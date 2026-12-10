using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text.Json.Serialization;

namespace Semavex.BlockFlow.Model;

/// <summary>Turns entity registrations into a validated <see cref="BlockFlowModel"/>.</summary>
internal static class ModelBuilder
{
    /// <summary>Table names with this prefix are reserved for BlockFlow's own tables.</summary>
    public const string ReservedTablePrefix = "blockflow_";

    private static readonly Type[] SupportedKeyTypes = [typeof(Guid), typeof(long), typeof(string)];

    public static BlockFlowModel Build(string schema, IReadOnlyList<EntityRegistration> registrations)
    {
        var entities = new List<EntityModel>(registrations.Count);

        // Each entity owns three tables: its own, plus "_ledger" and "_keys" variants.
        var typesByTable = new Dictionary<string, Type>(StringComparer.Ordinal);

        foreach (var registration in registrations)
        {
            var entity = BuildEntity(registration);

            foreach (var table in new[] { entity.TableName, entity.LedgerTableName, entity.KeysTableName })
            {
                if (typesByTable.TryGetValue(table, out var otherType))
                {
                    throw new InvalidOperationException(
                        $"Entity types '{otherType.FullName}' and '{entity.ClrType.FullName}' both use table '{table}'. " +
                        "Give one of them a different name with ToTable(...).");
                }

                typesByTable.Add(table, entity.ClrType);
            }

            entities.Add(entity);
        }

        return new BlockFlowModel(schema, entities);
    }

    private static EntityModel BuildEntity(EntityRegistration registration)
    {
        var type = registration.ClrType;

        if (!type.IsClass || type.IsAbstract)
        {
            throw new InvalidOperationException(
                $"Entity type '{type.FullName}' must be a non-abstract class.");
        }

        var tableName = ResolveTableName(registration);
        var version = FindVersion(type);

        var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property != version?.Property)
            .Where(property =>
                property.GetIndexParameters().Length == 0 &&
                property.GetMethod is { IsPublic: true } &&
                property.SetMethod is not null &&
                property.GetCustomAttribute<JsonIgnoreAttribute>(inherit: true) is not { Condition: JsonIgnoreCondition.Always })
            .Select(property => new PropertyModel(
                property,
                isEncrypted: property.IsDefined(typeof(EncryptedAttribute), inherit: true),
                isIndexed: property.IsDefined(typeof(IndexedAttribute), inherit: true)))
            .ToList();

        var key = FindKey(type, properties);

        var conflict = properties.Find(property => property.IsEncrypted && property.IsIndexed);
        if (conflict is not null)
        {
            throw new InvalidOperationException(
                $"'{type.Name}.{conflict.Name}' is marked both [Encrypted] and [Indexed]. Encrypted values can't be indexed.");
        }

        var unqueryable = properties.Find(property => property.IsIndexed && property.QueryKind == QueryKind.None);
        if (unqueryable is not null)
        {
            throw new InvalidOperationException(
                $"'{type.Name}.{unqueryable.Name}' is marked [Indexed], but its type, {unqueryable.ClrType.Name}, can't be queried. " +
                "Index strings, GUIDs, numbers, booleans, enums, dates or times.");
        }

        properties.Remove(key);
        return new EntityModel(type, tableName, key, properties, version);
    }

    private static PropertyModel? FindVersion(Type type)
    {
        var marked = type.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .Where(property => property.IsDefined(typeof(VersionAttribute), inherit: true))
            .ToList();

        if (marked.Count == 0)
        {
            return null;
        }

        if (marked.Count > 1)
        {
            throw new InvalidOperationException($"'{type.FullName}' has more than one [Version] property.");
        }

        var property = marked[0];
        if (property.PropertyType != typeof(int) || property.GetMethod is not { IsPublic: true } || property.SetMethod is null)
        {
            throw new InvalidOperationException(
                $"[Version] property '{type.Name}.{property.Name}' must be a public int with a setter, which BlockFlow sets on every read and write.");
        }

        if (property.IsDefined(typeof(EncryptedAttribute), inherit: true) ||
            property.IsDefined(typeof(IndexedAttribute), inherit: true) ||
            property.IsDefined(typeof(KeyAttribute), inherit: true))
        {
            throw new InvalidOperationException(
                $"[Version] property '{type.Name}.{property.Name}' can't also be [Key], [Encrypted] or [Indexed].");
        }

        return new PropertyModel(property, isEncrypted: false, isIndexed: false);
    }

    private static string ResolveTableName(EntityRegistration registration)
    {
        var type = registration.ClrType;
        var tableName = registration.TableName ?? Identifier.ToSnakeCase(type.Name);

        if (registration.TableName is null && !Identifier.IsValid(tableName))
        {
            throw new InvalidOperationException(
                $"Can't derive a valid table name from type name '{type.Name}'. " +
                $"Set one with AddEntity<{type.Name}>(entity => entity.ToTable(\"...\")).");
        }

        if (tableName.StartsWith(ReservedTablePrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Table name '{tableName}' for '{type.FullName}' starts with '{ReservedTablePrefix}', which is reserved for BlockFlow's own tables.");
        }

        return tableName;
    }

    private static PropertyModel FindKey(Type type, List<PropertyModel> properties)
    {
        var marked = properties.FindAll(property => property.Property.IsDefined(typeof(KeyAttribute), inherit: true));

        if (marked.Count > 1)
        {
            throw new InvalidOperationException(
                $"'{type.FullName}' has more than one [Key] property. BlockFlow supports a single key property.");
        }

        var key = marked.SingleOrDefault()
            ?? properties.Find(property => property.Name == "Id")
            ?? properties.Find(property => property.Name == type.Name + "Id")
            ?? throw new InvalidOperationException(
                $"'{type.FullName}' has no key. Add a property named 'Id' or '{type.Name}Id', or mark one with [Key].");

        if (!SupportedKeyTypes.Contains(key.ClrType))
        {
            throw new InvalidOperationException(
                $"Key '{type.Name}.{key.Name}' is a {key.ClrType.Name}. Supported key types are Guid, long and string.");
        }

        if (key.IsEncrypted)
        {
            throw new InvalidOperationException(
                $"Key '{type.Name}.{key.Name}' can't be [Encrypted]: BlockFlow uses the key to find and link records.");
        }

        if (key.IsIndexed)
        {
            throw new InvalidOperationException(
                $"Key '{type.Name}.{key.Name}' is always indexed. Remove [Indexed] from it.");
        }

        return key;
    }
}
