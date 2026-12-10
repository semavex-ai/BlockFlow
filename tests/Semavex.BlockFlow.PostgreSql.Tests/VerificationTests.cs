using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Semavex.BlockFlow.Security;

namespace Semavex.BlockFlow.PostgreSql.Tests;

/// <summary>
/// The tamper suite. Each test changes the database the way an attacker could, with or without the
/// keys, then checks that verification reports exactly that.
/// </summary>
public sealed class VerificationTests(PostgresFixture postgres) : IDisposable
{
    private static readonly byte[] MasterKey = LocalKeyProvider.GenerateKey();

    private readonly string _schema = PostgresFixture.NewSchemaName();
    private readonly string _anchorDirectory = Path.Combine(Path.GetTempPath(), "blockflow-tests", Guid.NewGuid().ToString("N"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Ledger => $"\"{_schema}\".patient_ledger";

    private string Current => $"\"{_schema}\".patient";

    private string Keys => $"\"{_schema}\".patient_keys";

    public void Dispose()
    {
        if (Directory.Exists(_anchorDirectory))
        {
            Directory.Delete(_anchorDirectory, recursive: true);
        }
    }

    // ---- Healthy data ----

    [Fact]
    public async Task Every_kind_of_change_verifies()
    {
        await using var services = await StartAsync();
        var store = services.GetRequiredService<IBlockFlowStore>();
        var (_, second) = await SeedAsync(store);
        await store.DeleteAsync<Patient>(second.Id, Ct);
        await store.InsertAsync(second, Ct);
        var third = NewPatient("Hedy");
        await store.InsertAsync(third, Ct);
        await store.EraseAsync<Patient>(third.Id, Ct);

        var report = await VerifyAsync();

        Assert.True(report.IsValid, Describe(report));
        Assert.True(report.AnchorConfigured);
        var patients = report.Tables.Single(table => table.Table == "patient");
        Assert.Equal((9L, 3L), (patients.LedgerEntries, patients.Entities));
        Assert.Equal((1L, 1L), report.Tables.Single(table => table.Table == "order") is var orders ? (orders.LedgerEntries, orders.Entities) : default);
    }

    [Fact]
    public async Task An_empty_schema_verifies()
    {
        await (await StartAsync()).DisposeAsync();

        var report = await VerifyAsync();

        Assert.True(report.IsValid, Describe(report));
        Assert.All(report.Tables, table => Assert.Equal(0, table.LedgerEntries));
    }

    [Fact]
    public async Task The_ledger_is_compared_with_every_checkpoint()
    {
        await using var services = await StartAsync();
        var store = services.GetRequiredService<IBlockFlowStore>();
        var auditor = services.GetRequiredService<IBlockFlowAuditor>();
        var (first, _) = await SeedAsync(store);
        var checkpoint = await auditor.CreateCheckpointAsync(Ct);
        await store.UpdateAsync(first, Ct);
        await auditor.CreateCheckpointAsync(Ct);

        var report = await VerifyAsync();

        Assert.True(report.IsValid, Describe(report));
        Assert.Equal(2, report.CheckpointsVerified);
        Assert.All(report.Tables, table => Assert.Equal(2, table.CheckpointEntriesMatched));
        Assert.Equal(["order", "patient"], checkpoint.Entries.Select(entry => entry.Table));
        Assert.Equal([1L, 5L], checkpoint.Entries.Select(entry => entry.Sequence));
    }

    // ---- Attacks on the ledger by someone without the keys ----

    [Fact]
    public async Task A_modified_ledger_entry_is_detected()
    {
        await using var services = await StartAsync();
        await SeedAsync(services.GetRequiredService<IBlockFlowStore>());

        await BypassTriggersAsync($"UPDATE {Ledger} SET payload = set_byte(payload, 30, get_byte(payload, 30) # 1) WHERE seq = 3");

        var finding = Assert.Single((await VerifyAsync()).Findings);
        Assert.Equal((FindingKind.EntryHashMismatch, 3L), (finding.Kind, finding.Sequence));
    }

    [Fact]
    public async Task Reports_can_be_written_as_json_for_logs_and_apis()
    {
        await using var services = await StartAsync();
        await SeedAsync(services.GetRequiredService<IBlockFlowStore>());
        await BypassTriggersAsync($"UPDATE {Ledger} SET payload = set_byte(payload, 30, get_byte(payload, 30) # 1) WHERE seq = 3");

        var json = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(await VerifyAsync()))!;

        Assert.False(json["IsValid"]!.GetValue<bool>());
        Assert.Equal("patient", json["Tables"]![0]!["Table"]!.GetValue<string>());
        Assert.Equal(3, json["Findings"]![0]!["Sequence"]!.GetValue<long>());
    }

    [Fact]
    public async Task A_modified_newest_entry_is_also_reported_as_unreadable()
    {
        await using var services = await StartAsync();
        await SeedAsync(services.GetRequiredService<IBlockFlowStore>());

        await BypassTriggersAsync($"UPDATE {Ledger} SET payload = set_byte(payload, 30, get_byte(payload, 30) # 1) WHERE seq = 5");

        Assert.Equal([FindingKind.EntryHashMismatch, FindingKind.MalformedEntry], Kinds(await VerifyAsync()).Order().ToArray());
    }

    [Fact]
    public async Task A_modified_entry_with_a_recomputed_hash_is_caught_by_the_chain()
    {
        await using var services = await StartAsync();
        await SeedAsync(services.GetRequiredService<IBlockFlowStore>());

        // The entry hash has no key, so anyone can recompute it; the chain value needs the chain key.
        var row = (await ReadLedgerAsync()).Single(row => row.Sequence == 3);
        var payload = (byte[])row.Payload!.Clone();
        payload[30] ^= 1;
        var hash = LedgerHasher.ComputeEntryHash(_schema, "patient", 3, row.Key.ToString("D"), row.Version, row.Kind, row.RecordedAt, payload);
        await BypassTriggersAsync(
            $"UPDATE {Ledger} SET payload = decode('{Convert.ToHexString(payload)}', 'hex'), " +
            $"entry_hash = decode('{Convert.ToHexString(hash)}', 'hex') WHERE seq = 3");

        var finding = Assert.Single((await VerifyAsync()).Findings);
        Assert.Equal((FindingKind.ChainMismatch, 3L), (finding.Kind, finding.Sequence));
    }

    [Fact]
    public async Task A_removed_ledger_entry_is_detected()
    {
        await using var services = await StartAsync();
        await SeedAsync(services.GetRequiredService<IBlockFlowStore>());

        await BypassTriggersAsync($"DELETE FROM {Ledger} WHERE seq = 3");

        var report = await VerifyAsync();
        Assert.Equal(
            [FindingKind.SequenceGap, FindingKind.ChainMismatch, FindingKind.InvalidHistory],
            Kinds(report).Order().ToArray());
    }

    [Fact]
    public async Task Reordered_ledger_entries_are_detected()
    {
        await using var services = await StartAsync();
        await SeedAsync(services.GetRequiredService<IBlockFlowStore>());

        await BypassTriggersAsync(
            $"UPDATE {Ledger} SET seq = -3 WHERE seq = 3; UPDATE {Ledger} SET seq = 3 WHERE seq = 4; UPDATE {Ledger} SET seq = 4 WHERE seq = -3");

        var report = await VerifyAsync();
        var mismatches = report.Findings.Where(finding => finding.Kind == FindingKind.EntryHashMismatch).Select(finding => finding.Sequence);
        Assert.Equal([3L, 4L], mismatches);
    }

    [Fact]
    public async Task Removing_the_newest_entries_is_only_caught_by_a_checkpoint()
    {
        await using var services = await StartAsync();
        var store = services.GetRequiredService<IBlockFlowStore>();
        await SeedAsync(store);
        var third = NewPatient("Hedy");
        await store.InsertAsync(third, Ct);
        await services.GetRequiredService<IBlockFlowAuditor>().CreateCheckpointAsync(Ct);

        // Remove the newest entry and every trace of it: what's left is consistent.
        await BypassTriggersAsync($"DELETE FROM {Ledger} WHERE seq = 6");
        await SqlAsync($"DELETE FROM {Current} WHERE entity_key = '{third.Id}'; DELETE FROM {Keys} WHERE entity_key = '{third.Id}'");

        Assert.True((await VerifyAsync(withAnchor: false)).IsValid);

        var finding = Assert.Single((await VerifyAsync()).Findings);
        Assert.Equal((FindingKind.LedgerTruncated, 6L), (finding.Kind, finding.Sequence));
    }

    // ---- Attacks by someone holding every key ----

    [Fact]
    public async Task A_rewrite_with_the_keys_is_only_caught_by_a_checkpoint()
    {
        await using var services = await StartAsync();
        var (first, _) = await SeedAsync(services.GetRequiredService<IBlockFlowStore>());
        await services.GetRequiredService<IBlockFlowAuditor>().CreateCheckpointAsync(Ct);

        // Change the first version's diagnosis, re-encrypt it, and recompute the whole chain.
        var rows = await ReadLedgerAsync();
        var original = rows[0];
        rows[0] = original with
        {
            Payload = await ReencryptAsync(original, json =>
            {
                json["Diagnosis"] = "Healthy";
                return json;
            }),
        };
        await RewriteLedgerAsync(rows);

        var history = await services.GetRequiredService<IBlockFlowStore>().GetHistoryAsync<Patient>(first.Id, Ct);
        Assert.Equal("Healthy", history[0].Entity!.Diagnosis);

        Assert.True((await VerifyAsync(withAnchor: false)).IsValid);

        var finding = Assert.Single((await VerifyAsync()).Findings);
        Assert.Equal((FindingKind.CheckpointMismatch, 5L), (finding.Kind, finding.Sequence));
    }

    [Fact]
    public async Task Even_with_the_keys_removing_a_version_leaves_a_gap_in_the_entitys_history()
    {
        await using var services = await StartAsync();
        var (first, second) = await SeedAsync(services.GetRequiredService<IBlockFlowStore>());

        // Remove the first patient's second version (entry 3), renumber, rechain, and repoint the current states.
        var rows = (await ReadLedgerAsync()).Where(row => row.Sequence != 3)
            .Select((row, index) => row with { Sequence = index + 1 })
            .ToList();
        await RewriteLedgerAsync(rows);
        await SqlAsync(
            $"UPDATE {Current} SET ledger_seq = 3 WHERE entity_key = '{second.Id}'; " +
            $"UPDATE {Current} SET ledger_seq = 4 WHERE entity_key = '{first.Id}'");

        var finding = Assert.Single((await VerifyAsync()).Findings);
        Assert.Equal(FindingKind.InvalidHistory, finding.Kind);
        Assert.Equal(first.Id, finding.EntityKey);
    }

    // ---- Attacks on the current state ----

    [Fact]
    public async Task An_edited_unencrypted_property_is_detected_by_comparing_contents()
    {
        await using var services = await StartAsync();
        var (first, _) = await SeedAsync(services.GetRequiredService<IBlockFlowStore>());

        await SqlAsync($"UPDATE {Current} SET attributes = jsonb_set(attributes, '{{Clinic}}', '\"south\"') WHERE entity_key = '{first.Id}'");

        var finding = Assert.Single((await VerifyAsync()).Findings);
        Assert.Equal((FindingKind.CurrentStateMismatch, (object)first.Id), (finding.Kind, finding.EntityKey!));

        // The cheaper check only compares versions, so it can't see this.
        Assert.True((await VerifyAsync(new VerificationOptions { CompareCurrentState = false })).IsValid);
    }

    [Fact]
    public async Task A_current_state_rolled_back_to_an_older_version_is_detected()
    {
        await using var services = await StartAsync();
        var store = services.GetRequiredService<IBlockFlowStore>();
        var patient = NewPatient();
        await store.InsertAsync(patient, Ct);
        await SqlAsync($"CREATE TABLE \"{_schema}\".saved AS SELECT * FROM {Current}");
        patient.Diagnosis = "Hypertension";
        await store.UpdateAsync(patient, Ct);

        // Restore the whole earlier row: its ciphertext is genuine, just old. Reads can't tell.
        await SqlAsync(
            $"UPDATE {Current} c SET version = s.version, attributes = s.attributes, secrets = s.secrets, " +
            $"ledger_seq = s.ledger_seq, updated_at = s.updated_at FROM \"{_schema}\".saved s WHERE c.entity_key = s.entity_key");
        Assert.Equal("Flu", (await store.FindAsync<Patient>(patient.Id, Ct))!.Diagnosis);

        var finding = Assert.Single((await VerifyAsync()).Findings);
        Assert.Equal(FindingKind.CurrentStateMismatch, finding.Kind);
    }

    [Fact]
    public async Task A_deleted_current_state_is_detected()
    {
        await using var services = await StartAsync();
        var (first, _) = await SeedAsync(services.GetRequiredService<IBlockFlowStore>());

        await SqlAsync($"DELETE FROM {Current} WHERE entity_key = '{first.Id}'");

        Assert.Equal([FindingKind.CurrentStateMissing], Kinds(await VerifyAsync()));
    }

    [Fact]
    public async Task A_current_state_restored_for_a_deleted_entity_is_detected()
    {
        await using var services = await StartAsync();
        var store = services.GetRequiredService<IBlockFlowStore>();
        var (first, _) = await SeedAsync(store);
        await SqlAsync($"CREATE TABLE \"{_schema}\".saved AS SELECT * FROM {Current} WHERE entity_key = '{first.Id}'");
        await store.DeleteAsync<Patient>(first.Id, Ct);

        await SqlAsync($"INSERT INTO {Current} SELECT * FROM \"{_schema}\".saved");

        Assert.Equal([FindingKind.UnexpectedCurrentState], Kinds(await VerifyAsync()));
    }

    [Fact]
    public async Task Encrypted_properties_copied_from_another_entity_are_detected()
    {
        await using var services = await StartAsync();
        var (first, second) = await SeedAsync(services.GetRequiredService<IBlockFlowStore>());

        await SqlAsync(
            $"UPDATE {Current} SET secrets = (SELECT secrets FROM {Current} WHERE entity_key = '{second.Id}') " +
            $"WHERE entity_key = '{first.Id}'");

        Assert.Equal([FindingKind.CurrentStateMismatch], Kinds(await VerifyAsync()));
    }

    // ---- Attacks on keys ----

    [Fact]
    public async Task A_data_key_destroyed_outside_BlockFlow_is_detected()
    {
        await using var services = await StartAsync();
        var (first, _) = await SeedAsync(services.GetRequiredService<IBlockFlowStore>());

        await SqlAsync($"UPDATE {Keys} SET key_id = NULL, wrapped_key = NULL, erased_at = now() WHERE entity_key = '{first.Id}'");

        Assert.Equal([FindingKind.DataKeyMismatch], Kinds(await VerifyAsync()));
    }

    [Fact]
    public async Task A_deleted_data_key_record_is_detected()
    {
        await using var services = await StartAsync();
        var (first, _) = await SeedAsync(services.GetRequiredService<IBlockFlowStore>());

        await SqlAsync($"DELETE FROM {Keys} WHERE entity_key = '{first.Id}'");

        Assert.Equal([FindingKind.DataKeyMismatch], Kinds(await VerifyAsync()));
    }

    [Fact]
    public async Task A_modified_data_key_is_detected()
    {
        await using var services = await StartAsync();
        var (first, _) = await SeedAsync(services.GetRequiredService<IBlockFlowStore>());

        await SqlAsync($"UPDATE {Keys} SET wrapped_key = set_byte(wrapped_key, 20, get_byte(wrapped_key, 20) # 1) WHERE entity_key = '{first.Id}'");

        Assert.Equal([FindingKind.DataKeyMismatch], Kinds(await VerifyAsync()));
    }

    [Fact]
    public async Task A_deleted_chain_key_is_detected()
    {
        await using var services = await StartAsync();
        await SeedAsync(services.GetRequiredService<IBlockFlowStore>());

        await SqlAsync($"DELETE FROM \"{_schema}\".blockflow_chain_key");

        Assert.Equal([FindingKind.ChainKeyMissing], Kinds(await VerifyAsync()));
    }

    [Fact]
    public async Task A_modified_chain_key_is_detected()
    {
        await using var services = await StartAsync();
        await SeedAsync(services.GetRequiredService<IBlockFlowStore>());

        await SqlAsync($"UPDATE \"{_schema}\".blockflow_chain_key SET wrapped_key = set_byte(wrapped_key, 20, get_byte(wrapped_key, 20) # 1)");

        Assert.Equal([FindingKind.ChainKeyInvalid], Kinds(await VerifyAsync()));
    }

    // The running application has already loaded the chain key; its own verification must still
    // check the one that's stored.

    [Fact]
    public async Task A_chain_key_deleted_while_the_application_runs_is_detected_by_its_own_verification()
    {
        await using var services = await StartAsync();
        await SeedAsync(services.GetRequiredService<IBlockFlowStore>());
        var auditor = services.GetRequiredService<IBlockFlowAuditor>();
        Assert.True((await auditor.VerifyAsync(null, Ct)).IsValid);

        await SqlAsync($"DELETE FROM \"{_schema}\".blockflow_chain_key");

        Assert.Equal([FindingKind.ChainKeyMissing], Kinds(await auditor.VerifyAsync(null, Ct)));
    }

    [Fact]
    public async Task A_chain_key_modified_while_the_application_runs_is_detected_by_its_own_verification()
    {
        await using var services = await StartAsync();
        await SeedAsync(services.GetRequiredService<IBlockFlowStore>());
        var auditor = services.GetRequiredService<IBlockFlowAuditor>();
        Assert.True((await auditor.VerifyAsync(null, Ct)).IsValid);

        await SqlAsync($"UPDATE \"{_schema}\".blockflow_chain_key SET wrapped_key = set_byte(wrapped_key, 20, get_byte(wrapped_key, 20) # 1)");

        Assert.Equal([FindingKind.ChainKeyInvalid], Kinds(await auditor.VerifyAsync(null, Ct)));
    }

    [Fact]
    public async Task A_chain_key_replaced_while_the_application_runs_is_detected_by_its_own_verification()
    {
        await using var services = await StartAsync();
        await SeedAsync(services.GetRequiredService<IBlockFlowStore>());
        var auditor = services.GetRequiredService<IBlockFlowAuditor>();
        Assert.True((await auditor.VerifyAsync(null, Ct)).IsValid);

        // Delete the chain key, then let another instance of the application write: it creates a new one.
        await SqlAsync($"DELETE FROM \"{_schema}\".blockflow_chain_key");
        await using (var otherInstance = CreateServices())
        {
            await otherInstance.GetRequiredService<IBlockFlowStore>().InsertAsync(NewPatient("Hedy"), Ct);
        }

        var report = await auditor.VerifyAsync(null, Ct);

        Assert.False(report.IsValid);
        Assert.Contains(FindingKind.ChainMismatch, Kinds(report));
        Assert.Equal(Kinds(await VerifyAsync()), Kinds(report));
    }

    [Fact]
    public async Task An_unchanged_chain_key_is_not_unwrapped_again_for_each_verification()
    {
        var keyProvider = new CountingKeyProvider(new LocalKeyProvider("test-1", MasterKey));
        await using var services = postgres.CreateServices(_schema, blockFlow =>
            blockFlow.UseKeyProvider(keyProvider).AddEntity<Patient>().AddEntity<Order>());
        await services.EnsureBlockFlowSchemaAsync(Ct);
        await SeedAsync(services.GetRequiredService<IBlockFlowStore>());
        var auditor = services.GetRequiredService<IBlockFlowAuditor>();
        var chainKeyContext = KeyContexts.ChainKey(_schema);

        Assert.True((await auditor.VerifyAsync(null, Ct)).IsValid);
        Assert.True((await auditor.VerifyAsync(null, Ct)).IsValid);

        Assert.Equal(1, keyProvider.Unwraps(chainKeyContext));
    }

    // ---- Attacks on checkpoints ----

    [Fact]
    public async Task A_forged_checkpoint_is_reported_and_ignored()
    {
        await using var services = await StartAsync();
        await SeedAsync(services.GetRequiredService<IBlockFlowStore>());
        var genuine = await services.GetRequiredService<IBlockFlowAuditor>().CreateCheckpointAsync(Ct);

        // Someone who can write to the anchor, but has no keys, plants a checkpoint matching a rewritten ledger.
        var forgedId = CheckpointDocument.NewId(genuine.CreatedAt.AddMinutes(1));
        var json = JsonNode.Parse(await File.ReadAllBytesAsync(CheckpointPath(genuine.Id), Ct))!.AsObject();
        json["id"] = forgedId;
        json["entries"]![1]!["chainValue"] = Convert.ToBase64String(new byte[32]);
        await File.WriteAllTextAsync(CheckpointPath(forgedId), json.ToJsonString(), Ct);

        var report = await VerifyAsync();

        var finding = Assert.Single(report.Findings);
        Assert.Equal((FindingKind.InvalidCheckpoint, forgedId), (finding.Kind, finding.CheckpointId));
        Assert.Equal(1, report.CheckpointsVerified);
    }

    [Fact]
    public async Task A_checkpoint_copied_from_another_schema_is_reported()
    {
        await using var services = await StartAsync();
        await SeedAsync(services.GetRequiredService<IBlockFlowStore>());

        var otherSchema = PostgresFixture.NewSchemaName();
        await using (var other = postgres.CreateServices(otherSchema, blockFlow => blockFlow
            .UseKeyProvider(new LocalKeyProvider("test-1", MasterKey))
            .UseAnchor(new FileSystemAnchor(_anchorDirectory))
            .AddEntity<Patient>()))
        {
            await other.EnsureBlockFlowSchemaAsync(Ct);
            await other.GetRequiredService<IBlockFlowStore>().InsertAsync(NewPatient(), Ct);
            var foreign = await other.GetRequiredService<IBlockFlowAuditor>().CreateCheckpointAsync(Ct);
            Directory.CreateDirectory(Path.Combine(_anchorDirectory, _schema));
            File.Copy(Path.Combine(_anchorDirectory, otherSchema, foreign.Id + ".json"), CheckpointPath(foreign.Id));
        }

        Assert.Equal([FindingKind.InvalidCheckpoint], Kinds(await VerifyAsync()));
    }

    [Fact]
    public async Task Unreadable_documents_in_the_anchor_are_reported()
    {
        await using var services = await StartAsync();
        await SeedAsync(services.GetRequiredService<IBlockFlowStore>());
        Directory.CreateDirectory(Path.Combine(_anchorDirectory, _schema));
        await File.WriteAllTextAsync(CheckpointPath("20261209T101112.345678Z-00000000"), "not a checkpoint", Ct);

        Assert.Equal([FindingKind.InvalidCheckpoint], Kinds(await VerifyAsync()));
    }

    // ---- Reporting and scheduling ----

    [Fact]
    public async Task Findings_beyond_the_limit_are_counted_but_not_listed()
    {
        await using var services = await StartAsync();
        await SeedAsync(services.GetRequiredService<IBlockFlowStore>());

        // Entries 1 to 3 are older versions, so each produces exactly one finding.
        await BypassTriggersAsync($"UPDATE {Ledger} SET payload = set_byte(payload, 30, get_byte(payload, 30) # 1) WHERE seq <= 3");

        var report = await VerifyAsync(new VerificationOptions { MaxFindingsPerTable = 1 });

        Assert.False(report.IsValid);
        Assert.Single(report.Findings);
        Assert.Equal(2, report.Tables.Single(table => table.Table == "patient").UnlistedFindings);
    }

    [Fact]
    public async Task Scheduled_checkpoints_run_in_the_background_and_skip_unchanged_ledgers()
    {
        var anchor = new MemoryAnchor();
        await using var services = postgres.CreateServices(_schema, blockFlow => blockFlow
            .UseKeyProvider(new LocalKeyProvider("test-1", MasterKey))
            .UseAnchor(anchor)
            .CreateCheckpointsEvery(TimeSpan.FromMilliseconds(50))
            .AddEntity<Patient>());
        await services.EnsureBlockFlowSchemaAsync(Ct);
        var store = services.GetRequiredService<IBlockFlowStore>();
        await store.InsertAsync(NewPatient(), Ct);

        var hostedServices = services.GetServices<IHostedService>().ToList();
        foreach (var hostedService in hostedServices)
        {
            await hostedService.StartAsync(Ct);
        }

        try
        {
            await anchor.WaitForCountAsync(1);
            await Task.Delay(TimeSpan.FromMilliseconds(500), Ct);
            Assert.Equal(1, anchor.Count); // nothing changed since

            await store.InsertAsync(NewPatient(), Ct);
            await anchor.WaitForCountAsync(2);
        }
        finally
        {
            foreach (var hostedService in hostedServices)
            {
                await hostedService.StopAsync(Ct);
            }
        }

        var report = await services.GetRequiredService<IBlockFlowAuditor>().VerifyAsync(cancellationToken: Ct);
        Assert.True(report.IsValid, Describe(report));
        Assert.Equal(2, report.CheckpointsVerified);
    }

    // ---- Helpers ----

    private ServiceProvider CreateServices(IBlockFlowAnchor? anchor = null) =>
        postgres.CreateServices(_schema, blockFlow =>
        {
            blockFlow.UseKeyProvider(new LocalKeyProvider("test-1", MasterKey)).AddEntity<Patient>().AddEntity<Order>();
            if (anchor is not null)
            {
                blockFlow.UseAnchor(anchor);
            }
        });

    private async Task<ServiceProvider> StartAsync()
    {
        var services = CreateServices(new FileSystemAnchor(_anchorDirectory));
        await services.EnsureBlockFlowSchemaAsync(Ct);
        return services;
    }

    /// <summary>Verifies with fresh services and no cached keys, the way a separate verification job would.</summary>
    private async Task<VerificationReport> VerifyAsync(VerificationOptions? options = null, bool withAnchor = true)
    {
        await using var services = CreateServices(withAnchor ? new FileSystemAnchor(_anchorDirectory) : null);
        return await services.GetRequiredService<IBlockFlowAuditor>().VerifyAsync(options, Ct);
    }

    /// <summary>Stores two patients and an order: patient ledger entries 1 to 5, order ledger entry 1.</summary>
    private static async Task<(Patient First, Patient Second)> SeedAsync(IBlockFlowStore store)
    {
        var first = NewPatient("Ada");
        var second = NewPatient("Grace");

        await store.InsertAsync(first, Ct);          // 1: first v1
        await store.InsertAsync(second, Ct);         // 2: second v1
        first.Visits = 2;
        await store.UpdateAsync(first, Ct);          // 3: first v2
        second.Visits = 5;
        await store.UpdateAsync(second, Ct);         // 4: second v2
        first.Visits = 3;
        await store.UpdateAsync(first, Ct);          // 5: first v3
        await store.InsertAsync(new Order { Id = 1, Total = 10 }, Ct);

        return (first, second);
    }

    private static Patient NewPatient(string name = "Ada") => new()
    {
        Id = Guid.NewGuid(),
        Clinic = "north",
        Visits = 1,
        Name = name,
        Diagnosis = "Flu",
    };

    private static FindingKind[] Kinds(VerificationReport report) => report.Findings.Select(finding => finding.Kind).ToArray();

    private static string Describe(VerificationReport report) =>
        string.Join(Environment.NewLine, report.Findings.Select(finding => $"{finding.Kind}: {finding.Message}"));

    private string CheckpointPath(string id) => Path.Combine(_anchorDirectory, _schema, id + ".json");

    private Task SqlAsync(string sql) => postgres.ExecuteAsync(sql, Ct);

    /// <summary>A key provider that counts unwraps, as a key management service would bill them.</summary>
    private sealed class CountingKeyProvider(IBlockFlowKeyProvider inner) : IBlockFlowKeyProvider
    {
        private readonly ConcurrentQueue<byte[]> _unwrapContexts = new();

        public int Unwraps(byte[] context) => _unwrapContexts.Count(unwrapped => unwrapped.AsSpan().SequenceEqual(context));

        public ValueTask<WrappedKey> WrapKeyAsync(
            ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> context, CancellationToken cancellationToken = default) =>
            inner.WrapKeyAsync(key, context, cancellationToken);

        public ValueTask<byte[]> UnwrapKeyAsync(
            WrappedKey wrappedKey, ReadOnlyMemory<byte> context, CancellationToken cancellationToken = default)
        {
            _unwrapContexts.Enqueue(context.ToArray());
            return inner.UnwrapKeyAsync(wrappedKey, context, cancellationToken);
        }
    }

    /// <summary>Runs SQL with the ledger's append-only triggers off, as the table's owner can.</summary>
    private Task BypassTriggersAsync(string sql) =>
        SqlAsync($"ALTER TABLE {Ledger} DISABLE TRIGGER USER; {sql}; ALTER TABLE {Ledger} ENABLE TRIGGER USER;");

    private Task<List<LedgerRow>> ReadLedgerAsync() => postgres.QueryAsync(
        $"SELECT seq, entity_key, version, operation, recorded_at, payload FROM {Ledger} ORDER BY seq",
        reader => new LedgerRow(
            reader.GetInt64(0),
            reader.GetGuid(1),
            reader.GetInt32(2),
            (ChangeKind)reader.GetInt16(3),
            reader.GetFieldValue<DateTimeOffset>(4),
            reader.IsDBNull(5) ? null : reader.GetFieldValue<byte[]>(5)),
        Ct);

    /// <summary>Decrypts a ledger payload, changes it, and encrypts it again: possible only with the keys.</summary>
    private async Task<byte[]> ReencryptAsync(LedgerRow row, Func<JsonObject, JsonObject> change)
    {
        var (keyId, wrappedKey) = (await postgres.QueryAsync(
            $"SELECT key_id, wrapped_key FROM {Keys} WHERE entity_key = '{row.Key}'",
            reader => (reader.GetString(0), reader.GetFieldValue<byte[]>(1)),
            Ct)).Single();

        var canonicalKey = row.Key.ToString("D");
        var dataKey = await new LocalKeyProvider("test-1", MasterKey).UnwrapKeyAsync(
            new WrappedKey(keyId, wrappedKey), KeyContexts.DataKey(_schema, "patient", canonicalKey), Ct);
        var context = KeyContexts.LedgerPayload(_schema, "patient", row.Version, canonicalKey);

        var json = JsonNode.Parse(AeadCipher.Decrypt(dataKey, row.Payload, context))!.AsObject();
        return AeadCipher.Encrypt(dataKey, Encoding.UTF8.GetBytes(change(json).ToJsonString()), context);
    }

    /// <summary>
    /// Replaces the patient ledger with <paramref name="rows"/>, every hash and chain value recomputed
    /// with the chain key: what someone holding every key can do.
    /// </summary>
    private async Task RewriteLedgerAsync(IReadOnlyList<LedgerRow> rows)
    {
        byte[] chainKey;
        await using (var services = CreateServices())
        {
            chainKey = await services.GetRequiredService<ChainKeyStore>().GetAsync(Ct);
        }

        await using var dataSource = NpgsqlDataSource.Create(postgres.ConnectionString);
        await using var connection = await dataSource.OpenConnectionAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);

        await using (var command = new NpgsqlCommand($"ALTER TABLE {Ledger} DISABLE TRIGGER USER; DELETE FROM {Ledger}", connection, transaction))
        {
            await command.ExecuteNonQueryAsync(Ct);
        }

        var previousChainValue = LedgerHasher.CreateGenesisChainValue();
        foreach (var row in rows)
        {
            var entryHash = LedgerHasher.ComputeEntryHash(
                _schema, "patient", row.Sequence, row.Key.ToString("D"), row.Version, row.Kind, row.RecordedAt, row.Payload);
            var chainValue = LedgerHasher.ComputeChainValue(chainKey, previousChainValue, entryHash);

            await using var insert = new NpgsqlCommand(
                $"INSERT INTO {Ledger} (seq, entity_key, version, operation, recorded_at, payload, entry_hash, chain_value) " +
                "VALUES ($1, $2, $3, $4, $5, $6, $7, $8)",
                connection,
                transaction)
            {
                Parameters =
                {
                    new() { Value = row.Sequence },
                    new() { Value = row.Key },
                    new() { Value = row.Version },
                    new() { Value = (short)row.Kind },
                    new() { Value = row.RecordedAt },
                    new() { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bytea, Value = (object?)row.Payload ?? DBNull.Value },
                    new() { Value = entryHash },
                    new() { Value = chainValue },
                },
            };
            await insert.ExecuteNonQueryAsync(Ct);

            previousChainValue = chainValue;
        }

        await using (var command = new NpgsqlCommand($"ALTER TABLE {Ledger} ENABLE TRIGGER USER", connection, transaction))
        {
            await command.ExecuteNonQueryAsync(Ct);
        }

        await transaction.CommitAsync(Ct);
    }

    private sealed record LedgerRow(long Sequence, Guid Key, int Version, ChangeKind Kind, DateTimeOffset RecordedAt, byte[]? Payload);

    /// <summary>An in-memory anchor that lets tests wait for checkpoints.</summary>
    private sealed class MemoryAnchor : IBlockFlowAnchor
    {
        private readonly ConcurrentDictionary<string, byte[]> _documents = new(StringComparer.Ordinal);

        public int Count => _documents.Count;

        public Task PublishAsync(string schema, string checkpointId, ReadOnlyMemory<byte> document, CancellationToken cancellationToken = default) =>
            _documents.TryAdd($"{schema}/{checkpointId}", document.ToArray())
                ? Task.CompletedTask
                : throw new InvalidOperationException("Duplicate checkpoint.");

        public async IAsyncEnumerable<AnchoredDocument> ReadAllAsync(
            string schema,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            foreach (var (key, content) in _documents.Where(pair => pair.Key.StartsWith(schema + "/", StringComparison.Ordinal)))
            {
                yield return new AnchoredDocument(key[(schema.Length + 1)..], content);
            }
        }

        public async Task WaitForCountAsync(int count)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            while (Count < count)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
            }
        }
    }
}
