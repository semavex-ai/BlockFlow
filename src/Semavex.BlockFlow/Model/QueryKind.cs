using System.Reflection;
using System.Text.Json.Serialization;

namespace Semavex.BlockFlow.Model;

/// <summary>
/// How a property's stored JSON value is compared in queries. Providers turn each kind into one
/// expression, and index [Indexed] properties on exactly that expression so queries can use it.
/// </summary>
internal enum QueryKind
{
    /// <summary>The property can't be used in queries: an object, a collection or a custom JSON format.</summary>
    None,

    /// <summary>Compared as text, for equality only: strings, characters, GUIDs and enums stored as names.</summary>
    Text,

    /// <summary>Compared as text, ordinally: dates and times of day, whose ISO format sorts correctly.</summary>
    OrdinalText,

    /// <summary>Compared as exact numbers: integers, decimals and enums stored as numbers.</summary>
    Numeric,

    /// <summary>Compared as floating-point numbers.</summary>
    Double,

    /// <summary>Compared as booleans.</summary>
    Boolean,

    /// <summary>Compared as instants: <see cref="DateTimeOffset"/>, and <see cref="DateTime"/> read as UTC unless it has an offset.</summary>
    Timestamp,
}

internal static class QueryKinds
{
    public static QueryKind Of(PropertyInfo property)
    {
        var type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;

        // A converter changes how the value is written, so only the ones BlockFlow understands are allowed.
        var converter =
            property.GetCustomAttribute<JsonConverterAttribute>(inherit: true) ??
            type.GetCustomAttribute<JsonConverterAttribute>(inherit: true);

        if (type.IsEnum)
        {
            return converter is null ? QueryKind.Numeric
                : IsStringEnumConverter(converter.ConverterType) ? QueryKind.Text
                : QueryKind.None;
        }

        if (converter is not null)
        {
            return QueryKind.None;
        }

        if (type == typeof(string) || type == typeof(char) || type == typeof(Guid))
        {
            return QueryKind.Text;
        }

        if (type == typeof(bool))
        {
            return QueryKind.Boolean;
        }

        if (type == typeof(DateTime) || type == typeof(DateTimeOffset))
        {
            return QueryKind.Timestamp;
        }

        if (type == typeof(DateOnly) || type == typeof(TimeOnly))
        {
            return QueryKind.OrdinalText;
        }

        if (type == typeof(float) || type == typeof(double))
        {
            return QueryKind.Double;
        }

        return Type.GetTypeCode(type) switch
        {
            TypeCode.SByte or TypeCode.Byte or TypeCode.Int16 or TypeCode.UInt16 or TypeCode.Int32 or
            TypeCode.UInt32 or TypeCode.Int64 or TypeCode.UInt64 or TypeCode.Decimal => QueryKind.Numeric,
            _ => QueryKind.None,
        };
    }

    /// <summary>Whether values of this kind can be compared with &lt;, &lt;=, &gt; and &gt;=.</summary>
    public static bool IsOrdered(this QueryKind kind) =>
        kind is QueryKind.Numeric or QueryKind.Double or QueryKind.Timestamp or QueryKind.OrdinalText;

    private static bool IsStringEnumConverter(Type? converterType) =>
        converterType is not null &&
        (converterType == typeof(JsonStringEnumConverter) ||
         (converterType.IsGenericType && converterType.GetGenericTypeDefinition() == typeof(JsonStringEnumConverter<>)));
}
