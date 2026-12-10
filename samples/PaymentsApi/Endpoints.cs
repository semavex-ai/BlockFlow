using System.Globalization;
using Npgsql;
using Semavex.BlockFlow;

namespace PaymentsApi;

public static class Endpoints
{
    public static void MapPayers(this IEndpointRouteBuilder app)
    {
        var payers = app.MapGroup("/payers");

        payers.MapPost("/", async (CreatePayer request, IBlockFlowStore store, CancellationToken ct) =>
        {
            var payer = new Payer
            {
                Id = Guid.CreateVersion7(),
                Name = request.Name,
                Iban = request.Iban,
                CreatedAt = DateTimeOffset.UtcNow,
            };

            await store.InsertAsync(payer, ct);
            return Results.Created($"/payers/{payer.Id}", payer);
        });

        payers.MapGet("/{id:guid}", async (Guid id, IBlockFlowStore store, CancellationToken ct) =>
            await store.FindAsync<Payer>(id, ct) is { } payer ? Results.Ok(payer) : Results.NotFound());

        // The right to erasure: the payer's data key is destroyed, so their name and IBAN can't be
        // read anywhere, including the ledger. The ledger still verifies, and payments are untouched.
        payers.MapDelete("/{id:guid}", async (Guid id, IBlockFlowStore store, CancellationToken ct) =>
        {
            try
            {
                await store.EraseAsync<Payer>(id, ct);
                return Results.NoContent();
            }
            catch (EntityNotFoundException)
            {
                return Results.NotFound();
            }
            catch (EntityErasedException)
            {
                return Results.NoContent();
            }
        });
    }

    public static void MapPayments(this IEndpointRouteBuilder app)
    {
        var payments = app.MapGroup("/payments");

        payments.MapPost("/", async (CreatePayment request, IBlockFlowStore store, CancellationToken ct) =>
        {
            if (request.Amount <= 0 || request.Currency.Length != 3)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["payment"] = ["The amount must be positive and the currency a three-letter code."],
                });
            }

            if (await store.FindAsync<Payer>(request.PayerId, ct) is null)
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Unknown payer.");
            }

            var payment = new Payment
            {
                Id = Guid.CreateVersion7(),
                AccountId = request.AccountId,
                PayerId = request.PayerId,
                Amount = request.Amount,
                Currency = request.Currency.ToUpperInvariant(),
                Reference = request.Reference,
                Status = PaymentStatus.Pending,
                CreatedAt = DateTimeOffset.UtcNow,
            };

            await store.InsertAsync(payment, ct);
            return WithETag(Results.Created($"/payments/{payment.Id}", payment), payment.Version);
        });

        payments.MapGet("/{id:guid}", async (Guid id, IBlockFlowStore store, CancellationToken ct) =>
            await store.FindAsync<Payment>(id, ct) is { } payment ? WithETag(Results.Ok(payment), payment.Version) : Results.NotFound());

        // Filters run in PostgreSQL. AccountId, PayerId, Status and CreatedAt are [Indexed].
        payments.MapGet("/", async (
            IBlockFlowStore store,
            string? accountId,
            Guid? payerId,
            PaymentStatus? status,
            DateTimeOffset? since,
            int? page,
            int? pageSize,
            CancellationToken ct) =>
        {
            var size = pageSize ?? 20;
            var number = page ?? 1;
            if (number < 1 || size is < 1 or > 100)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["page"] = ["page starts at 1, and pageSize is between 1 and 100."],
                });
            }

            var query = store.Query<Payment>();
            if (accountId is not null)
            {
                query = query.Where(payment => payment.AccountId == accountId);
            }

            if (payerId is { } payer)
            {
                query = query.Where(payment => payment.PayerId == payer);
            }

            if (status is { } wanted)
            {
                query = query.Where(payment => payment.Status == wanted);
            }

            if (since is { } from)
            {
                query = query.Where(payment => payment.CreatedAt >= from);
            }

            var total = await query.CountAsync(ct);
            var items = await query
                .OrderByDescending(payment => payment.CreatedAt)
                .Skip((number - 1) * size)
                .Take(size)
                .ToListAsync(ct);

            return Results.Ok(new { total, page = number, pageSize = size, items });
        });

        payments.MapPost("/{id:guid}/settle", (Guid id, HttpRequest request, NpgsqlDataSource dataSource, IBlockFlowStore store, AccountBalances balances, CancellationToken ct) =>
            ChangeStatusAsync(id, request, dataSource, store, balances, PaymentStatus.Pending, PaymentStatus.Settled, ct));

        payments.MapPost("/{id:guid}/refund", (Guid id, HttpRequest request, NpgsqlDataSource dataSource, IBlockFlowStore store, AccountBalances balances, CancellationToken ct) =>
            ChangeStatusAsync(id, request, dataSource, store, balances, PaymentStatus.Settled, PaymentStatus.Refunded, ct));

        // Every version, oldest first. After the payer is erased, the payments' history still reads.
        payments.MapGet("/{id:guid}/history", async (Guid id, IBlockFlowStore store, CancellationToken ct) =>
        {
            var history = await store.GetHistoryAsync<Payment>(id, ct);
            return history.Count == 0 ? Results.NotFound() : Results.Ok(history);
        });

        app.MapGet("/accounts/{accountId}", async (string accountId, AccountBalances balances, CancellationToken ct) =>
            Results.Ok(new { accountId, balance = await balances.GetAsync(accountId, ct) }));
    }

    public static void MapAudit(this IEndpointRouteBuilder app)
    {
        // Checks the whole ledger, every current state and every checkpoint. Run it on a schedule.
        app.MapGet("/audit", async (IBlockFlowAuditor auditor, CancellationToken ct) =>
            Results.Ok(await auditor.VerifyAsync(cancellationToken: ct)));

        // Checkpoints are also created every few minutes; this creates one now.
        app.MapPost("/audit/checkpoints", async (IBlockFlowAuditor auditor, CancellationToken ct) =>
            Results.Ok(await auditor.CreateCheckpointAsync(ct)));
    }

    /// <summary>
    /// Settles or refunds a payment and changes the account's balance in one transaction. The client
    /// sends the ETag it last saw in If-Match; if the payment changed since, nothing is changed.
    /// </summary>
    private static async Task<IResult> ChangeStatusAsync(
        Guid id,
        HttpRequest request,
        NpgsqlDataSource dataSource,
        IBlockFlowStore store,
        AccountBalances balances,
        PaymentStatus from,
        PaymentStatus to,
        CancellationToken ct)
    {
        if (!TryReadIfMatch(request, out var expectedVersion))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status428PreconditionRequired,
                title: "Send the payment's ETag in an If-Match header.");
        }

        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var ledger = store.WithTransaction(transaction);

        var payment = await ledger.FindAsync<Payment>(id, ct);
        if (payment is null)
        {
            return Results.NotFound();
        }

        if (payment.Version != expectedVersion)
        {
            return Changed(payment.Version);
        }

        if (payment.Status != from)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: $"The payment is {payment.Status}.");
        }

        payment.Status = to;
        if (to == PaymentStatus.Settled)
        {
            payment.SettledAt = DateTimeOffset.UtcNow;
        }
        else
        {
            payment.RefundedAt = DateTimeOffset.UtcNow;
        }

        try
        {
            // Checks the version again under BlockFlow's write lock, in case another request got
            // there between the read and now.
            await ledger.UpdateAsync(payment, ct);
        }
        catch (ConcurrencyConflictException conflict)
        {
            return Changed(conflict.ActualVersion);
        }

        var balance = await balances.AdjustAsync(
            transaction,
            payment.AccountId,
            to == PaymentStatus.Settled ? payment.Amount : -payment.Amount,
            ct);

        await transaction.CommitAsync(ct);
        return WithETag(Results.Ok(new { payment, balance }), payment.Version);
    }

    private static IResult Changed(int currentVersion) =>
        Results.Problem(
            statusCode: StatusCodes.Status412PreconditionFailed,
            title: "The payment was changed by someone else.",
            detail: $"It's at version {currentVersion}. Get it again, then retry.");

    private static bool TryReadIfMatch(HttpRequest request, out int version)
    {
        version = 0;
        var value = request.Headers.IfMatch.ToString();
        return value.Length > 2 && value[0] == '"' && value[^1] == '"' &&
               int.TryParse(value.AsSpan(1, value.Length - 2), NumberStyles.None, CultureInfo.InvariantCulture, out version);
    }

    private static IResult WithETag(IResult result, int version) => new ETagResult(result, $"\"{version}\"");

    private sealed class ETagResult(IResult inner, string etag) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.Headers.ETag = etag;
            return inner.ExecuteAsync(httpContext);
        }
    }
}
