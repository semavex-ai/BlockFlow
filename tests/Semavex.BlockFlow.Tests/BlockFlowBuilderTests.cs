using Microsoft.Extensions.DependencyInjection;
using Semavex.BlockFlow.Model;

namespace Semavex.BlockFlow.Tests;

public sealed class BlockFlowBuilderTests
{
    private const string TestProvider = "Test";

    private static readonly LocalKeyProvider KeyProvider = new("test", LocalKeyProvider.GenerateKey());

    private static BlockFlowModel BuildModel(Action<BlockFlowBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddBlockFlow(builder =>
        {
            builder.UseProvider(TestProvider);
            builder.UseKeyProvider(KeyProvider);
            configure(builder);
        });

        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<BlockFlowModel>();
    }

    private static InvalidOperationException ModelError(Action<BlockFlowBuilder> configure) =>
        Assert.Throws<InvalidOperationException>(() => BuildModel(configure));

    [Fact]
    public void AddBlockFlow_requires_a_database_provider()
    {
        var services = new ServiceCollection();

        var error = Assert.Throws<InvalidOperationException>(
            () => services.AddBlockFlow(builder => builder.AddEntity<Payment>()));

        Assert.Contains("No database provider", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AddBlockFlow_can_only_be_called_once()
    {
        var services = new ServiceCollection();
        services.AddBlockFlow(builder => builder.UseProvider(TestProvider));

        Assert.Throws<InvalidOperationException>(
            () => services.AddBlockFlow(builder => builder.UseProvider(TestProvider)));
    }

    [Fact]
    public void Only_one_database_provider_can_be_configured()
    {
        var error = ModelError(builder => builder.UseProvider("Another"));

        Assert.Contains("already configured", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Uses_the_default_schema_unless_one_is_set()
    {
        Assert.Equal(BlockFlowBuilder.DefaultSchema, BuildModel(_ => { }).Schema);
        Assert.Equal("audit", BuildModel(builder => builder.UseSchema("audit")).Schema);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("Audit")]
    [InlineData("1audit")]
    [InlineData("audit-log")]
    [InlineData("audit log")]
    [InlineData("audit;drop")]
    [InlineData("audit\"x")]
    [InlineData("audit\n")]
    [InlineData("abcdefghijabcdefghijabcdefghijabcdefghijk")]
    public void UseSchema_rejects_unsafe_names(string schema)
    {
        Assert.ThrowsAny<ArgumentException>(() => BuildModel(builder => builder.UseSchema(schema)));
    }

    [Fact]
    public void ToTable_rejects_unsafe_names()
    {
        Assert.ThrowsAny<ArgumentException>(
            () => BuildModel(builder => builder.AddEntity<Payment>(entity => entity.ToTable("payments; drop table x"))));
    }

    [Fact]
    public void Table_name_defaults_to_the_type_name_in_snake_case()
    {
        var model = BuildModel(builder => builder
            .AddEntity<PaymentTransaction>()
            .AddEntity<HTTPRequestLog>());

        Assert.Equal("payment_transaction", model.GetEntity(typeof(PaymentTransaction)).TableName);
        Assert.Equal("http_request_log", model.GetEntity(typeof(HTTPRequestLog)).TableName);
    }

    [Fact]
    public void ToTable_sets_the_table_name()
    {
        var model = BuildModel(builder => builder.AddEntity<Payment>(entity => entity.ToTable("payments")));

        Assert.Equal("payments", model.GetEntity(typeof(Payment)).TableName);
    }

    [Fact]
    public void Generic_types_need_an_explicit_table_name()
    {
        var error = ModelError(builder => builder.AddEntity<Box<int>>());
        Assert.Contains("ToTable", error.Message, StringComparison.Ordinal);

        var model = BuildModel(builder => builder.AddEntity<Box<int>>(entity => entity.ToTable("int_boxes")));
        Assert.Equal("int_boxes", model.GetEntity(typeof(Box<int>)).TableName);
    }

    [Fact]
    public void Registering_an_entity_twice_throws()
    {
        ModelError(builder => builder.AddEntity<Payment>().AddEntity<Payment>());
    }

    [Fact]
    public void Two_entities_cannot_share_a_table()
    {
        var error = ModelError(builder => builder
            .AddEntity<Payment>(entity => entity.ToTable("records"))
            .AddEntity<Customer>(entity => entity.ToTable("records")));

        Assert.Contains("both use table 'records'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Table_names_starting_with_blockflow_are_reserved()
    {
        var error = ModelError(builder => builder.AddEntity<Payment>(entity => entity.ToTable("blockflow_payments")));

        Assert.Contains("reserved", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Key_is_found_by_convention_or_attribute()
    {
        var model = BuildModel(builder => builder
            .AddEntity<Payment>()
            .AddEntity<Customer>()
            .AddEntity<Order>());

        Assert.Equal(nameof(Payment.Id), model.GetEntity(typeof(Payment)).Key.Name);
        Assert.Equal(nameof(Customer.CustomerId), model.GetEntity(typeof(Customer)).Key.Name);

        // [Key] wins over a property named Id.
        Assert.Equal(nameof(Order.OrderNumber), model.GetEntity(typeof(Order)).Key.Name);
    }

    [Fact]
    public void Entity_without_a_key_throws()
    {
        var error = ModelError(builder => builder.AddEntity<NoKey>());

        Assert.Contains("has no key", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Entity_with_two_key_attributes_throws()
    {
        ModelError(builder => builder.AddEntity<TwoKeys>());
    }

    [Fact]
    public void Unsupported_key_types_throw()
    {
        var error = ModelError(builder => builder.AddEntity<DecimalKey>());

        Assert.Contains("Supported key types", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Key_cannot_be_encrypted_or_indexed()
    {
        ModelError(builder => builder.AddEntity<EncryptedKey>());
        ModelError(builder => builder.AddEntity<IndexedKey>());
    }

    [Fact]
    public void A_property_cannot_be_both_encrypted_and_indexed()
    {
        var error = ModelError(builder => builder.AddEntity<EncryptedAndIndexed>());

        Assert.Contains("both [Encrypted] and [Indexed]", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Indexed_properties_must_be_a_type_queries_can_compare()
    {
        var error = ModelError(builder => builder.AddEntity<IndexedBytes>());

        Assert.Contains("can't be queried", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_version_property_is_kept_apart_from_the_stored_properties()
    {
        var entity = BuildModel(builder => builder.AddEntity<Shipment>()).GetEntity(typeof(Shipment));

        Assert.Equal(nameof(Shipment.Version), entity.VersionProperty?.Name);
        Assert.DoesNotContain(entity.Properties, property => property.Name == nameof(Shipment.Version));

        var shipment = new Shipment { Version = 4 };
        Assert.Equal(4, entity.GetExpectedVersion(shipment));
        entity.SetVersion(shipment, 5);
        Assert.Equal(5, shipment.Version);
    }

    [Fact]
    public void Entities_without_a_version_property_have_no_expected_version()
    {
        var entity = BuildModel(builder => builder.AddEntity<Payment>()).GetEntity(typeof(Payment));

        Assert.Null(entity.VersionProperty);
        Assert.Null(entity.GetExpectedVersion(new Payment()));
        entity.SetVersion(new Payment(), 3); // nothing to set
    }

    [Fact]
    public void An_entity_has_at_most_one_version_property()
    {
        ModelError(builder => builder.AddEntity<TwoVersions>());
    }

    [Fact]
    public void The_version_property_must_be_a_settable_int_that_isnt_indexed()
    {
        ModelError(builder => builder.AddEntity<LongVersion>());
        ModelError(builder => builder.AddEntity<ReadOnlyVersion>());
        ModelError(builder => builder.AddEntity<IndexedVersion>());
    }

    [Fact]
    public void Abstract_entity_types_throw()
    {
        ModelError(builder => builder.AddEntity<AbstractEntity>());
    }

    [Fact]
    public void Properties_record_their_attributes_and_exclude_the_key()
    {
        var entity = BuildModel(builder => builder.AddEntity<Payment>()).GetEntity(typeof(Payment));

        Assert.Equal(
            new[] { nameof(Payment.AccountId), nameof(Payment.Amount), nameof(Payment.CardNumber) },
            entity.Properties.Select(property => property.Name).Order(StringComparer.Ordinal).ToArray());

        var properties = entity.Properties.ToDictionary(property => property.Name);
        Assert.True(properties[nameof(Payment.AccountId)].IsIndexed);
        Assert.False(properties[nameof(Payment.AccountId)].IsEncrypted);
        Assert.True(properties[nameof(Payment.CardNumber)].IsEncrypted);
        Assert.False(properties[nameof(Payment.Amount)].IsEncrypted);
    }

    [Fact]
    public void Read_only_properties_are_not_stored()
    {
        var entity = BuildModel(builder => builder.AddEntity<Invoice>()).GetEntity(typeof(Invoice));

        Assert.Empty(entity.Properties);
    }

    [Fact]
    public void Unregistered_entity_types_are_reported_clearly()
    {
        var model = BuildModel(_ => { });

        var error = Assert.Throws<InvalidOperationException>(() => model.GetEntity(typeof(Payment)));
        Assert.Contains("AddEntity<Payment>()", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Registering_entities_requires_a_key_provider()
    {
        var services = new ServiceCollection();

        var error = Assert.Throws<InvalidOperationException>(
            () => services.AddBlockFlow(builder =>
            {
                builder.UseProvider(TestProvider);
                builder.AddEntity<Payment>();
            }));

        Assert.Contains("UseKeyProvider", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Only_one_key_provider_can_be_configured()
    {
        var error = ModelError(builder => builder.UseKeyProvider(_ => KeyProvider));

        Assert.Contains("key provider is already set", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_store_is_registered_once_a_key_provider_is_set()
    {
        var services = new ServiceCollection();
        services.AddBlockFlow(builder =>
        {
            builder.UseProvider(TestProvider);
            builder.UseKeyProvider(KeyProvider).AddEntity<Payment>();
        });

        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IBlockFlowStore));
    }

    [Theory]
    [InlineData("payment_ledger")]
    [InlineData("payment_keys")]
    public void Entity_tables_may_not_collide_with_another_entitys_ledger_or_key_table(string table)
    {
        var error = ModelError(builder => builder
            .AddEntity<Payment>()
            .AddEntity<Customer>(entity => entity.ToTable(table)));

        Assert.Contains($"'{table}'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Properties_ignored_by_System_Text_Json_are_not_stored()
    {
        var entity = BuildModel(builder => builder.AddEntity<Account>()).GetEntity(typeof(Account));

        Assert.DoesNotContain(entity.Properties, property => property.Name == nameof(Account.Scratch));
    }

    [Fact]
    public void Each_entity_has_a_ledger_and_a_key_table()
    {
        var entity = BuildModel(builder => builder.AddEntity<Payment>()).GetEntity(typeof(Payment));

        Assert.Equal("payment_ledger", entity.LedgerTableName);
        Assert.Equal("payment_keys", entity.KeysTableName);
    }

    [Fact]
    public void An_anchor_registers_the_auditor_and_needs_a_key_provider()
    {
        var anchor = new FileSystemAnchor(Path.GetTempPath());
        var services = new ServiceCollection();
        services.AddBlockFlow(builder =>
        {
            builder.UseProvider(TestProvider);
            builder.UseKeyProvider(KeyProvider).UseAnchor(anchor);
        });

        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IBlockFlowAuditor));
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IBlockFlowAnchor));

        var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddBlockFlow(builder =>
        {
            builder.UseProvider(TestProvider);
            builder.UseAnchor(anchor);
        }));
        Assert.Contains("UseKeyProvider", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Only_one_anchor_can_be_configured()
    {
        var anchor = new FileSystemAnchor(Path.GetTempPath());

        var error = ModelError(builder => builder.UseAnchor(anchor).UseAnchor(_ => anchor));

        Assert.Contains("anchor is already set", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Scheduled_checkpoints_need_an_anchor_and_register_a_hosted_service()
    {
        var error = ModelError(builder => builder.CreateCheckpointsEvery(TimeSpan.FromMinutes(15)));
        Assert.Contains("UseAnchor", error.Message, StringComparison.Ordinal);

        var services = new ServiceCollection();
        services.AddBlockFlow(builder =>
        {
            builder.UseProvider(TestProvider);
            builder.UseKeyProvider(KeyProvider)
                .UseAnchor(new FileSystemAnchor(Path.GetTempPath()))
                .CreateCheckpointsEvery(TimeSpan.FromMinutes(15));
        });

        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService));
    }

    [Fact]
    public void Checkpoint_intervals_must_be_positive()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => BuildModel(builder => builder.CreateCheckpointsEvery(TimeSpan.Zero)));
    }
}
