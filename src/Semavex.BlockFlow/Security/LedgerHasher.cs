using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Semavex.BlockFlow.Security;

/// <summary>
/// Computes ledger entry hashes and the keyed chain that links them.
/// </summary>
/// <remarks>
/// <para>
/// The entry hash is SHA-256 over a fixed binary encoding of every field of the entry, including
/// the schema and table, so an entry can't be moved to another table or position unnoticed. It
/// covers the encrypted payload, never the plaintext, so it can be checked without decrypting and
/// still verifies after an entity is erased.
/// </para>
/// <para>
/// The chain value is HMAC-SHA256(chain key, previous chain value || entry hash). Without the chain
/// key, nobody can produce a valid chain for edited, inserted, removed or reordered entries.
/// </para>
/// <para>Changing this encoding breaks verification of existing ledgers: version it instead.</para>
/// </remarks>
internal static class LedgerHasher
{
    public const int HashSize = 32;

    private static readonly byte[] Domain = "Semavex.BlockFlow/ledger-entry/v1"u8.ToArray();

    /// <summary>The "previous chain value" of a table's first entry: 32 zero bytes.</summary>
    public static byte[] CreateGenesisChainValue() => new byte[HashSize];

    public static byte[] ComputeEntryHash(
        string schema,
        string table,
        long sequence,
        string canonicalKey,
        int version,
        ChangeKind kind,
        DateTimeOffset recordedAt,
        byte[]? payload)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Domain);
        AppendString(hash, schema);
        AppendString(hash, table);
        AppendInt64(hash, sequence);
        AppendString(hash, canonicalKey);
        AppendInt32(hash, version);
        AppendInt32(hash, (int)kind);
        AppendInt64(hash, ToUnixMicroseconds(recordedAt));

        if (payload is null)
        {
            AppendInt32(hash, -1);
        }
        else
        {
            AppendInt32(hash, payload.Length);
            hash.AppendData(payload);
        }

        return hash.GetHashAndReset();
    }

    public static byte[] ComputeChainValue(
        ReadOnlySpan<byte> chainKey,
        ReadOnlySpan<byte> previousChainValue,
        ReadOnlySpan<byte> entryHash)
    {
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, chainKey);
        hmac.AppendData(previousChainValue);
        hmac.AppendData(entryHash);
        return hmac.GetHashAndReset();
    }

    /// <summary>
    /// Timestamps are stored with microsecond precision (PostgreSQL's), so they're truncated
    /// before hashing to make the hash reproducible from what's stored.
    /// </summary>
    public static DateTimeOffset TruncateToMicroseconds(DateTimeOffset value)
    {
        var ticks = value.UtcTicks;
        return new DateTimeOffset(ticks - (ticks % TicksPerMicrosecond), TimeSpan.Zero);
    }

    private const long TicksPerMicrosecond = 10;

    private static long ToUnixMicroseconds(DateTimeOffset value) =>
        (value.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / TicksPerMicrosecond;

    private static void AppendString(IncrementalHash hash, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        AppendInt32(hash, bytes.Length);
        hash.AppendData(bytes);
    }

    private static void AppendInt32(IncrementalHash hash, int value)
    {
        Span<byte> buffer = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(buffer, value);
        hash.AppendData(buffer);
    }

    private static void AppendInt64(IncrementalHash hash, long value)
    {
        Span<byte> buffer = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(buffer, value);
        hash.AppendData(buffer);
    }
}
