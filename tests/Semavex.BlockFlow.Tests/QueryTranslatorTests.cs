using System.Linq.Expressions;
using Semavex.BlockFlow.Model;
using Semavex.BlockFlow.Querying;
using Semavex.BlockFlow.Serialization;
using Semavex.BlockFlow.Storage;

namespace Semavex.BlockFlow.Tests;

public sealed class QueryTranslatorTests
{
    private static readonly BlockFlowModel Model = ModelBuilder.Build(
        "blockflow",
        [new EntityRegistration(typeof(Shipment), null), new EntityRegistration(typeof(Customer), null)]);

    private static readonly EntityModel ShipmentModel = Model.GetEntity(typeof(Shipment));

    private static readonly QueryTranslator Translator = new(ShipmentModel, new EntitySerializer(Model));

    private static QueryFilter Filter(Expression<Func<Shipment, bool>> predicate) => Translator.TranslateFilter(predicate);

    private static QueryField Field<TValue>(Expression<Func<Shipment, TValue>> selector) => Translator.TranslateField(selector);

    private static AttributeField Attribute(string name) =>
        new(ShipmentModel.Properties.Single(property => property.Name == name));

    private static NotSupportedException Unsupported(Expression<Func<Shipment, bool>> predicate) =>
        Assert.Throws<NotSupportedException>(() => Filter(predicate));

    [Fact]
    public void Properties_get_the_query_kind_of_their_type()
    {
        var kinds = ShipmentModel.Properties.ToDictionary(property => property.Name, property => property.QueryKind);

        Assert.Equal(QueryKind.Text, kinds["Sender"]);
        Assert.Equal(QueryKind.Text, kinds["Note"]);
        Assert.Equal(QueryKind.Text, kinds["Grade"]);
        Assert.Equal(QueryKind.Text, kinds["CourierId"]);
        Assert.Equal(QueryKind.Text, kinds["Stage"]);
        Assert.Equal(QueryKind.Numeric, kinds["Items"]);
        Assert.Equal(QueryKind.Numeric, kinds["Weight"]);
        Assert.Equal(QueryKind.Numeric, kinds["Value"]);
        Assert.Equal(QueryKind.Numeric, kinds["Status"]);
        Assert.Equal(QueryKind.Double, kinds["Ratio"]);
        Assert.Equal(QueryKind.Boolean, kinds["Fragile"]);
        Assert.Equal(QueryKind.Boolean, kinds["Insured"]);
        Assert.Equal(QueryKind.Timestamp, kinds["SentAt"]);
        Assert.Equal(QueryKind.Timestamp, kinds["DeliveredAt"]);
        Assert.Equal(QueryKind.OrdinalText, kinds["Day"]);
        Assert.Equal(QueryKind.None, kinds["Label"]);
        Assert.Equal(QueryKind.None, kinds["Code"]);
    }

    [Fact]
    public void A_comparison_becomes_a_typed_value()
    {
        Assert.Equal(new ComparisonFilter(Attribute("Sender"), ComparisonOperator.Equal, "alice"), Filter(s => s.Sender == "alice"));
        Assert.Equal(new ComparisonFilter(Attribute("Items"), ComparisonOperator.GreaterThan, 5m), Filter(s => s.Items > 5));
        Assert.Equal(new ComparisonFilter(Attribute("Value"), ComparisonOperator.LessThanOrEqual, 9.5m), Filter(s => s.Value <= 9.5m));
        Assert.Equal(new ComparisonFilter(Attribute("Fragile"), ComparisonOperator.Equal, true), Filter(s => s.Fragile));
        Assert.Equal(new ComparisonFilter(KeyField.Instance, ComparisonOperator.Equal, 7L), Filter(s => s.Id == 7));
        Assert.Equal(new ComparisonFilter(VersionField.Instance, ComparisonOperator.GreaterThanOrEqual, 2), Filter(s => s.Version >= 2));
    }

    [Fact]
    public void A_value_on_the_left_flips_the_comparison()
    {
        Assert.Equal(new ComparisonFilter(Attribute("Items"), ComparisonOperator.LessThan, 5m), Filter(s => 5 > s.Items));
        Assert.Equal(new ComparisonFilter(Attribute("Sender"), ComparisonOperator.Equal, "bob"), Filter(s => "bob" == s.Sender));
    }

    [Fact]
    public void Captured_variables_and_computed_values_are_evaluated_once()
    {
        var sender = "alice";
        var limits = new { Minimum = 3 };
        var since = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(2));

        Assert.Equal(new ComparisonFilter(Attribute("Sender"), ComparisonOperator.Equal, "alice"), Filter(s => s.Sender == sender));
        Assert.Equal(new ComparisonFilter(Attribute("Items"), ComparisonOperator.GreaterThan, 4m), Filter(s => s.Items > limits.Minimum + 1));
        Assert.Equal(
            new ComparisonFilter(Attribute("SentAt"), ComparisonOperator.GreaterThan, new DateTime(2026, 1, 2, 1, 4, 5, DateTimeKind.Utc)),
            Filter(s => s.SentAt > since));
    }

    [Fact]
    public void Dates_without_a_time_zone_are_read_as_utc_and_local_ones_are_converted()
    {
        var unspecified = new DateTime(2026, 5, 6, 7, 8, 9, DateTimeKind.Unspecified);
        var local = new DateTime(2026, 5, 6, 7, 8, 9, DateTimeKind.Local);

        var fromUnspecified = Assert.IsType<ComparisonFilter>(Filter(s => s.DeliveredAt < unspecified));
        var fromLocal = Assert.IsType<ComparisonFilter>(Filter(s => s.DeliveredAt < local));

        Assert.Equal(DateTime.SpecifyKind(unspecified, DateTimeKind.Utc), fromUnspecified.Value);
        Assert.Equal(DateTimeKind.Utc, ((DateTime)fromUnspecified.Value).Kind);
        Assert.Equal(local.ToUniversalTime(), fromLocal.Value);
    }

    [Fact]
    public void Times_are_cut_to_microseconds_like_the_stored_ones()
    {
        var precise = new DateTime(2026, 5, 6, 7, 8, 9, DateTimeKind.Utc).AddTicks(1_234_567);

        var filter = Assert.IsType<ComparisonFilter>(Filter(s => s.DeliveredAt == precise));

        Assert.Equal(precise.AddTicks(-7), filter.Value);
    }

    [Fact]
    public void Text_values_are_encoded_the_way_they_are_stored()
    {
        var courier = Guid.NewGuid();

        Assert.Equal(new ComparisonFilter(Attribute("CourierId"), ComparisonOperator.Equal, courier.ToString()), Filter(s => s.CourierId == courier));
        Assert.Equal(new ComparisonFilter(Attribute("Grade"), ComparisonOperator.Equal, "A"), Filter(s => s.Grade == 'A'));
        Assert.Equal(new ComparisonFilter(Attribute("Day"), ComparisonOperator.LessThan, "2026-03-04"), Filter(s => s.Day < new DateOnly(2026, 3, 4)));
    }

    [Fact]
    public void Enums_are_compared_by_number_or_by_name_the_way_they_are_stored()
    {
        Assert.Equal(new ComparisonFilter(Attribute("Status"), ComparisonOperator.Equal, 2m), Filter(s => s.Status == ShipmentStatus.Shipped));
        Assert.Equal(new ComparisonFilter(Attribute("Status"), ComparisonOperator.GreaterThan, 1m), Filter(s => s.Status > ShipmentStatus.Created));
        Assert.Equal(new ComparisonFilter(Attribute("Stage"), ComparisonOperator.Equal, "Shipped"), Filter(s => s.Stage == ShipmentStatus.Shipped));

        // Names don't sort the way the numbers do.
        Unsupported(s => s.Stage > ShipmentStatus.Created);
    }

    [Fact]
    public void Null_checks_and_comparisons_with_null_follow_csharp()
    {
        string? none = null;
        long? noWeight = null;

        Assert.Equal(new NullFilter(Attribute("Note"), IsNull: true), Filter(s => s.Note == null));
        Assert.Equal(new NullFilter(Attribute("Note"), IsNull: false), Filter(s => s.Note != none));
        Assert.Equal(new NullFilter(Attribute("Weight"), IsNull: false), Filter(s => s.Weight.HasValue));
        Assert.Equal(new NotFilter(new NullFilter(Attribute("Weight"), IsNull: false)), Filter(s => !s.Weight.HasValue));

        // In C#, an ordering comparison with null is false.
        Assert.Equal(ConstantFilter.False, Filter(s => s.Weight > noWeight));
        Assert.Equal(ConstantFilter.False, Filter(s => s.Items <= noWeight));
    }

    [Fact]
    public void Nullable_values_can_be_read_through_Value()
    {
        Assert.Equal(new ComparisonFilter(Attribute("Weight"), ComparisonOperator.GreaterThan, 10m), Filter(s => s.Weight!.Value > 10));
        Assert.Equal(new ComparisonFilter(Attribute("Insured"), ComparisonOperator.Equal, true), Filter(s => s.Insured == true));
    }

    [Fact]
    public void Logical_operators_combine_filters_and_constants_fold_away()
    {
        var everyone = true;

        Assert.Equal(
            new AndFilter(
                new ComparisonFilter(Attribute("Sender"), ComparisonOperator.Equal, "alice"),
                new OrFilter(
                    new ComparisonFilter(Attribute("Items"), ComparisonOperator.Equal, 1m),
                    new NotFilter(new ComparisonFilter(Attribute("Fragile"), ComparisonOperator.Equal, true)))),
            Filter(s => s.Sender == "alice" && (s.Items == 1 || !s.Fragile)));

        Assert.Equal(new ComparisonFilter(Attribute("Items"), ComparisonOperator.Equal, 1m), Filter(s => everyone && s.Items == 1));
        Assert.Equal(ConstantFilter.True, Filter(s => everyone || s.Items == 1));
        Assert.Equal(ConstantFilter.False, Filter(_ => false));
    }

    [Fact]
    public void Contains_on_an_array_or_list_becomes_a_set_of_values()
    {
        string[] senders = ["alice", "bob"];
        var items = new List<int> { 1, 2 };
        long[] ids = [3, 4];

        var fromArray = Assert.IsType<InFilter>(Filter(s => senders.Contains(s.Sender)));
        var fromList = Assert.IsType<InFilter>(Filter(s => items.Contains(s.Items)));
        var fromKeys = Assert.IsType<InFilter>(Filter(s => ids.Contains(s.Id)));

        Assert.Equal((Attribute("Sender"), false), (fromArray.Field, fromArray.OrNull));
        Assert.Equal(["alice", "bob"], (string[])fromArray.Values);
        Assert.Equal([1m, 2m], (decimal[])fromList.Values);
        Assert.Equal(KeyField.Instance, fromKeys.Field);
        Assert.Equal([3L, 4L], (long[])fromKeys.Values);
    }

    [Fact]
    public void Contains_keeps_null_in_the_set_and_an_empty_set_matches_nothing()
    {
        string?[] withNull = ["alice", null];
        string?[] onlyNull = [null];
        string[] empty = [];

        var filter = Assert.IsType<InFilter>(Filter(s => withNull.Contains(s.Note)));

        Assert.True(filter.OrNull);
        Assert.Equal(new[] { "alice" }, (string[])filter.Values);
        Assert.Equal(new NullFilter(Attribute("Note"), IsNull: true), Filter(s => onlyNull.Contains(s.Note)));
        Assert.Equal(ConstantFilter.False, Filter(s => empty.Contains(s.Sender)));
    }

    [Fact]
    public void Contains_with_a_comparer_or_on_text_is_rejected()
    {
        string[] senders = ["alice"];

        Unsupported(s => senders.Contains(s.Sender, StringComparer.OrdinalIgnoreCase));
        var error = Unsupported(s => s.Sender.Contains("li"));

        Assert.Contains("searching within text isn't supported", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Equals_works_like_the_equality_operator()
    {
        Assert.Equal(new ComparisonFilter(Attribute("Sender"), ComparisonOperator.Equal, "alice"), Filter(s => s.Sender.Equals("alice")));
        Assert.Equal(new ComparisonFilter(Attribute("Items"), ComparisonOperator.Equal, 3m), Filter(s => Equals(s.Items, 3)));
    }

    [Fact]
    public void Lossy_conversions_are_rejected_instead_of_changing_what_matches()
    {
        Unsupported(s => (int)s.Value == 3);
        Unsupported(s => (byte)s.Items == 3);
    }

    [Fact]
    public void Properties_the_database_cant_compare_are_rejected_with_the_reason()
    {
        Assert.Contains("[Encrypted]", Unsupported(s => s.Recipient == "Bob").Message, StringComparison.Ordinal);
        Assert.Contains("isn't stored", Unsupported(s => s.Display == "x").Message, StringComparison.Ordinal);
        Assert.Contains("can't be used in a query", Unsupported(s => s.Code == "x").Message, StringComparison.Ordinal);
        Assert.Contains("can't be used in a query", Unsupported(s => s.Label == null).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Text_and_guids_can_only_be_compared_for_equality()
    {
        var courier = Guid.NewGuid();

        Assert.Contains("only be compared for equality", Unsupported(s => s.Grade > 'A').Message, StringComparison.Ordinal);
        Unsupported(s => s.CourierId < courier);
        Unsupported(s => string.Compare(s.Sender, "m", StringComparison.Ordinal) > 0);
    }

    [Fact]
    public void Comparisons_between_two_properties_or_with_computed_properties_are_rejected()
    {
        Assert.Contains("between a property of the entity and a value", Unsupported(s => s.Items == s.Weight).Message, StringComparison.Ordinal);
        Unsupported(s => s.Items + 1 == 3);
        Unsupported(s => s.Sender.ToUpperInvariant() == "ALICE");
    }

    [Fact]
    public void Keys_and_versions_take_only_whole_numbers_in_range()
    {
        Unsupported(s => s.Id == 1.5m);
        Unsupported(s => s.Version > 1e10);
    }

    [Fact]
    public void Sort_fields_must_be_properties()
    {
        Assert.Equal(Attribute("SentAt"), Field(s => s.SentAt));
        Assert.Equal(KeyField.Instance, Field(s => s.Id));
        Assert.Equal(Attribute("Weight"), Field(s => s.Weight));
        Assert.Throws<NotSupportedException>(() => Field(s => s.Items * 2));
        Assert.Throws<NotSupportedException>(() => Field(s => s.Recipient));
    }

    [Fact]
    public void Text_keys_are_compared_as_text()
    {
        var customers = new QueryTranslator(Model.GetEntity(typeof(Customer)), new EntitySerializer(Model));

        Assert.Equal(
            new ComparisonFilter(KeyField.Instance, ComparisonOperator.Equal, "c-1"),
            customers.TranslateFilter((Expression<Func<Customer, bool>>)(c => c.CustomerId == "c-1")));
    }
}
