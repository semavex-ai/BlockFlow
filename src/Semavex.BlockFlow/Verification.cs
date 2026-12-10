using System.Text.Json.Serialization;

namespace Semavex.BlockFlow;

/// <summary>
/// Checks stored data for tampering and records checkpoints of it outside the database.
/// </summary>
public interface IBlockFlowAuditor
{
    /// <summary>
    /// Records every ledger's current length and chain value in the configured
    /// <see cref="IBlockFlowAnchor"/>. Changes to history older than the newest checkpoint are then
    /// detected even if whoever made them holds the keys.
    /// </summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The checkpoint that was stored.</returns>
    /// <exception cref="InvalidOperationException">No anchor is configured.</exception>
    Task<Checkpoint> CreateCheckpointAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks every entity table: that its ledger is complete and unmodified, that each entity's
    /// history is valid, that current states and data keys match the ledger, and that the ledger
    /// matches every checkpoint in the anchor.
    /// </summary>
    /// <remarks>
    /// Reads every row, so it takes a while on large tables; run it in the background, such as on a
    /// schedule. Writes can continue while it runs.
    /// </remarks>
    /// <param name="options">What to check. Defaults to everything.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The results. Tampering shows up as findings, never as an exception.</returns>
    Task<VerificationReport> VerifyAsync(VerificationOptions? options = null, CancellationToken cancellationToken = default);
}

/// <summary>Options for <see cref="IBlockFlowAuditor.VerifyAsync"/>.</summary>
public sealed class VerificationOptions
{
    /// <summary>
    /// Whether to decrypt each entity's current state and compare it with its latest ledger entry.
    /// This catches edits to unencrypted properties, but unwraps one data key per entity, which can
    /// be slow or costly with a remote key management service. Default: <see langword="true"/>.
    /// </summary>
    public bool CompareCurrentState { get; set; } = true;

    /// <summary>
    /// The most findings reported per table; the rest are counted but not listed. Default: 100.
    /// </summary>
    public int MaxFindingsPerTable { get; set; } = 100;
}

/// <summary>The results of <see cref="IBlockFlowAuditor.VerifyAsync"/>.</summary>
public sealed class VerificationReport
{
    internal VerificationReport(
        DateTimeOffset startedAt,
        DateTimeOffset completedAt,
        bool anchorConfigured,
        int checkpointsVerified,
        IReadOnlyList<TableVerification> tables,
        IReadOnlyList<VerificationFinding> findings)
    {
        StartedAt = startedAt;
        CompletedAt = completedAt;
        AnchorConfigured = anchorConfigured;
        CheckpointsVerified = checkpointsVerified;
        Tables = tables;
        Findings = findings;
    }

    /// <summary>Whether everything verified: there are no findings.</summary>
    public bool IsValid => Findings.Count == 0 && Tables.All(table => table.UnlistedFindings == 0);

    /// <summary>When verification started.</summary>
    public DateTimeOffset StartedAt { get; }

    /// <summary>When verification finished.</summary>
    public DateTimeOffset CompletedAt { get; }

    /// <summary>
    /// Whether an anchor is configured. Without checkpoints, removal of the newest entries, and
    /// rewrites by someone holding the keys, can't be detected.
    /// </summary>
    public bool AnchorConfigured { get; }

    /// <summary>How many authentic checkpoints the ledgers were compared with.</summary>
    public int CheckpointsVerified { get; }

    /// <summary>Per-table results.</summary>
    public IReadOnlyList<TableVerification> Tables { get; }

    /// <summary>Everything that failed to verify. Empty when <see cref="IsValid"/> is <see langword="true"/>.</summary>
    public IReadOnlyList<VerificationFinding> Findings { get; }
}

/// <summary>The results for one entity table.</summary>
/// <param name="EntityType">The entity type. Not written to JSON, where <paramref name="Table"/> identifies it.</param>
/// <param name="Table">The entity table.</param>
/// <param name="LedgerEntries">The number of ledger entries checked.</param>
/// <param name="Entities">The number of distinct entities in the ledger.</param>
/// <param name="CheckpointEntriesMatched">How many checkpoint entries for this table matched the ledger.</param>
/// <param name="UnlistedFindings">Findings beyond <see cref="VerificationOptions.MaxFindingsPerTable"/>, counted but not listed.</param>
public sealed record TableVerification(
    [property: JsonIgnore] Type EntityType,
    string Table,
    long LedgerEntries,
    long Entities,
    int CheckpointEntriesMatched,
    long UnlistedFindings);

/// <summary>Something that failed to verify.</summary>
/// <param name="Kind">What failed.</param>
/// <param name="Table">The entity table, if the finding is about one.</param>
/// <param name="Message">A description of the problem.</param>
public sealed record VerificationFinding(FindingKind Kind, string? Table, string Message)
{
    /// <summary>The ledger entry concerned, if any.</summary>
    public long? Sequence { get; init; }

    /// <summary>The key of the entity concerned, if any.</summary>
    public object? EntityKey { get; init; }

    /// <summary>The checkpoint concerned, if any.</summary>
    public string? CheckpointId { get; init; }
}

/// <summary>The kinds of problems verification finds.</summary>
public enum FindingKind
{
    /// <summary>The chain key is missing although ledgers have entries: it was deleted outside BlockFlow.</summary>
    ChainKeyMissing = 1,

    /// <summary>The chain key can't be decrypted: it was replaced or modified, or the master key is wrong.</summary>
    ChainKeyInvalid,

    /// <summary>Ledger entries are missing, duplicated or out of order.</summary>
    SequenceGap,

    /// <summary>A ledger entry's content doesn't match its hash: it was modified.</summary>
    EntryHashMismatch,

    /// <summary>A ledger entry's chain value doesn't follow from the entry before it.</summary>
    ChainMismatch,

    /// <summary>
    /// A ledger entry has an unknown kind, a payload where none belongs (or the reverse), or a payload
    /// its entity's data key can't decrypt.
    /// </summary>
    MalformedEntry,

    /// <summary>An entity's versions aren't consecutive, or its changes are in an impossible order.</summary>
    InvalidHistory,

    /// <summary>An entity that exists according to the ledger has no current state.</summary>
    CurrentStateMissing,

    /// <summary>There's a current state for an entity that, according to the ledger, doesn't exist.</summary>
    UnexpectedCurrentState,

    /// <summary>An entity's current state differs from its latest ledger entry.</summary>
    CurrentStateMismatch,

    /// <summary>An entity's data key is missing, unreadable, or destroyed when it shouldn't be (or the reverse).</summary>
    DataKeyMismatch,

    /// <summary>A ledger entry differs from what a checkpoint recorded: history was rewritten.</summary>
    CheckpointMismatch,

    /// <summary>A ledger is shorter than a checkpoint recorded: its newest entries were removed.</summary>
    LedgerTruncated,

    /// <summary>A document in the anchor isn't a valid, authentic checkpoint for this schema.</summary>
    InvalidCheckpoint,

    /// <summary>Someone tried to replace or delete a checkpoint in the anchor.</summary>
    CheckpointModified,
}
