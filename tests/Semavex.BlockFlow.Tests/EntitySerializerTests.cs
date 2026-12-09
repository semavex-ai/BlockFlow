using System.Text;
using System.Text.Json.Nodes;
using Semavex.BlockFlow.Model;
using Semavex.BlockFlow.Serialization;

namespace Semavex.BlockFlow.Tests;

public sealed class EntitySerializerTests
{
    private static readonly BlockFlowModel Model = ModelBuilder.Build(
        "blockflow",
        [new EntityRegistration(typeof(Account), null), new EntityRegistration(typeof(Customer), null)]);

    private static readonly EntityModel AccountModel = Model.GetEntity(typeof(Account));

    private static readonly EntitySerializer Serializer = new(Model);

    private static Account NewAccount()
    {
        var account = new Account
        {
            Id = Guid.NewGuid(),
            HolderName = "Ada",
            Iban = "DE89370400440532013000",
            BirthDate = new DateOnly(1990, 12, 10),
            Scratch = "not stored",
        };
        account.Deposit(250);
        return account;
    }

    private static JsonObject Parse(string json) => JsonNode.Parse(json)!.AsObject();

    private static JsonObject Parse(byte[] json) => JsonNode.Parse(json)!.AsObject();

    [Fact]
    public void Attributes_hold_only_unencrypted_properties_without_the_key()
    {
        var attributes = Parse(Serializer.Serialize(AccountModel, NewAccount()).Attributes);

        Assert.Equal(["Balance", "holder"], attributes.Select(pair => pair.Key).Order(StringComparer.Ordinal));
        Assert.Equal("Ada", (string?)attributes["holder"]);
        Assert.Equal(250, (int?)attributes["Balance"]);
    }

    [Fact]
    public void Secrets_hold_the_encrypted_properties()
    {
        var secrets = Parse(Serializer.Serialize(AccountModel, NewAccount()).Secrets!);

        Assert.Equal(["BirthDate", "Iban"], secrets.Select(pair => pair.Key).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Computed_and_ignored_properties_are_never_written()
    {
        var account = NewAccount();
        var serialized = Serializer.Serialize(AccountModel, account);

        var payload = Encoding.UTF8.GetString(serialized.Payload);
        Assert.DoesNotContain("Summary", payload, StringComparison.Ordinal);
        Assert.DoesNotContain("not stored", payload, StringComparison.Ordinal);
        Assert.DoesNotContain(account.Iban, serialized.Attributes, StringComparison.Ordinal);
    }

    [Fact]
    public void The_payload_holds_every_stored_property_including_the_key()
    {
        var account = NewAccount();

        var payload = Parse(Serializer.Serialize(AccountModel, account).Payload);

        Assert.Equal(
            ["Balance", "BirthDate", "Iban", "Id", "holder"],
            payload.Select(pair => pair.Key).Order(StringComparer.Ordinal));
        Assert.Equal(account.Id, payload["Id"]!.GetValue<Guid>());
    }

    [Fact]
    public void Materialize_rebuilds_the_entity_from_attributes_and_secrets()
    {
        var account = NewAccount();
        var serialized = Serializer.Serialize(AccountModel, account);

        var restored = (Account)Serializer.Materialize(AccountModel, account.Id, serialized.Attributes, serialized.Secrets);

        AssertSameAccount(account, restored);
    }

    [Fact]
    public void Deserialize_rebuilds_the_entity_from_the_payload()
    {
        var account = NewAccount();
        var serialized = Serializer.Serialize(AccountModel, account);

        var restored = (Account)Serializer.Deserialize(AccountModel, account.Id, serialized.Payload);

        AssertSameAccount(account, restored);
    }

    [Fact]
    public void Types_without_encrypted_properties_have_no_secrets()
    {
        var customer = new Customer { CustomerId = "c-1", Name = "Grace" };

        var serialized = Serializer.Serialize(Model.GetEntity(typeof(Customer)), customer);

        Assert.Null(serialized.Secrets);
        Assert.Equal("{\"Name\":\"Grace\"}", serialized.Attributes);
    }

    private static void AssertSameAccount(Account expected, Account actual)
    {
        Assert.Equal(expected.Id, actual.Id);
        Assert.Equal(expected.HolderName, actual.HolderName);
        Assert.Equal(expected.Iban, actual.Iban);
        Assert.Equal(expected.BirthDate, actual.BirthDate);
        Assert.Equal(expected.Balance, actual.Balance); // private setter
        Assert.Equal("", actual.Scratch);
    }
}
