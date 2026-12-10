using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Semavex.BlockFlow.Serialization;

/// <summary>
/// Compares JSON by meaning rather than text: property order, whitespace and number formatting don't
/// matter. Needed because databases such as PostgreSQL normalize stored JSON.
/// </summary>
internal static class JsonEquivalence
{
    public static bool AreEquivalent(JsonNode? left, JsonNode? right)
    {
        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        return (left, right) switch
        {
            (JsonObject a, JsonObject b) => ObjectsAreEquivalent(a, b),
            (JsonArray a, JsonArray b) => a.Count == b.Count && a.Zip(b).All(pair => AreEquivalent(pair.First, pair.Second)),
            (JsonValue a, JsonValue b) => ValuesAreEquivalent(a, b),
            _ => false,
        };
    }

    private static bool ObjectsAreEquivalent(JsonObject left, JsonObject right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        foreach (var (name, value) in left)
        {
            if (!right.TryGetPropertyValue(name, out var other) || !AreEquivalent(value, other))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ValuesAreEquivalent(JsonValue left, JsonValue right)
    {
        var kind = left.GetValueKind();
        if (kind != right.GetValueKind())
        {
            return false;
        }

        return kind switch
        {
            JsonValueKind.String => string.Equals(left.GetValue<string>(), right.GetValue<string>(), StringComparison.Ordinal),
            JsonValueKind.Number => NumbersAreEqual(left.ToJsonString(), right.ToJsonString()),
            _ => true, // true, false and null carry no further value
        };
    }

    private static bool NumbersAreEqual(string left, string right)
    {
        const NumberStyles Style = NumberStyles.Float;

        if (decimal.TryParse(left, Style, CultureInfo.InvariantCulture, out var leftDecimal) &&
            decimal.TryParse(right, Style, CultureInfo.InvariantCulture, out var rightDecimal))
        {
            return leftDecimal == rightDecimal;
        }

        return double.TryParse(left, Style, CultureInfo.InvariantCulture, out var leftDouble) &&
               double.TryParse(right, Style, CultureInfo.InvariantCulture, out var rightDouble) &&
               leftDouble.Equals(rightDouble);
    }
}
