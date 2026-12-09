using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Semavex.BlockFlow.PostgreSql;
using Semavex.BlockFlow.Storage;

namespace Semavex.BlockFlow;

/// <summary>Configures BlockFlow to store data in PostgreSQL.</summary>
public static class BlockFlowPostgreSqlBuilderExtensions
{
    internal const string ProviderName = "PostgreSQL";

    /// <summary>
    /// Stores data in PostgreSQL using a connection string. BlockFlow creates the
    /// <see cref="NpgsqlDataSource"/> and disposes it when the service provider is disposed.
    /// </summary>
    /// <param name="builder">The BlockFlow builder.</param>
    /// <param name="connectionString">An Npgsql connection string.</param>
    /// <returns>The builder, for chaining.</returns>
    /// <exception cref="ArgumentException">The connection string is empty or malformed.</exception>
    public static BlockFlowBuilder UsePostgreSql(this BlockFlowBuilder builder, string connectionString)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        // Parse now so a malformed connection string fails at startup, not on first use.
        _ = new NpgsqlConnectionStringBuilder(connectionString);

        return builder.UsePostgreSqlCore(services =>
        {
            var dataSourceBuilder = new NpgsqlDataSourceBuilder(connectionString);

            if (services.GetService<ILoggerFactory>() is { } loggerFactory)
            {
                dataSourceBuilder.UseLoggerFactory(loggerFactory);
            }

            return new PostgreSqlConnectionSource(dataSourceBuilder.Build(), ownsDataSource: true);
        });
    }

    /// <summary>
    /// Stores data in PostgreSQL using an existing <see cref="NpgsqlDataSource"/>.
    /// BlockFlow doesn't dispose it.
    /// </summary>
    /// <param name="builder">The BlockFlow builder.</param>
    /// <param name="dataSource">The data source to use.</param>
    /// <returns>The builder, for chaining.</returns>
    public static BlockFlowBuilder UsePostgreSql(this BlockFlowBuilder builder, NpgsqlDataSource dataSource)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(dataSource);

        return builder.UsePostgreSqlCore(_ => new PostgreSqlConnectionSource(dataSource, ownsDataSource: false));
    }

    /// <summary>
    /// Stores data in PostgreSQL using an <see cref="NpgsqlDataSource"/> taken from the service
    /// provider, for example one registered with <c>AddNpgsqlDataSource</c>. BlockFlow doesn't dispose it.
    /// </summary>
    /// <param name="builder">The BlockFlow builder.</param>
    /// <param name="dataSourceFactory">Returns the data source to use.</param>
    /// <returns>The builder, for chaining.</returns>
    public static BlockFlowBuilder UsePostgreSql(
        this BlockFlowBuilder builder,
        Func<IServiceProvider, NpgsqlDataSource> dataSourceFactory)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(dataSourceFactory);

        return builder.UsePostgreSqlCore(services =>
            new PostgreSqlConnectionSource(dataSourceFactory(services), ownsDataSource: false));
    }

    private static BlockFlowBuilder UsePostgreSqlCore(
        this BlockFlowBuilder builder,
        Func<IServiceProvider, PostgreSqlConnectionSource> connectionSourceFactory)
    {
        builder.UseProvider(ProviderName);
        builder.Services.AddSingleton(connectionSourceFactory);
        builder.Services.AddSingleton<IBlockFlowSchema, PostgreSqlSchema>();
        builder.Services.AddSingleton<IBlockFlowStorage, PostgreSqlStorage>();
        return builder;
    }
}
