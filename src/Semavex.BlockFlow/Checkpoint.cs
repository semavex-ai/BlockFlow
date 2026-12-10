namespace Semavex.BlockFlow;

/// <summary>
/// A record of every ledger's length and latest chain value at one moment, stored in an
/// <see cref="IBlockFlowAnchor"/> outside the database.
/// </summary>
/// <param name="Id">The checkpoint's ID, sortable by creation time.</param>
/// <param name="Schema">The BlockFlow schema it covers.</param>
/// <param name="CreatedAt">When it was created, in UTC with microsecond precision.</param>
/// <param name="Entries">One entry per ledger that had entries, ordered by table name.</param>
public sealed record Checkpoint(string Id, string Schema, DateTimeOffset CreatedAt, IReadOnlyList<CheckpointEntry> Entries);

/// <summary>One ledger's position in a <see cref="Checkpoint"/>.</summary>
/// <param name="Table">The entity table whose ledger this is.</param>
/// <param name="Sequence">The ledger's last entry when the checkpoint was created.</param>
/// <param name="ChainValue">That entry's chain value, which depends on every entry before it.</param>
public sealed record CheckpointEntry(string Table, long Sequence, ReadOnlyMemory<byte> ChainValue);
