using Microsoft.Extensions.DependencyInjection;

namespace Semavex.BlockFlow.PostgreSql.Tests;

/// <summary>Optimistic concurrency through the [Version] property.</summary>
public sealed class ConcurrencyTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly byte[] MasterKey = LocalKeyProvider.GenerateKey();

    private async Task<ServiceProvider> StartAsync()
    {
        var services = postgres.CreateServices(PostgresFixture.NewSchemaName(), blockFlow => blockFlow
            .UseKeyProvider(new LocalKeyProvider("test-1", MasterKey))
            .AddEntity<Parcel>()
            .AddEntity<Patient>());
        await services.EnsureBlockFlowSchemaAsync(Ct);
        return services;
    }

    private static Parcel NewParcel() => new() { Id = Guid.NewGuid(), Sender = "alice", Items = 1, Recipient = "Bob" };

    [Fact]
    public async Task Every_read_and_write_sets_the_version()
    {
        await using var services = await StartAsync();
        var store = services.GetRequiredService<IBlockFlowStore>();
        var parcel = NewParcel();

        await store.InsertAsync(parcel, Ct);
        Assert.Equal(1, parcel.Version);

        parcel.Items = 2;
        await store.UpdateAsync(parcel, Ct);
        Assert.Equal(2, parcel.Version);

        Assert.Equal(2, (await store.FindAsync<Parcel>(parcel.Id, Ct))!.Version);
        Assert.Equal(2, (await store.Query<Parcel>().FirstOrDefaultAsync(Ct))!.Version);
        Assert.Equal([1, 2], (await store.GetHistoryAsync<Parcel>(parcel.Id, Ct)).Select(entry => entry.Entity!.Version));
    }

    [Fact]
    public async Task The_version_is_kept_in_the_ledger_not_in_the_stored_data()
    {
        await using var services = await StartAsync();
        var store = services.GetRequiredService<IBlockFlowStore>();
        var parcel = NewParcel();
        await store.InsertAsync(parcel, Ct);

        var attributes = (await postgres.QueryAsync(
            $"SELECT attributes::text FROM \"{services.GetRequiredService<Model.BlockFlowModel>().Schema}\".parcel",
            reader => reader.GetString(0),
            Ct)).Single();

        Assert.DoesNotContain("Version", attributes, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_update_based_on_a_stale_version_is_rejected()
    {
        await using var services = await StartAsync();
        var store = services.GetRequiredService<IBlockFlowStore>();
        var parcel = NewParcel();
        await store.InsertAsync(parcel, Ct);

        var mine = (await store.FindAsync<Parcel>(parcel.Id, Ct))!;
        var theirs = (await store.FindAsync<Parcel>(parcel.Id, Ct))!;
        theirs.Items = 5;
        await store.UpdateAsync(theirs, Ct);

        mine.Items = 9;
        var conflict = await Assert.ThrowsAsync<ConcurrencyConflictException>(() => store.UpdateAsync(mine, Ct));

        Assert.Equal((1, 2), (conflict.ExpectedVersion, conflict.ActualVersion));
        Assert.Equal(1, mine.Version);
        Assert.Equal(5, (await store.FindAsync<Parcel>(parcel.Id, Ct))!.Items);
        Assert.Equal(2, (await store.GetHistoryAsync<Parcel>(parcel.Id, Ct)).Count);
    }

    [Fact]
    public async Task An_entity_that_was_never_read_cant_overwrite_one_that_exists()
    {
        await using var services = await StartAsync();
        var store = services.GetRequiredService<IBlockFlowStore>();
        var parcel = NewParcel();
        await store.InsertAsync(parcel, Ct);

        var blind = NewParcel();
        blind.Id = parcel.Id;

        var conflict = await Assert.ThrowsAsync<ConcurrencyConflictException>(() => store.UpdateAsync(blind, Ct));
        Assert.Equal(0, conflict.ExpectedVersion);
    }

    [Fact]
    public async Task Only_one_of_two_concurrent_updates_from_the_same_version_succeeds()
    {
        await using var services = await StartAsync();
        var store = services.GetRequiredService<IBlockFlowStore>();
        var parcel = NewParcel();
        await store.InsertAsync(parcel, Ct);

        // Both read version 1 before either writes.
        var copies = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => store.FindAsync<Parcel>(parcel.Id, Ct)));

        var updates = copies.Select(async (copy, index) =>
        {
            copy!.Items = 10 + index;
            try
            {
                await store.UpdateAsync(copy, Ct);
                return true;
            }
            catch (ConcurrencyConflictException)
            {
                return false;
            }
        });

        var results = await Task.WhenAll(updates);

        Assert.Single(results, succeeded => succeeded);
        Assert.Equal(2, (await store.FindAsync<Parcel>(parcel.Id, Ct))!.Version);
    }

    [Fact]
    public async Task A_delete_can_require_the_version_the_caller_read()
    {
        await using var services = await StartAsync();
        var store = services.GetRequiredService<IBlockFlowStore>();
        var parcel = NewParcel();
        await store.InsertAsync(parcel, Ct);
        await store.UpdateAsync(parcel, Ct);

        var conflict = await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => store.DeleteAsync<Parcel>(parcel.Id, expectedVersion: 1, Ct));
        Assert.Equal(2, conflict.ActualVersion);
        Assert.NotNull(await store.FindAsync<Parcel>(parcel.Id, Ct));

        var receipt = await store.DeleteAsync<Parcel>(parcel.Id, expectedVersion: 2, Ct);
        Assert.Equal((3, ChangeKind.Delete), (receipt.Version, receipt.Kind));
    }

    [Fact]
    public async Task A_value_postgres_cant_store_is_rejected_clearly_and_nothing_is_written()
    {
        await using var services = await StartAsync();
        var store = services.GetRequiredService<IBlockFlowStore>();
        var parcel = NewParcel();
        parcel.Note = "before\0after";

        var error = await Assert.ThrowsAsync<ArgumentException>(() => store.InsertAsync(parcel, Ct));

        Assert.Contains("[Encrypted]", error.Message, StringComparison.Ordinal);
        Assert.Null(await store.FindAsync<Parcel>(parcel.Id, Ct));
        Assert.Empty(await store.GetHistoryAsync<Parcel>(parcel.Id, Ct));
        Assert.True((await services.GetRequiredService<IBlockFlowAuditor>().VerifyAsync(cancellationToken: Ct)).IsValid);
    }

    [Fact]
    public async Task Without_a_version_property_the_last_write_wins()
    {
        await using var services = await StartAsync();
        var store = services.GetRequiredService<IBlockFlowStore>();
        var patient = new Patient { Id = Guid.NewGuid(), Clinic = "north", Name = "Ada" };
        await store.InsertAsync(patient, Ct);

        var first = (await store.FindAsync<Patient>(patient.Id, Ct))!;
        var second = (await store.FindAsync<Patient>(patient.Id, Ct))!;
        first.Visits = 1;
        second.Visits = 2;
        await store.UpdateAsync(first, Ct);
        await store.UpdateAsync(second, Ct);

        Assert.Equal(2, (await store.FindAsync<Patient>(patient.Id, Ct))!.Visits);
    }
}
