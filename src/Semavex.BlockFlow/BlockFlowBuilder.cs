using Microsoft.Extensions.DependencyInjection;
using Semavex.BlockFlow.Model;

namespace Semavex.BlockFlow;

/// <summary>
/// Configures BlockFlow: the database provider, the schema and the entity types it stores.
/// Get one by calling <see cref="BlockFlowServiceCollectionExtensions.AddBlockFlow"/>.
/// </summary>
public sealed class BlockFlowBuilder
{
    /// <summary>The database schema BlockFlow uses when <see cref="UseSchema"/> isn't called.</summary>
    public const string DefaultSchema = "blockflow";

    private readonly List<EntityRegistration> _entities = [];

    internal BlockFlowBuilder(IServiceCollection services)
    {
        Services = services;
    }

    /// <summary>The service collection BlockFlow registers its services into.</summary>
    public IServiceCollection Services { get; }

    internal string Schema { get; private set; } = DefaultSchema;

    internal string? ProviderName { get; private set; }

    internal bool HasKeyProvider { get; private set; }

    internal bool HasAnchor { get; private set; }

    internal TimeSpan? CheckpointInterval { get; private set; }

    /// <summary>Sets the database schema that holds BlockFlow's tables.</summary>
    /// <param name="schema">
    /// 1 to 40 lowercase letters, digits and underscores, starting with a letter or underscore.
    /// </param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="schema"/> isn't a valid name.</exception>
    public BlockFlowBuilder UseSchema(string schema)
    {
        Identifier.EnsureValid(schema, nameof(schema));
        Schema = schema;
        return this;
    }

    /// <summary>Registers an entity type for BlockFlow to store.</summary>
    /// <typeparam name="TEntity">
    /// The entity type. It needs a key property: one named <c>Id</c> or <c>{TypeName}Id</c>,
    /// or one marked with <see cref="System.ComponentModel.DataAnnotations.KeyAttribute"/>.
    /// The key can be a <see cref="Guid"/>, <see cref="long"/> or <see cref="string"/>.
    /// </typeparam>
    /// <param name="configure">Optional settings for this entity, such as its table name.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="InvalidOperationException">The type is already registered.</exception>
    public BlockFlowBuilder AddEntity<TEntity>(Action<EntityBuilder<TEntity>>? configure = null)
        where TEntity : class
    {
        if (_entities.Exists(e => e.ClrType == typeof(TEntity)))
        {
            throw new InvalidOperationException(
                $"Entity type '{typeof(TEntity).FullName}' is already registered with BlockFlow.");
        }

        var entityBuilder = new EntityBuilder<TEntity>();
        configure?.Invoke(entityBuilder);
        _entities.Add(new EntityRegistration(typeof(TEntity), entityBuilder.TableName));
        return this;
    }

    /// <summary>
    /// Sets the key provider that protects BlockFlow's encryption keys. Required once any entity
    /// type is registered.
    /// </summary>
    /// <param name="keyProvider">
    /// The key provider, for example a <see cref="LocalKeyProvider"/>. BlockFlow doesn't dispose it.
    /// </param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="InvalidOperationException">A key provider is already set.</exception>
    public BlockFlowBuilder UseKeyProvider(IBlockFlowKeyProvider keyProvider)
    {
        ArgumentNullException.ThrowIfNull(keyProvider);
        ClaimKeyProvider();
        Services.AddSingleton(keyProvider);
        return this;
    }

    /// <summary>
    /// Sets the key provider that protects BlockFlow's encryption keys, created from the
    /// application's services. Required once any entity type is registered.
    /// </summary>
    /// <param name="keyProviderFactory">Creates the key provider.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="InvalidOperationException">A key provider is already set.</exception>
    public BlockFlowBuilder UseKeyProvider(Func<IServiceProvider, IBlockFlowKeyProvider> keyProviderFactory)
    {
        ArgumentNullException.ThrowIfNull(keyProviderFactory);
        ClaimKeyProvider();
        Services.AddSingleton(keyProviderFactory);
        return this;
    }

    /// <summary>
    /// Sets the anchor that stores checkpoints outside the database. With checkpoints, verification
    /// detects rewrites of history even by someone holding the keys. Requires a key provider.
    /// </summary>
    /// <param name="anchor">The anchor, for example an S3 Object Lock anchor. BlockFlow doesn't dispose it.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="InvalidOperationException">An anchor is already set.</exception>
    public BlockFlowBuilder UseAnchor(IBlockFlowAnchor anchor)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        ClaimAnchor();
        Services.AddSingleton(anchor);
        return this;
    }

    /// <summary>
    /// Sets the anchor that stores checkpoints outside the database, created from the application's
    /// services. Requires a key provider.
    /// </summary>
    /// <param name="anchorFactory">Creates the anchor.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="InvalidOperationException">An anchor is already set.</exception>
    public BlockFlowBuilder UseAnchor(Func<IServiceProvider, IBlockFlowAnchor> anchorFactory)
    {
        ArgumentNullException.ThrowIfNull(anchorFactory);
        ClaimAnchor();
        Services.AddSingleton(anchorFactory);
        return this;
    }

    /// <summary>
    /// Creates a checkpoint in the background on a fixed interval while the application runs,
    /// skipping intervals in which nothing was written. Requires an anchor and a host that runs
    /// hosted services, such as ASP.NET Core or the .NET Generic Host.
    /// </summary>
    /// <remarks>
    /// The interval bounds what someone holding the keys could rewrite undetected: only changes made
    /// since the newest checkpoint. Each application instance creates its own checkpoints.
    /// </remarks>
    /// <param name="interval">The time between checkpoints, for example 15 minutes.</param>
    /// <returns>This builder, for chaining.</returns>
    public BlockFlowBuilder CreateCheckpointsEvery(TimeSpan interval)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(interval, TimeSpan.FromMilliseconds(1));
        CheckpointInterval = interval;
        return this;
    }

    private void ClaimAnchor()
    {
        if (HasAnchor)
        {
            throw new InvalidOperationException("An anchor is already set. BlockFlow uses one anchor.");
        }

        HasAnchor = true;
    }

    private void ClaimKeyProvider()
    {
        if (HasKeyProvider)
        {
            throw new InvalidOperationException("A key provider is already set. BlockFlow uses one key provider.");
        }

        HasKeyProvider = true;
    }

    /// <summary>Called by provider packages to claim this builder. Only one provider is allowed.</summary>
    internal void UseProvider(string providerName)
    {
        if (ProviderName is not null)
        {
            throw new InvalidOperationException(
                $"BlockFlow is already configured to use {ProviderName}. Only one database provider can be used.");
        }

        ProviderName = providerName;
    }

    internal BlockFlowModel BuildModel() => ModelBuilder.Build(Schema, _entities);
}
