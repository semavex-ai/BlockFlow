namespace Semavex.BlockFlow;

/// <summary>
/// Stores entities with encrypted, tamper-evident history. Every change is appended to the
/// entity table's ledger; the current state of each entity is kept alongside for fast reads.
/// </summary>
/// <remarks>
/// Keys identify entities and are stored unencrypted, so don't use personal data such as email
/// addresses as keys. Writes to the same entity type are serialized, one at a time.
/// </remarks>
public interface IBlockFlowStore
{
    /// <summary>Stores a new entity.</summary>
    /// <typeparam name="TEntity">A registered entity type.</typeparam>
    /// <param name="entity">The entity. Its key must be set.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The ledger entry the insert was recorded as.</returns>
    /// <exception cref="EntityAlreadyExistsException">An entity with this key exists.</exception>
    /// <exception cref="EntityErasedException">An entity with this key was erased; erased keys can't be reused.</exception>
    Task<ChangeReceipt> InsertAsync<TEntity>(TEntity entity, CancellationToken cancellationToken = default)
        where TEntity : class;

    /// <summary>Stores a new version of an existing entity.</summary>
    /// <typeparam name="TEntity">A registered entity type.</typeparam>
    /// <param name="entity">The entity's new state.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The ledger entry the update was recorded as.</returns>
    /// <exception cref="EntityNotFoundException">No entity with this key exists.</exception>
    /// <exception cref="EntityErasedException">The entity was erased.</exception>
    Task<ChangeReceipt> UpdateAsync<TEntity>(TEntity entity, CancellationToken cancellationToken = default)
        where TEntity : class;

    /// <summary>
    /// Deletes an entity. Its history stays in the ledger and stays readable; use
    /// <see cref="EraseAsync{TEntity}"/> to make it unreadable.
    /// </summary>
    /// <typeparam name="TEntity">A registered entity type.</typeparam>
    /// <param name="key">The entity's key.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The ledger entry the deletion was recorded as.</returns>
    /// <exception cref="EntityNotFoundException">No entity with this key exists.</exception>
    /// <exception cref="EntityErasedException">The entity was erased.</exception>
    Task<ChangeReceipt> DeleteAsync<TEntity>(object key, CancellationToken cancellationToken = default)
        where TEntity : class;

    /// <summary>
    /// Erases an entity by destroying its data key: its current state is removed and every stored
    /// version becomes permanently unreadable, while the ledger stays intact and verifiable.
    /// Works for deleted entities too. Copies in database backups stay readable until those
    /// backups expire.
    /// </summary>
    /// <typeparam name="TEntity">A registered entity type.</typeparam>
    /// <param name="key">The entity's key.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The ledger entry the erasure was recorded as.</returns>
    /// <exception cref="EntityNotFoundException">No entity with this key was ever stored.</exception>
    /// <exception cref="EntityErasedException">The entity was already erased.</exception>
    Task<ChangeReceipt> EraseAsync<TEntity>(object key, CancellationToken cancellationToken = default)
        where TEntity : class;

    /// <summary>Reads the current state of an entity.</summary>
    /// <typeparam name="TEntity">A registered entity type.</typeparam>
    /// <param name="key">The entity's key.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The entity, or <see langword="null"/> if it doesn't exist, was deleted or was erased.</returns>
    /// <exception cref="DataIntegrityException">The stored data failed authentication.</exception>
    Task<TEntity?> FindAsync<TEntity>(object key, CancellationToken cancellationToken = default)
        where TEntity : class;

    /// <summary>Reads every recorded change to an entity, oldest first.</summary>
    /// <typeparam name="TEntity">A registered entity type.</typeparam>
    /// <param name="key">The entity's key.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The entity's history; empty if it was never stored.</returns>
    /// <exception cref="DataIntegrityException">The stored data failed authentication.</exception>
    Task<IReadOnlyList<HistoryEntry<TEntity>>> GetHistoryAsync<TEntity>(object key, CancellationToken cancellationToken = default)
        where TEntity : class;
}
