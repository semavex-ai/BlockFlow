using Microsoft.Extensions.DependencyInjection;

namespace Semavex.BlockFlow.PostgreSql.Tests;

public sealed class SchemaTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EnsureCreated_creates_the_schema_and_records_its_version()
    {
        var schema = PostgresFixture.NewSchemaName();
        await using var services = postgres.CreateServices(schema);

        await services.EnsureBlockFlowSchemaAsync(Ct);

        Assert.Equal(new[] { PostgreSqlSchemaScript.CurrentVersion }, await postgres.ReadSchemaVersionsAsync(schema, Ct));
    }

    [Fact]
    public async Task EnsureCreated_can_run_repeatedly()
    {
        var schema = PostgresFixture.NewSchemaName();
        await using var services = postgres.CreateServices(schema);

        await services.EnsureBlockFlowSchemaAsync(Ct);
        await services.EnsureBlockFlowSchemaAsync(Ct);

        Assert.Equal(new[] { PostgreSqlSchemaScript.CurrentVersion }, await postgres.ReadSchemaVersionsAsync(schema, Ct));
    }

    [Fact]
    public async Task EnsureCreated_is_safe_when_several_app_instances_start_together()
    {
        var schema = PostgresFixture.NewSchemaName();

        // Separate service providers stand in for separate app instances, each with its own connection pool.
        var instances = Enumerable.Range(0, 8).Select(_ => postgres.CreateServices(schema)).ToList();
        try
        {
            await Task.WhenAll(instances.Select(services => services.EnsureBlockFlowSchemaAsync(Ct)));
        }
        finally
        {
            foreach (var services in instances)
            {
                await services.DisposeAsync();
            }
        }

        Assert.Equal(new[] { PostgreSqlSchemaScript.CurrentVersion }, await postgres.ReadSchemaVersionsAsync(schema, Ct));
    }

    [Fact]
    public async Task EnsureCreated_refuses_a_schema_set_up_by_a_newer_version()
    {
        var schema = PostgresFixture.NewSchemaName();
        await using var services = postgres.CreateServices(schema);
        await services.EnsureBlockFlowSchemaAsync(Ct);

        await postgres.ExecuteAsync($"INSERT INTO \"{schema}\".blockflow_schema_version (version) VALUES (999)", Ct);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => services.EnsureBlockFlowSchemaAsync(Ct));
        Assert.Contains("newer version of BlockFlow", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Generated_script_sets_up_the_schema_when_run_by_hand()
    {
        var schema = PostgresFixture.NewSchemaName();
        await using var services = postgres.CreateServices(schema);
        var script = services.GetRequiredService<IBlockFlowSchema>().GenerateScript();

        await postgres.ExecuteAsync(script, Ct);
        await postgres.ExecuteAsync(script, Ct);

        Assert.Equal(new[] { PostgreSqlSchemaScript.CurrentVersion }, await postgres.ReadSchemaVersionsAsync(schema, Ct));

        // The app can still call EnsureCreated afterwards.
        await services.EnsureBlockFlowSchemaAsync(Ct);
    }

    [Fact]
    public async Task Reserved_words_work_as_schema_names()
    {
        await using var services = postgres.CreateServices("order");

        await services.EnsureBlockFlowSchemaAsync(Ct);

        Assert.Equal(new[] { PostgreSqlSchemaScript.CurrentVersion }, await postgres.ReadSchemaVersionsAsync("order", Ct));
    }
}
