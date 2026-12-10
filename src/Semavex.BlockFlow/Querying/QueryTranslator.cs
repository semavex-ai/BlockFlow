using System.Collections;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using Semavex.BlockFlow.Model;
using Semavex.BlockFlow.Serialization;
using Semavex.BlockFlow.Storage;

namespace Semavex.BlockFlow.Querying;

/// <summary>
/// Turns query expressions into the provider-independent query model. Anything it can't translate
/// with the same meaning it would have in C# is rejected with <see cref="NotSupportedException"/>.
/// </summary>
internal sealed class QueryTranslator(EntityModel entity, EntitySerializer serializer)
{
    // Implicit numeric conversions in C#: comparing through one of these doesn't change which values match.
    private static readonly Dictionary<Type, Type[]> WideningConversions = new()
    {
        [typeof(sbyte)] = [typeof(short), typeof(int), typeof(long), typeof(float), typeof(double), typeof(decimal)],
        [typeof(byte)] = [typeof(short), typeof(ushort), typeof(int), typeof(uint), typeof(long), typeof(ulong), typeof(float), typeof(double), typeof(decimal)],
        [typeof(short)] = [typeof(int), typeof(long), typeof(float), typeof(double), typeof(decimal)],
        [typeof(ushort)] = [typeof(int), typeof(uint), typeof(long), typeof(ulong), typeof(float), typeof(double), typeof(decimal)],
        [typeof(int)] = [typeof(long), typeof(float), typeof(double), typeof(decimal)],
        [typeof(uint)] = [typeof(long), typeof(ulong), typeof(float), typeof(double), typeof(decimal)],
        [typeof(long)] = [typeof(float), typeof(double), typeof(decimal)],
        [typeof(ulong)] = [typeof(float), typeof(double), typeof(decimal)],
        [typeof(char)] = [typeof(ushort), typeof(int), typeof(uint), typeof(long), typeof(ulong), typeof(float), typeof(double), typeof(decimal)],
        [typeof(float)] = [typeof(double)],
    };

    public QueryFilter TranslateFilter(LambdaExpression predicate) => Filter(predicate.Body, predicate.Parameters[0]);

    public QueryField TranslateField(LambdaExpression selector) =>
        TryField(selector.Body, selector.Parameters[0], out var field)
            ? field
            : throw new NotSupportedException(
                $"BlockFlow can't sort by '{selector.Body}'. Sort by a property of the entity, such as p => p.CreatedAt.");

    private QueryFilter Filter(Expression node, ParameterExpression parameter)
    {
        if (!References(node, parameter))
        {
            return (bool)Evaluate(node)! ? ConstantFilter.True : ConstantFilter.False;
        }

        switch (node)
        {
            case BinaryExpression { NodeType: ExpressionType.AndAlso or ExpressionType.And } binary when binary.Type == typeof(bool):
                return QueryFilters.And(Filter(binary.Left, parameter), Filter(binary.Right, parameter));

            case BinaryExpression { NodeType: ExpressionType.OrElse or ExpressionType.Or } binary when binary.Type == typeof(bool):
                return QueryFilters.Or(Filter(binary.Left, parameter), Filter(binary.Right, parameter));

            case UnaryExpression { NodeType: ExpressionType.Not } unary when unary.Type == typeof(bool):
                return QueryFilters.Not(Filter(unary.Operand, parameter));

            case BinaryExpression binary when ToOperator(binary.NodeType) is { } comparison:
                return Compare(binary, comparison, binary.Left, binary.Right, parameter);

            // p.HasValue on a nullable property.
            case MemberExpression { Member.Name: "HasValue", Expression: { } nullable }
                when Nullable.GetUnderlyingType(nullable.Type) is not null && TryField(nullable, parameter, out var field):
                return new NullFilter(field, IsNull: false);

            // A boolean property on its own: p.IsActive.
            case MemberExpression member when member.Type == typeof(bool) && TryField(member, parameter, out var field):
                return Comparison(field, ComparisonOperator.Equal, true);

            case MethodCallExpression call:
                return Call(call, parameter);

            default:
                throw Unsupported(node);
        }
    }

    private QueryFilter Call(MethodCallExpression call, ParameterExpression parameter)
    {
        var method = call.Method;

        if (method.Name == nameof(Equals) && call.Object is { } instance && call.Arguments.Count == 1)
        {
            return Compare(call, ComparisonOperator.Equal, instance, call.Arguments[0], parameter);
        }

        if (method.Name == nameof(Equals) && call.Object is null && call.Arguments.Count == 2 && method.DeclaringType == typeof(object))
        {
            return Compare(call, ComparisonOperator.Equal, call.Arguments[0], call.Arguments[1], parameter);
        }

        if (method.Name == nameof(Enumerable.Contains))
        {
            Expression? source = null;
            Expression? item = null;

            if (call.Object is null &&
                (method.DeclaringType == typeof(Enumerable) || method.DeclaringType == typeof(MemoryExtensions)) &&
                call.Arguments.Count is 2 or 3)
            {
                // From C# 14, array.Contains(x) binds to MemoryExtensions.Contains on an implicit span.
                source = UnwrapSpan(call.Arguments[0]);
                item = call.Arguments[1];

                if (call.Arguments.Count == 3 && Evaluate(call.Arguments[2]) is not null)
                {
                    throw Unsupported(call, "Contains with a custom comparer can't be translated.");
                }
            }
            else if (call.Object is not null && call.Object.Type != typeof(string) && call.Arguments.Count == 1)
            {
                source = call.Object;
                item = call.Arguments[0];
            }

            if (source is not null && item is not null && !References(source, parameter) && TryField(item, parameter, out var field))
            {
                return In(field, Evaluate(source) as IEnumerable
                    ?? throw Unsupported(call, "The collection is null."));
            }
        }

        throw Unsupported(
            call,
            call.Object?.Type == typeof(string)
                ? "Text can only be compared for equality; searching within text isn't supported."
                : "Supported methods are Equals and values.Contains(entity.Property).");
    }

    private QueryFilter Compare(
        Expression node,
        ComparisonOperator comparison,
        Expression left,
        Expression right,
        ParameterExpression parameter)
    {
        if (TryField(left, parameter, out var field) && !References(right, parameter))
        {
            return Comparison(field, comparison, Evaluate(right));
        }

        if (TryField(right, parameter, out field) && !References(left, parameter))
        {
            return Comparison(field, Flip(comparison), Evaluate(left));
        }

        throw Unsupported(node, "Each comparison must be between a property of the entity and a value.");
    }

    private QueryFilter Comparison(QueryField field, ComparisonOperator comparison, object? value)
    {
        // As in C#: x == null is a null check, and an ordering comparison with null is false.
        if (value is null)
        {
            return comparison switch
            {
                ComparisonOperator.Equal => new NullFilter(field, IsNull: true),
                ComparisonOperator.NotEqual => new NullFilter(field, IsNull: false),
                _ => ConstantFilter.False,
            };
        }

        if (comparison is not (ComparisonOperator.Equal or ComparisonOperator.NotEqual) && !IsOrdered(field))
        {
            throw new NotSupportedException(
                $"{Describe(field)} can only be compared for equality: its stored form doesn't sort the way its values do.");
        }

        return new ComparisonFilter(field, comparison, Encode(field, value));
    }

    private QueryFilter In(QueryField field, IEnumerable values)
    {
        var encoded = new List<object>();
        var orNull = false;

        foreach (var value in values)
        {
            if (value is null)
            {
                orNull = true;
            }
            else
            {
                encoded.Add(Encode(field, value));
            }
        }

        if (encoded.Count == 0)
        {
            return orNull ? new NullFilter(field, IsNull: true) : ConstantFilter.False;
        }

        var array = Array.CreateInstance(ValueType(field), encoded.Count);
        for (var index = 0; index < encoded.Count; index++)
        {
            array.SetValue(encoded[index], index);
        }

        return new InFilter(field, array, orNull);
    }

    /// <summary>
    /// Finds the entity property an expression reads, looking through conversions that don't change
    /// which values match. Throws if it's a property that can't be queried.
    /// </summary>
    private bool TryField(Expression node, ParameterExpression parameter, out QueryField field)
    {
        field = null!;
        node = StripConversions(node);

        // p.Amount.Value on a nullable property.
        if (node is MemberExpression { Member.Name: "Value", Expression: { } nullable } &&
            Nullable.GetUnderlyingType(nullable.Type) is not null)
        {
            node = StripConversions(nullable);
        }

        if (node is not MemberExpression { Member: PropertyInfo property, Expression: { } target } ||
            StripConversions(target) != parameter)
        {
            return false;
        }

        field = Resolve(property);
        return true;
    }

    private QueryField Resolve(PropertyInfo property)
    {
        var name = property.Name;

        if (name == entity.Key.Name)
        {
            return KeyField.Instance;
        }

        if (name == entity.VersionProperty?.Name)
        {
            return VersionField.Instance;
        }

        var stored = entity.Properties.FirstOrDefault(candidate => candidate.Name == name)
            ?? throw new NotSupportedException(
                $"{entity.ClrType.Name}.{name} isn't stored by BlockFlow, so it can't be used in a query.");

        if (stored.IsEncrypted)
        {
            throw new NotSupportedException(
                $"{entity.ClrType.Name}.{name} is [Encrypted], so it can't be used in a query: the database only holds its ciphertext.");
        }

        if (stored.QueryKind == QueryKind.None)
        {
            throw new NotSupportedException(
                $"{entity.ClrType.Name}.{name} is a {stored.ClrType.Name}, which can't be used in a query. " +
                "Queries can use strings, GUIDs, numbers, booleans, enums, dates and times.");
        }

        return new AttributeField(stored);
    }

    private bool IsOrdered(QueryField field) => field switch
    {
        KeyField => entity.KeyKind == KeyKind.Int64,
        VersionField => true,
        AttributeField attribute => attribute.Property.QueryKind.IsOrdered(),
        _ => false,
    };

    private Type ValueType(QueryField field) => field switch
    {
        KeyField => entity.Key.ClrType,
        VersionField => typeof(int),
        AttributeField attribute => attribute.Property.QueryKind switch
        {
            QueryKind.Numeric => typeof(decimal),
            QueryKind.Double => typeof(double),
            QueryKind.Boolean => typeof(bool),
            QueryKind.Timestamp => typeof(DateTime),
            _ => typeof(string),
        },
        _ => throw new ArgumentOutOfRangeException(nameof(field)),
    };

    /// <summary>Converts a value to the type the query model uses for the field.</summary>
    private object Encode(QueryField field, object value)
    {
        switch (field)
        {
            case KeyField:
                return entity.KeyKind switch
                {
                    KeyKind.Guid => (Guid)value,
                    KeyKind.Int64 => WholeNumber(field, value, long.MinValue, long.MaxValue),
                    _ => (string)value,
                };

            case VersionField:
                return (int)WholeNumber(field, value, int.MinValue, int.MaxValue);

            case AttributeField { Property: var property }:
                var type = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
                return property.QueryKind switch
                {
                    QueryKind.Numeric => ToDecimal(field, value),
                    QueryKind.Double => value is float single
                        ? double.Parse(single.ToString("R", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)
                        : Convert.ToDouble(value, CultureInfo.InvariantCulture),
                    QueryKind.Boolean => (bool)value,
                    QueryKind.Timestamp => ToMicroseconds(value switch
                    {
                        DateTimeOffset offset => offset.UtcDateTime,
                        DateTime { Kind: DateTimeKind.Local } local => local.ToUniversalTime(),
                        DateTime time => DateTime.SpecifyKind(time, DateTimeKind.Utc),
                        _ => throw new NotSupportedException($"{Describe(field)} can't be compared with a {value.GetType().Name}."),
                    }),
                    _ when type == typeof(string) => (string)value,
                    _ => serializer.EncodeText(property, ToPropertyType(type, value)),
                };

            default:
                throw new ArgumentOutOfRangeException(nameof(field));
        }
    }

    // Databases keep microseconds, not .NET's 100-nanosecond ticks. Stored times are cut the same way.
    private static DateTime ToMicroseconds(DateTime time) =>
        new(time.Ticks - (time.Ticks % 10), time.Kind);

    // A comparison may reach here as the underlying number: C# compares enums and chars as integers.
    private static object ToPropertyType(Type type, object value) =>
        value.GetType() == type ? value
        : type.IsEnum ? Enum.ToObject(type, value)
        : type == typeof(char) ? Convert.ToChar(value, CultureInfo.InvariantCulture)
        : value;

    private decimal ToDecimal(QueryField field, object value)
    {
        try
        {
            return Convert.ToDecimal(value, CultureInfo.InvariantCulture);
        }
        catch (OverflowException exception)
        {
            throw new NotSupportedException($"{Describe(field)} can't be compared with {value}: it's out of range.", exception);
        }
    }

    private long WholeNumber(QueryField field, object value, long minimum, long maximum)
    {
        var number = ToDecimal(field, value);
        return decimal.Truncate(number) == number && number >= minimum && number <= maximum
            ? (long)number
            : throw new NotSupportedException($"{Describe(field)} can only be compared with whole numbers in its range, not {value}.");
    }

    private static Expression StripConversions(Expression node)
    {
        while (node is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } conversion &&
               IsLossless(conversion.Operand.Type, conversion.Type))
        {
            node = conversion.Operand;
        }

        return node;
    }

    private static bool IsLossless(Type from, Type to)
    {
        if (to == typeof(object))
        {
            return true;
        }

        var fromValue = Nullable.GetUnderlyingType(from) ?? from;
        var toValue = Nullable.GetUnderlyingType(to) ?? to;

        return fromValue == toValue ||
               (fromValue.IsEnum && Enum.GetUnderlyingType(fromValue) == toValue) ||
               (WideningConversions.TryGetValue(fromValue, out var targets) && targets.Contains(toValue));
    }

    private static Expression UnwrapSpan(Expression node) => node switch
    {
        MethodCallExpression { Method.Name: "op_Implicit", Arguments: [var operand] } call when IsSpan(call.Type) => operand,
        UnaryExpression { NodeType: ExpressionType.Convert, Method.Name: "op_Implicit" } conversion when IsSpan(conversion.Type) => conversion.Operand,
        _ => node,
    };

    private static bool IsSpan(Type type) =>
        type.IsGenericType &&
        (type.GetGenericTypeDefinition() == typeof(ReadOnlySpan<>) || type.GetGenericTypeDefinition() == typeof(Span<>));

    private static ComparisonOperator? ToOperator(ExpressionType nodeType) => nodeType switch
    {
        ExpressionType.Equal => ComparisonOperator.Equal,
        ExpressionType.NotEqual => ComparisonOperator.NotEqual,
        ExpressionType.LessThan => ComparisonOperator.LessThan,
        ExpressionType.LessThanOrEqual => ComparisonOperator.LessThanOrEqual,
        ExpressionType.GreaterThan => ComparisonOperator.GreaterThan,
        ExpressionType.GreaterThanOrEqual => ComparisonOperator.GreaterThanOrEqual,
        _ => null,
    };

    private static ComparisonOperator Flip(ComparisonOperator comparison) => comparison switch
    {
        ComparisonOperator.LessThan => ComparisonOperator.GreaterThan,
        ComparisonOperator.LessThanOrEqual => ComparisonOperator.GreaterThanOrEqual,
        ComparisonOperator.GreaterThan => ComparisonOperator.LessThan,
        ComparisonOperator.GreaterThanOrEqual => ComparisonOperator.LessThanOrEqual,
        _ => comparison,
    };

    private string Describe(QueryField field) => field switch
    {
        KeyField => $"{entity.ClrType.Name}.{entity.Key.Name}",
        VersionField => $"{entity.ClrType.Name}.{entity.VersionProperty?.Name}",
        AttributeField attribute => $"{entity.ClrType.Name}.{attribute.Property.Name}",
        _ => field.ToString(),
    };

    private static NotSupportedException Unsupported(Expression node, string? reason = null) =>
        new($"BlockFlow can't translate '{node}' into a query.{(reason is null ? "" : " " + reason)}");

    private static bool References(Expression node, ParameterExpression parameter)
    {
        var finder = new ParameterFinder(parameter);
        finder.Visit(node);
        return finder.Found;
    }

    /// <summary>Evaluates a part of the expression that doesn't depend on the entity, such as a captured variable.</summary>
    private static object? Evaluate(Expression node)
    {
        switch (node)
        {
            case ConstantExpression constant:
                return constant.Value;

            case MemberExpression { Member: FieldInfo fieldInfo, Expression: var target }
                when target is null or ConstantExpression or MemberExpression:
                return fieldInfo.GetValue(target is null ? null : Evaluate(target));

            case MemberExpression { Member: PropertyInfo propertyInfo, Expression: var target }
                when target is null or ConstantExpression or MemberExpression:
                return propertyInfo.GetValue(target is null ? null : Evaluate(target));

            default:
                return Expression.Lambda<Func<object?>>(Expression.Convert(node, typeof(object)))
                    .Compile(preferInterpretation: true)();
        }
    }

    private sealed class ParameterFinder(ParameterExpression parameter) : ExpressionVisitor
    {
        public bool Found { get; private set; }

        [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(node))]
        public override Expression? Visit(Expression? node) => Found ? node : base.Visit(node);

        protected override Expression VisitParameter(ParameterExpression node)
        {
            Found |= node == parameter;
            return node;
        }
    }
}
