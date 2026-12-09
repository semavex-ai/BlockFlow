namespace Semavex.BlockFlow;

/// <summary>Identifies the ledger entry that a change was recorded as.</summary>
/// <param name="Sequence">The entry's position in its table's ledger. Starts at 1, with no gaps.</param>
/// <param name="Version">The entity's version after the change. Starts at 1.</param>
/// <param name="Kind">The kind of change.</param>
/// <param name="RecordedAt">When BlockFlow recorded the change, in UTC with microsecond precision.</param>
public sealed record ChangeReceipt(long Sequence, int Version, ChangeKind Kind, DateTimeOffset RecordedAt);
