using System.Data;
using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Semavex.BlockFlow.PostgreSql.Tests;

/// <summary>BlockFlow writes and reads inside the application's own transaction.</summary>
public sealed class TransactionTests(PostgresFixture postgres) : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly byte[] MasterKey = LocalKeyProvider.GenerateKey();

    private readonly string _schema = PostgresFixture.NewSchemaName();
    private ServiceProvider _services = null!;
    private NpgsqlDataSource _dataSource = null!;

    private IBlockFlowStore Store => _services.GetRequiredService<IBlockFlowStore>();

    public async ValueTask InitializeAsync()
    {
        _services = postgres.CreateServices(_schema, blockFlow => blockFlow
            .UseKeyProvider(new LocalKeyProvider("test-1", MasterKey))
            .AddEntity<Parcel>()
            .AddEntity<Patient>());
        await _services.EnsureBlockFlowSchemaAsync(Ct);

        // The application's own table, next to BlockFlow's.
        _dataSource = NpgsqlDataSource.Create(postgres.ConnectionString);
        await using var command = _dataSource.CreateCommand($"CREATE TABLE \"{_schema}\".shipping_label (parcel_id uuid PRIMARY KEY)");
        await command.ExecuteNonQueryAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _dataSource.DisposeAsync();
    }

    private static Parcel NewParcel() => new() { Id = Guid.NewGuid(), Sender = "alice", Items = 1, Recipient = "Bob" };

    private async Task AddLabelAsync(NpgsqlTransaction transaction, Guid parcelId)
    {
        await using var command = new NpgsqlCommand(
            $"INSERT INTO \"{_schema}\".shipping_label (parcel_id) VALUES ($1)", transaction.Connection, transaction)
        {
            Parameters = { new() { Value = parcelId } },
        };
        await command.ExecuteNonQueryAsync(Ct);
    }

    private async Task<long> CountLabelsAsync()
    {
        await using var command = _dataSource.CreateCommand($"SELECT count(*) FROM \"{_schema}\".shipping_label");
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    private async Task<VerificationReport> VerifyAsync() =>
        await _services.GetRequiredService<IBlockFlowAuditor>().VerifyAsync(cancellationToken: Ct);

    [Fact]
    public async Task Committing_keeps_the_applications_changes_and_blockflows_together()
    {
        var parcel = NewParcel();

        await using (var connection = await _dataSource.OpenConnectionAsync(Ct))
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            await AddLabelAsync(transaction, parcel.Id);
            await Store.WithTransaction(transaction).InsertAsync(parcel, Ct);

            Assert.Null(await Store.FindAsync<Parcel>(parcel.Id, Ct)); // not visible outside until committed
            await transaction.CommitAsync(Ct);
        }

        Assert.Equal(1, await CountLabelsAsync());
        Assert.Equal("Bob", (await Store.FindAsync<Parcel>(parcel.Id, Ct))!.Recipient);
        Assert.True((await VerifyAsync()).IsValid);
    }

    [Fact]
    public async Task Rolling_back_undoes_both_and_leaves_no_gap_in_the_ledger()
    {
        var parcel = NewParcel();

        await using (var connection = await _dataSource.OpenConnectionAsync(Ct))
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            await AddLabelAsync(transaction, parcel.Id);
            var store = Store.WithTransaction(transaction);
            await store.InsertAsync(parcel, Ct);
            await store.UpdateAsync(parcel, Ct);
            await transaction.RollbackAsync(Ct);
        }

        Assert.Equal(0, await CountLabelsAsync());
        Assert.Null(await Store.FindAsync<Parcel>(parcel.Id, Ct));
        Assert.Empty(await Store.GetHistoryAsync<Parcel>(parcel.Id, Ct));

        // The next write takes the sequence the rolled-back one would have had.
        var receipt = await Store.InsertAsync(NewParcel(), Ct);
        Assert.Equal(1, receipt.Sequence);
        Assert.True((await VerifyAsync()).IsValid);
    }

    [Fact]
    public async Task Reads_in_the_transaction_see_its_uncommitted_writes()
    {
        var parcel = NewParcel();

        await using var connection = await _dataSource.OpenConnectionAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        var store = Store.WithTransaction(transaction);
        await store.InsertAsync(parcel, Ct);
        parcel.Items = 7;
        await store.UpdateAsync(parcel, Ct);

        Assert.Equal(7, (await store.FindAsync<Parcel>(parcel.Id, Ct))!.Items);
        Assert.Equal(2, (await store.GetHistoryAsync<Parcel>(parcel.Id, Ct)).Count);
        Assert.Equal(parcel.Id, (await store.Query<Parcel>().Where(p => p.Items == 7).FirstOrDefaultAsync(Ct))?.Id);
        Assert.Equal(1, await store.Query<Parcel>().CountAsync(Ct));
        Assert.Equal(0, await Store.Query<Parcel>().CountAsync(Ct));
    }

    [Fact]
    public async Task A_failed_write_is_undone_without_aborting_the_transaction()
    {
        var existing = NewParcel();
        await Store.InsertAsync(existing, Ct);
        var other = NewParcel();

        await using (var connection = await _dataSource.OpenConnectionAsync(Ct))
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            var store = Store.WithTransaction(transaction);
            await store.InsertAsync(other, Ct);

            await Assert.ThrowsAsync<EntityAlreadyExistsException>(() => store.InsertAsync(existing, Ct));

            // A database error inside a write, too, is undone just for that write.
            var unstorable = NewParcel();
            unstorable.Note = "\0";
            await Assert.ThrowsAsync<ArgumentException>(() => store.InsertAsync(unstorable, Ct));

            await AddLabelAsync(transaction, other.Id);
            await transaction.CommitAsync(Ct);
        }

        Assert.Equal(1, await CountLabelsAsync());
        Assert.NotNull(await Store.FindAsync<Parcel>(other.Id, Ct));
        Assert.True((await VerifyAsync()).IsValid);
    }

    [Fact]
    public async Task Every_kind_of_change_works_in_a_transaction()
    {
        var parcel = NewParcel();
        var patient = new Patient { Id = Guid.NewGuid(), Clinic = "north", Name = "Ada", Diagnosis = "Flu" };

        await using (var connection = await _dataSource.OpenConnectionAsync(Ct))
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            var store = Store.WithTransaction(transaction);
            await store.InsertAsync(parcel, Ct);
            await store.UpdateAsync(parcel, Ct);
            await store.DeleteAsync<Parcel>(parcel.Id, expectedVersion: 2, Ct);
            await store.InsertAsync(patient, Ct);
            await store.EraseAsync<Patient>(patient.Id, Ct);
            await transaction.CommitAsync(Ct);
        }

        Assert.Equal(
            [ChangeKind.Insert, ChangeKind.Update, ChangeKind.Delete],
            (await Store.GetHistoryAsync<Parcel>(parcel.Id, Ct)).Select(entry => entry.Kind));
        Assert.All(await Store.GetHistoryAsync<Patient>(patient.Id, Ct), entry => Assert.Null(entry.Entity));
        Assert.True((await VerifyAsync()).IsValid);
    }

    [Fact]
    public async Task Other_writers_wait_for_the_transaction_and_the_chain_stays_intact()
    {
        await using var connection = await _dataSource.OpenConnectionAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await Store.WithTransaction(transaction).InsertAsync(NewParcel(), Ct);

        // Holds the parcel table's write lock until the transaction ends.
        var outside = Store.InsertAsync(NewParcel(), Ct);
        await Task.Delay(TimeSpan.FromMilliseconds(300), Ct);
        Assert.False(outside.IsCompleted);

        await transaction.CommitAsync(Ct);
        var receipt = await outside;

        Assert.Equal(2, receipt.Sequence);
        Assert.True((await VerifyAsync()).IsValid);
    }

    [Theory]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.Serializable)]
    public async Task Writes_in_stricter_isolation_levels_are_refused_and_the_transaction_stays_usable(IsolationLevel isolationLevel)
    {
        var parcel = NewParcel();

        await using (var connection = await _dataSource.OpenConnectionAsync(Ct))
        await using (var transaction = await connection.BeginTransactionAsync(isolationLevel, Ct))
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => Store.WithTransaction(transaction).InsertAsync(parcel, Ct));
            Assert.Contains("READ COMMITTED", error.Message, StringComparison.Ordinal);

            await AddLabelAsync(transaction, parcel.Id);
            await transaction.CommitAsync(Ct);
        }

        Assert.Equal(1, await CountLabelsAsync());
        Assert.Null(await Store.FindAsync<Parcel>(parcel.Id, Ct));
    }

    [Fact]
    public async Task Only_open_postgresql_transactions_can_be_joined()
    {
        await using var connection = await _dataSource.OpenConnectionAsync(Ct);
        var transaction = await connection.BeginTransactionAsync(Ct);
        await transaction.CommitAsync(Ct);

        Assert.Throws<ArgumentException>(() => Store.WithTransaction(transaction));
        Assert.Throws<ArgumentException>(() => Store.WithTransaction(new OtherTransaction()));
    }

    /// <summary>A transaction from some other database provider.</summary>
    private sealed class OtherTransaction : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

        protected override DbConnection? DbConnection => null;

        public override void Commit()
        {
        }

        public override void Rollback()
        {
        }
    }
}
