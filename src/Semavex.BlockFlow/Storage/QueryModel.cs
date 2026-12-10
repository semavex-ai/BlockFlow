using Semavex.BlockFlow.Model;

namespace Semavex.BlockFlow.Storage;

// The provider-independent form of a query. The core translates expressions into it; a provider
// turns it into its own query language. Values are already converted to one .NET type per field,
// listed on QueryField, so providers only bind them as parameters.

/// <summary>Something a query compares or sorts by.</summary>
/// <remarks>
/// Comparison values have these types: the key's type for <see cref="KeyField"/>; <see cref="int"/>
/// for <see cref="VersionField"/>; and for <see cref="AttributeField"/>, by the property's
/// <see cref="QueryKind"/>: <see cref="string"/> for Text and OrdinalText, <see cref="decimal"/> for
/// Numeric, <see cref="double"/> for Double, <see cref="bool"/> for Boolean, and a UTC
/// <see cref="DateTime"/> for Timestamp.
/// </remarks>
internal abstract record QueryField;

/// <summary>The entity's key.</summary>
internal sealed record KeyField : QueryField
{
    public static KeyField Instance { get; } = new();
}

/// <summary>The entity's current version, exposed through its [Version] property.</summary>
internal sealed record VersionField : QueryField
{
    public static VersionField Instance { get; } = new();
}

/// <summary>An unencrypted, stored property.</summary>
internal sealed record AttributeField(PropertyModel Property) : QueryField;

internal enum ComparisonOperator
{
    Equal,

    /// <summary>Also true when the stored value is null, as in C#.</summary>
    NotEqual,
    LessThan,
    LessThanOrEqual,
    GreaterThan,
    GreaterThanOrEqual,
}

/// <summary>A condition. Comparisons with a null stored value are false, as in C#.</summary>
internal abstract record QueryFilter;

internal sealed record AndFilter(QueryFilter Left, QueryFilter Right) : QueryFilter;

internal sealed record OrFilter(QueryFilter Left, QueryFilter Right) : QueryFilter;

/// <summary>True when the operand is false or, for a comparison with a null value, unknown.</summary>
internal sealed record NotFilter(QueryFilter Operand) : QueryFilter;

internal sealed record ConstantFilter(bool Value) : QueryFilter
{
    public static ConstantFilter True { get; } = new(true);

    public static ConstantFilter False { get; } = new(false);
}

/// <summary>Compares a field with a non-null value.</summary>
internal sealed record ComparisonFilter(QueryField Field, ComparisonOperator Operator, object Value) : QueryFilter;

/// <summary>Whether a field's stored value is null (or missing).</summary>
internal sealed record NullFilter(QueryField Field, bool IsNull) : QueryFilter;

/// <summary>Whether a field equals one of <paramref name="Values"/>, a non-empty array of non-null values; or is null, if <paramref name="OrNull"/>.</summary>
internal sealed record InFilter(QueryField Field, Array Values, bool OrNull) : QueryFilter;

internal sealed record QueryOrder(QueryField Field, bool Descending);

/// <summary>A whole query: filter, sort order and page. Providers break ties in the order by key.</summary>
internal sealed record QuerySpec(QueryFilter? Filter, IReadOnlyList<QueryOrder> Orders, int Skip, int? Take)
{
    public static QuerySpec Empty { get; } = new(null, [], 0, null);

    public bool IsPaged => Skip > 0 || Take is not null;
}

/// <summary>A current state matched by a query, with its data key when it has encrypted properties.</summary>
internal sealed record QueryRow(CurrentRecord Current, DataKeyRecord? DataKey);

internal static class QueryFilters
{
    public static QueryFilter And(QueryFilter left, QueryFilter right) => (left, right) switch
    {
        (ConstantFilter { Value: false }, _) or (_, ConstantFilter { Value: false }) => ConstantFilter.False,
        (ConstantFilter { Value: true }, _) => right,
        (_, ConstantFilter { Value: true }) => left,
        _ => new AndFilter(left, right),
    };

    public static QueryFilter Or(QueryFilter left, QueryFilter right) => (left, right) switch
    {
        (ConstantFilter { Value: true }, _) or (_, ConstantFilter { Value: true }) => ConstantFilter.True,
        (ConstantFilter { Value: false }, _) => right,
        (_, ConstantFilter { Value: false }) => left,
        _ => new OrFilter(left, right),
    };

    public static QueryFilter Not(QueryFilter operand) =>
        operand is ConstantFilter constant ? (constant.Value ? ConstantFilter.False : ConstantFilter.True) : new NotFilter(operand);
}
