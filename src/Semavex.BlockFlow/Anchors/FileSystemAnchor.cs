using System.Runtime.CompilerServices;
using Semavex.BlockFlow.Model;
using Semavex.BlockFlow.Security;

namespace Semavex.BlockFlow;

/// <summary>
/// Stores checkpoints as files in a directory, one subdirectory per schema.
/// </summary>
/// <remarks>
/// Anyone who can write to the directory can change or delete checkpoints, so on its own this only
/// suits development and tests, or a directory on write-once (WORM) storage. For production, use an
/// anchor with enforced immutability, such as the S3 Object Lock anchor from the
/// Semavex.BlockFlow.Anchors.S3 package.
/// </remarks>
public sealed class FileSystemAnchor : IBlockFlowAnchor
{
    private const string Extension = ".json";

    private readonly string _directory;

    /// <summary>Creates an anchor that writes to <paramref name="directory"/>. It's created if needed.</summary>
    /// <param name="directory">The directory.</param>
    public FileSystemAnchor(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = Path.GetFullPath(directory);
    }

    /// <inheritdoc />
    public async Task PublishAsync(
        string schema,
        string checkpointId,
        ReadOnlyMemory<byte> document,
        CancellationToken cancellationToken = default)
    {
        var schemaDirectory = SchemaDirectory(schema);
        if (!CheckpointDocument.IsValidId(checkpointId))
        {
            throw new ArgumentException($"'{checkpointId}' isn't a valid checkpoint ID.", nameof(checkpointId));
        }

        Directory.CreateDirectory(schemaDirectory);

        // CreateNew fails if the file exists: a checkpoint is never replaced.
        var stream = new FileStream(
            Path.Combine(schemaDirectory, checkpointId + Extension),
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 4096,
            useAsync: true);

        await using (stream.ConfigureAwait(false))
        {
            await stream.WriteAsync(document, cancellationToken).ConfigureAwait(false);
            stream.Flush(flushToDisk: true);
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<AnchoredDocument> ReadAllAsync(
        string schema,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var schemaDirectory = SchemaDirectory(schema);
        if (!Directory.Exists(schemaDirectory))
        {
            yield break;
        }

        foreach (var path in Directory.EnumerateFiles(schemaDirectory, "*" + Extension).Order(StringComparer.Ordinal))
        {
            var content = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            yield return new AnchoredDocument(Path.GetFileNameWithoutExtension(path), content);
        }
    }

    private string SchemaDirectory(string schema)
    {
        Identifier.EnsureValid(schema, nameof(schema));
        return Path.Combine(_directory, schema);
    }
}
