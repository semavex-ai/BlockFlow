using Microsoft.Extensions.DependencyInjection;

namespace Semavex.BlockFlow;

/// <summary>Shortcuts for using BlockFlow from a built service provider.</summary>
public static class BlockFlowServiceProviderExtensions
{
    /// <summary>
    /// Creates BlockFlow's database objects if they don't exist yet.
    /// A shortcut for <see cref="IBlockFlowSchema.EnsureCreatedAsync"/>.
    /// </summary>
    /// <param name="services">The application's service provider.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A task that completes when the schema is ready.</returns>
    public static Task EnsureBlockFlowSchemaAsync(this IServiceProvider services, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.GetRequiredService<IBlockFlowSchema>().EnsureCreatedAsync(cancellationToken);
    }
}
