using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Semavex.BlockFlow.Model;
using Semavex.BlockFlow.Security;
using Semavex.BlockFlow.Serialization;
using Semavex.BlockFlow.Storage;

namespace Semavex.BlockFlow;

/// <summary>
/// Implements <see cref="IBlockFlowAuditor"/>. All checks live here, in the core, so every database
/// provider is verified by the same rules; providers only stream rows.
/// </summary>
internal sealed partial class BlockFlowAuditor : IBlockFlowAuditor
{
    private readonly BlockFlowModel _model;
    private readonly IBlockFlowStorage _storage;
    private readonly IBlockFlowKeyProvider _keyProvider;
    private readonly ChainKeyStore _chainKeys;
    private readonly TimeProvider _timeProvider;
    private readonly IBlockFlowAnchor? _anchor;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _checkpointGate = new(1, 1);
    private string? _lastCheckpointedHeads;

    // The anchor and logging are optional: verification works without them.
    public BlockFlowAuditor(
        BlockFlowModel model,
        IBlockFlowStorage storage,
        IBlockFlowKeyProvider keyProvider,
        ChainKeyStore chainKeys,
        TimeProvider timeProvider,
        IBlockFlowAnchor? anchor = null,
        ILogger<BlockFlowAuditor>? logger = null)
    {
        _model = model;
        _storage = storage;
        _keyProvider = keyProvider;
        _chainKeys = chainKeys;
        _timeProvider = timeProvider;
        _anchor = anchor;
        _logger = logger ?? (ILogger)NullLogger.Instance;
    }

    public async Task<Checkpoint> CreateCheckpointAsync(CancellationToken cancellationToken = default) =>
        (await CreateCheckpointAsync(skipIfUnchanged: false, cancellationToken).ConfigureAwait(false))!;

    /// <summary>
    /// Creates a checkpoint. With <paramref name="skipIfUnchanged"/>, returns <see langword="null"/>
    /// instead when no ledger changed since the last checkpoint this instance created, or all are empty.
    /// </summary>
    internal async Task<Checkpoint?> CreateCheckpointAsync(bool skipIfUnchanged, CancellationToken cancellationToken)
    {
        if (_anchor is null)
        {
            throw new InvalidOperationException(
                "No anchor is configured, so checkpoints can't be stored. Call UseAnchor(...) inside AddBlockFlow(...).");
        }

        await _checkpointGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var chainKey = await _chainKeys.GetAsync(cancellationToken).ConfigureAwait(false);

            var entries = new List<CheckpointEntry>();
            foreach (var entity in _model.Entities.OrderBy(entity => entity.TableName, StringComparer.Ordinal))
            {
                var head = await _storage.ReadHeadAsync(entity, cancellationToken).ConfigureAwait(false);
                if (head.Sequence > 0)
                {
                    entries.Add(new CheckpointEntry(entity.TableName, head.Sequence, head.ChainValue));
                }
            }

            var heads = string.Join(";", entries.Select(entry => $"{entry.Table}:{entry.Sequence}"));
            if (skipIfUnchanged && (entries.Count == 0 || heads == _lastCheckpointedHeads))
            {
                return null;
            }

            var createdAt = HashEncoding.TruncateToMicroseconds(_timeProvider.GetUtcNow());
            var checkpoint = new Checkpoint(CheckpointDocument.NewId(createdAt), _model.Schema, createdAt, entries);

            await _anchor.PublishAsync(
                _model.Schema,
                checkpoint.Id,
                CheckpointDocument.Serialize(checkpoint, chainKey),
                cancellationToken).ConfigureAwait(false);

            _lastCheckpointedHeads = heads;
            LogCheckpointCreated(_logger, checkpoint.Id, _model.Schema, entries.Count);
            return checkpoint;
        }
        finally
        {
            _checkpointGate.Release();
        }
    }

    public async Task<VerificationReport> VerifyAsync(
        VerificationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new VerificationOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxFindingsPerTable, 1, nameof(options));

        var startedAt = _timeProvider.GetUtcNow();
        var findings = new List<VerificationFinding>();

        byte[]? chainKey = null;
        try
        {
            // The stored key, not the one this process cached: it may have been deleted or replaced since.
            chainKey = await _chainKeys.ReadStoredAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DataIntegrityException exception)
        {
            findings.Add(new VerificationFinding(FindingKind.ChainKeyInvalid, null, exception.Message));
        }

        var chainKeyIsInvalid = findings.Count > 0;
        var checkpoints = await ReadCheckpointsAsync(chainKey, findings, cancellationToken).ConfigureAwait(false);

        var tables = new List<TableVerification>();
        foreach (var entity in _model.Entities)
        {
            var tableFindings = new FindingList(options.MaxFindingsPerTable);
            var result = await VerifyTableAsync(entity, chainKey, checkpoints, options, tableFindings, cancellationToken)
                .ConfigureAwait(false);

            tables.Add(result);
            findings.AddRange(tableFindings.Listed);
        }

        if (chainKey is null && !chainKeyIsInvalid && tables.Any(table => table.LedgerEntries > 0))
        {
            findings.Insert(0, new VerificationFinding(
                FindingKind.ChainKeyMissing,
                null,
                $"The chain key of schema '{_model.Schema}' is missing although ledgers have entries: it was deleted " +
                "outside BlockFlow. Chain values couldn't be checked."));
        }

        var report = new VerificationReport(
            startedAt,
            _timeProvider.GetUtcNow(),
            _anchor is not null,
            checkpoints.Count,
            tables,
            findings);

        if (report.IsValid)
        {
            LogVerified(_logger, _model.Schema, tables.Sum(table => table.LedgerEntries), checkpoints.Count);
        }
        else
        {
            LogVerificationFailed(_logger, _model.Schema, findings.Count + tables.Sum(table => table.UnlistedFindings));
        }

        return report;
    }

    /// <summary>Reads the anchor's checkpoints, reporting any that are unreadable, foreign, forged or tampered with.</summary>
    private async Task<List<Checkpoint>> ReadCheckpointsAsync(
        byte[]? chainKey,
        List<VerificationFinding> findings,
        CancellationToken cancellationToken)
    {
        var checkpoints = new List<Checkpoint>();
        if (_anchor is null)
        {
            return checkpoints;
        }

        await foreach (var document in _anchor.ReadAllAsync(_model.Schema, cancellationToken).ConfigureAwait(false))
        {
            if (document.WasModified)
            {
                findings.Add(new VerificationFinding(
                    FindingKind.CheckpointModified,
                    null,
                    $"Someone tried to replace or delete checkpoint '{document.CheckpointId}'. Its original version is still used.")
                {
                    CheckpointId = document.CheckpointId,
                });
            }

            ParsedCheckpoint parsed;
            try
            {
                parsed = CheckpointDocument.Parse(document.Content);
            }
            catch (FormatException exception)
            {
                findings.Add(InvalidCheckpoint(document.CheckpointId, $"it can't be read: {exception.Message}"));
                continue;
            }

            if (parsed.Checkpoint.Id != document.CheckpointId || parsed.Checkpoint.Schema != _model.Schema)
            {
                findings.Add(InvalidCheckpoint(document.CheckpointId, "it belongs to another checkpoint or schema"));
                continue;
            }

            // Without the chain key a checkpoint can't be authenticated, but it can still be compared
            // with the ledger: that needs no key.
            if (chainKey is not null && !CheckpointDocument.IsAuthentic(parsed, chainKey))
            {
                findings.Add(InvalidCheckpoint(document.CheckpointId, "it isn't authentic: it wasn't created by BlockFlow with this schema's keys"));
                continue;
            }

            checkpoints.Add(parsed.Checkpoint);
        }

        return checkpoints;

        static VerificationFinding InvalidCheckpoint(string id, string reason) =>
            new(FindingKind.InvalidCheckpoint, null, $"Checkpoint '{id}' was ignored because {reason}.") { CheckpointId = id };
    }

    private async Task<TableVerification> VerifyTableAsync(
        EntityModel entity,
        byte[]? chainKey,
        List<Checkpoint> checkpoints,
        VerificationOptions options,
        FindingList findings,
        CancellationToken cancellationToken)
    {
        var session = await _storage.BeginReadAsync(entity, cancellationToken).ConfigureAwait(false);
        await using (session.ConfigureAwait(false))
        {
            var checkpointEntries = checkpoints
                .SelectMany(checkpoint => checkpoint.Entries
                    .Where(entry => entry.Table == entity.TableName)
                    .Select(entry => (Entry: entry, CheckpointId: checkpoint.Id)))
                .OrderBy(pair => pair.Entry.Sequence);

            var (ledgerEntries, checkpointEntriesMatched) = await VerifyLedgerAsync(
                session, entity, chainKey, new Queue<(CheckpointEntry, string)>(checkpointEntries), findings, cancellationToken)
                .ConfigureAwait(false);

            var entities = await VerifyHistoriesAsync(session, entity, findings, cancellationToken).ConfigureAwait(false);

            await foreach (var snapshot in session.ReadSnapshotsAsync(cancellationToken).ConfigureAwait(false))
            {
                await VerifySnapshotAsync(entity, snapshot, options, findings, cancellationToken).ConfigureAwait(false);
            }

            return new TableVerification(
                entity.ClrType,
                entity.TableName,
                ledgerEntries,
                entities,
                checkpointEntriesMatched,
                findings.Unlisted);
        }
    }

    /// <summary>Checks every entry's hash, the chain linking them, and the checkpoints, in sequence order.</summary>
    private async Task<(long Entries, int CheckpointEntriesMatched)> VerifyLedgerAsync(
        IStorageReadSession session,
        EntityModel entity,
        byte[]? chainKey,
        Queue<(CheckpointEntry Entry, string CheckpointId)> checkpointEntries,
        FindingList findings,
        CancellationToken cancellationToken)
    {
        var table = entity.TableName;
        long entries = 0;
        long expectedSequence = 1;
        var matched = 0;
        var previousChainValue = LedgerHasher.CreateGenesisChainValue();

        await foreach (var record in session.ReadLedgerAsync(cancellationToken).ConfigureAwait(false))
        {
            entries++;
            var sequence = record.Sequence;

            if (sequence != expectedSequence)
            {
                findings.Add(new VerificationFinding(
                    FindingKind.SequenceGap,
                    table,
                    sequence > expectedSequence
                        ? $"Ledger entries {expectedSequence} to {sequence - 1} are missing."
                        : $"Ledger entry {sequence} is out of order: it follows entry {expectedSequence - 1}.")
                {
                    Sequence = sequence,
                });
            }

            if (!Enum.IsDefined(record.Kind) || (record.Payload is null) != (record.Kind is ChangeKind.Delete or ChangeKind.Erase))
            {
                findings.Add(new VerificationFinding(
                    FindingKind.MalformedEntry,
                    table,
                    $"Ledger entry {sequence} has kind {(int)record.Kind} and {(record.Payload is null ? "no" : "a")} payload, which don't belong together.")
                {
                    Sequence = sequence,
                    EntityKey = record.EntityKey,
                });
            }

            var entryHash = LedgerHasher.ComputeEntryHash(
                _model.Schema, table, sequence, EntityModel.FormatKey(record.EntityKey), record.Version, record.Kind,
                record.RecordedAt, record.Payload);

            if (!CryptographicOperations.FixedTimeEquals(entryHash, record.EntryHash))
            {
                findings.Add(new VerificationFinding(
                    FindingKind.EntryHashMismatch,
                    table,
                    $"Ledger entry {sequence} was modified: its content doesn't match its hash.")
                {
                    Sequence = sequence,
                    EntityKey = record.EntityKey,
                });
            }

            // Chained from the stored values, so each modified entry is reported on its own rather than
            // breaking everything after it.
            if (chainKey is not null &&
                !CryptographicOperations.FixedTimeEquals(
                    LedgerHasher.ComputeChainValue(chainKey, previousChainValue, record.EntryHash), record.ChainValue))
            {
                findings.Add(new VerificationFinding(
                    FindingKind.ChainMismatch,
                    table,
                    $"Ledger entry {sequence} doesn't chain from the entry before it: one of them was modified, replaced or removed.")
                {
                    Sequence = sequence,
                    EntityKey = record.EntityKey,
                });
            }

            while (checkpointEntries.Count > 0 && checkpointEntries.Peek().Entry.Sequence <= sequence)
            {
                var (entry, checkpointId) = checkpointEntries.Dequeue();
                if (entry.Sequence < sequence)
                {
                    findings.Add(CheckpointFinding(
                        FindingKind.CheckpointMismatch,
                        $"Ledger entry {entry.Sequence}, recorded by checkpoint '{checkpointId}', is missing.",
                        entry.Sequence,
                        checkpointId));
                }
                else if (!entry.ChainValue.Span.SequenceEqual(record.ChainValue))
                {
                    findings.Add(CheckpointFinding(
                        FindingKind.CheckpointMismatch,
                        $"Ledger entry {sequence} differs from what checkpoint '{checkpointId}' recorded: history up to it was rewritten.",
                        sequence,
                        checkpointId));
                }
                else
                {
                    matched++;
                }
            }

            previousChainValue = record.ChainValue;
            expectedSequence = Math.Max(expectedSequence, sequence + 1);
        }

        while (checkpointEntries.Count > 0)
        {
            var (entry, checkpointId) = checkpointEntries.Dequeue();
            findings.Add(CheckpointFinding(
                FindingKind.LedgerTruncated,
                $"Checkpoint '{checkpointId}' recorded {entry.Sequence} ledger entries, but the ledger ends at entry " +
                $"{expectedSequence - 1}: newer entries were removed.",
                entry.Sequence,
                checkpointId));
        }

        return (entries, matched);

        VerificationFinding CheckpointFinding(FindingKind kind, string message, long sequence, string checkpointId) =>
            new(kind, entity.TableName, message) { Sequence = sequence, CheckpointId = checkpointId };
    }

    /// <summary>Checks that each entity's versions are consecutive and its changes in a possible order.</summary>
    private static async Task<long> VerifyHistoriesAsync(
        IStorageReadSession session,
        EntityModel entity,
        FindingList findings,
        CancellationToken cancellationToken)
    {
        long entities = 0;
        object? entityKey = null;
        var expectedVersion = 1;
        ChangeKind? previousKind = null;

        await foreach (var entry in session.ReadHistoriesAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!Equals(entry.EntityKey, entityKey))
            {
                entityKey = entry.EntityKey;
                entities++;
                expectedVersion = 1;
                previousKind = null;
            }

            string? problem = null;
            if (entry.Version != expectedVersion)
            {
                problem = $"version {entry.Version} follows version {expectedVersion - 1}: versions are missing or duplicated.";
            }
            else if (!IsValidTransition(previousKind, entry.Kind))
            {
                problem = previousKind is null
                    ? $"its history starts with {entry.Kind} instead of Insert."
                    : $"{entry.Kind} can't follow {previousKind}.";
            }

            if (problem is not null)
            {
                findings.Add(new VerificationFinding(
                    FindingKind.InvalidHistory,
                    entity.TableName,
                    $"{entity.ClrType.Name} '{entry.EntityKey}' has an invalid history: {problem}")
                {
                    Sequence = entry.Sequence,
                    EntityKey = entry.EntityKey,
                });
            }

            expectedVersion = entry.Version + 1;
            previousKind = entry.Kind;
        }

        return entities;
    }

    private static bool IsValidTransition(ChangeKind? previous, ChangeKind next) => (previous, next) switch
    {
        (null, ChangeKind.Insert) => true,
        (ChangeKind.Insert or ChangeKind.Update, ChangeKind.Update or ChangeKind.Delete or ChangeKind.Erase) => true,
        (ChangeKind.Delete, ChangeKind.Insert or ChangeKind.Erase) => true,
        _ => false,
    };

    /// <summary>Checks an entity's current state and data key against its latest ledger entry.</summary>
    private async Task VerifySnapshotAsync(
        EntityModel entity,
        EntitySnapshot snapshot,
        VerificationOptions options,
        FindingList findings,
        CancellationToken cancellationToken)
    {
        var (key, latest, current, dataKey) = (snapshot.EntityKey, snapshot.Latest, snapshot.Current, snapshot.DataKey);
        var name = $"{entity.ClrType.Name} '{key}'";

        if (latest is null)
        {
            if (current is not null)
            {
                Add(FindingKind.UnexpectedCurrentState, $"{name} has a current state but no history in the ledger.");
            }

            if (dataKey is not null)
            {
                Add(FindingKind.DataKeyMismatch, $"{name} has a data key but no history in the ledger.");
            }

            return;
        }

        var dataKeyIsUsable = false;
        if (dataKey is null)
        {
            Add(FindingKind.DataKeyMismatch, $"The data key record of {name} is missing.");
        }
        else if (dataKey.IsErased != (latest.Kind == ChangeKind.Erase))
        {
            Add(
                FindingKind.DataKeyMismatch,
                dataKey.IsErased
                    ? $"The data key of {name} was destroyed, but the entity was never erased."
                    : $"{name} was erased, but its data key still exists.");
        }
        else if (!dataKey.IsErased)
        {
            dataKeyIsUsable = dataKey.MasterKeyId is not null && dataKey.WrappedKey is not null;
            if (!dataKeyIsUsable)
            {
                Add(FindingKind.DataKeyMismatch, $"The data key record of {name} is incomplete.");
            }
        }

        if (latest.Kind is not (ChangeKind.Insert or ChangeKind.Update))
        {
            if (current is not null)
            {
                Add(FindingKind.UnexpectedCurrentState, $"{name} has a current state, but its latest change was {latest.Kind}.");
            }

            return;
        }

        if (current is null)
        {
            Add(FindingKind.CurrentStateMissing, $"{name} has no current state, although its latest change was {latest.Kind}.");
        }
        else if (current.Version != latest.Version || current.LedgerSequence != latest.Sequence)
        {
            Add(
                FindingKind.CurrentStateMismatch,
                $"The current state of {name} is version {current.Version} (ledger entry {current.LedgerSequence}), " +
                $"but its latest version is {latest.Version} (ledger entry {latest.Sequence}).");
        }
        else if (options.CompareCurrentState && dataKeyIsUsable && snapshot.LatestPayload is not null)
        {
            var problem = await CompareContentAsync(entity, key, snapshot.LatestPayload, current, dataKey!, cancellationToken)
                .ConfigureAwait(false);

            if (problem is not null)
            {
                Add(problem.Value.Kind, $"{name}: {problem.Value.Message}");
            }
        }

        void Add(FindingKind kind, string message) =>
            findings.Add(new VerificationFinding(kind, entity.TableName, message) { Sequence = latest?.Sequence, EntityKey = key });
    }

    /// <summary>Decrypts the latest ledger entry and the current state, and compares their contents.</summary>
    private async Task<(FindingKind Kind, string Message)?> CompareContentAsync(
        EntityModel entity,
        object key,
        byte[] latestPayload,
        CurrentRecord current,
        DataKeyRecord dataKeyRecord,
        CancellationToken cancellationToken)
    {
        var canonicalKey = EntityModel.FormatKey(key);
        var table = entity.TableName;

        byte[] dataKey;
        try
        {
            dataKey = await _keyProvider.UnwrapKeyAsync(
                new WrappedKey(dataKeyRecord.MasterKeyId!, dataKeyRecord.WrappedKey!),
                KeyContexts.DataKey(_model.Schema, table, canonicalKey),
                cancellationToken).ConfigureAwait(false);
        }
        catch (CryptographicException)
        {
            return (FindingKind.DataKeyMismatch, "its data key can't be decrypted: it was modified or replaced.");
        }

        try
        {
            JsonObject expected;
            try
            {
                var payload = AeadCipher.Decrypt(
                    dataKey, latestPayload, KeyContexts.LedgerPayload(_model.Schema, table, current.Version, canonicalKey));
                expected = JsonNode.Parse(payload)!.AsObject();
            }
            catch (Exception exception) when (exception is CryptographicException or JsonException or InvalidOperationException)
            {
                return (FindingKind.MalformedEntry, "its latest ledger entry can't be decrypted with its data key.");
            }

            expected.Remove(entity.Key.JsonName);

            JsonObject actual;
            try
            {
                actual = JsonNode.Parse(current.Attributes)!.AsObject();
                if (current.Secrets is not null)
                {
                    var secrets = AeadCipher.Decrypt(
                        dataKey, current.Secrets, KeyContexts.CurrentSecrets(_model.Schema, table, current.Version, canonicalKey));

                    foreach (var (name, value) in JsonNode.Parse(secrets)!.AsObject().ToList())
                    {
                        if (!actual.TryAdd(name, value?.DeepClone()))
                        {
                            return (FindingKind.CurrentStateMismatch, $"'{name}' is stored both encrypted and unencrypted.");
                        }
                    }
                }
            }
            catch (CryptographicException)
            {
                return (FindingKind.CurrentStateMismatch,
                    "its encrypted properties fail authentication: they were modified or copied from elsewhere.");
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException)
            {
                return (FindingKind.CurrentStateMismatch, "its current state isn't valid JSON.");
            }

            return JsonEquivalence.AreEquivalent(expected, actual)
                ? null
                : (FindingKind.CurrentStateMismatch,
                    "its current state differs from its latest ledger entry: it was modified outside BlockFlow.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dataKey);
        }
    }

    [LoggerMessage(EventId = 2001, Level = LogLevel.Information, Message = "Created BlockFlow checkpoint {CheckpointId} of schema '{Schema}' covering {TableCount} ledgers")]
    private static partial void LogCheckpointCreated(ILogger logger, string checkpointId, string schema, int tableCount);

    [LoggerMessage(EventId = 2002, Level = LogLevel.Information, Message = "BlockFlow schema '{Schema}' verified: {EntryCount} ledger entries, {CheckpointCount} checkpoints")]
    private static partial void LogVerified(ILogger logger, string schema, long entryCount, int checkpointCount);

    [LoggerMessage(EventId = 2003, Level = LogLevel.Warning, Message = "BlockFlow schema '{Schema}' failed verification with {FindingCount} findings")]
    private static partial void LogVerificationFailed(ILogger logger, string schema, long findingCount);

    /// <summary>Collects one table's findings, listing up to a limit and counting the rest.</summary>
    private sealed class FindingList(int max)
    {
        public List<VerificationFinding> Listed { get; } = [];

        public long Unlisted { get; private set; }

        public void Add(VerificationFinding finding)
        {
            if (Listed.Count < max)
            {
                Listed.Add(finding);
            }
            else
            {
                Unlisted++;
            }
        }
    }
}
