using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Semavex.BlockFlow.Security;

/// <summary>
/// The fixed binary encoding hashed and MACed by BlockFlow: big-endian integers, and strings and
/// byte arrays prefixed with their length, so adjacent fields can never be confused.
/// </summary>
internal static class HashEncoding
{
    /// <summary>The ticks in one microsecond, PostgreSQL's timestamp precision.</summary>
    public const long TicksPerMicrosecond = 10;

    public static void AppendString(IncrementalHash hash, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        AppendInt32(hash, bytes.Length);
        hash.AppendData(bytes);
    }

    /// <summary>Appends a length-prefixed byte array; <see langword="null"/> is encoded as length -1.</summary>
    public static void AppendBytes(IncrementalHash hash, ReadOnlySpan<byte> value, bool isNull = false)
    {
        if (isNull)
        {
            AppendInt32(hash, -1);
            return;
        }

        AppendInt32(hash, value.Length);
        hash.AppendData(value);
    }

    public static void AppendInt32(IncrementalHash hash, int value)
    {
        Span<byte> buffer = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(buffer, value);
        hash.AppendData(buffer);
    }

    public static void AppendInt64(IncrementalHash hash, long value)
    {
        Span<byte> buffer = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(buffer, value);
        hash.AppendData(buffer);
    }

    /// <summary>Appends a timestamp as microseconds since the Unix epoch, UTC.</summary>
    public static void AppendTimestamp(IncrementalHash hash, DateTimeOffset value) =>
        AppendInt64(hash, (value.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / TicksPerMicrosecond);

    /// <summary>
    /// Timestamps are stored with microsecond precision, so they're truncated before hashing to make
    /// hashes reproducible from what's stored.
    /// </summary>
    public static DateTimeOffset TruncateToMicroseconds(DateTimeOffset value)
    {
        var ticks = value.UtcTicks;
        return new DateTimeOffset(ticks - (ticks % TicksPerMicrosecond), TimeSpan.Zero);
    }
}
