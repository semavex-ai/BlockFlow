using System.Data.Common;

namespace Semavex.BlockFlow;

/// <summary>
/// Stores entities with encrypted, tamper-evident history. Every change is appended to the
/// entity table's ledger; the current state of each entity is kept alongside for fast reads.
/// </summary>
/// <remarks>
/// <para>
/// Keys identify entities and are stored unencrypted, so don't use personal data such as email
/// addresses as keys. Writes to the same entity type are serialized, one at a time.
/// </para>
/// <para>
/// If the entity type has a [Version] property, BlockFlow sets it to the entity's version on every
/// read and write, and <see cref="UpdateAsync{TEntity}"/> checks it to prevent lost updates.
/// </para>
/// </remarks>
public interface IBlockFlowStore
{
    /// <summary>Stores a new entity, and sets its [Version] property, if it has one.</summary>
    /// <typeparam name="TEntity">A registered entity type.</typeparam>
    /// <param name="entity">The entity. Its key must be set.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The ledger entry the insert was recorded as.</returns>
    /// <exception cref="EntityAlreadyExistsException">An entity with this key exists.</exception>
    /// <exception cref="EntityErasedException">An entity with this key was erased; erased keys can't be reused.</exception>
    Task<ChangeReceipt> InsertAsync<TEntity>(TEntity entity, CancellationToken cancellationToken = default)
        where TEntity : class;

    /// <summary>
    /// Stores a new version of an existing entity. If the type has a [Version] property, the update
    /// is only made if the entity is still at that version, and the property is then set to the new one.
    /// </summary>
    /// <typeparam name="TEntity">A registered entity type.</typeparam>
    /// <param name="entity">The entity's new state.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The ledger entry the update was recorded as.</returns>
    /// <exception cref="EntityNotFoundException">No entity with this key exists.</exception>
    /// <exception cref="EntityErasedException">The entity was erased.</exception>
    /// <exception cref="ConcurrencyConflictException">The entity was changed since the version in its [Version] property.</exception>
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
    /// Deletes an entity if it's still at <paramref name="expectedVersion"/>, so a change made since
    /// the caller read it isn't deleted unseen.
    /// </summary>
    /// <typeparam name="TEntity">A registered entity type.</typeparam>
    /// <param name="key">The entity's key.</param>
    /// <param name="expectedVersion">The version the caller read.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The ledger entry the deletion was recorded as.</returns>
    /// <exception cref="EntityNotFoundException">No entity with this key exists.</exception>
    /// <exception cref="EntityErasedException">The entity was erased.</exception>
    /// <exception cref="ConcurrencyConflictException">The entity is at another version.</exception>
    Task<ChangeReceipt> DeleteAsync<TEntity>(object key, int expectedVersion, CancellationToken cancellationToken = default)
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

    /// <summary>
    /// Starts a query over the current state of an entity type: filter, sort and page it, then run
    /// it with a method such as <see cref="IBlockFlowQuery{TEntity}.ToListAsync"/>.
    /// </summary>
    /// <typeparam name="TEntity">A registered entity type.</typeparam>
    /// <returns>A query matching every entity of the type.</returns>
    IBlockFlowQuery<TEntity> Query<TEntity>()
        where TEntity : class;

    /// <summary>
    /// Returns a store that reads and writes inside the application's own transaction, so BlockFlow's
    /// changes commit or roll back together with the application's.
    /// </summary>
    /// <example>
    /// <code>
    /// await using var transaction = await connection.BeginTransactionAsync();
    /// // ... the application's own changes ...
    /// await store.WithTransaction(transaction).InsertAsync(payment);
    /// await transaction.CommitAsync();
    /// </code>
    /// </example>
    /// <remarks>
    /// <para>
    /// BlockFlow never commits or rolls back the transaction. If one of its writes fails, it undoes
    /// just that write, so the transaction stays usable.
    /// </para>
    /// <para>
    /// The transaction must be on a connection to BlockFlow's database, at the default READ COMMITTED
    /// isolation level, and not used by two operations at once. Each write holds its entity type's
    /// write lock until the transaction ends, so keep these transactions short. With Entity Framework
    /// Core, pass <c>context.Database.CurrentTransaction.GetDbTransaction()</c>.
    /// </para>
    /// </remarks>
    /// <param name="transaction">An open transaction from the database provider BlockFlow uses, such as an <c>NpgsqlTransaction</c>.</param>
    /// <returns>A store bound to the transaction.</returns>
    /// <exception cref="ArgumentException">The transaction is from another database provider, or has ended.</exception>
    IBlockFlowStore WithTransaction(DbTransaction transaction);
}
