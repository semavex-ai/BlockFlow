using Npgsql;

namespace PaymentsApi;

/// <summary>
/// The application's own table, outside BlockFlow. Settling or refunding a payment changes the
/// balance in the same transaction as the payment, so the two never disagree.
/// </summary>
public sealed class AccountBalances(NpgsqlDataSource dataSource)
{
    public async Task EnsureTableAsync(CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            "CREATE TABLE IF NOT EXISTS public.account_balance (account_id text PRIMARY KEY, balance numeric NOT NULL)");
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Adds <paramref name="amount"/> to the account's balance, in the caller's transaction.</summary>
    public async Task<decimal> AdjustAsync(NpgsqlTransaction transaction, string accountId, decimal amount, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO public.account_balance (account_id, balance) VALUES ($1, $2)
            ON CONFLICT (account_id) DO UPDATE SET balance = account_balance.balance + EXCLUDED.balance
            RETURNING balance
            """,
            transaction.Connection,
            transaction)
        {
            Parameters = { new() { Value = accountId }, new() { Value = amount } },
        };

        return (decimal)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<decimal> GetAsync(string accountId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("SELECT balance FROM public.account_balance WHERE account_id = $1");
        command.Parameters.Add(new() { Value = accountId });
        return await command.ExecuteScalarAsync(cancellationToken) as decimal? ?? 0m;
    }
}
