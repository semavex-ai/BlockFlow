using System.Globalization;
using System.Text;

namespace Semavex.BlockFlow.Security;

/// <summary>
/// The associated data that binds each ciphertext and wrapped key to where it belongs, so it
/// can't be copied to another entity, table, version or schema and still decrypt.
/// </summary>
/// <remarks>
/// Schema and table names can't contain ':' and versions are numbers, so putting the entity key
/// last keeps every context unambiguous even when the key contains ':'.
/// </remarks>
internal static class KeyContexts
{
    public static byte[] ChainKey(string schema) =>
        Utf8($"blockflow:chain-key:{schema}");

    public static byte[] DataKey(string schema, string table, string canonicalKey) =>
        Utf8($"blockflow:data-key:{schema}:{table}:{canonicalKey}");

    public static byte[] LedgerPayload(string schema, string table, int version, string canonicalKey) =>
        Utf8(string.Create(CultureInfo.InvariantCulture, $"blockflow:ledger:{schema}:{table}:{version}:{canonicalKey}"));

    public static byte[] CurrentSecrets(string schema, string table, int version, string canonicalKey) =>
        Utf8(string.Create(CultureInfo.InvariantCulture, $"blockflow:current:{schema}:{table}:{version}:{canonicalKey}"));

    private static byte[] Utf8(string value) => Encoding.UTF8.GetBytes(value);
}
