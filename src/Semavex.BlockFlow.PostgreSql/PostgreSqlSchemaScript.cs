using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Semavex.BlockFlow.PostgreSql;

/// <summary>The SQL that creates BlockFlow's database objects in PostgreSQL.</summary>
internal static class PostgreSqlSchemaScript
{
    /// <summary>
    /// The schema version this library creates. Bump it, and add the upgrade SQL,
    /// whenever the database layout changes.
    /// </summary>
    public const int CurrentVersion = 1;

    public const string VersionTableName = "blockflow_schema_version";

    /// <summary>Quotes an identifier. Names are validated already; quoting also lets reserved words such as "order" be used.</summary>
    public static string Quote(string identifier) =>
        "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    public static string VersionTable(string schema) => $"{Quote(schema)}.{Quote(VersionTableName)}";

    /// <summary>
    /// A stable advisory-lock key per schema, so concurrent setups of the same schema
    /// (several app instances starting together) run one at a time.
    /// </summary>
    public static long LockKey(string schema)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes("Semavex.BlockFlow:schema:" + schema), hash);
        return BinaryPrimitives.ReadInt64BigEndian(hash);
    }

    public static string AcquireLock(string schema) => $"SELECT pg_advisory_xact_lock({LockKey(schema)});";

    /// <summary>The idempotent statements that create or upgrade the schema.</summary>
    public static string Build(string schema)
    {
        var versionTable = VersionTable(schema);

        return $"""
            CREATE SCHEMA IF NOT EXISTS {Quote(schema)};

            CREATE TABLE IF NOT EXISTS {versionTable} (
                version    integer     NOT NULL PRIMARY KEY,
                applied_at timestamptz NOT NULL DEFAULT now()
            );

            INSERT INTO {versionTable} (version)
            VALUES ({CurrentVersion})
            ON CONFLICT (version) DO NOTHING;
            """;
    }

    /// <summary>A self-contained script, with its own transaction and lock, for running by hand.</summary>
    public static string BuildStandalone(string schema) => $"""
        -- Semavex.BlockFlow: schema "{schema}", schema version {CurrentVersion}.
        -- Safe to run more than once.
        BEGIN;

        {AcquireLock(schema)}

        {Build(schema)}

        COMMIT;
        """;
}
