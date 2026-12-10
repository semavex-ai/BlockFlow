using System.Globalization;
using System.Text;
using Npgsql;
using NpgsqlTypes;
using Semavex.BlockFlow.Model;
using Semavex.BlockFlow.Storage;
using static Semavex.BlockFlow.PostgreSql.PostgreSqlSchemaScript;

namespace Semavex.BlockFlow.PostgreSql;

/// <summary>
/// Renders the query model as SQL over an entity's current-state table. Every value is bound as a
/// typed parameter; only identifiers and the numbers in OFFSET and LIMIT appear in the SQL itself.
/// </summary>
internal static class PostgreSqlQuerySql
{
    private const string Alias = "c";

    public static NpgsqlCommand Select(NpgsqlCommand command, string schema, EntityModel entity, QuerySpec query)
    {
        var builder = new Builder(schema, command);
        var keys = Table(schema, entity.KeysTableName);

        command.CommandText = new StringBuilder()
            .Append($"SELECT {Alias}.entity_key, {Alias}.version, {Alias}.attributes::text, {Alias}.secrets, ")
            .Append($"{Alias}.ledger_seq, {Alias}.updated_at, k.key_id, k.wrapped_key, k.created_at, k.erased_at ")
            .Append($"FROM {Table(schema, entity.TableName)} {Alias} ")
            // The data key is only needed to decrypt [Encrypted] properties.
            .Append($"LEFT JOIN {keys} k ON {Alias}.secrets IS NOT NULL AND k.entity_key = {Alias}.entity_key")
            .Append(builder.Where(query))
            .Append(builder.OrderBy(query))
            .Append(Page(query))
            .ToString();

        return command;
    }

    public static NpgsqlCommand Count(NpgsqlCommand command, string schema, EntityModel entity, QuerySpec query)
    {
        var builder = new Builder(schema, command);
        var matches = $"FROM {Table(schema, entity.TableName)} {Alias}{builder.Where(query)}";

        command.CommandText = query.IsPaged
            ? $"SELECT count(*) FROM (SELECT 1 {matches}{Page(query)}) page"
            : $"SELECT count(*) {matches}";

        return command;
    }

    /// <summary>Reads a row of <see cref="Select"/>.</summary>
    public static QueryRow ReadRow(NpgsqlDataReader reader)
    {
        var key = reader.GetValue(0);

        var current = new CurrentRecord(
            key,
            reader.GetInt32(1),
            reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetFieldValue<byte[]>(3),
            reader.GetInt64(4),
            reader.GetFieldValue<DateTimeOffset>(5));

        var dataKey = reader.IsDBNull(8)
            ? null
            : new DataKeyRecord(
                key,
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetFieldValue<byte[]>(7),
                reader.GetFieldValue<DateTimeOffset>(8),
                reader.IsDBNull(9) ? null : reader.GetFieldValue<DateTimeOffset>(9));

        return new QueryRow(current, dataKey);
    }

    private static string Page(QuerySpec query) =>
        (query.Skip > 0 ? $" OFFSET {query.Skip.ToString(CultureInfo.InvariantCulture)}" : "") +
        (query.Take is { } take ? $" LIMIT {take.ToString(CultureInfo.InvariantCulture)}" : "");

    private sealed class Builder(string schema, NpgsqlCommand command)
    {
        public string Where(QuerySpec query) => query.Filter is null ? "" : " WHERE " + Filter(query.Filter);

        public string OrderBy(QuerySpec query)
        {
            var terms = query.Orders
                .Select(order => Field(order.Field) + (order.Descending ? " DESC" : ""))
                .ToList();

            // Ties are broken by key, so the order, and every page, is stable.
            if (!query.Orders.Any(order => order.Field is KeyField))
            {
                terms.Add($"{Alias}.entity_key");
            }

            return " ORDER BY " + string.Join(", ", terms);
        }

        private string Filter(QueryFilter filter) => filter switch
        {
            AndFilter and => $"({Filter(and.Left)} AND {Filter(and.Right)})",
            OrFilter or => $"({Filter(or.Left)} OR {Filter(or.Right)})",

            // IS NOT TRUE also matches unknown, for comparisons with null: !(x > 5) is true in C# when x is null.
            NotFilter not => $"(({Filter(not.Operand)}) IS NOT TRUE)",
            ConstantFilter constant => constant.Value ? "TRUE" : "FALSE",
            NullFilter isNull => $"{StoredValue(isNull.Field)} IS {(isNull.IsNull ? "" : "NOT ")}NULL",
            ComparisonFilter comparison => Comparison(comparison),
            InFilter values => values.OrNull
                ? $"({Field(values.Field)} = ANY({Parameter(values.Field, values.Values, isArray: true)}) OR {StoredValue(values.Field)} IS NULL)"
                : $"{Field(values.Field)} = ANY({Parameter(values.Field, values.Values, isArray: true)})",
            _ => throw new ArgumentOutOfRangeException(nameof(filter), $"Unknown filter {filter.GetType().Name}."),
        };

        private string Comparison(ComparisonFilter comparison)
        {
            var field = Field(comparison.Field);
            var value = Parameter(comparison.Field, comparison.Value, isArray: false);

            return comparison.Operator switch
            {
                ComparisonOperator.Equal => $"{field} = {value}",

                // In C#, null != value is true.
                ComparisonOperator.NotEqual => $"{field} IS DISTINCT FROM {value}",
                ComparisonOperator.LessThan => $"{field} < {value}",
                ComparisonOperator.LessThanOrEqual => $"{field} <= {value}",
                ComparisonOperator.GreaterThan => $"{field} > {value}",
                ComparisonOperator.GreaterThanOrEqual => $"{field} >= {value}",
                _ => throw new ArgumentOutOfRangeException(nameof(comparison)),
            };
        }

        private string Field(QueryField field) => field switch
        {
            KeyField => $"{Alias}.entity_key",
            VersionField => $"{Alias}.version",
            AttributeField attribute => AttributeExpression(schema, attribute.Property, $"{Alias}.attributes"),
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };

        private string StoredValue(QueryField field) =>
            field is AttributeField attribute ? AttributeText(attribute.Property, $"{Alias}.attributes") : Field(field);

        private string Parameter(QueryField field, object value, bool isArray)
        {
            var parameter = new NpgsqlParameter { Value = value };

            // Timestamps are bound explicitly: a UTC DateTime would also be inferred, but not reliably in arrays.
            if (field is AttributeField { Property.QueryKind: QueryKind.Timestamp })
            {
                parameter.NpgsqlDbType = isArray ? NpgsqlDbType.Array | NpgsqlDbType.TimestampTz : NpgsqlDbType.TimestampTz;
            }

            command.Parameters.Add(parameter);
            return "$" + command.Parameters.Count.ToString(CultureInfo.InvariantCulture);
        }
    }
}
