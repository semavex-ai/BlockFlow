using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Semavex.BlockFlow.Model;
using Semavex.BlockFlow.Security;

namespace Semavex.BlockFlow;

/// <summary>Registers BlockFlow in a service collection.</summary>
public static class BlockFlowServiceCollectionExtensions
{
    /// <summary>
    /// Adds BlockFlow to the service collection and configures it. Afterwards, resolve
    /// <see cref="IBlockFlowStore"/> to read and write entities.
    /// </summary>
    /// <example>
    /// <code>
    /// services.AddBlockFlow(blockFlow => blockFlow
    ///     .UsePostgreSql(connectionString)
    ///     .UseKeyProvider(new LocalKeyProvider("2026-12", masterKey))
    ///     .AddEntity&lt;Payment&gt;());
    /// </code>
    /// </example>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Configures the database provider, key provider, schema and entity types.</param>
    /// <returns>The same service collection, for chaining.</returns>
    /// <exception cref="InvalidOperationException">
    /// BlockFlow was already added, no database or key provider was configured, or an entity type can't be stored.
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
        var model = builder.BuildModel();

        if (model.Entities.Count > 0 && !builder.HasKeyProvider)
        {
            throw new InvalidOperationException(
                "Entity types are registered but no key provider is configured. Call UseKeyProvider(...) inside " +
                "AddBlockFlow(...); to supply master keys yourself, use a LocalKeyProvider.");
        }

        services.AddSingleton(model);

        if (builder.HasKeyProvider)
        {
            services.TryAddSingleton(TimeProvider.System);
            services.AddSingleton<ChainKeyStore>();
            services.AddSingleton<IBlockFlowStore, BlockFlowStore>();
        }

        return services;
    }
}
