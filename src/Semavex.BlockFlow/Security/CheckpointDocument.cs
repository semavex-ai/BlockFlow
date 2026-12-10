using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using static Semavex.BlockFlow.Security.HashEncoding;

namespace Semavex.BlockFlow.Security;

/// <summary>A checkpoint parsed from its document, with the MAC that was stored alongside it.</summary>
internal sealed record ParsedCheckpoint(Checkpoint Checkpoint, byte[] Mac);

/// <summary>
/// Writes and reads checkpoint documents: JSON, authenticated by an HMAC-SHA256 under a key derived
/// from the chain key. The MAC covers a fixed binary encoding of the fields, not the JSON text.
/// </summary>
/// <remarks>
/// The MAC lets verification tell genuine checkpoints from ones planted by someone who can write to
/// the anchor but doesn't hold the keys. Comparing a checkpoint with the ledger needs no key at all.
/// </remarks>
internal static partial class CheckpointDocument
{
    public const string Format = "Semavex.BlockFlow/checkpoint/v1";

    private const string TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'";
    private const string IdTimestampFormat = "yyyyMMdd'T'HHmmss'.'ffffff'Z'";

    private static readonly byte[] MacDomain = "Semavex.BlockFlow/checkpoint/v1"u8.ToArray();
    private static readonly byte[] MacKeyLabel = "Semavex.BlockFlow/checkpoint-key/v1"u8.ToArray();

    /// <summary>A new ID: the creation time, sortable, plus random characters to keep concurrent checkpoints apart.</summary>
    public static string NewId(DateTimeOffset createdAt) =>
        createdAt.UtcDateTime.ToString(IdTimestampFormat, CultureInfo.InvariantCulture) + "-" +
        Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();

    /// <summary>Whether an ID is safe to use as a file or object name.</summary>
    public static bool IsValidId(string? id) => id is not null && IdPattern().IsMatch(id);

    public static byte[] Serialize(Checkpoint checkpoint, ReadOnlySpan<byte> chainKey)
    {
        var mac = ComputeMac(checkpoint, chainKey);

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("format", Format);
            writer.WriteString("id", checkpoint.Id);
            writer.WriteString("schema", checkpoint.Schema);
            writer.WriteString("createdAt", checkpoint.CreatedAt.UtcDateTime.ToString(TimestampFormat, CultureInfo.InvariantCulture));
            writer.WriteStartArray("entries");
            foreach (var entry in checkpoint.Entries)
            {
                writer.WriteStartObject();
                writer.WriteString("table", entry.Table);
                writer.WriteNumber("sequence", entry.Sequence);
                writer.WriteBase64String("chainValue", entry.ChainValue.Span);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteBase64String("mac", mac);
            writer.WriteEndObject();
        }

        return stream.ToArray();
    }

    /// <exception cref="FormatException">The document isn't a checkpoint in a format this version reads.</exception>
    public static ParsedCheckpoint Parse(ReadOnlyMemory<byte> document)
    {
        try
        {
            using var json = JsonDocument.Parse(document);
            var root = json.RootElement;

            if (Required(root, "format").GetString() != Format)
            {
                throw new FormatException($"Not a checkpoint in format '{Format}'.");
            }

            var id = Required(root, "id").GetString();
            if (!IsValidId(id))
            {
                throw new FormatException("The checkpoint ID is invalid.");
            }

            var createdAt = DateTime.ParseExact(
                Required(root, "createdAt").GetString()!,
                TimestampFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

            var entries = new List<CheckpointEntry>();
            foreach (var element in Required(root, "entries").EnumerateArray())
            {
                var chainValue = Required(element, "chainValue").GetBytesFromBase64();
                var sequence = Required(element, "sequence").GetInt64();
                if (chainValue.Length != LedgerHasher.HashSize || sequence < 1)
                {
                    throw new FormatException("A checkpoint entry is invalid.");
                }

                entries.Add(new CheckpointEntry(Required(element, "table").GetString()!, sequence, chainValue));
            }

            var checkpoint = new Checkpoint(
                id!,
                Required(root, "schema").GetString()!,
                new DateTimeOffset(createdAt, TimeSpan.Zero),
                entries);

            return new ParsedCheckpoint(checkpoint, Required(root, "mac").GetBytesFromBase64());
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentNullException)
        {
            throw new FormatException("The checkpoint document isn't valid JSON in the expected shape.", exception);
        }
    }

    public static bool IsAuthentic(ParsedCheckpoint parsed, ReadOnlySpan<byte> chainKey) =>
        CryptographicOperations.FixedTimeEquals(ComputeMac(parsed.Checkpoint, chainKey), parsed.Mac);

    private static byte[] ComputeMac(Checkpoint checkpoint, ReadOnlySpan<byte> chainKey)
    {
        // A key of its own, derived from the chain key, so checkpoint MACs and chain values can
        // never be confused with each other.
        Span<byte> macKey = stackalloc byte[LedgerHasher.HashSize];
        HMACSHA256.HashData(chainKey, MacKeyLabel, macKey);

        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, macKey);
        hmac.AppendData(MacDomain);
        AppendString(hmac, checkpoint.Id);
        AppendString(hmac, checkpoint.Schema);
        AppendTimestamp(hmac, checkpoint.CreatedAt);
        AppendInt32(hmac, checkpoint.Entries.Count);
        foreach (var entry in checkpoint.Entries)
        {
            AppendString(hmac, entry.Table);
            AppendInt64(hmac, entry.Sequence);
            AppendBytes(hmac, entry.ChainValue.Span);
        }

        CryptographicOperations.ZeroMemory(macKey);
        return hmac.GetHashAndReset();
    }

    private static JsonElement Required(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            ? value
            : throw new FormatException($"The checkpoint document has no '{name}'.");

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9.\-]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();
}
