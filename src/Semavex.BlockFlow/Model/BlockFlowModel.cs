using System.Globalization;
using System.Reflection;
using System.Text.Json.Serialization;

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

/// <summary>The supported key types.</summary>
internal enum KeyKind
{
    Guid,
    Int64,
    String,
}

/// <summary>One registered entity type.</summary>
internal sealed class EntityModel
{
    /// <summary>Suffix of the append-only table holding every change.</summary>
    public const string LedgerSuffix = "_ledger";

    /// <summary>Suffix of the table holding each entity's wrapped data key.</summary>
    public const string KeysSuffix = "_keys";

    public EntityModel(
        Type clrType,
        string tableName,
        PropertyModel key,
        IReadOnlyList<PropertyModel> properties,
        PropertyModel? versionProperty = null)
    {
        ClrType = clrType;
        TableName = tableName;
        Key = key;
        Properties = properties;
        VersionProperty = versionProperty;
        EncryptedProperties = properties.Where(property => property.IsEncrypted).ToList();
        IndexedProperties = properties.Where(property => property.IsIndexed).ToList();
        KeyKind = key.ClrType == typeof(Guid) ? KeyKind.Guid
            : key.ClrType == typeof(long) ? KeyKind.Int64
            : KeyKind.String;
    }

    public Type ClrType { get; }

    /// <summary>The table holding each entity's current state.</summary>
    public string TableName { get; }

    public string LedgerTableName => TableName + LedgerSuffix;

    public string KeysTableName => TableName + KeysSuffix;

    public PropertyModel Key { get; }

    public KeyKind KeyKind { get; }

    /// <summary>Every stored property except the key. The version property isn't stored.</summary>
    public IReadOnlyList<PropertyModel> Properties { get; }

    /// <summary>The [Version] property, if the type has one.</summary>
    public PropertyModel? VersionProperty { get; }

    public IReadOnlyList<PropertyModel> EncryptedProperties { get; }

    public IReadOnlyList<PropertyModel> IndexedProperties { get; }

    /// <summary>Reads and validates the key of an entity instance.</summary>
    public object GetKey(object instance) =>
        TryNormalizeKey(Key.Property.GetValue(instance), out var key)
            ? key
            : throw new ArgumentException(
                $"{ClrType.Name}.{Key.Name} must be set before saving. BlockFlow doesn't generate keys, and empty or zero keys aren't allowed.",
                "entity");

    /// <summary>Sets the [Version] property, if the type has one.</summary>
    public void SetVersion(object instance, int version) => VersionProperty?.Property.SetValue(instance, version);

    /// <summary>The version the caller read, from the [Version] property; null if the type has none.</summary>
    public int? GetExpectedVersion(object instance) => (int?)VersionProperty?.Property.GetValue(instance);

    /// <summary>Validates a key passed by the caller. An <see cref="int"/> is accepted for <see cref="long"/> keys.</summary>
    public object NormalizeKey(object? key) =>
        TryNormalizeKey(key, out var normalized)
            ? normalized
            : throw new ArgumentException(
                $"'{key ?? "null"}' isn't a valid key for {ClrType.Name}: keys are non-empty, non-zero {Key.ClrType.Name} values.",
                nameof(key));

    /// <summary>The key as text, as used in hashes and encryption contexts.</summary>
    public static string FormatKey(object key) => key switch
    {
        Guid guid => guid.ToString("D"),
        long number => number.ToString(CultureInfo.InvariantCulture),
        string text => text,
        _ => throw new ArgumentException($"Unsupported key type '{key.GetType().Name}'.", nameof(key)),
    };

    private bool TryNormalizeKey(object? key, out object normalized)
    {
        normalized = (KeyKind, key) switch
        {
            (KeyKind.Guid, Guid guid) when guid != Guid.Empty => guid,
            (KeyKind.Int64, long number) when number != 0 => number,
            (KeyKind.Int64, int number) when number != 0 => (long)number,
            (KeyKind.String, string text) when text.Length > 0 => text,
            _ => null!,
        };

        return normalized is not null;
    }
}

/// <summary>One stored property of an entity.</summary>
internal sealed class PropertyModel(PropertyInfo property, bool isEncrypted, bool isIndexed)
{
    public PropertyInfo Property { get; } = property;

    public string Name => Property.Name;

    /// <summary>The property's name in stored JSON. Honors <see cref="JsonPropertyNameAttribute"/>.</summary>
    public string JsonName { get; } =
        property.GetCustomAttribute<JsonPropertyNameAttribute>(inherit: true)?.Name ?? property.Name;

    public Type ClrType => Property.PropertyType;

    public bool IsEncrypted { get; } = isEncrypted;

    public bool IsIndexed { get; } = isIndexed;

    /// <summary>How the property is compared in queries.</summary>
    public QueryKind QueryKind { get; } = QueryKinds.Of(property);
}

/// <summary>What <see cref="BlockFlowBuilder.AddEntity{TEntity}"/> records before validation.</summary>
internal sealed record EntityRegistration(Type ClrType, string? TableName);
