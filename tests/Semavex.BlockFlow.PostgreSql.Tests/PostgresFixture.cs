using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Semavex.BlockFlow.PostgreSql.Tests;
using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(PostgresFixture))]

namespace Semavex.BlockFlow.PostgreSql.Tests;

/// <summary>
/// One real PostgreSQL server (in Docker) shared by every test in the assembly.
/// Tests isolate themselves by each using their own schema.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    public const string Image = "postgres:18-alpine";

    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder(Image).Build();

    public string ConnectionString => _container.GetConnectionString();

    public static string NewSchemaName() => "t_" + Guid.NewGuid().ToString("N")[..16];

    public ServiceProvider CreateServices(string schema, Action<BlockFlowBuilder>? configure = null) =>
        new ServiceCollection()
            .AddLogging()
            .AddBlockFlow(blockFlow =>
            {
                blockFlow.UsePostgreSql(ConnectionString).UseSchema(schema);
                configure?.Invoke(blockFlow);
            })
            .BuildServiceProvider();

    public async Task<List<T>> QueryAsync<T>(string sql, Func<NpgsqlDataReader, T> read, CancellationToken cancellationToken)
    {
        await using var dataSource = NpgsqlDataSource.Create(ConnectionString);
        await using var command = dataSource.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        var rows = new List<T>();
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(read(reader));
        }

        return rows;
    }

    public async Task<int[]> ReadSchemaVersionsAsync(string schema, CancellationToken cancellationToken)
    {
        await using var dataSource = NpgsqlDataSource.Create(ConnectionString);
        await using var command = dataSource.CreateCommand(
            $"SELECT version FROM \"{schema}\".blockflow_schema_version ORDER BY version");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        var versions = new List<int>();
        while (await reader.ReadAsync(cancellationToken))
        {
            versions.Add(reader.GetInt32(0));
        }

        return [.. versions];
    }

    public async Task ExecuteAsync(string sql, CancellationToken cancellationToken)
    {
        await using var dataSource = NpgsqlDataSource.Create(ConnectionString);
        await using var command = dataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async ValueTask InitializeAsync() => await _container.StartAsync(TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();
}
