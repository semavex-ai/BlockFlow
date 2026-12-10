using System.Data.Common;
using System.Security.Cryptography;
using Semavex.BlockFlow.Model;
using Semavex.BlockFlow.Querying;
using Semavex.BlockFlow.Security;
using Semavex.BlockFlow.Serialization;
using Semavex.BlockFlow.Storage;

namespace Semavex.BlockFlow;

/// <summary>
/// Implements <see cref="IBlockFlowStore"/>: encrypts, hashes and chains every change in the core,
/// so every database provider stores identical, verifiable ledgers.
/// </summary>
/// <remarks>
/// <para>Each entity has its own random data key, wrapped by the master key. It encrypts:</para>
/// <list type="bullet">
/// <item>the whole entity in every ledger entry, so the ledger reveals nothing once the key is destroyed;</item>
/// <item>the [Encrypted] properties in the current-state table. The other properties stay queryable there.</item>
/// </list>
/// </remarks>
internal sealed class BlockFlowStore(
    BlockFlowModel model,
    IBlockFlowStorage storage,
    IBlockFlowKeyProvider keyProvider,
    ChainKeyStore chainKeys,
    TimeProvider timeProvider,
    EntitySerializer serializer) : IBlockFlowStore
{
    private const int DataKeySize = AeadCipher.KeySize;

    public async Task<ChangeReceipt> InsertAsync<TEntity>(TEntity entity, CancellationToken cancellationToken = default)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(entity);

        var entityModel = model.GetEntity(typeof(TEntity));
        var key = entityModel.GetKey(entity);
        var serialized = serializer.Serialize(entityModel, entity);
        var chainKey = await chainKeys.GetAsync(cancellationToken).ConfigureAwait(false);

        // Wrap a fresh data key before taking the table's write lock, so a slow key service
        // doesn't hold up other writers. It's discarded if the entity already has one.
        var newDataKey = RandomNumberGenerator.GetBytes(DataKeySize);
        byte[]? existingDataKey = null;
        try
        {
            var wrapped = await keyProvider.WrapKeyAsync(newDataKey, DataKeyContext(entityModel, key), cancellationToken)
                .ConfigureAwait(false);

            var session = await storage.BeginWriteAsync(entityModel, cancellationToken).ConfigureAwait(false);
            await using (session.ConfigureAwait(false))
            {
                var state = await session.ReadEntityStateAsync(key, cancellationToken).ConfigureAwait(false);
                if (state.Current is not null)
                {
                    throw new EntityAlreadyExistsException(typeof(TEntity), key);
                }

                var recordedAt = Now();
                byte[] dataKey;

                if (state.DataKey is null)
                {
                    await session.InsertDataKeyAsync(
                        new DataKeyRecord(key, wrapped.KeyId, wrapped.Ciphertext.ToArray(), recordedAt, ErasedAt: null),
                        cancellationToken).ConfigureAwait(false);
                    dataKey = newDataKey;
                }
                else if (state.DataKey.IsErased)
                {
                    throw new EntityErasedException(typeof(TEntity), key);
                }
                else
                {
                    // Inserting again after a delete keeps the original data key, so the whole
                    // history stays readable, and erasable, as one.
                    existingDataKey = await UnwrapDataKeyAsync(entityModel, key, state.DataKey, cancellationToken)
                        .ConfigureAwait(false);
                    dataKey = existingDataKey;
                }

                var receipt = await WriteVersionAsync(
                    session, entityModel, key, state.LastVersion + 1, ChangeKind.Insert,
                    serialized, dataKey, chainKey, recordedAt, cancellationToken).ConfigureAwait(false);

                await session.CommitAsync(cancellationToken).ConfigureAwait(false);
                entityModel.SetVersion(entity, receipt.Version);
                return receipt;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(newDataKey);
            Zero(existingDataKey);
        }
    }

    public async Task<ChangeReceipt> UpdateAsync<TEntity>(TEntity entity, CancellationToken cancellationToken = default)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(entity);

        var entityModel = model.GetEntity(typeof(TEntity));
        var key = entityModel.GetKey(entity);
        var expectedVersion = entityModel.GetExpectedVersion(entity);
        var serialized = serializer.Serialize(entityModel, entity);
        var chainKey = await chainKeys.GetAsync(cancellationToken).ConfigureAwait(false);

        var session = await storage.BeginWriteAsync(entityModel, cancellationToken).ConfigureAwait(false);
        await using (session.ConfigureAwait(false))
        {
            var state = await session.ReadEntityStateAsync(key, cancellationToken).ConfigureAwait(false);
            if (state.Current is null)
            {
                throw NotFoundOrErased(typeof(TEntity), key, state.DataKey);
            }

            // Checked under the table's write lock, so no other write can slip in between.
            if (expectedVersion is not null && expectedVersion != state.Current.Version)
            {
                throw new ConcurrencyConflictException(typeof(TEntity), key, expectedVersion.Value, state.Current.Version);
            }

            var dataKey = await RequireDataKeyAsync(entityModel, key, state.DataKey, cancellationToken).ConfigureAwait(false);
            try
            {
                var receipt = await WriteVersionAsync(
                    session, entityModel, key, state.LastVersion + 1, ChangeKind.Update,
                    serialized, dataKey, chainKey, Now(), cancellationToken).ConfigureAwait(false);

                await session.CommitAsync(cancellationToken).ConfigureAwait(false);
                entityModel.SetVersion(entity, receipt.Version);
                return receipt;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(dataKey);
            }
        }
    }

    public Task<ChangeReceipt> DeleteAsync<TEntity>(object key, CancellationToken cancellationToken = default)
        where TEntity : class =>
        DeleteCoreAsync<TEntity>(key, expectedVersion: null, cancellationToken);

    public Task<ChangeReceipt> DeleteAsync<TEntity>(object key, int expectedVersion, CancellationToken cancellationToken = default)
        where TEntity : class =>
        DeleteCoreAsync<TEntity>(key, expectedVersion, cancellationToken);

    private async Task<ChangeReceipt> DeleteCoreAsync<TEntity>(object key, int? expectedVersion, CancellationToken cancellationToken)
        where TEntity : class
    {
        var entityModel = model.GetEntity(typeof(TEntity));
        key = entityModel.NormalizeKey(key);
        var chainKey = await chainKeys.GetAsync(cancellationToken).ConfigureAwait(false);

        var session = await storage.BeginWriteAsync(entityModel, cancellationToken).ConfigureAwait(false);
        await using (session.ConfigureAwait(false))
        {
            var state = await session.ReadEntityStateAsync(key, cancellationToken).ConfigureAwait(false);
            if (state.Current is null)
            {
                throw NotFoundOrErased(typeof(TEntity), key, state.DataKey);
            }

            if (expectedVersion is not null && expectedVersion != state.Current.Version)
            {
                throw new ConcurrencyConflictException(typeof(TEntity), key, expectedVersion.Value, state.Current.Version);
            }

            var receipt = await AppendAsync(
                session, entityModel, key, state.LastVersion + 1, ChangeKind.Delete,
                payload: null, chainKey, Now(), cancellationToken).ConfigureAwait(false);

            await session.DeleteCurrentAsync(key, cancellationToken).ConfigureAwait(false);
            await session.CommitAsync(cancellationToken).ConfigureAwait(false);
            return receipt;
        }
    }

    public async Task<ChangeReceipt> EraseAsync<TEntity>(object key, CancellationToken cancellationToken = default)
        where TEntity : class
    {
        var entityModel = model.GetEntity(typeof(TEntity));
        key = entityModel.NormalizeKey(key);
        var chainKey = await chainKeys.GetAsync(cancellationToken).ConfigureAwait(false);

        var session = await storage.BeginWriteAsync(entityModel, cancellationToken).ConfigureAwait(false);
        await using (session.ConfigureAwait(false))
        {
            var state = await session.ReadEntityStateAsync(key, cancellationToken).ConfigureAwait(false);
            if (state.DataKey is null)
            {
                throw new EntityNotFoundException(typeof(TEntity), key);
            }

            if (state.DataKey.IsErased)
            {
                throw new EntityErasedException(typeof(TEntity), key);
            }

            var recordedAt = Now();
            var receipt = await AppendAsync(
                session, entityModel, key, state.LastVersion + 1, ChangeKind.Erase,
                payload: null, chainKey, recordedAt, cancellationToken).ConfigureAwait(false);

            if (state.Current is not null)
            {
                await session.DeleteCurrentAsync(key, cancellationToken).ConfigureAwait(false);
            }

            await session.EraseDataKeyAsync(key, recordedAt, cancellationToken).ConfigureAwait(false);
            await session.CommitAsync(cancellationToken).ConfigureAwait(false);
            return receipt;
        }
    }

    public async Task<TEntity?> FindAsync<TEntity>(object key, CancellationToken cancellationToken = default)
        where TEntity : class
    {
        var entityModel = model.GetEntity(typeof(TEntity));
        key = entityModel.NormalizeKey(key);

        var current = await storage.ReadCurrentAsync(entityModel, key, cancellationToken).ConfigureAwait(false);
        if (current is null)
        {
            return null;
        }

        var dataKey = current.Secrets is null
            ? null
            : await storage.ReadDataKeyAsync(entityModel, key, cancellationToken).ConfigureAwait(false);

        return (TEntity)await MaterializeAsync(entityModel, current, dataKey, cancellationToken).ConfigureAwait(false);
    }

    public IBlockFlowQuery<TEntity> Query<TEntity>()
        where TEntity : class
    {
        var entityModel = model.GetEntity(typeof(TEntity));
        return new BlockFlowQuery<TEntity>(this, entityModel, new QueryTranslator(entityModel, serializer), QuerySpec.Empty);
    }

    public IBlockFlowStore WithTransaction(DbTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        return new BlockFlowStore(model, storage.WithTransaction(transaction), keyProvider, chainKeys, timeProvider, serializer);
    }

    internal async Task<IReadOnlyList<TEntity>> ExecuteQueryAsync<TEntity>(
        EntityModel entity,
        QuerySpec query,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        if (query.Take == 0)
        {
            return [];
        }

        var rows = await storage.QueryAsync(entity, query, cancellationToken).ConfigureAwait(false);

        var results = new List<TEntity>(rows.Count);
        foreach (var row in rows)
        {
            results.Add((TEntity)await MaterializeAsync(entity, row.Current, row.DataKey, cancellationToken).ConfigureAwait(false));
        }

        return results;
    }

    internal Task<long> CountAsync(EntityModel entity, QuerySpec query, CancellationToken cancellationToken) =>
        query.Take == 0 ? Task.FromResult(0L) : storage.CountAsync(entity, query, cancellationToken);

    /// <summary>Rebuilds an entity from its current state, decrypting its [Encrypted] properties.</summary>
    private async Task<object> MaterializeAsync(
        EntityModel entity,
        CurrentRecord current,
        DataKeyRecord? dataKeyRecord,
        CancellationToken cancellationToken)
    {
        var key = current.EntityKey;
        byte[]? secrets = null;

        if (current.Secrets is not null)
        {
            var dataKey = await RequireDataKeyAsync(entity, key, dataKeyRecord, cancellationToken).ConfigureAwait(false);
            try
            {
                secrets = Decrypt(
                    dataKey,
                    current.Secrets,
                    KeyContexts.CurrentSecrets(model.Schema, entity.TableName, current.Version, EntityModel.FormatKey(key)),
                    () => $"the current state of {entity.ClrType.Name} '{key}'");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(dataKey);
            }
        }

        return serializer.Materialize(entity, key, current.Version, current.Attributes, secrets);
    }

    public async Task<IReadOnlyList<HistoryEntry<TEntity>>> GetHistoryAsync<TEntity>(
        object key,
        CancellationToken cancellationToken = default)
        where TEntity : class
    {
        var entityModel = model.GetEntity(typeof(TEntity));
        key = entityModel.NormalizeKey(key);

        var records = await storage.ReadLedgerAsync(entityModel, key, cancellationToken).ConfigureAwait(false);
        if (records.Count == 0)
        {
            return [];
        }

        // Erasure keeps a record of the key row, so a missing row means it was removed outside BlockFlow.
        var dataKeyRecord = await storage.ReadDataKeyAsync(entityModel, key, cancellationToken).ConfigureAwait(false)
            ?? throw new DataIntegrityException(
                $"The data key record of {entityModel.ClrType.Name} '{key}' is missing although it has ledger entries.");

        var dataKey = dataKeyRecord.IsErased
            ? null
            : await UnwrapDataKeyAsync(entityModel, key, dataKeyRecord, cancellationToken).ConfigureAwait(false);
        try
        {
            var canonicalKey = EntityModel.FormatKey(key);
            return records
                .Select(record => new HistoryEntry<TEntity>(
                    record.Sequence,
                    record.Version,
                    record.Kind,
                    record.RecordedAt,
                    record.Payload is null || dataKey is null
                        ? null
                        : (TEntity)serializer.Deserialize(
                            entityModel,
                            key,
                            record.Version,
                            Decrypt(
                                dataKey,
                                record.Payload,
                                KeyContexts.LedgerPayload(model.Schema, entityModel.TableName, record.Version, canonicalKey),
                                () => $"ledger entry {record.Sequence} of {entityModel.ClrType.Name}"))))
                .ToList();
        }
        finally
        {
            Zero(dataKey);
        }
    }

    /// <summary>Records a new version: an encrypted ledger entry plus the matching current state.</summary>
    private async Task<ChangeReceipt> WriteVersionAsync(
        IStorageWriteSession session,
        EntityModel entity,
        object key,
        int version,
        ChangeKind kind,
        SerializedEntity serialized,
        byte[] dataKey,
        byte[] chainKey,
        DateTimeOffset recordedAt,
        CancellationToken cancellationToken)
    {
        var canonicalKey = EntityModel.FormatKey(key);

        var payload = AeadCipher.Encrypt(
            dataKey,
            serialized.Payload,
            KeyContexts.LedgerPayload(model.Schema, entity.TableName, version, canonicalKey));

        var receipt = await AppendAsync(
            session, entity, key, version, kind, payload, chainKey, recordedAt, cancellationToken).ConfigureAwait(false);

        var secrets = serialized.Secrets is null
            ? null
            : AeadCipher.Encrypt(
                dataKey,
                serialized.Secrets,
                KeyContexts.CurrentSecrets(model.Schema, entity.TableName, version, canonicalKey));

        await session.WriteCurrentAsync(
            new CurrentRecord(key, version, serialized.Attributes, secrets, receipt.Sequence, recordedAt),
            cancellationToken).ConfigureAwait(false);

        return receipt;
    }

    /// <summary>Appends a ledger entry, linked to the previous one by the chain.</summary>
    private async Task<ChangeReceipt> AppendAsync(
        IStorageWriteSession session,
        EntityModel entity,
        object key,
        int version,
        ChangeKind kind,
        byte[]? payload,
        byte[] chainKey,
        DateTimeOffset recordedAt,
        CancellationToken cancellationToken)
    {
        var head = await session.ReadHeadAsync(cancellationToken).ConfigureAwait(false);
        var sequence = head.Sequence + 1;

        var entryHash = LedgerHasher.ComputeEntryHash(
            model.Schema, entity.TableName, sequence, EntityModel.FormatKey(key), version, kind, recordedAt, payload);
        var chainValue = LedgerHasher.ComputeChainValue(chainKey, head.ChainValue, entryHash);

        await session.AppendAsync(
            new LedgerRecord(sequence, key, version, kind, recordedAt, payload, entryHash, chainValue),
            cancellationToken).ConfigureAwait(false);

        return new ChangeReceipt(sequence, version, kind, recordedAt);
    }

    private async Task<byte[]> RequireDataKeyAsync(
        EntityModel entity,
        object key,
        DataKeyRecord? record,
        CancellationToken cancellationToken)
    {
        if (record is null)
        {
            throw new DataIntegrityException(
                $"The data key of {entity.ClrType.Name} '{key}' is missing although the entity exists.");
        }

        if (record.IsErased)
        {
            throw new EntityErasedException(entity.ClrType, key);
        }

        return await UnwrapDataKeyAsync(entity, key, record, cancellationToken).ConfigureAwait(false);
    }

    private async Task<byte[]> UnwrapDataKeyAsync(
        EntityModel entity,
        object key,
        DataKeyRecord record,
        CancellationToken cancellationToken)
    {
        if (record.MasterKeyId is null || record.WrappedKey is null)
        {
            throw new DataIntegrityException($"The data key record of {entity.ClrType.Name} '{key}' is incomplete.");
        }

        try
        {
            return await keyProvider.UnwrapKeyAsync(
                new WrappedKey(record.MasterKeyId, record.WrappedKey),
                DataKeyContext(entity, key),
                cancellationToken).ConfigureAwait(false);
        }
        catch (CryptographicException exception)
        {
            throw new DataIntegrityException(
                $"The data key of {entity.ClrType.Name} '{key}' couldn't be decrypted. It was modified, or the master key is wrong.",
                exception);
        }
    }

    private static byte[] Decrypt(byte[] key, byte[] ciphertext, byte[] context, Func<string> describe)
    {
        try
        {
            return AeadCipher.Decrypt(key, ciphertext, context);
        }
        catch (CryptographicException exception)
        {
            throw new DataIntegrityException(
                $"Stored data failed authentication: {describe()} was modified outside BlockFlow or moved from elsewhere.",
                exception);
        }
    }

    private byte[] DataKeyContext(EntityModel entity, object key) =>
        KeyContexts.DataKey(model.Schema, entity.TableName, EntityModel.FormatKey(key));

    private static EntityException NotFoundOrErased(Type entityType, object key, DataKeyRecord? dataKey) =>
        dataKey is { IsErased: true }
            ? new EntityErasedException(entityType, key)
            : new EntityNotFoundException(entityType, key);

    private DateTimeOffset Now() => LedgerHasher.TruncateToMicroseconds(timeProvider.GetUtcNow());

    private static void Zero(byte[]? key)
    {
        if (key is not null)
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }
}
