using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using Npgsql;
using NpgsqlTypes;
using Semavex.BlockFlow.Model;
using Semavex.BlockFlow.Storage;

namespace Semavex.BlockFlow.PostgreSql;

/// <summary>Implements BlockFlow's storage contract on PostgreSQL.</summary>
internal sealed class PostgreSqlStorage : IBlockFlowStorage
{
    private readonly PostgreSqlConnectionSource _connectionSource;
    private readonly string _schema;
    private readonly Dictionary<Type, PostgreSqlEntitySql> _sql;
    private readonly string _selectChainKey;
    private readonly string _insertChainKey;

    // The application's transaction this storage joined, if any.
    private readonly NpgsqlTransaction? _transaction;

    public PostgreSqlStorage(PostgreSqlConnectionSource connectionSource, BlockFlowModel model)
    {
        _connectionSource = connectionSource;
        _schema = model.Schema;
        _sql = model.Entities.ToDictionary(entity => entity.ClrType, entity => new PostgreSqlEntitySql(model.Schema, entity));

        var chainKeyTable = PostgreSqlSchemaScript.ChainKeyTable(model.Schema);
        _selectChainKey = $"SELECT key_id, wrapped_key FROM {chainKeyTable} WHERE id = 1";
        _insertChainKey = $"INSERT INTO {chainKeyTable} (id, key_id, wrapped_key) VALUES (1, $1, $2) ON CONFLICT (id) DO NOTHING";
    }

    private PostgreSqlStorage(PostgreSqlStorage storage, NpgsqlTransaction transaction)
    {
        _connectionSource = storage._connectionSource;
        _schema = storage._schema;
        _sql = storage._sql;
        _selectChainKey = storage._selectChainKey;
        _insertChainKey = storage._insertChainKey;
        _transaction = transaction;
    }

    public IBlockFlowStorage WithTransaction(DbTransaction transaction)
    {
        if (transaction is not NpgsqlTransaction npgsqlTransaction)
        {
            throw new ArgumentException(
                $"BlockFlow stores data in PostgreSQL, so it needs an NpgsqlTransaction, not a {transaction.GetType().Name}.",
                nameof(transaction));
        }

        try
        {
            // Npgsql keeps the connection after a transaction ends, but refuses to report its isolation level.
            if (npgsqlTransaction.Connection is not null)
            {
                _ = npgsqlTransaction.IsolationLevel;
                return new PostgreSqlStorage(this, npgsqlTransaction);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException)
        {
            throw new ArgumentException("The transaction has already been committed or rolled back.", nameof(transaction), exception);
        }

        throw new ArgumentException("The transaction has already been committed or rolled back.", nameof(transaction));
    }

    public Task<CurrentRecord?> ReadCurrentAsync(EntityModel entity, object key, CancellationToken cancellationToken) =>
        TranslateErrors(async () =>
        {
            await using var command = CreateCommand(Sql(entity).SelectCurrent);
            command.Parameters.Add(new NpgsqlParameter { Value = key });

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? PostgreSqlEntitySql.ReadCurrent(reader, key)
                : null;
        });

    public Task<IReadOnlyList<LedgerRecord>> ReadLedgerAsync(EntityModel entity, object key, CancellationToken cancellationToken) =>
        TranslateErrors<IReadOnlyList<LedgerRecord>>(async () =>
        {
            await using var command = CreateCommand(Sql(entity).SelectLedger);
            command.Parameters.Add(new NpgsqlParameter { Value = key });

            var records = new List<LedgerRecord>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                records.Add(PostgreSqlEntitySql.ReadLedger(reader, key));
            }

            return records;
        });

    public Task<DataKeyRecord?> ReadDataKeyAsync(EntityModel entity, object key, CancellationToken cancellationToken) =>
        TranslateErrors(async () =>
        {
            await using var command = CreateCommand(Sql(entity).SelectDataKey);
            command.Parameters.Add(new NpgsqlParameter { Value = key });

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? PostgreSqlEntitySql.ReadDataKey(reader, key)
                : null;
        });

    public Task<ChainKeyRecord?> ReadChainKeyAsync(CancellationToken cancellationToken) =>
        TranslateErrors(async () =>
        {
            await using var command = _connectionSource.DataSource.CreateCommand(_selectChainKey);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? new ChainKeyRecord(reader.GetString(0), reader.GetFieldValue<byte[]>(1))
                : null;
        });

    public Task<ChainKeyRecord> CreateChainKeyAsync(ChainKeyRecord candidate, CancellationToken cancellationToken) =>
        TranslateErrors(async () =>
        {
            await using (var command = _connectionSource.DataSource.CreateCommand(_insertChainKey))
            {
                command.Parameters.Add(new NpgsqlParameter { Value = candidate.MasterKeyId });
                command.Parameters.Add(new NpgsqlParameter { Value = candidate.WrappedKey });
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            return await ReadChainKeyAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"The chain key of schema '{_schema}' couldn't be stored.");
        });

    public Task<IStorageWriteSession> BeginWriteAsync(EntityModel entity, CancellationToken cancellationToken) =>
        TranslateErrors<IStorageWriteSession>(async () => _transaction is null
            ? await PostgreSqlWriteSession.BeginAsync(_connectionSource.DataSource, Sql(entity), cancellationToken).ConfigureAwait(false)
            : await PostgreSqlWriteSession.JoinAsync(_transaction, Sql(entity), cancellationToken).ConfigureAwait(false));

    public Task<LedgerHead> ReadHeadAsync(EntityModel entity, CancellationToken cancellationToken) =>
        TranslateErrors(async () =>
        {
            await using var command = _connectionSource.DataSource.CreateCommand(Sql(entity).SelectHead);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? new LedgerHead(reader.GetInt64(0), reader.GetFieldValue<byte[]>(1))
                : PostgreSqlEntitySql.EmptyHead();
        });

    public Task<IStorageReadSession> BeginReadAsync(EntityModel entity, CancellationToken cancellationToken) =>
        TranslateErrors<IStorageReadSession>(async () =>
            await PostgreSqlReadSession.BeginAsync(_connectionSource.DataSource, Sql(entity), cancellationToken)
                .ConfigureAwait(false));

    public Task<IReadOnlyList<QueryRow>> QueryAsync(EntityModel entity, QuerySpec query, CancellationToken cancellationToken) =>
        TranslateErrors<IReadOnlyList<QueryRow>>(async () =>
        {
            await using var command = PostgreSqlQuerySql.Select(CreateCommand(""), _schema, entity, query);

            var rows = new List<QueryRow>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(PostgreSqlQuerySql.ReadRow(reader));
            }

            return rows;
        });

    public Task<long> CountAsync(EntityModel entity, QuerySpec query, CancellationToken cancellationToken) =>
        TranslateErrors(async () =>
        {
            await using var command = PostgreSqlQuerySql.Count(CreateCommand(""), _schema, entity, query);
            return (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        });

    private PostgreSqlEntitySql Sql(EntityModel entity) => _sql[entity.ClrType];

    /// <summary>A command on the joined transaction, or on a pooled connection of its own.</summary>
    private NpgsqlCommand CreateCommand(string sql) =>
        _transaction is null
            ? _connectionSource.DataSource.CreateCommand(sql)
            : new NpgsqlCommand(sql, _transaction.Connection, _transaction);

    /// <summary>Turns "table doesn't exist" into an explanation of what to do.</summary>
    private async Task<T> TranslateErrors<T>(Func<Task<T>> operation)
    {
        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            throw MissingTables(_schema, exception);
        }
    }

    public static InvalidOperationException MissingTables(string schema, Exception innerException) => new(
        $"BlockFlow's tables don't exist in schema '{schema}', or are out of date. Call " +
        "EnsureBlockFlowSchemaAsync() at startup, or run the script from IBlockFlowSchema.GenerateScript().",
        innerException);
}

/// <summary>
/// A write transaction holding one entity table's advisory lock: BlockFlow's own, or a savepoint in
/// the application's transaction.
/// </summary>
internal sealed class PostgreSqlWriteSession : IStorageWriteSession
{
    private const string Savepoint = "blockflow_write";

    // Every write reads the ledger head after taking the lock. Under READ COMMITTED each statement
    // sees what was committed before it; under REPEATABLE READ or SERIALIZABLE it would see a
    // snapshot from before the lock was granted, and miss the entries the previous writer added.
    private const string LockSql =
        "SELECT current_setting('transaction_isolation'), pg_advisory_xact_lock($1)";

    private readonly NpgsqlConnection _connection;
    private readonly NpgsqlTransaction _transaction;
    private readonly PostgreSqlEntitySql _sql;
    private readonly bool _joined;
    private bool _completed;

    private PostgreSqlWriteSession(NpgsqlConnection connection, NpgsqlTransaction transaction, PostgreSqlEntitySql sql, bool joined)
    {
        _connection = connection;
        _transaction = transaction;
        _sql = sql;
        _joined = joined;
    }

    public static async Task<PostgreSqlWriteSession> BeginAsync(
        NpgsqlDataSource dataSource,
        PostgreSqlEntitySql sql,
        CancellationToken cancellationToken)
    {
        var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Explicit, in case the server's default isolation level is stricter.
            var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
                .ConfigureAwait(false);

            var session = new PostgreSqlWriteSession(connection, transaction, sql, joined: false);
            await session.LockAsync(cancellationToken).ConfigureAwait(false);
            return session;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Joins the application's transaction. A savepoint lets a failed write be undone without
    /// aborting the rest of the transaction; the lock is held until the transaction ends.
    /// </summary>
    public static async Task<PostgreSqlWriteSession> JoinAsync(
        NpgsqlTransaction transaction,
        PostgreSqlEntitySql sql,
        CancellationToken cancellationToken)
    {
        var connection = transaction.Connection
            ?? throw new InvalidOperationException("The transaction has already been committed or rolled back.");

        await transaction.SaveAsync(Savepoint, cancellationToken).ConfigureAwait(false);

        var session = new PostgreSqlWriteSession(connection, transaction, sql, joined: true);
        try
        {
            await session.LockAsync(cancellationToken).ConfigureAwait(false);
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task LockAsync(CancellationToken cancellationToken)
    {
        await using var command = Command(LockSql);
        command.Parameters.Add(new NpgsqlParameter { Value = _sql.LockKey });

        string isolation;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            isolation = reader.GetString(0);
        }

        if (isolation != "read committed")
        {
            throw new InvalidOperationException(
                $"BlockFlow can only write in READ COMMITTED transactions; this one is {isolation.ToUpperInvariant()}. " +
                "Begin the transaction with the default isolation level.");
        }
    }

    public async Task<LedgerHead> ReadHeadAsync(CancellationToken cancellationToken)
    {
        await using var command = Command(_sql.SelectHead);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new LedgerHead(reader.GetInt64(0), reader.GetFieldValue<byte[]>(1))
            : PostgreSqlEntitySql.EmptyHead();
    }

    // Every write reads the entity's state first, so this is where missing tables show up.
    public async Task<EntityState> ReadEntityStateAsync(object key, CancellationToken cancellationToken)
    {
        try
        {
            return await ReadEntityStateCoreAsync(key, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            throw PostgreSqlStorage.MissingTables(_sql.Schema, exception);
        }
    }

    private async Task<EntityState> ReadEntityStateCoreAsync(object key, CancellationToken cancellationToken)
    {
        await using var batch = new NpgsqlBatch(_connection, _transaction)
        {
            BatchCommands =
            {
                new NpgsqlBatchCommand(_sql.SelectCurrent) { Parameters = { new NpgsqlParameter { Value = key } } },
                new NpgsqlBatchCommand(_sql.SelectLastVersion) { Parameters = { new NpgsqlParameter { Value = key } } },
                new NpgsqlBatchCommand(_sql.SelectDataKey) { Parameters = { new NpgsqlParameter { Value = key } } },
            },
        };

        await using var reader = await batch.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        var current = await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? PostgreSqlEntitySql.ReadCurrent(reader, key)
            : null;

        await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        var lastVersion = reader.GetInt32(0);

        await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
        var dataKey = await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? PostgreSqlEntitySql.ReadDataKey(reader, key)
            : null;

        return new EntityState(current, lastVersion, dataKey);
    }

    public Task AppendAsync(LedgerRecord record, CancellationToken cancellationToken) =>
        ExecuteAsync(
            _sql.InsertLedger,
            cancellationToken,
            new NpgsqlParameter { Value = record.Sequence },
            new NpgsqlParameter { Value = record.EntityKey },
            new NpgsqlParameter { Value = record.Version },
            new NpgsqlParameter { Value = (short)record.Kind },
            new NpgsqlParameter { Value = record.RecordedAt },
            Bytes(record.Payload),
            new NpgsqlParameter { Value = record.EntryHash },
            new NpgsqlParameter { Value = record.ChainValue });

    public async Task WriteCurrentAsync(CurrentRecord record, CancellationToken cancellationToken)
    {
        try
        {
            await ExecuteAsync(
                _sql.UpsertCurrent,
                cancellationToken,
                new NpgsqlParameter { Value = record.EntityKey },
                new NpgsqlParameter { Value = record.Version },
                new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = record.Attributes },
                Bytes(record.Secrets),
                new NpgsqlParameter { Value = record.LedgerSequence },
                new NpgsqlParameter { Value = record.UpdatedAt }).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UntranslatableCharacter)
        {
            // The ledger entry was written first, but the failed statement rolls the write back.
            throw new ArgumentException(
                $"The {_sql.EntityName} with key '{record.EntityKey}' can't be stored: one of its unencrypted properties contains " +
                "a character PostgreSQL can't store in JSON, such as the null character U+0000. Remove it, or mark the property [Encrypted].",
                "entity",
                exception);
        }
    }

    public Task DeleteCurrentAsync(object key, CancellationToken cancellationToken) =>
        ExecuteAsync(_sql.DeleteCurrent, cancellationToken, new NpgsqlParameter { Value = key });

    public Task InsertDataKeyAsync(DataKeyRecord record, CancellationToken cancellationToken) =>
        ExecuteAsync(
            _sql.InsertDataKey,
            cancellationToken,
            new NpgsqlParameter { Value = record.EntityKey },
            new NpgsqlParameter { Value = record.MasterKeyId },
            Bytes(record.WrappedKey),
            new NpgsqlParameter { Value = record.CreatedAt });

    public Task EraseDataKeyAsync(object key, DateTimeOffset erasedAt, CancellationToken cancellationToken) =>
        ExecuteAsync(
            _sql.EraseDataKey,
            cancellationToken,
            new NpgsqlParameter { Value = key },
            new NpgsqlParameter { Value = erasedAt });

    public async Task CommitAsync(CancellationToken cancellationToken)
    {
        if (_joined)
        {
            // The changes stay in the application's transaction, which commits or rolls back on its own.
            await _transaction.ReleaseAsync(Savepoint, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await _transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        _completed = true;
    }

    public async ValueTask DisposeAsync()
    {
        if (!_joined)
        {
            await _transaction.DisposeAsync().ConfigureAwait(false);
            await _connection.DisposeAsync().ConfigureAwait(false);
            return;
        }

        if (_completed)
        {
            return;
        }

        // Undo just this write, which also clears an error, so the application's transaction stays usable.
        try
        {
            await _transaction.RollbackAsync(Savepoint).ConfigureAwait(false);
            await _transaction.ReleaseAsync(Savepoint).ConfigureAwait(false);
        }
        catch (Exception) when (_connection.FullState is ConnectionState.Closed || _connection.FullState.HasFlag(ConnectionState.Broken))
        {
            // The connection is gone and the transaction with it, so nothing of this write can commit.
        }
    }

    private NpgsqlCommand Command(string sql) => new(sql, _connection, _transaction);

    private async Task ExecuteAsync(string sql, CancellationToken cancellationToken, params NpgsqlParameter[] parameters)
    {
        await using var command = Command(sql);
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static NpgsqlParameter Bytes(byte[]? value) =>
        new() { NpgsqlDbType = NpgsqlDbType.Bytea, Value = (object?)value ?? DBNull.Value };
}

/// <summary>
/// A read-only transaction on one consistent snapshot (REPEATABLE READ), so verification sees the
/// tables as they were at one moment while writes continue.
/// </summary>
internal sealed class PostgreSqlReadSession : IStorageReadSession
{
    private readonly NpgsqlConnection _connection;
    private readonly NpgsqlTransaction _transaction;
    private readonly PostgreSqlEntitySql _sql;

    private PostgreSqlReadSession(NpgsqlConnection connection, NpgsqlTransaction transaction, PostgreSqlEntitySql sql)
    {
        _connection = connection;
        _transaction = transaction;
        _sql = sql;
    }

    public static async Task<PostgreSqlReadSession> BeginAsync(
        NpgsqlDataSource dataSource,
        PostgreSqlEntitySql sql,
        CancellationToken cancellationToken)
    {
        var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken)
                .ConfigureAwait(false);

            await using (var command = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, transaction))
            {
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            return new PostgreSqlReadSession(connection, transaction, sql);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public IAsyncEnumerable<LedgerRecord> ReadLedgerAsync(CancellationToken cancellationToken) =>
        ReadAsync(_sql.SelectAllLedger, PostgreSqlEntitySql.ReadLedgerWithKey, cancellationToken);

    public IAsyncEnumerable<LedgerEntryInfo> ReadHistoriesAsync(CancellationToken cancellationToken) =>
        ReadAsync(_sql.SelectHistories, PostgreSqlEntitySql.ReadHistory, cancellationToken);

    public IAsyncEnumerable<EntitySnapshot> ReadSnapshotsAsync(CancellationToken cancellationToken) =>
        ReadAsync(_sql.SelectSnapshots, PostgreSqlEntitySql.ReadSnapshot, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        await _transaction.DisposeAsync().ConfigureAwait(false);
        await _connection.DisposeAsync().ConfigureAwait(false);
    }

    private async IAsyncEnumerable<T> ReadAsync<T>(
        string sql,
        Func<NpgsqlDataReader, T> read,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, _connection, _transaction);

        NpgsqlDataReader reader;
        try
        {
            reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            throw PostgreSqlStorage.MissingTables(_sql.Schema, exception);
        }

        await using (reader.ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return read(reader);
            }
        }
    }
}
