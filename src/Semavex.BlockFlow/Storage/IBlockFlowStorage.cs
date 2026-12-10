using Semavex.BlockFlow.Model;

namespace Semavex.BlockFlow.Storage;

// The contract between the core and a database provider. It stays internal until a second
// provider exists, so it can still change without breaking anyone.
//
// Providers only move bytes: all encryption, hashing and chaining happens in the core, so every
// provider produces identical, verifiable ledgers.

/// <summary>Database access for one BlockFlow schema.</summary>
internal interface IBlockFlowStorage
{
    Task<CurrentRecord?> ReadCurrentAsync(EntityModel entity, object key, CancellationToken cancellationToken);

    Task<IReadOnlyList<LedgerRecord>> ReadLedgerAsync(EntityModel entity, object key, CancellationToken cancellationToken);

    Task<DataKeyRecord?> ReadDataKeyAsync(EntityModel entity, object key, CancellationToken cancellationToken);

    Task<ChainKeyRecord?> ReadChainKeyAsync(CancellationToken cancellationToken);

    /// <summary>Stores <paramref name="candidate"/> unless a chain key exists, then returns the stored one.</summary>
    Task<ChainKeyRecord> CreateChainKeyAsync(ChainKeyRecord candidate, CancellationToken cancellationToken);

    /// <summary>
    /// Starts a transaction that holds the entity table's write lock until it ends, so writes to one
    /// table happen one at a time and its ledger sequence has no gaps.
    /// </summary>
    Task<IStorageWriteSession> BeginWriteAsync(EntityModel entity, CancellationToken cancellationToken);

    /// <summary>The last ledger entry, or sequence 0 with the genesis chain value when the ledger is empty.</summary>
    Task<LedgerHead> ReadHeadAsync(EntityModel entity, CancellationToken cancellationToken);

    /// <summary>
    /// Starts a read-only transaction on one consistent snapshot of an entity's tables, for
    /// verification. Writes can continue meanwhile; they just aren't seen. Never joins a transaction.
    /// </summary>
    Task<IStorageReadSession> BeginReadAsync(EntityModel entity, CancellationToken cancellationToken);

    /// <summary>The current states matching a query, in its order, with their data keys when needed.</summary>
    Task<IReadOnlyList<QueryRow>> QueryAsync(EntityModel entity, QuerySpec query, CancellationToken cancellationToken);

    /// <summary>How many current states a query matches, within its page.</summary>
    Task<long> CountAsync(EntityModel entity, QuerySpec query, CancellationToken cancellationToken);

    /// <summary>
    /// Storage that reads and writes inside the application's transaction. Its write sessions don't
    /// commit: they undo their own changes if they fail, and otherwise leave the transaction to the
    /// caller. Chain keys are still read and created outside it.
    /// </summary>
    /// <exception cref="ArgumentException">The transaction isn't one of this provider's.</exception>
    IBlockFlowStorage WithTransaction(System.Data.Common.DbTransaction transaction);
}

/// <summary>A read-only snapshot of one entity table. Enumerate one stream at a time.</summary>
internal interface IStorageReadSession : IAsyncDisposable
{
    /// <summary>Every ledger entry, in sequence order.</summary>
    IAsyncEnumerable<LedgerRecord> ReadLedgerAsync(CancellationToken cancellationToken);

    /// <summary>Every ledger entry without its payload, grouped by entity and in version order within each.</summary>
    IAsyncEnumerable<LedgerEntryInfo> ReadHistoriesAsync(CancellationToken cancellationToken);

    /// <summary>
    /// One row per entity key found in any of the entity's tables: its latest ledger entry, current
    /// state and data key, each missing if absent. In any order.
    /// </summary>
    IAsyncEnumerable<EntitySnapshot> ReadSnapshotsAsync(CancellationToken cancellationToken);
}

/// <summary>A write transaction on one entity table. Disposing without committing rolls back.</summary>
internal interface IStorageWriteSession : IAsyncDisposable
{
    /// <summary>The last ledger entry, or sequence 0 with the genesis chain value when the ledger is empty.</summary>
    Task<LedgerHead> ReadHeadAsync(CancellationToken cancellationToken);

    Task<EntityState> ReadEntityStateAsync(object key, CancellationToken cancellationToken);

    Task AppendAsync(LedgerRecord record, CancellationToken cancellationToken);

    /// <summary>Inserts or replaces the entity's current state.</summary>
    Task WriteCurrentAsync(CurrentRecord record, CancellationToken cancellationToken);

    Task DeleteCurrentAsync(object key, CancellationToken cancellationToken);

    Task InsertDataKeyAsync(DataKeyRecord record, CancellationToken cancellationToken);

    /// <summary>Destroys the wrapped data key, keeping a record of when.</summary>
    Task EraseDataKeyAsync(object key, DateTimeOffset erasedAt, CancellationToken cancellationToken);

    /// <summary>Commits the transaction, or, in a joined transaction, keeps the session's changes in it.</summary>
    Task CommitAsync(CancellationToken cancellationToken);
}

/// <summary>One row of an entity's append-only ledger.</summary>
internal sealed record LedgerRecord(
    long Sequence,
    object EntityKey,
    int Version,
    ChangeKind Kind,
    DateTimeOffset RecordedAt,
    byte[]? Payload,
    byte[] EntryHash,
    byte[] ChainValue);

/// <summary>An entity's current state: unencrypted attributes as JSON, encrypted properties as ciphertext.</summary>
internal sealed record CurrentRecord(
    object EntityKey,
    int Version,
    string Attributes,
    byte[]? Secrets,
    long LedgerSequence,
    DateTimeOffset UpdatedAt);

/// <summary>An entity's wrapped data key. After erasure only the timestamps remain.</summary>
internal sealed record DataKeyRecord(
    object EntityKey,
    string? MasterKeyId,
    byte[]? WrappedKey,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ErasedAt)
{
    public bool IsErased => ErasedAt is not null;
}

/// <summary>The schema's wrapped chain key.</summary>
internal sealed record ChainKeyRecord(string MasterKeyId, byte[] WrappedKey);

internal sealed record LedgerHead(long Sequence, byte[] ChainValue);

/// <summary>What a write needs to know about an entity, read inside the write transaction.</summary>
internal sealed record EntityState(CurrentRecord? Current, int LastVersion, DataKeyRecord? DataKey);

/// <summary>A ledger entry's metadata, without the payload.</summary>
internal sealed record LedgerEntryInfo(object EntityKey, long Sequence, int Version, ChangeKind Kind, bool HasPayload);

/// <summary>Everything stored about one entity key.</summary>
internal sealed record EntitySnapshot(
    object EntityKey,
    LedgerEntryInfo? Latest,
    byte[]? LatestPayload,
    CurrentRecord? Current,
    DataKeyRecord? DataKey);
