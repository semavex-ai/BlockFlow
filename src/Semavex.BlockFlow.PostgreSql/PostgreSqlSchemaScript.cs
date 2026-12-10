using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Semavex.BlockFlow.Model;

namespace Semavex.BlockFlow.PostgreSql;

/// <summary>The SQL that creates BlockFlow's database objects in PostgreSQL (14 or later).</summary>
internal static class PostgreSqlSchemaScript
{
    /// <summary>
    /// The layout version this library creates. Until 2.0.0 ships, version 1 may still change;
    /// after that, bump it and add upgrade SQL whenever the layout changes.
    /// </summary>
    public const int CurrentVersion = 1;

    public const string VersionTableName = "blockflow_schema_version";

    public const string ChainKeyTableName = "blockflow_chain_key";

    private const string RejectFunctionName = "blockflow_reject_ledger_change";

    private const string TimestampFunctionName = "blockflow_timestamptz";

    private const int MaxIdentifierBytes = 63;

    /// <summary>Quotes an identifier. Names are validated already; quoting also lets reserved words such as "order" be used.</summary>
    public static string Quote(string identifier) =>
        "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    public static string Table(string schema, string table) => $"{Quote(schema)}.{Quote(table)}";

    public static string VersionTable(string schema) => Table(schema, VersionTableName);

    public static string ChainKeyTable(string schema) => Table(schema, ChainKeyTableName);

    /// <summary>
    /// A stable advisory-lock key per schema, so concurrent setups of the same schema
    /// (several app instances starting together) run one at a time.
    /// </summary>
    public static long SchemaLockKey(string schema) => LockKey("schema:" + schema);

    /// <summary>The advisory-lock key that serializes writes to one entity table.</summary>
    public static long LedgerLockKey(string schema, string table) => LockKey($"ledger:{schema}.{table}");

    public static string AcquireLock(string schema) => $"SELECT pg_advisory_xact_lock({SchemaLockKey(schema)});";

    /// <summary>
    /// The expression a query compares a property with, by its kind. [Indexed] properties are indexed
    /// on exactly this expression, which is what lets PostgreSQL use the index.
    /// </summary>
    /// <param name="schema">The schema, for the timestamp function.</param>
    /// <param name="property">An unencrypted property that can be queried.</param>
    /// <param name="column">The attributes column, qualified as the query needs.</param>
    public static string AttributeExpression(string schema, PropertyModel property, string column = "attributes")
    {
        var value = $"{column} ->> {Literal(property.JsonName)}";
        return property.QueryKind switch
        {
            QueryKind.Text => $"({value})",
            QueryKind.OrdinalText => $"(({value}) COLLATE \"C\")",
            QueryKind.Numeric => $"(({value})::numeric)",
            QueryKind.Double => $"(({value})::double precision)",
            QueryKind.Boolean => $"(({value})::boolean)",
            QueryKind.Timestamp => $"{Quote(schema)}.{Quote(TimestampFunctionName)}({value})",
            _ => throw new ArgumentOutOfRangeException(nameof(property), $"{property.Name} can't be queried."),
        };
    }

    /// <summary>The stored text of a property, which is null when its value is null or missing.</summary>
    public static string AttributeText(PropertyModel property, string column = "attributes") =>
        $"({column} ->> {Literal(property.JsonName)})";

    /// <summary>The idempotent statements that create or upgrade the schema and every entity's tables.</summary>
    public static string Build(BlockFlowModel model)
    {
        var schema = model.Schema;
        var versionTable = VersionTable(schema);
        var rejectFunction = $"{Quote(schema)}.{Quote(RejectFunctionName)}";

        var sql = new StringBuilder();
        sql.Append($"""
            CREATE SCHEMA IF NOT EXISTS {Quote(schema)};

            CREATE TABLE IF NOT EXISTS {versionTable} (
                version    integer     NOT NULL PRIMARY KEY,
                applied_at timestamptz NOT NULL DEFAULT now()
            );

            INSERT INTO {versionTable} (version)
            VALUES ({CurrentVersion})
            ON CONFLICT (version) DO NOTHING;

            CREATE TABLE IF NOT EXISTS {ChainKeyTable(schema)} (
                id          smallint    NOT NULL PRIMARY KEY CHECK (id = 1),
                key_id      text        NOT NULL,
                wrapped_key bytea       NOT NULL,
                created_at  timestamptz NOT NULL DEFAULT now()
            );

            CREATE OR REPLACE FUNCTION {rejectFunction}() RETURNS trigger
            LANGUAGE plpgsql AS $blockflow$
            BEGIN
                RAISE EXCEPTION 'BlockFlow ledger %.% is append-only: % is not allowed',
                    TG_TABLE_SCHEMA, TG_TABLE_NAME, TG_OP;
            END;
            $blockflow$;

            -- Reads a stored date and time as an instant. BlockFlow writes them in ISO 8601: with an
            -- offset or Z the instant is fixed, and without one BlockFlow reads it as UTC. .NET's
            -- 100-nanosecond digits are cut to PostgreSQL's microseconds, as BlockFlow cuts query
            -- values, rather than rounded. The result never depends on session settings, so the
            -- function is immutable and can be indexed. Indexes are built on what it returns: to
            -- change that, create a function with a new name.
            CREATE OR REPLACE FUNCTION {Quote(schema)}.{Quote(TimestampFunctionName)}(value text) RETURNS timestamptz
            LANGUAGE plpgsql IMMUTABLE STRICT PARALLEL SAFE AS $blockflow$
            DECLARE
                micros text := regexp_replace(value, '([.][0-9][0-9][0-9][0-9][0-9][0-9])[0-9]+', '\1');
            BEGIN
                IF micros ~ '(Z|[+-][0-9][0-9]:[0-9][0-9])$' THEN
                    RETURN micros::timestamptz;
                END IF;
                RETURN micros::timestamp AT TIME ZONE 'UTC';
            END;
            $blockflow$;
            """);

        foreach (var entity in model.Entities)
        {
            sql.AppendLine().AppendLine();
            AppendEntity(sql, schema, entity, rejectFunction);
        }

        return sql.ToString();
    }

    /// <summary>A self-contained script, with its own transaction and lock, for running by hand.</summary>
    public static string BuildStandalone(BlockFlowModel model) => $"""
        -- Semavex.BlockFlow: schema "{model.Schema}", layout version {CurrentVersion}.
        -- Safe to run more than once. BlockFlow creates its chain key on first use.
        BEGIN;

        {AcquireLock(model.Schema)}

        {Build(model)}

        COMMIT;
        """;

    private static void AppendEntity(StringBuilder sql, string schema, EntityModel entity, string rejectFunction)
    {
        var keyType = entity.KeyKind switch
        {
            KeyKind.Guid => "uuid",
            KeyKind.Int64 => "bigint",
            _ => "text",
        };

        var current = Table(schema, entity.TableName);
        var ledger = Table(schema, entity.LedgerTableName);
        var keys = Table(schema, entity.KeysTableName);

        sql.Append($"""
            -- {entity.ClrType.FullName}
            CREATE TABLE IF NOT EXISTS {current} (
                entity_key {keyType}   NOT NULL PRIMARY KEY,
                version    integer     NOT NULL,
                attributes jsonb       NOT NULL,
                secrets    bytea       NULL,
                ledger_seq bigint      NOT NULL,
                updated_at timestamptz NOT NULL
            );

            CREATE TABLE IF NOT EXISTS {ledger} (
                seq         bigint      NOT NULL PRIMARY KEY,
                entity_key  {keyType}   NOT NULL,
                version     integer     NOT NULL,
                operation   smallint    NOT NULL,
                recorded_at timestamptz NOT NULL,
                payload     bytea       NULL,
                entry_hash  bytea       NOT NULL,
                chain_value bytea       NOT NULL,
                UNIQUE (entity_key, version)
            );

            CREATE OR REPLACE TRIGGER blockflow_append_only
                BEFORE UPDATE OR DELETE ON {ledger}
                FOR EACH ROW EXECUTE FUNCTION {rejectFunction}();

            CREATE OR REPLACE TRIGGER blockflow_no_truncate
                BEFORE TRUNCATE ON {ledger}
                FOR EACH STATEMENT EXECUTE FUNCTION {rejectFunction}();

            CREATE TABLE IF NOT EXISTS {keys} (
                entity_key  {keyType}   NOT NULL PRIMARY KEY,
                key_id      text        NULL,
                wrapped_key bytea       NULL,
                created_at  timestamptz NOT NULL,
                erased_at   timestamptz NULL,
                CHECK ((wrapped_key IS NULL) = (erased_at IS NOT NULL)),
                CHECK ((key_id IS NULL) = (erased_at IS NOT NULL))
            );
            """);

        var indexes = entity.IndexedProperties
            .Select(property => (Name: IndexName(entity, property, AttributeExpression(schema, property)), Expression: AttributeExpression(schema, property)))
            .ToList();

        // [Indexed] indexes follow the model: drop the ones for properties that are no longer
        // indexed, or whose type changed, so a stale expression can't reject new rows.
        var prefix = IndexPrefix(entity);
        var expected = indexes.Count == 0 ? "ARRAY[]::text[]" : $"ARRAY[{string.Join(", ", indexes.Select(index => Literal(index.Name)))}]";
        sql.AppendLine().AppendLine().Append($"""
            DO $blockflow$
            DECLARE
                stale text;
            BEGIN
                FOR stale IN
                    SELECT index_class.relname
                    FROM pg_index
                    JOIN pg_class index_class ON index_class.oid = pg_index.indexrelid
                    WHERE pg_index.indrelid = {Literal(current)}::regclass
                      AND left(index_class.relname, {prefix.Length}) = {Literal(prefix)}
                      AND index_class.relname <> ALL ({expected})
                LOOP
                    EXECUTE format('DROP INDEX %I.%I', {Literal(schema)}, stale);
                END LOOP;
            END
            $blockflow$;
            """);

        foreach (var (name, expression) in indexes)
        {
            sql.AppendLine().AppendLine().Append(
                $"CREATE INDEX IF NOT EXISTS {Quote(name)} ON {current} (({expression}));");
        }
    }

    private static string IndexPrefix(EntityModel entity) => $"{entity.TableName}_ix_";

    /// <summary>
    /// The property's name plus a hash of the indexed expression, so changing how a property is
    /// compared creates a new index. Index names are scoped to the schema and limited to 63 bytes:
    /// long ones become a hash, rather than being silently truncated by PostgreSQL.
    /// </summary>
    private static string IndexName(EntityModel entity, PropertyModel property, string expression)
    {
        var expressionHash = ShortHash(expression);
        var name = $"{IndexPrefix(entity)}{property.JsonName}_{expressionHash}";
        return Encoding.UTF8.GetByteCount(name) <= MaxIdentifierBytes
            ? name
            : $"{IndexPrefix(entity)}{ShortHash(property.JsonName + "\n" + expression)}";
    }

    private static string ShortHash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)), 0, 4).ToLowerInvariant();

    private static string Literal(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static long LockKey(string name)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes("Semavex.BlockFlow:" + name), hash);
        return BinaryPrimitives.ReadInt64BigEndian(hash);
    }
}
