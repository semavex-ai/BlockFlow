using System.Linq.Expressions;

namespace Semavex.BlockFlow;

/// <summary>
/// A query over the current state of one entity type, started with
/// <see cref="IBlockFlowStore.Query{TEntity}"/>. Each method returns a new query and leaves this one
/// unchanged. Nothing runs until a method such as <see cref="ToListAsync"/> is awaited.
/// </summary>
/// <example>
/// <code>
/// var recent = await store.Query&lt;Payment&gt;()
///     .Where(payment => payment.AccountId == accountId &amp;&amp; payment.Amount &gt;= 100)
///     .OrderByDescending(payment => payment.CreatedAt)
///     .Take(50)
///     .ToListAsync();
/// </code>
/// </example>
/// <remarks>
/// <para>
/// Queries can filter and sort by the key, the [Version] property and unencrypted properties that are
/// strings, characters, GUIDs, booleans, numbers, enums, dates or times (including their nullable
/// forms). [Encrypted] properties can't be queried: the database only holds their ciphertext. Mark
/// properties you filter on often with [Indexed].
/// </para>
/// <para>
/// Filters support <c>==</c>, <c>!=</c>, <c>&amp;&amp;</c>, <c>||</c>, <c>!</c>, null checks,
/// <c>values.Contains(entity.Property)</c> and, except on text, GUIDs and enums stored as names,
/// <c>&lt;</c>, <c>&lt;=</c>, <c>&gt;</c> and <c>&gt;=</c>. Each comparison is between a property
/// and a value: a constant or a variable. Comparisons with null behave as in C#. Anything else throws
/// <see cref="NotSupportedException"/> when the filter is added.
/// Dates and times are compared as instants, to the microsecond; <see cref="DateTime"/> values
/// without a time zone are read as UTC.
/// </para>
/// <para>
/// Results are decrypted like <see cref="IBlockFlowStore.FindAsync{TEntity}"/>, which unwraps one
/// data key per entity with [Encrypted] properties, so page large results with <see cref="Skip"/>
/// and <see cref="Take"/>. Like reads, queries trust the unencrypted properties stored in the
/// database; <see cref="IBlockFlowAuditor.VerifyAsync"/> detects if they were changed.
/// </para>
/// </remarks>
/// <typeparam name="TEntity">A registered entity type.</typeparam>
public interface IBlockFlowQuery<TEntity>
    where TEntity : class
{
    /// <summary>Keeps only the entities that match <paramref name="predicate"/>, in addition to earlier filters.</summary>
    /// <param name="predicate">The condition, such as <c>payment => payment.Status == PaymentStatus.Settled</c>.</param>
    /// <returns>The filtered query.</returns>
    /// <exception cref="NotSupportedException">The condition can't be translated into a query.</exception>
    /// <exception cref="InvalidOperationException"><see cref="Skip"/> or <see cref="Take"/> was already called.</exception>
    IBlockFlowQuery<TEntity> Where(Expression<Func<TEntity, bool>> predicate);

    /// <summary>Sorts by a property, ascending, replacing any earlier sort order.</summary>
    /// <remarks>
    /// Text sorts by the database's collation. Null values come last when ascending and first when
    /// descending. Entities that compare equal are sorted by key, so pages are stable.
    /// </remarks>
    /// <typeparam name="TValue">The property's type.</typeparam>
    /// <param name="property">The property, such as <c>payment => payment.CreatedAt</c>.</param>
    /// <returns>The sorted query.</returns>
    IBlockFlowQuery<TEntity> OrderBy<TValue>(Expression<Func<TEntity, TValue>> property);

    /// <summary>Sorts by a property, descending, replacing any earlier sort order.</summary>
    /// <typeparam name="TValue">The property's type.</typeparam>
    /// <param name="property">The property, such as <c>payment => payment.CreatedAt</c>.</param>
    /// <returns>The sorted query.</returns>
    IBlockFlowQuery<TEntity> OrderByDescending<TValue>(Expression<Func<TEntity, TValue>> property);

    /// <summary>Sorts entities that are equal so far by another property, ascending.</summary>
    /// <typeparam name="TValue">The property's type.</typeparam>
    /// <param name="property">The property.</param>
    /// <returns>The sorted query.</returns>
    IBlockFlowQuery<TEntity> ThenBy<TValue>(Expression<Func<TEntity, TValue>> property);

    /// <summary>Sorts entities that are equal so far by another property, descending.</summary>
    /// <typeparam name="TValue">The property's type.</typeparam>
    /// <param name="property">The property.</param>
    /// <returns>The sorted query.</returns>
    IBlockFlowQuery<TEntity> ThenByDescending<TValue>(Expression<Func<TEntity, TValue>> property);

    /// <summary>Skips the first <paramref name="count"/> results.</summary>
    /// <param name="count">How many to skip.</param>
    /// <returns>The query.</returns>
    IBlockFlowQuery<TEntity> Skip(int count);

    /// <summary>Returns at most <paramref name="count"/> results.</summary>
    /// <param name="count">The most results to return.</param>
    /// <returns>The query.</returns>
    IBlockFlowQuery<TEntity> Take(int count);

    /// <summary>Runs the query.</summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The matching entities, decrypted.</returns>
    /// <exception cref="DataIntegrityException">The stored data of a result failed authentication.</exception>
    Task<IReadOnlyList<TEntity>> ToListAsync(CancellationToken cancellationToken = default);

    /// <summary>Runs the query and returns its first result.</summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The first matching entity, or <see langword="null"/> if there's none.</returns>
    /// <exception cref="DataIntegrityException">The stored data of the result failed authentication.</exception>
    Task<TEntity?> FirstOrDefaultAsync(CancellationToken cancellationToken = default);

    /// <summary>Counts the matching entities, without reading them.</summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>How many entities match, within <see cref="Skip"/> and <see cref="Take"/>.</returns>
    Task<long> CountAsync(CancellationToken cancellationToken = default);

    /// <summary>Checks whether any entity matches, without reading it.</summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Whether at least one entity matches.</returns>
    Task<bool> AnyAsync(CancellationToken cancellationToken = default);
}
