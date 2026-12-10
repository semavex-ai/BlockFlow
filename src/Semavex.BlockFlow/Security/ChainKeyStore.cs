using System.Security.Cryptography;
using Semavex.BlockFlow.Model;
using Semavex.BlockFlow.Storage;

namespace Semavex.BlockFlow.Security;

/// <summary>
/// Provides the schema's chain key: the HMAC key that links ledger entries. It's generated once,
/// stored wrapped by the master key, and cached in memory after the first unwrap.
/// </summary>
/// <remarks>
/// Writers use the cached key. Verification uses <see cref="ReadStoredAsync"/>, which always reads the
/// stored key, so a chain key deleted, modified or replaced while the application runs is reported by
/// the application's own verification too, not only after a restart. If the stored chain key were
/// deleted, writers that haven't loaded it yet would create a new one and chain later entries with it;
/// verification reports that as well.
/// </remarks>
internal sealed class ChainKeyStore(BlockFlowModel model, IBlockFlowStorage storage, IBlockFlowKeyProvider keyProvider)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private LoadedKey? _loaded;

    /// <summary>Returns the chain key, creating it if the schema has none yet.</summary>
    /// <remarks>Reads the stored key only the first time; after that it returns the cached key.</remarks>
    /// <exception cref="DataIntegrityException">The stored chain key can't be decrypted.</exception>
    public async ValueTask<byte[]> GetAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _loaded) is { } cached)
        {
            return cached.Key;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_loaded is { } loaded)
            {
                return loaded.Key;
            }

            var stored = await storage.ReadChainKeyAsync(cancellationToken).ConfigureAwait(false)
                ?? await CreateAsync(cancellationToken).ConfigureAwait(false);
            var key = await UnwrapAsync(stored, cancellationToken).ConfigureAwait(false);

            Volatile.Write(ref _loaded, new LoadedKey(stored, key));
            return key;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Returns the chain key that's stored now, or <see langword="null"/> if the schema has none. Unlike
    /// <see cref="GetAsync"/>, it reads the stored key every time, so it notices one deleted, modified or
    /// replaced since it was cached. It never creates a chain key.
    /// </summary>
    /// <remarks>
    /// The stored key is unwrapped again only when it differs from the cached one, so an unchanged key
    /// costs one database read, not a call to the key provider. A different stored key doesn't replace
    /// the cached one that writers use.
    /// </remarks>
    /// <exception cref="DataIntegrityException">The stored chain key can't be decrypted.</exception>
    public async ValueTask<byte[]?> ReadStoredAsync(CancellationToken cancellationToken)
    {
        var stored = await storage.ReadChainKeyAsync(cancellationToken).ConfigureAwait(false);
        if (stored is null)
        {
            return null;
        }

        if (Volatile.Read(ref _loaded) is { } cached && cached.Matches(stored))
        {
            return cached.Key;
        }

        var key = await UnwrapAsync(stored, cancellationToken).ConfigureAwait(false);

        // Cache it if nothing is cached yet, as GetAsync would have.
        Interlocked.CompareExchange(ref _loaded, new LoadedKey(stored, key), null);
        return key;
    }

    private async ValueTask<byte[]> UnwrapAsync(ChainKeyRecord stored, CancellationToken cancellationToken)
    {
        try
        {
            return await keyProvider.UnwrapKeyAsync(
                new WrappedKey(stored.MasterKeyId, stored.WrappedKey),
                KeyContexts.ChainKey(model.Schema),
                cancellationToken).ConfigureAwait(false);
        }
        catch (CryptographicException exception)
        {
            throw new DataIntegrityException(
                $"The chain key of schema '{model.Schema}' couldn't be decrypted. It was modified, or the master key is wrong.",
                exception);
        }
    }

    private async Task<ChainKeyRecord> CreateAsync(CancellationToken cancellationToken)
    {
        var key = RandomNumberGenerator.GetBytes(LedgerHasher.HashSize);
        try
        {
            var wrapped = await keyProvider.WrapKeyAsync(key, KeyContexts.ChainKey(model.Schema), cancellationToken)
                .ConfigureAwait(false);

            // Another app instance may create one at the same moment; whichever is stored first wins.
            return await storage.CreateChainKeyAsync(
                new ChainKeyRecord(wrapped.KeyId, wrapped.Ciphertext.ToArray()),
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>The cached key, with the stored record it was unwrapped from.</summary>
    private sealed record LoadedKey(ChainKeyRecord Record, byte[] Key)
    {
        public bool Matches(ChainKeyRecord stored) =>
            string.Equals(Record.MasterKeyId, stored.MasterKeyId, StringComparison.Ordinal) &&
            Record.WrappedKey.AsSpan().SequenceEqual(stored.WrappedKey);
    }
}
