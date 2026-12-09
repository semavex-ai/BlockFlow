using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Semavex.BlockFlow.Model;
using Semavex.BlockFlow.Security;

namespace Semavex.BlockFlow.PostgreSql;

/// <summary>Creates and upgrades BlockFlow's database objects in PostgreSQL.</summary>
internal sealed partial class PostgreSqlSchema : IBlockFlowSchema
{
    private readonly PostgreSqlConnectionSource _connectionSource;
    private readonly BlockFlowModel _model;
    private readonly ChainKeyStore? _chainKeys;
    private readonly ILogger _logger;

    // The chain key store exists only when a key provider is configured, and logging is optional
    // so BlockFlow also works in apps that haven't registered it.
    public PostgreSqlSchema(
        PostgreSqlConnectionSource connectionSource,
        BlockFlowModel model,
        ChainKeyStore? chainKeys = null,
        ILogger<PostgreSqlSchema>? logger = null)
    {
        _connectionSource = connectionSource;
        _model = model;
        _chainKeys = chainKeys;
        _logger = logger ?? (ILogger)NullLogger.Instance;
    }

    public string GenerateScript() => PostgreSqlSchemaScript.BuildStandalone(_model);

    public async Task EnsureCreatedAsync(CancellationToken cancellationToken = default)
    {
        var schema = _model.Schema;
        LogEnsuring(_logger, schema);

        await using (var connection = await _connectionSource.DataSource
            .OpenConnectionAsync(cancellationToken)
            .ConfigureAwait(false))
        {
            await using var transaction = await connection
                .BeginTransactionAsync(cancellationToken)
                .ConfigureAwait(false);

            await ExecuteAsync(connection, transaction, PostgreSqlSchemaScript.AcquireLock(schema), cancellationToken)
                .ConfigureAwait(false);

            var installedVersion = await GetInstalledVersionAsync(connection, transaction, schema, cancellationToken)
                .ConfigureAwait(false);

            if (installedVersion > PostgreSqlSchemaScript.CurrentVersion)
            {
                throw new InvalidOperationException(
                    $"Schema '{schema}' was set up by a newer version of BlockFlow (schema version {installedVersion}; " +
                    $"this version supports up to {PostgreSqlSchemaScript.CurrentVersion}). Upgrade the Semavex.BlockFlow packages.");
            }

            await ExecuteAsync(connection, transaction, PostgreSqlSchemaScript.Build(_model), cancellationToken)
                .ConfigureAwait(false);

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        // Create (or check) the chain key now, so a wrong master key fails at startup.
        if (_chainKeys is not null && _model.Entities.Count > 0)
        {
            await _chainKeys.GetAsync(cancellationToken).ConfigureAwait(false);
        }

        LogReady(_logger, schema, PostgreSqlSchemaScript.CurrentVersion, _model.Entities.Count);
    }

    private static async Task<int> GetInstalledVersionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string schema,
        CancellationToken cancellationToken)
    {
        // to_regclass returns NULL, rather than failing, when the schema or table doesn't exist.
        await using (var exists = new NpgsqlCommand("SELECT to_regclass($1) IS NOT NULL", connection, transaction))
        {
            exists.Parameters.Add(new NpgsqlParameter { Value = PostgreSqlSchemaScript.VersionTable(schema) });

            if (await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
            {
                return 0;
            }
        }

        await using var max = new NpgsqlCommand(
            $"SELECT coalesce(max(version), 0) FROM {PostgreSqlSchemaScript.VersionTable(schema)}",
            connection,
            transaction);

        return (int)(await max.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    private static async Task ExecuteAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(EventId = 1001, Level = LogLevel.Debug, Message = "Ensuring BlockFlow schema '{Schema}' exists")]
    private static partial void LogEnsuring(ILogger logger, string schema);

    [LoggerMessage(
        EventId = 1002,
        Level = LogLevel.Information,
        Message = "BlockFlow schema '{Schema}' is ready (layout version {Version}, {EntityCount} entity types)")]
    private static partial void LogReady(ILogger logger, string schema, int version, int entityCount);
}
