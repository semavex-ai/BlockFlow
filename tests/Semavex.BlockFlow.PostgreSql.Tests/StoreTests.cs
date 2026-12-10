using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Semavex.BlockFlow.Security;

namespace Semavex.BlockFlow.PostgreSql.Tests;

public sealed class StoreTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly byte[] MasterKey = LocalKeyProvider.GenerateKey();

    private static LocalKeyProvider Keys() => new("test-1", MasterKey);

    private ServiceProvider CreateServices(string schema, IBlockFlowKeyProvider? keyProvider = null) =>
        postgres.CreateServices(schema, blockFlow => blockFlow
            .UseKeyProvider(keyProvider ?? Keys())
            .AddEntity<Patient>()
            .AddEntity<Order>()
            .AddEntity<Document>()
            .AddEntity<LongIndexName>());

    private async Task<ServiceProvider> StartAsync(string schema, IBlockFlowKeyProvider? keyProvider = null)
    {
        var services = CreateServices(schema, keyProvider);
        await services.EnsureBlockFlowSchemaAsync(Ct);
        return services;
    }

    private static Patient NewPatient(string name = "Ada Lovelace") => new()
    {
        Id = Guid.NewGuid(),
        Clinic = "north",
        Visits = 1,
        Name = name,
        Diagnosis = "Hypertension",
    };

    private static void AssertSamePatient(Patient expected, Patient? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(
            (expected.Id, expected.Clinic, expected.Visits, expected.Name, expected.Diagnosis),
            (actual.Id, actual.Clinic, actual.Visits, actual.Name, actual.Diagnosis));
    }

    [Fact]
    public async Task Insert_then_find_returns_the_entity()
    {
        await using var services = await StartAsync(PostgresFixture.NewSchemaName());
        var store = services.GetRequiredService<IBlockFlowStore>();
        var patient = NewPatient();

        var receipt = await store.InsertAsync(patient, Ct);

        Assert.Equal((1L, 1, ChangeKind.Insert), (receipt.Sequence, receipt.Version, receipt.Kind));
        AssertSamePatient(patient, await store.FindAsync<Patient>(patient.Id, Ct));
    }

    [Fact]
    public async Task Find_returns_null_for_unknown_keys()
    {
        await using var services = await StartAsync(PostgresFixture.NewSchemaName());

        Assert.Null(await services.GetRequiredService<IBlockFlowStore>().FindAsync<Patient>(Guid.NewGuid(), Ct));
    }

    [Fact]
    public async Task Encrypted_properties_never_reach_the_database_in_plaintext()
    {
        var schema = PostgresFixture.NewSchemaName();
        await using var services = await StartAsync(schema);
        var patient = NewPatient("Grace Hopper");
        await services.GetRequiredService<IBlockFlowStore>().InsertAsync(patient, Ct);

        var current = (await postgres.QueryAsync(
            $"SELECT attributes::text, secrets FROM \"{schema}\".patient",
            reader => (Attributes: reader.GetString(0), Secrets: reader.GetFieldValue<byte[]>(1)),
            Ct)).Single();
        var payload = (await postgres.QueryAsync(
            $"SELECT payload FROM \"{schema}\".patient_ledger",
            reader => reader.GetFieldValue<byte[]>(0),
            Ct)).Single();

        // Unencrypted properties stay queryable; encrypted ones are only in the ciphertext.
        Assert.Contains("north", current.Attributes, StringComparison.Ordinal);
        Assert.DoesNotContain("Grace", current.Attributes, StringComparison.Ordinal);
        Assert.DoesNotContain("Hypertension", current.Attributes, StringComparison.Ordinal);

        // The ledger encrypts the whole entity, unencrypted properties included.
        foreach (var plaintext in new[] { "Grace", "Hypertension", "north" })
        {
            var bytes = Encoding.UTF8.GetBytes(plaintext);
            Assert.False(current.Secrets.AsSpan().IndexOf(bytes) >= 0, $"'{plaintext}' found in secrets");
            Assert.False(payload.AsSpan().IndexOf(bytes) >= 0, $"'{plaintext}' found in ledger payload");
        }
    }

    [Fact]
    public async Task Insert_rejects_an_existing_key()
    {
        await using var services = await StartAsync(PostgresFixture.NewSchemaName());
        var store = services.GetRequiredService<IBlockFlowStore>();
        var patient = NewPatient();
        await store.InsertAsync(patient, Ct);

        var error = await Assert.ThrowsAsync<EntityAlreadyExistsException>(() => store.InsertAsync(patient, Ct));

        Assert.Equal(patient.Id, error.Key);
    }

    [Fact]
    public async Task Update_stores_a_new_version_and_history_keeps_every_version()
    {
        await using var services = await StartAsync(PostgresFixture.NewSchemaName());
        var store = services.GetRequiredService<IBlockFlowStore>();
        var patient = NewPatient();
        var inserted = await store.InsertAsync(patient, Ct);

        var updated = new Patient { Id = patient.Id, Clinic = "south", Visits = 2, Name = patient.Name, Diagnosis = "Recovered" };
        var receipt = await store.UpdateAsync(updated, Ct);

        Assert.Equal((2L, 2, ChangeKind.Update), (receipt.Sequence, receipt.Version, receipt.Kind));
        AssertSamePatient(updated, await store.FindAsync<Patient>(patient.Id, Ct));

        var history = await store.GetHistoryAsync<Patient>(patient.Id, Ct);
        Assert.Equal([ChangeKind.Insert, ChangeKind.Update], history.Select(entry => entry.Kind));
        Assert.Equal([1, 2], history.Select(entry => entry.Version));
        AssertSamePatient(patient, history[0].Entity);
        AssertSamePatient(updated, history[1].Entity);
        Assert.Equal(inserted.RecordedAt, history[0].RecordedAt);
        Assert.Equal(receipt.RecordedAt, history[1].RecordedAt);
    }

    [Fact]
    public async Task Changing_an_unknown_entity_throws_not_found()
    {
        await using var services = await StartAsync(PostgresFixture.NewSchemaName());
        var store = services.GetRequiredService<IBlockFlowStore>();

        await Assert.ThrowsAsync<EntityNotFoundException>(() => store.UpdateAsync(NewPatient(), Ct));
        await Assert.ThrowsAsync<EntityNotFoundException>(() => store.DeleteAsync<Patient>(Guid.NewGuid(), Ct));
        await Assert.ThrowsAsync<EntityNotFoundException>(() => store.EraseAsync<Patient>(Guid.NewGuid(), Ct));
        Assert.Empty(await store.GetHistoryAsync<Patient>(Guid.NewGuid(), Ct));
    }

    [Fact]
    public async Task Delete_removes_the_current_state_but_keeps_the_history_readable()
    {
        await using var services = await StartAsync(PostgresFixture.NewSchemaName());
        var store = services.GetRequiredService<IBlockFlowStore>();
        var patient = NewPatient();
        await store.InsertAsync(patient, Ct);

        var deleted = await store.DeleteAsync<Patient>(patient.Id, Ct);

        Assert.Equal((2, ChangeKind.Delete), (deleted.Version, deleted.Kind));
        Assert.Null(await store.FindAsync<Patient>(patient.Id, Ct));
        await Assert.ThrowsAsync<EntityNotFoundException>(() => store.UpdateAsync(patient, Ct));

        var history = await store.GetHistoryAsync<Patient>(patient.Id, Ct);
        AssertSamePatient(patient, history[0].Entity);
        Assert.Null(history[1].Entity);
    }

    [Fact]
    public async Task A_deleted_entity_can_be_inserted_again_and_its_versions_continue()
    {
        await using var services = await StartAsync(PostgresFixture.NewSchemaName());
        var store = services.GetRequiredService<IBlockFlowStore>();
        var patient = NewPatient();
        await store.InsertAsync(patient, Ct);
        await store.DeleteAsync<Patient>(patient.Id, Ct);

        var reinserted = await store.InsertAsync(patient, Ct);

        Assert.Equal((3, ChangeKind.Insert), (reinserted.Version, reinserted.Kind));
        AssertSamePatient(patient, await store.FindAsync<Patient>(patient.Id, Ct));

        var history = await store.GetHistoryAsync<Patient>(patient.Id, Ct);
        Assert.Equal([ChangeKind.Insert, ChangeKind.Delete, ChangeKind.Insert], history.Select(entry => entry.Kind));
        AssertSamePatient(patient, history[2].Entity);
    }

    [Fact]
    public async Task Erase_makes_every_version_unreadable_and_keeps_the_ledger()
    {
        var schema = PostgresFixture.NewSchemaName();
        await using var services = await StartAsync(schema);
        var store = services.GetRequiredService<IBlockFlowStore>();
        var patient = NewPatient();
        await store.InsertAsync(patient, Ct);
        await store.UpdateAsync(patient, Ct);

        var erased = await store.EraseAsync<Patient>(patient.Id, Ct);

        Assert.Equal((3L, 3, ChangeKind.Erase), (erased.Sequence, erased.Version, erased.Kind));
        Assert.Null(await store.FindAsync<Patient>(patient.Id, Ct));

        var history = await store.GetHistoryAsync<Patient>(patient.Id, Ct);
        Assert.Equal([ChangeKind.Insert, ChangeKind.Update, ChangeKind.Erase], history.Select(entry => entry.Kind));
        Assert.All(history, entry => Assert.Null(entry.Entity));

        // The encrypted payloads stay, so the chain still verifies; only the key is gone.
        var payloads = await postgres.QueryAsync(
            $"SELECT payload IS NOT NULL FROM \"{schema}\".patient_ledger ORDER BY seq",
            reader => reader.GetBoolean(0),
            Ct);
        Assert.Equal([true, true, false], payloads);

        var key = (await postgres.QueryAsync(
            $"SELECT key_id IS NULL, wrapped_key IS NULL, erased_at FROM \"{schema}\".patient_keys",
            reader => (NoKeyId: reader.GetBoolean(0), NoKey: reader.GetBoolean(1), ErasedAt: reader.GetFieldValue<DateTimeOffset>(2)),
            Ct)).Single();
        Assert.Equal((true, true, erased.RecordedAt), key);

        Assert.Equal((3, 0), await VerifyChainAsync(services, schema, "patient"));
    }

    [Fact]
    public async Task Erased_keys_cannot_be_changed_or_reused()
    {
        await using var services = await StartAsync(PostgresFixture.NewSchemaName());
        var store = services.GetRequiredService<IBlockFlowStore>();
        var patient = NewPatient();
        await store.InsertAsync(patient, Ct);
        await store.EraseAsync<Patient>(patient.Id, Ct);

        await Assert.ThrowsAsync<EntityErasedException>(() => store.InsertAsync(patient, Ct));
        await Assert.ThrowsAsync<EntityErasedException>(() => store.UpdateAsync(patient, Ct));
        await Assert.ThrowsAsync<EntityErasedException>(() => store.DeleteAsync<Patient>(patient.Id, Ct));
        await Assert.ThrowsAsync<EntityErasedException>(() => store.EraseAsync<Patient>(patient.Id, Ct));
    }

    [Fact]
    public async Task A_deleted_entity_can_be_erased()
    {
        await using var services = await StartAsync(PostgresFixture.NewSchemaName());
        var store = services.GetRequiredService<IBlockFlowStore>();
        var patient = NewPatient();
        await store.InsertAsync(patient, Ct);
        await store.DeleteAsync<Patient>(patient.Id, Ct);

        await store.EraseAsync<Patient>(patient.Id, Ct);

        Assert.All(await store.GetHistoryAsync<Patient>(patient.Id, Ct), entry => Assert.Null(entry.Entity));
    }

    [Theory]
    [InlineData("UPDATE {0} SET version = 99")]
    [InlineData("DELETE FROM {0}")]
    [InlineData("TRUNCATE {0}")]
    public async Task The_ledger_is_append_only(string statement)
    {
        var schema = PostgresFixture.NewSchemaName();
        await using var services = await StartAsync(schema);
        await services.GetRequiredService<IBlockFlowStore>().InsertAsync(NewPatient(), Ct);

        var error = await Assert.ThrowsAsync<PostgresException>(
            () => postgres.ExecuteAsync(string.Format(statement, $"\"{schema}\".patient_ledger"), Ct));

        Assert.Contains("append-only", error.MessageText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Concurrent_writers_produce_one_gapless_verifiable_chain()
    {
        var schema = PostgresFixture.NewSchemaName();
        const int Instances = 4;
        const int WritesPerInstance = 25;

        // Separate service providers stand in for separate app instances.
        var instances = new List<ServiceProvider>();
        try
        {
            for (var i = 0; i < Instances; i++)
            {
                instances.Add(await StartAsync(schema));
            }

            await Task.WhenAll(instances.Select((services, instance) => Task.Run(async () =>
            {
                var store = services.GetRequiredService<IBlockFlowStore>();
                for (var write = 1; write <= WritesPerInstance; write++)
                {
                    await store.InsertAsync(new Order { Id = (instance * 1000) + write, Total = write }, Ct);
                }
            }, Ct)));

            Assert.Equal((Instances * WritesPerInstance, 0), await VerifyChainAsync(instances[0], schema, "order"));
        }
        finally
        {
            foreach (var services in instances)
            {
                await services.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task Tampered_ciphertext_is_detected_on_read()
    {
        var schema = PostgresFixture.NewSchemaName();
        await using var services = await StartAsync(schema);
        var store = services.GetRequiredService<IBlockFlowStore>();
        var patient = NewPatient();
        await store.InsertAsync(patient, Ct);

        await postgres.ExecuteAsync(
            $"UPDATE \"{schema}\".patient SET secrets = set_byte(secrets, 20, get_byte(secrets, 20) # 1)", Ct);

        await Assert.ThrowsAsync<DataIntegrityException>(() => store.FindAsync<Patient>(patient.Id, Ct));
    }

    [Fact]
    public async Task Ciphertext_copied_to_another_entity_is_detected()
    {
        var schema = PostgresFixture.NewSchemaName();
        await using var services = await StartAsync(schema);
        var store = services.GetRequiredService<IBlockFlowStore>();
        var source = NewPatient("Source");
        var target = NewPatient("Target");
        await store.InsertAsync(source, Ct);
        await store.InsertAsync(target, Ct);

        await postgres.ExecuteAsync(
            $"UPDATE \"{schema}\".patient SET secrets = (SELECT secrets FROM \"{schema}\".patient WHERE entity_key = '{source.Id}') " +
            $"WHERE entity_key = '{target.Id}'",
            Ct);

        await Assert.ThrowsAsync<DataIntegrityException>(() => store.FindAsync<Patient>(target.Id, Ct));
    }

    [Fact]
    public async Task Ciphertext_from_an_older_version_is_detected()
    {
        var schema = PostgresFixture.NewSchemaName();
        await using var services = await StartAsync(schema);
        var store = services.GetRequiredService<IBlockFlowStore>();
        var patient = NewPatient();
        await store.InsertAsync(patient, Ct);
        await store.UpdateAsync(patient, Ct);

        await postgres.ExecuteAsync($"UPDATE \"{schema}\".patient SET version = 1", Ct);

        await Assert.ThrowsAsync<DataIntegrityException>(() => store.FindAsync<Patient>(patient.Id, Ct));
    }

    [Fact]
    public async Task Ledger_entries_changed_behind_the_triggers_are_detected()
    {
        var schema = PostgresFixture.NewSchemaName();
        await using var services = await StartAsync(schema);
        var store = services.GetRequiredService<IBlockFlowStore>();
        var patient = NewPatient();
        await store.InsertAsync(patient, Ct);
        await store.UpdateAsync(patient, Ct);

        // A database owner can switch the triggers off; the chain and authenticated encryption still catch it.
        var ledger = $"\"{schema}\".patient_ledger";
        await postgres.ExecuteAsync(
            $"ALTER TABLE {ledger} DISABLE TRIGGER blockflow_append_only; " +
            $"UPDATE {ledger} SET payload = set_byte(payload, 20, get_byte(payload, 20) # 1) WHERE seq = 1; " +
            $"ALTER TABLE {ledger} ENABLE TRIGGER blockflow_append_only;",
            Ct);

        await Assert.ThrowsAsync<DataIntegrityException>(() => store.GetHistoryAsync<Patient>(patient.Id, Ct));
        Assert.Equal((2, 1), await VerifyChainAsync(services, schema, "patient"));
    }

    [Fact]
    public async Task A_wrong_master_key_fails_at_startup()
    {
        var schema = PostgresFixture.NewSchemaName();
        await (await StartAsync(schema)).DisposeAsync();

        await using var services = CreateServices(schema, new LocalKeyProvider("test-1", LocalKeyProvider.GenerateKey()));

        await Assert.ThrowsAsync<DataIntegrityException>(() => services.EnsureBlockFlowSchemaAsync(Ct));
    }

    [Fact]
    public async Task After_master_key_rotation_old_entities_stay_readable_and_new_keys_use_the_new_master_key()
    {
        var schema = PostgresFixture.NewSchemaName();
        var oldMasterKey = LocalKeyProvider.GenerateKey();
        var before = NewPatient("Before");
        var after = NewPatient("After");

        await using (var services = await StartAsync(schema, new LocalKeyProvider("2026-01", oldMasterKey)))
        {
            await services.GetRequiredService<IBlockFlowStore>().InsertAsync(before, Ct);
        }

        var rotated = new LocalKeyProvider("2026-12", LocalKeyProvider.GenerateKey()).AddRetiredKey("2026-01", oldMasterKey);
        await using (var services = await StartAsync(schema, rotated))
        {
            var store = services.GetRequiredService<IBlockFlowStore>();
            await store.InsertAsync(after, Ct);
            await store.UpdateAsync(before, Ct);

            AssertSamePatient(before, await store.FindAsync<Patient>(before.Id, Ct));
            AssertSamePatient(after, await store.FindAsync<Patient>(after.Id, Ct));
        }

        var keyIds = await postgres.QueryAsync(
            $"SELECT entity_key, key_id FROM \"{schema}\".patient_keys",
            reader => (Key: reader.GetGuid(0), KeyId: reader.GetString(1)),
            Ct);
        Assert.Equal("2026-01", keyIds.Single(row => row.Key == before.Id).KeyId);
        Assert.Equal("2026-12", keyIds.Single(row => row.Key == after.Id).KeyId);
    }

    [Fact]
    public async Task Long_and_string_keys_work()
    {
        await using var services = await StartAsync(PostgresFixture.NewSchemaName());
        var store = services.GetRequiredService<IBlockFlowStore>();

        await store.InsertAsync(new Order { Id = 42, Total = 19.99m }, Ct);
        await store.InsertAsync(new Document { Id = "contracts/2026:42", Body = "Confidential" }, Ct);

        Assert.Equal(19.99m, (await store.FindAsync<Order>(42, Ct))?.Total); // an int is accepted for long keys
        Assert.Equal("Confidential", (await store.FindAsync<Document>("contracts/2026:42", Ct))?.Body);
        Assert.Single(await store.GetHistoryAsync<Order>(42L, Ct));
    }

    [Fact]
    public async Task Invalid_keys_are_rejected()
    {
        await using var services = await StartAsync(PostgresFixture.NewSchemaName());
        var store = services.GetRequiredService<IBlockFlowStore>();

        await Assert.ThrowsAsync<ArgumentException>(() => store.InsertAsync(new Patient(), Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.InsertAsync(new Document(), Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.FindAsync<Order>(0L, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.FindAsync<Patient>("not a guid", Ct));
    }

    [Fact]
    public async Task Unregistered_entity_types_are_rejected()
    {
        await using var services = await StartAsync(PostgresFixture.NewSchemaName());

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => services.GetRequiredService<IBlockFlowStore>().InsertAsync(new Unregistered { Id = Guid.NewGuid() }, Ct));

        Assert.Contains("AddEntity<Unregistered>()", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Using_the_store_before_creating_the_schema_explains_what_to_do()
    {
        await using var services = CreateServices(PostgresFixture.NewSchemaName());

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => services.GetRequiredService<IBlockFlowStore>().InsertAsync(NewPatient(), Ct));

        Assert.Contains("EnsureBlockFlowSchemaAsync", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Using_an_entity_added_after_the_schema_was_created_explains_what_to_do()
    {
        var schema = PostgresFixture.NewSchemaName();
        await using (var before = postgres.CreateServices(schema, blockFlow => blockFlow.UseKeyProvider(Keys()).AddEntity<Patient>()))
        {
            await before.EnsureBlockFlowSchemaAsync(Ct);
        }

        await using var services = CreateServices(schema);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => services.GetRequiredService<IBlockFlowStore>().InsertAsync(new Order { Id = 1 }, Ct));

        Assert.Contains("EnsureBlockFlowSchemaAsync", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Indexed_properties_get_an_index_with_a_name_postgres_keeps_intact()
    {
        var schema = PostgresFixture.NewSchemaName();
        await using var services = await StartAsync(schema);

        var indexes = await postgres.QueryAsync(
            $"SELECT indexname FROM pg_indexes WHERE schemaname = '{schema}' AND indexname LIKE '%\\_ix\\_%'",
            reader => reader.GetString(0),
            Ct);

        // The name ends in a hash of the indexed expression, so a property whose type changes gets a new index.
        Assert.Single(indexes, name => System.Text.RegularExpressions.Regex.IsMatch(name, "^patient_ix_Clinic_[0-9a-f]{8}$"));
        var longName = Assert.Single(indexes, name => name.StartsWith("long_index_name_ix_", StringComparison.Ordinal));
        Assert.Equal("long_index_name_ix_".Length + 8, longName.Length);
    }

    [Fact]
    public async Task The_generated_script_creates_everything_the_store_needs()
    {
        var schema = PostgresFixture.NewSchemaName();
        await using var services = CreateServices(schema);
        var script = services.GetRequiredService<IBlockFlowSchema>().GenerateScript();

        await postgres.ExecuteAsync(script, Ct);
        await postgres.ExecuteAsync(script, Ct);

        // No EnsureBlockFlowSchemaAsync: the chain key is created on first use.
        var store = services.GetRequiredService<IBlockFlowStore>();
        var patient = NewPatient();
        await store.InsertAsync(patient, Ct);
        AssertSamePatient(patient, await store.FindAsync<Patient>(patient.Id, Ct));
    }

    /// <summary>
    /// Recomputes every entry hash and chain value of a ledger. Phase 3 turns this into the
    /// library's verification API; until then it checks the chain is written correctly.
    /// </summary>
    /// <returns>The number of entries, and how many of them don't verify.</returns>
    private async Task<(int Entries, int Failures)> VerifyChainAsync(ServiceProvider services, string schema, string table)
    {
        var chainKey = await services.GetRequiredService<ChainKeyStore>().GetAsync(Ct);
        var rows = await postgres.QueryAsync(
            "SELECT seq, entity_key::text, version, operation, recorded_at, payload, entry_hash, chain_value " +
            $"FROM \"{schema}\".\"{table}_ledger\" ORDER BY seq",
            reader => new LedgerRow(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetInt32(2),
                (ChangeKind)reader.GetInt16(3),
                reader.GetFieldValue<DateTimeOffset>(4),
                reader.IsDBNull(5) ? null : reader.GetFieldValue<byte[]>(5),
                reader.GetFieldValue<byte[]>(6),
                reader.GetFieldValue<byte[]>(7)),
            Ct);

        var failures = 0;
        var previousChainValue = LedgerHasher.CreateGenesisChainValue();
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            var entryHash = LedgerHasher.ComputeEntryHash(
                schema, table, row.Sequence, row.Key, row.Version, row.Kind, row.RecordedAt, row.Payload);
            var chainValue = LedgerHasher.ComputeChainValue(chainKey, previousChainValue, entryHash);

            if (row.Sequence != index + 1 || !entryHash.AsSpan().SequenceEqual(row.EntryHash) ||
                !chainValue.AsSpan().SequenceEqual(row.ChainValue))
            {
                failures++;
            }

            previousChainValue = row.ChainValue;
        }

        return (rows.Count, failures);
    }

    private sealed record LedgerRow(
        long Sequence,
        string Key,
        int Version,
        ChangeKind Kind,
        DateTimeOffset RecordedAt,
        byte[]? Payload,
        byte[] EntryHash,
        byte[] ChainValue);
}

public sealed class Unregistered
{
    public Guid Id { get; set; }
}
