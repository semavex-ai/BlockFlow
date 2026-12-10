using Npgsql;
using Semavex.BlockFlow.Model;
using Semavex.BlockFlow.Security;
using Semavex.BlockFlow.Storage;
using static Semavex.BlockFlow.PostgreSql.PostgreSqlSchemaScript;

namespace Semavex.BlockFlow.PostgreSql;

/// <summary>The SQL for one entity type, built once at startup.</summary>
internal sealed class PostgreSqlEntitySql
{
    public PostgreSqlEntitySql(string schema, EntityModel entity)
    {
        var current = Table(schema, entity.TableName);
        var ledger = Table(schema, entity.LedgerTableName);
        var keys = Table(schema, entity.KeysTableName);

        Schema = schema;
        EntityName = entity.ClrType.Name;
        LockKey = LedgerLockKey(schema, entity.TableName);

        SelectCurrent = $"SELECT version, attributes::text, secrets, ledger_seq, updated_at FROM {current} WHERE entity_key = $1";
        UpsertCurrent =
            $"INSERT INTO {current} (entity_key, version, attributes, secrets, ledger_seq, updated_at) " +
            "VALUES ($1, $2, $3, $4, $5, $6) " +
            "ON CONFLICT (entity_key) DO UPDATE SET version = excluded.version, attributes = excluded.attributes, " +
            "secrets = excluded.secrets, ledger_seq = excluded.ledger_seq, updated_at = excluded.updated_at";
        DeleteCurrent = $"DELETE FROM {current} WHERE entity_key = $1";

        SelectHead = $"SELECT seq, chain_value FROM {ledger} ORDER BY seq DESC LIMIT 1";
        SelectLastVersion = $"SELECT coalesce(max(version), 0) FROM {ledger} WHERE entity_key = $1";
        SelectLedger =
            $"SELECT seq, version, operation, recorded_at, payload, entry_hash, chain_value FROM {ledger} " +
            "WHERE entity_key = $1 ORDER BY seq";
        InsertLedger =
            $"INSERT INTO {ledger} (seq, entity_key, version, operation, recorded_at, payload, entry_hash, chain_value) " +
            "VALUES ($1, $2, $3, $4, $5, $6, $7, $8)";

        SelectAllLedger =
            $"SELECT seq, entity_key, version, operation, recorded_at, payload, entry_hash, chain_value FROM {ledger} ORDER BY seq";
        SelectHistories =
            $"SELECT entity_key, seq, version, operation, payload IS NOT NULL FROM {ledger} ORDER BY entity_key, version";

        // One row per entity key found in any of the three tables. FULL JOINs on three tables can't
        // match every combination, so the keys are collected first.
        SelectSnapshots = $"""
            WITH latest AS (
                SELECT DISTINCT ON (entity_key) entity_key, seq, version, operation, payload
                FROM {ledger}
                ORDER BY entity_key, version DESC
            ),
            entity_keys AS (
                SELECT entity_key FROM latest
                UNION SELECT entity_key FROM {current}
                UNION SELECT entity_key FROM {keys}
            )
            SELECT e.entity_key,
                   l.seq, l.version, l.operation, l.payload,
                   c.version, c.attributes::text, c.secrets, c.ledger_seq, c.updated_at,
                   k.key_id, k.wrapped_key, k.created_at, k.erased_at
            FROM entity_keys e
            LEFT JOIN latest l ON l.entity_key = e.entity_key
            LEFT JOIN {current} c ON c.entity_key = e.entity_key
            LEFT JOIN {keys} k ON k.entity_key = e.entity_key
            """;

        SelectDataKey = $"SELECT key_id, wrapped_key, created_at, erased_at FROM {keys} WHERE entity_key = $1";
        InsertDataKey = $"INSERT INTO {keys} (entity_key, key_id, wrapped_key, created_at) VALUES ($1, $2, $3, $4)";
        EraseDataKey = $"UPDATE {keys} SET key_id = NULL, wrapped_key = NULL, erased_at = $2 WHERE entity_key = $1";
    }

    public string Schema { get; }

    public string EntityName { get; }

    public long LockKey { get; }

    public string SelectCurrent { get; }

    public string UpsertCurrent { get; }

    public string DeleteCurrent { get; }

    public string SelectHead { get; }

    public string SelectLastVersion { get; }

    public string SelectLedger { get; }

    public string InsertLedger { get; }

    public string SelectAllLedger { get; }

    public string SelectHistories { get; }

    public string SelectSnapshots { get; }

    public string SelectDataKey { get; }

    public string InsertDataKey { get; }

    public string EraseDataKey { get; }

    // Row readers, matching the column order of the SELECTs above.

    public static CurrentRecord ReadCurrent(NpgsqlDataReader reader, object key) => new(
        key,
        reader.GetInt32(0),
        reader.GetString(1),
        reader.IsDBNull(2) ? null : reader.GetFieldValue<byte[]>(2),
        reader.GetInt64(3),
        reader.GetFieldValue<DateTimeOffset>(4));

    public static LedgerRecord ReadLedger(NpgsqlDataReader reader, object key) => new(
        reader.GetInt64(0),
        key,
        reader.GetInt32(1),
        (ChangeKind)reader.GetInt16(2),
        reader.GetFieldValue<DateTimeOffset>(3),
        reader.IsDBNull(4) ? null : reader.GetFieldValue<byte[]>(4),
        reader.GetFieldValue<byte[]>(5),
        reader.GetFieldValue<byte[]>(6));

    public static DataKeyRecord ReadDataKey(NpgsqlDataReader reader, object key) => new(
        key,
        reader.IsDBNull(0) ? null : reader.GetString(0),
        reader.IsDBNull(1) ? null : reader.GetFieldValue<byte[]>(1),
        reader.GetFieldValue<DateTimeOffset>(2),
        reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3));

    /// <summary>Reads a row of <see cref="SelectAllLedger"/>.</summary>
    public static LedgerRecord ReadLedgerWithKey(NpgsqlDataReader reader) => new(
        reader.GetInt64(0),
        reader.GetValue(1),
        reader.GetInt32(2),
        (ChangeKind)reader.GetInt16(3),
        reader.GetFieldValue<DateTimeOffset>(4),
        reader.IsDBNull(5) ? null : reader.GetFieldValue<byte[]>(5),
        reader.GetFieldValue<byte[]>(6),
        reader.GetFieldValue<byte[]>(7));

    /// <summary>Reads a row of <see cref="SelectHistories"/>.</summary>
    public static LedgerEntryInfo ReadHistory(NpgsqlDataReader reader) => new(
        reader.GetValue(0),
        reader.GetInt64(1),
        reader.GetInt32(2),
        (ChangeKind)reader.GetInt16(3),
        reader.GetBoolean(4));

    /// <summary>Reads a row of <see cref="SelectSnapshots"/>.</summary>
    public static EntitySnapshot ReadSnapshot(NpgsqlDataReader reader)
    {
        var key = reader.GetValue(0);

        var latest = reader.IsDBNull(1)
            ? null
            : new LedgerEntryInfo(key, reader.GetInt64(1), reader.GetInt32(2), (ChangeKind)reader.GetInt16(3), !reader.IsDBNull(4));

        var current = reader.IsDBNull(5)
            ? null
            : new CurrentRecord(
                key,
                reader.GetInt32(5),
                reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetFieldValue<byte[]>(7),
                reader.GetInt64(8),
                reader.GetFieldValue<DateTimeOffset>(9));

        var dataKey = reader.IsDBNull(12)
            ? null
            : new DataKeyRecord(
                key,
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.IsDBNull(11) ? null : reader.GetFieldValue<byte[]>(11),
                reader.GetFieldValue<DateTimeOffset>(12),
                reader.IsDBNull(13) ? null : reader.GetFieldValue<DateTimeOffset>(13));

        return new EntitySnapshot(key, latest, latest is { HasPayload: true } ? reader.GetFieldValue<byte[]>(4) : null, current, dataKey);
    }

    public static LedgerHead EmptyHead() => new(0, LedgerHasher.CreateGenesisChainValue());
}
