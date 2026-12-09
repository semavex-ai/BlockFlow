using System.Data;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Semavex.BlockFlow.PostgreSql.Tests;

public sealed class ConfigurationTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void A_malformed_connection_string_fails_at_startup()
    {
        var services = new ServiceCollection();

        Assert.ThrowsAny<ArgumentException>(
            () => services.AddBlockFlow(blockFlow => blockFlow.UsePostgreSql("this is not a connection string")));
    }

    [Fact]
    public void Only_one_provider_can_be_configured()
    {
        var services = new ServiceCollection();

        Assert.Throws<InvalidOperationException>(() => services.AddBlockFlow(blockFlow => blockFlow
            .UsePostgreSql(postgres.ConnectionString)
            .UsePostgreSql(postgres.ConnectionString)));
    }

    [Fact]
    public async Task A_data_source_passed_in_is_not_disposed_by_BlockFlow()
    {
        await using var dataSource = NpgsqlDataSource.Create(postgres.ConnectionString);
        var services = new ServiceCollection()
            .AddBlockFlow(blockFlow => blockFlow
                .UsePostgreSql(dataSource)
                .UseSchema(PostgresFixture.NewSchemaName()))
            .BuildServiceProvider();

        await services.EnsureBlockFlowSchemaAsync(Ct);
        await services.DisposeAsync();

        await using var connection = await dataSource.OpenConnectionAsync(Ct);
        Assert.Equal(ConnectionState.Open, connection.State);
    }

    [Fact]
    public async Task A_data_source_can_come_from_the_service_provider()
    {
        await using var dataSource = NpgsqlDataSource.Create(postgres.ConnectionString);
        var schema = PostgresFixture.NewSchemaName();

        await using var services = new ServiceCollection()
            .AddSingleton(dataSource)
            .AddBlockFlow(blockFlow => blockFlow
                .UsePostgreSql(provider => provider.GetRequiredService<NpgsqlDataSource>())
                .UseSchema(schema))
            .BuildServiceProvider();

        await services.EnsureBlockFlowSchemaAsync(Ct);

        Assert.Equal(new[] { PostgreSqlSchemaScript.CurrentVersion }, await postgres.ReadSchemaVersionsAsync(schema, Ct));
    }

    [Fact]
    public async Task BlockFlow_works_without_logging_registered()
    {
        var schema = PostgresFixture.NewSchemaName();
        await using var services = new ServiceCollection()
            .AddBlockFlow(blockFlow => blockFlow.UsePostgreSql(postgres.ConnectionString).UseSchema(schema))
            .BuildServiceProvider();

        await services.EnsureBlockFlowSchemaAsync(Ct);

        Assert.Equal(new[] { PostgreSqlSchemaScript.CurrentVersion }, await postgres.ReadSchemaVersionsAsync(schema, Ct));
    }
}
