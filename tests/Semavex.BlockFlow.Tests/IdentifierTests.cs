using Semavex.BlockFlow.Model;

namespace Semavex.BlockFlow.Tests;

public sealed class IdentifierTests
{
    [Theory]
    [InlineData("Payment", "payment")]
    [InlineData("PaymentTransaction", "payment_transaction")]
    [InlineData("HTTPRequest", "http_request")]
    [InlineData("Order2Item", "order2_item")]
    [InlineData("already_snake", "already_snake")]
    [InlineData("Snake_Case", "snake_case")]
    public void ToSnakeCase_converts_type_names(string input, string expected)
    {
        Assert.Equal(expected, Identifier.ToSnakeCase(input));
    }

    [Theory]
    [InlineData("blockflow", true)]
    [InlineData("_private", true)]
    [InlineData("table_2", true)]
    [InlineData("order", true)] // reserved words are allowed; providers quote names
    [InlineData("", false)]
    [InlineData("2table", false)]
    [InlineData("Table", false)]
    [InlineData("tablé", false)]
    [InlineData("box`1", false)]
    [InlineData("name\n", false)]
    public void IsValid_allows_only_lowercase_ascii_names(string name, bool expected)
    {
        Assert.Equal(expected, Identifier.IsValid(name));
    }

    [Fact]
    public void IsValid_limits_length()
    {
        Assert.True(Identifier.IsValid(new string('a', Identifier.MaxLength)));
        Assert.False(Identifier.IsValid(new string('a', Identifier.MaxLength + 1)));
    }
}
