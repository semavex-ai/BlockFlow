using System.Data;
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

    public PostgreSqlStorage(PostgreSqlConnectionSource connectionSource, BlockFlowModel model)
    {
        _connectionSource = connectionSource;
        _schema = model.Schema;
        _sql = model.Entities.ToDictionary(entity => entity.ClrType, entity => new PostgreSqlEntitySql(model.Schema, entity));

        var chainKeyTable = PostgreSqlSchemaScript.ChainKeyTable(model.Schema);
        _selectChainKey = $"SELECT key_id, wrapped_key FROM {chainKeyTable} WHERE id = 1";
        _insertChainKey = $"INSERT INTO {chainKeyTable} (id, key_id, wrapped_key) VALUES (1, $1, $2) ON CONFLICT (id) DO NOTHING";
    }

    public Task<CurrentRecord?> ReadCurrentAsync(EntityModel entity, object key, CancellationToken cancellationToken) =>
        TranslateErrors(async () =>
        {
            await using var command = _connectionSource.DataSource.CreateCommand(Sql(entity).SelectCurrent);
            command.Parameters.Add(new NpgsqlParameter { Value = key });

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? PostgreSqlEntitySql.ReadCurrent(reader, key)
                : null;
        });

    public Task<IReadOnlyList<LedgerRecord>> ReadLedgerAsync(EntityModel entity, object key, CancellationToken cancellationToken) =>
        TranslateErrors<IReadOnlyList<LedgerRecord>>(async () =>
        {
            await using var command = _connectionSource.DataSource.CreateCommand(Sql(entity).SelectLedger);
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
            await using var command = _connectionSource.DataSource.CreateCommand(Sql(entity).SelectDataKey);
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
        TranslateErrors<IStorageWriteSession>(async () =>
            await PostgreSqlWriteSession.BeginAsync(_connectionSource.DataSource, Sql(entity), cancellationToken)
                .ConfigureAwait(false));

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

    private PostgreSqlEntitySql Sql(EntityModel entity) => _sql[entity.ClrType];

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

/// <summary>A write transaction holding one entity table's advisory lock.</summary>
internal sealed class PostgreSqlWriteSession : IStorageWriteSession
{
    private readonly NpgsqlConnection _connection;
    private readonly NpgsqlTransaction _transaction;
    private readonly PostgreSqlEntitySql _sql;

    private PostgreSqlWriteSession(NpgsqlConnection connection, NpgsqlTransaction transaction, PostgreSqlEntitySql sql)
    {
        _connection = connection;
        _transaction = transaction;
        _sql = sql;
    }

    public static async Task<PostgreSqlWriteSession> BeginAsync(
        NpgsqlDataSource dataSource,
        PostgreSqlEntitySql sql,
        CancellationToken cancellationToken)
    {
        var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            // Held until the transaction ends: writes to this table run one at a time.
            await using (var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock($1)", connection, transaction))
            {
                command.Parameters.Add(new NpgsqlParameter { Value = sql.LockKey });
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            return new PostgreSqlWriteSession(connection, transaction, sql);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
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

    public Task WriteCurrentAsync(CurrentRecord record, CancellationToken cancellationToken) =>
        ExecuteAsync(
            _sql.UpsertCurrent,
            cancellationToken,
            new NpgsqlParameter { Value = record.EntityKey },
            new NpgsqlParameter { Value = record.Version },
            new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = record.Attributes },
            Bytes(record.Secrets),
            new NpgsqlParameter { Value = record.LedgerSequence },
            new NpgsqlParameter { Value = record.UpdatedAt });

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

    public Task CommitAsync(CancellationToken cancellationToken) => _transaction.CommitAsync(cancellationToken);

    public async ValueTask DisposeAsync()
    {
        await _transaction.DisposeAsync().ConfigureAwait(false);
        await _connection.DisposeAsync().ConfigureAwait(false);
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
