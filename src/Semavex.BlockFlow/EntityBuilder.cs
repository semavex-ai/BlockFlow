using Semavex.BlockFlow.Model;

namespace Semavex.BlockFlow;

/// <summary>Configures how one entity type is stored.</summary>
/// <typeparam name="TEntity">The entity type being configured.</typeparam>
public sealed class EntityBuilder<TEntity>
    where TEntity : class
{
    internal EntityBuilder()
    {
    }

    internal string? TableName { get; private set; }

    /// <summary>
    /// Sets the table name. By default it's the type name in snake_case:
    /// <c>PaymentTransaction</c> becomes <c>payment_transaction</c>.
    /// </summary>
    /// <param name="name">
    /// 1 to 40 lowercase letters, digits and underscores, starting with a letter or underscore.
    /// Names starting with <c>blockflow_</c> are reserved.
    /// </param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> isn't a valid name.</exception>
    public EntityBuilder<TEntity> ToTable(string name)
    {
        Identifier.EnsureValid(name, nameof(name));
        TableName = name;
        return this;
    }
}
