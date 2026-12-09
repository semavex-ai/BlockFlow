using Microsoft.Extensions.DependencyInjection;
using Semavex.BlockFlow.Model;

namespace Semavex.BlockFlow;

/// <summary>Registers BlockFlow in a service collection.</summary>
public static class BlockFlowServiceCollectionExtensions
{
    /// <summary>Adds BlockFlow to the service collection and configures it.</summary>
    /// <example>
    /// <code>
    /// services.AddBlockFlow(blockFlow => blockFlow
    ///     .UsePostgreSql(connectionString)
    ///     .AddEntity&lt;Payment&gt;());
    /// </code>
    /// </example>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Configures the database provider, schema and entity types.</param>
    /// <returns>The same service collection, for chaining.</returns>
    /// <exception cref="InvalidOperationException">
    /// BlockFlow was already added, no database provider was configured, or an entity type can't be stored.
    /// </exception>
    public static IServiceCollection AddBlockFlow(this IServiceCollection services, Action<BlockFlowBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        if (services.Any(descriptor => descriptor.ServiceType == typeof(BlockFlowModel)))
        {
            throw new InvalidOperationException("AddBlockFlow has already been called for this service collection.");
        }

        var builder = new BlockFlowBuilder(services);
        configure(builder);

        if (builder.ProviderName is null)
        {
            throw new InvalidOperationException(
                "No database provider is configured. Call a provider method such as UsePostgreSql(...) inside AddBlockFlow(...).");
        }

        // Validate the entity model now, so mistakes fail at startup rather than on first use.
        services.AddSingleton(builder.BuildModel());
        return services;
    }
}
