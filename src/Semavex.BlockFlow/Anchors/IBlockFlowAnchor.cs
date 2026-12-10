namespace Semavex.BlockFlow;

/// <summary>
/// Stores checkpoints outside the database, where the people who run the database can't change
/// them, such as an S3 bucket with Object Lock.
/// </summary>
/// <remarks>
/// A checkpoint records each ledger's length and latest chain value. Anyone able to rewrite a
/// ledger, even with the keys, can't make it match checkpoints they can't change, so verification
/// catches any rewrite of history older than the newest checkpoint. Implementations only store and
/// return opaque documents; BlockFlow produces and checks their contents.
/// </remarks>
public interface IBlockFlowAnchor
{
    /// <summary>Stores a checkpoint document.</summary>
    /// <param name="schema">The BlockFlow schema the checkpoint belongs to. Keep each schema's documents apart.</param>
    /// <param name="checkpointId">
    /// The checkpoint's ID: letters, digits, '.' and '-', and sortable by creation time.
    /// </param>
    /// <param name="document">The document to store.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <remarks>Implementations must fail rather than replace an existing document with the same ID.</remarks>
    Task PublishAsync(
        string schema,
        string checkpointId,
        ReadOnlyMemory<byte> document,
        CancellationToken cancellationToken = default);

    /// <summary>Reads every checkpoint document stored for a schema, in any order.</summary>
    /// <param name="schema">The BlockFlow schema.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The documents.</returns>
    IAsyncEnumerable<AnchoredDocument> ReadAllAsync(string schema, CancellationToken cancellationToken = default);
}

/// <summary>A checkpoint document as stored by an <see cref="IBlockFlowAnchor"/>.</summary>
public sealed class AnchoredDocument
{
    /// <summary>Creates the document.</summary>
    /// <param name="checkpointId">The ID it was stored under.</param>
    /// <param name="content">The document as it was originally stored.</param>
    /// <param name="wasModified">
    /// Whether the anchor also holds later versions of the document, or a deletion marker for it.
    /// </param>
    public AnchoredDocument(string checkpointId, ReadOnlyMemory<byte> content, bool wasModified = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(checkpointId);
        CheckpointId = checkpointId;
        Content = content;
        WasModified = wasModified;
    }

    /// <summary>The ID the document was stored under.</summary>
    public string CheckpointId { get; }

    /// <summary>The document as it was originally stored.</summary>
    public ReadOnlyMemory<byte> Content { get; }

    /// <summary>
    /// Whether someone tried to replace or delete the document: the anchor holds later versions of
    /// it, or a deletion marker. <see cref="Content"/> is still the original.
    /// </summary>
    public bool WasModified { get; }
}
