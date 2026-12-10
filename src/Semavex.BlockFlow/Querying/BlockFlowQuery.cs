using System.Linq.Expressions;
using Semavex.BlockFlow.Model;
using Semavex.BlockFlow.Storage;

namespace Semavex.BlockFlow.Querying;

/// <summary>An immutable query: each method returns a new one.</summary>
internal sealed class BlockFlowQuery<TEntity>(
    BlockFlowStore store,
    EntityModel entity,
    QueryTranslator translator,
    QuerySpec spec) : IBlockFlowQuery<TEntity>
    where TEntity : class
{
    public IBlockFlowQuery<TEntity> Where(Expression<Func<TEntity, bool>> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        EnsureNotPaged(nameof(Where));

        var filter = translator.TranslateFilter(predicate);
        return With(spec with { Filter = spec.Filter is null ? filter : QueryFilters.And(spec.Filter, filter) });
    }

    public IBlockFlowQuery<TEntity> OrderBy<TValue>(Expression<Func<TEntity, TValue>> property) =>
        Order(property, descending: false, replace: true);

    public IBlockFlowQuery<TEntity> OrderByDescending<TValue>(Expression<Func<TEntity, TValue>> property) =>
        Order(property, descending: true, replace: true);

    public IBlockFlowQuery<TEntity> ThenBy<TValue>(Expression<Func<TEntity, TValue>> property) =>
        Order(property, descending: false, replace: false);

    public IBlockFlowQuery<TEntity> ThenByDescending<TValue>(Expression<Func<TEntity, TValue>> property) =>
        Order(property, descending: true, replace: false);

    public IBlockFlowQuery<TEntity> Skip(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);

        // Like LINQ: skipping after Take shortens the page.
        return With(spec with
        {
            Skip = checked(spec.Skip + count),
            Take = spec.Take is { } take ? Math.Max(0, take - count) : null,
        });
    }

    public IBlockFlowQuery<TEntity> Take(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        return With(spec with { Take = spec.Take is { } take ? Math.Min(take, count) : count });
    }

    public Task<IReadOnlyList<TEntity>> ToListAsync(CancellationToken cancellationToken = default) =>
        store.ExecuteQueryAsync<TEntity>(entity, spec, cancellationToken);

    public async Task<TEntity?> FirstOrDefaultAsync(CancellationToken cancellationToken = default)
    {
        var results = await store.ExecuteQueryAsync<TEntity>(entity, Limit(1), cancellationToken).ConfigureAwait(false);
        return results.Count > 0 ? results[0] : null;
    }

    public Task<long> CountAsync(CancellationToken cancellationToken = default) =>
        store.CountAsync(entity, spec, cancellationToken);

    public async Task<bool> AnyAsync(CancellationToken cancellationToken = default) =>
        await store.CountAsync(entity, Limit(1), cancellationToken).ConfigureAwait(false) > 0;

    private BlockFlowQuery<TEntity> Order(LambdaExpression property, bool descending, bool replace)
    {
        ArgumentNullException.ThrowIfNull(property);
        EnsureNotPaged(replace ? (descending ? nameof(OrderByDescending) : nameof(OrderBy)) : (descending ? nameof(ThenByDescending) : nameof(ThenBy)));

        var order = new QueryOrder(translator.TranslateField(property), descending);
        return With(spec with { Orders = replace ? [order] : [.. spec.Orders, order] });
    }

    private QuerySpec Limit(int count) => spec with { Take = spec.Take is { } take ? Math.Min(take, count) : count };

    private void EnsureNotPaged(string method)
    {
        if (spec.IsPaged)
        {
            throw new InvalidOperationException(
                $"Call {method} before Skip and Take: BlockFlow filters and sorts first, then pages.");
        }
    }

    private BlockFlowQuery<TEntity> With(QuerySpec newSpec) => new(store, entity, translator, newSpec);
}
