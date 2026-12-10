using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Semavex.BlockFlow.Model;

namespace Semavex.BlockFlow.Serialization;

/// <summary>An entity converted for storage.</summary>
/// <param name="Payload">The whole entity as UTF-8 JSON. Encrypted into the ledger.</param>
/// <param name="Attributes">Unencrypted properties as JSON, without the key. Stored queryable in the current-state table.</param>
/// <param name="Secrets">[Encrypted] properties as UTF-8 JSON, or null if the type has none. Encrypted into the current-state table.</param>
internal sealed record SerializedEntity(byte[] Payload, string Attributes, byte[]? Secrets);

/// <summary>Converts entities to and from their stored JSON, using System.Text.Json.</summary>
/// <remarks>
/// Entity types are written with exactly the properties in the model: getter-only properties are
/// left out, so a computed property can't copy an [Encrypted] value into the unencrypted attributes,
/// and properties with non-public setters are read back like any other.
/// </remarks>
internal sealed class EntitySerializer
{
    private readonly JsonSerializerOptions _options;

    // Enums whose property has [JsonConverter(typeof(JsonStringEnumConverter))] are written as names;
    // encoding a query value with these options produces the same name.
    private readonly Lazy<JsonSerializerOptions> _stringEnumOptions;

    public EntitySerializer(BlockFlowModel model)
    {
        var storedProperties = model.Entities.ToDictionary(
            entity => entity.ClrType,
            entity => entity.Properties.Append(entity.Key).ToDictionary(property => property.Name, StringComparer.Ordinal));

        _options = new JsonSerializerOptions(JsonSerializerDefaults.General)
        {
            TypeInfoResolver = new DefaultJsonTypeInfoResolver
            {
                Modifiers = { typeInfo => KeepModeledProperties(typeInfo, storedProperties) },
            },
        };

        _stringEnumOptions = new Lazy<JsonSerializerOptions>(() =>
            new JsonSerializerOptions(_options) { Converters = { new JsonStringEnumConverter() } });
    }

    public SerializedEntity Serialize(EntityModel entity, object instance)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(instance, entity.ClrType, _options);

        var attributes = JsonNode.Parse(payload)?.AsObject()
            ?? throw new InvalidOperationException($"{entity.ClrType.Name} serialized to JSON null.");
        attributes.Remove(entity.Key.JsonName);

        JsonObject? secrets = null;
        if (entity.EncryptedProperties.Count > 0)
        {
            secrets = [];
            foreach (var property in entity.EncryptedProperties)
            {
                // A node can only have one parent: detach it before moving it.
                if (attributes.TryGetPropertyValue(property.JsonName, out var value))
                {
                    attributes.Remove(property.JsonName);
                    secrets[property.JsonName] = value;
                }
            }
        }

        return new SerializedEntity(
            payload,
            attributes.ToJsonString(_options),
            secrets is null ? null : Encoding.UTF8.GetBytes(secrets.ToJsonString(_options)));
    }

    /// <summary>Rebuilds an entity from its current-state row.</summary>
    public object Materialize(EntityModel entity, object key, int version, string attributes, byte[]? secrets)
    {
        var json = JsonNode.Parse(attributes)?.AsObject()
            ?? throw new DataIntegrityException($"Stored attributes of {entity.ClrType.Name} '{key}' aren't a JSON object.");

        if (secrets is not null)
        {
            var secretValues = JsonNode.Parse(secrets)?.AsObject()
                ?? throw new DataIntegrityException($"Stored secrets of {entity.ClrType.Name} '{key}' aren't a JSON object.");

            foreach (var name in secretValues.Select(pair => pair.Key).ToList())
            {
                secretValues.TryGetPropertyValue(name, out var value);
                secretValues.Remove(name);
                json[name] = value;
            }
        }

        var instance = json.Deserialize(entity.ClrType, _options)
            ?? throw new DataIntegrityException($"Stored data of {entity.ClrType.Name} '{key}' deserialized to null.");

        entity.Key.Property.SetValue(instance, key);
        entity.SetVersion(instance, version);
        return instance;
    }

    /// <summary>Rebuilds an entity from a decrypted ledger payload.</summary>
    public object Deserialize(EntityModel entity, object key, int version, byte[] payload)
    {
        var instance = JsonSerializer.Deserialize(payload, entity.ClrType, _options)
            ?? throw new DataIntegrityException($"A ledger entry of {entity.ClrType.Name} '{key}' deserialized to null.");

        entity.Key.Property.SetValue(instance, key);
        entity.SetVersion(instance, version);
        return instance;
    }

    /// <summary>
    /// The JSON string a property's value is stored as, for comparing it in queries: a GUID's
    /// lowercase form, an enum's name, a date's ISO form.
    /// </summary>
    public string EncodeText(PropertyModel property, object value)
    {
        var type = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
        var options = type.IsEnum ? _stringEnumOptions.Value : _options;

        var element = JsonSerializer.SerializeToElement(value, type, options);
        return element.ValueKind == JsonValueKind.String
            ? element.GetString()!
            : throw new NotSupportedException(
                $"{property.Property.DeclaringType?.Name}.{property.Name} isn't stored as a JSON string, so it can't be compared as text.");
    }

    private static void KeepModeledProperties(
        JsonTypeInfo typeInfo,
        Dictionary<Type, Dictionary<string, PropertyModel>> storedProperties)
    {
        if (typeInfo.Kind != JsonTypeInfoKind.Object || !storedProperties.TryGetValue(typeInfo.Type, out var modeled))
        {
            return;
        }

        for (var index = typeInfo.Properties.Count - 1; index >= 0; index--)
        {
            var jsonProperty = typeInfo.Properties[index];

            if (jsonProperty.AttributeProvider is not PropertyInfo clrProperty ||
                !modeled.TryGetValue(clrProperty.Name, out var property))
            {
                typeInfo.Properties.RemoveAt(index);
                continue;
            }

            if (jsonProperty.Set is null)
            {
                var propertyInfo = property.Property;
                jsonProperty.Set = (target, value) => propertyInfo.SetValue(target, value);
            }
        }
    }
}
