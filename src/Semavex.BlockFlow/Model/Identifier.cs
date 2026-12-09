using System.Text;
using System.Text.RegularExpressions;

namespace Semavex.BlockFlow.Model;

/// <summary>
/// Validates and derives schema and table names. Names end up inside SQL, so only a strict,
/// database-neutral subset is allowed: lowercase ASCII letters, digits and underscores.
/// </summary>
internal static partial class Identifier
{
    /// <summary>
    /// PostgreSQL limits identifiers to 63 bytes, and BlockFlow appends suffixes such as
    /// <c>_ledger</c> to table names, so names are capped well below that.
    /// </summary>
    public const int MaxLength = 40;

    public static bool IsValid(string? name) =>
        name is { Length: > 0 and <= MaxLength } && ValidPattern().IsMatch(name);

    public static void EnsureValid(string name, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name, paramName);

        if (!IsValid(name))
        {
            throw new ArgumentException(
                $"'{name}' isn't a valid name. Use 1 to {MaxLength} lowercase letters, digits and underscores, starting with a letter or underscore.",
                paramName);
        }
    }

    /// <summary>
    /// Converts a type name to snake_case: <c>PaymentTransaction</c> → <c>payment_transaction</c>,
    /// <c>HTTPRequest</c> → <c>http_request</c>. The result still has to pass <see cref="IsValid"/>.
    /// </summary>
    public static string ToSnakeCase(string name)
    {
        var result = new StringBuilder(name.Length + 8);

        for (var i = 0; i < name.Length; i++)
        {
            var current = name[i];

            if (char.IsUpper(current))
            {
                var startsNewWord = i > 0 && name[i - 1] != '_' &&
                    (char.IsLower(name[i - 1]) ||
                     char.IsDigit(name[i - 1]) ||
                     (i + 1 < name.Length && char.IsLower(name[i + 1])));

                if (startsNewWord)
                {
                    result.Append('_');
                }

                result.Append(char.ToLowerInvariant(current));
            }
            else
            {
                result.Append(current);
            }
        }

        return result.ToString();
    }

    // \z rather than $: "$" would also accept a trailing newline.
    [GeneratedRegex(@"^[a-z_][a-z0-9_]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex ValidPattern();
}
