using System.Reflection;

namespace Semavex.BlockFlow.Model;

/// <summary>The validated configuration: schema and entity types. Built once at startup.</summary>
internal sealed class BlockFlowModel
{
    private readonly Dictionary<Type, EntityModel> _entitiesByType;

    public BlockFlowModel(string schema, IReadOnlyList<EntityModel> entities)
    {
        Schema = schema;
        Entities = entities;
        _entitiesByType = entities.ToDictionary(entity => entity.ClrType);
    }

    public string Schema { get; }

    public IReadOnlyList<EntityModel> Entities { get; }

    public EntityModel GetEntity(Type clrType) =>
        _entitiesByType.TryGetValue(clrType, out var entity)
            ? entity
            : throw new InvalidOperationException(
                $"Entity type '{clrType.FullName}' isn't registered with BlockFlow. Register it with AddEntity<{clrType.Name}>().");
}

/// <summary>One registered entity type.</summary>
internal sealed class EntityModel(Type clrType, string tableName, PropertyModel key, IReadOnlyList<PropertyModel> properties)
{
    public Type ClrType { get; } = clrType;

    public string TableName { get; } = tableName;

    public PropertyModel Key { get; } = key;

    /// <summary>Every stored property except the key.</summary>
    public IReadOnlyList<PropertyModel> Properties { get; } = properties;
}

/// <summary>One stored property of an entity.</summary>
internal sealed class PropertyModel(PropertyInfo property, bool isEncrypted, bool isIndexed)
{
    public PropertyInfo Property { get; } = property;

    public string Name => Property.Name;

    public Type ClrType => Property.PropertyType;

    public bool IsEncrypted { get; } = isEncrypted;

    public bool IsIndexed { get; } = isIndexed;
}

/// <summary>What <see cref="BlockFlowBuilder.AddEntity{TEntity}"/> records before validation.</summary>
internal sealed record EntityRegistration(Type ClrType, string? TableName);
