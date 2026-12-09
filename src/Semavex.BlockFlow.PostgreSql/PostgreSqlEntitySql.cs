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

        SelectDataKey = $"SELECT key_id, wrapped_key, created_at, erased_at FROM {keys} WHERE entity_key = $1";
        InsertDataKey = $"INSERT INTO {keys} (entity_key, key_id, wrapped_key, created_at) VALUES ($1, $2, $3, $4)";
        EraseDataKey = $"UPDATE {keys} SET key_id = NULL, wrapped_key = NULL, erased_at = $2 WHERE entity_key = $1";
    }

    public string Schema { get; }

    public long LockKey { get; }

    public string SelectCurrent { get; }

    public string UpsertCurrent { get; }

    public string DeleteCurrent { get; }

    public string SelectHead { get; }

    public string SelectLastVersion { get; }

    public string SelectLedger { get; }

    public string InsertLedger { get; }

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

    public static LedgerHead EmptyHead() => new(0, LedgerHasher.CreateGenesisChainValue());
}
