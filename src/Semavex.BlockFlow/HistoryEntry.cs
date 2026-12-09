namespace Semavex.BlockFlow;

/// <summary>One recorded change to an entity.</summary>
/// <typeparam name="TEntity">The entity type.</typeparam>
/// <param name="Sequence">The entry's position in its table's ledger.</param>
/// <param name="Version">The entity's version after the change.</param>
/// <param name="Kind">The kind of change.</param>
/// <param name="RecordedAt">When BlockFlow recorded the change, in UTC.</param>
/// <param name="Entity">
/// The entity as it was after the change. <see langword="null"/> for deletions and erasures, and
/// for every entry once the entity has been erased.
/// </param>
public sealed record HistoryEntry<TEntity>(
    long Sequence,
    int Version,
    ChangeKind Kind,
    DateTimeOffset RecordedAt,
    TEntity? Entity)
    where TEntity : class;
