using System.Security.Cryptography;
using Semavex.BlockFlow.Model;
using Semavex.BlockFlow.Storage;

namespace Semavex.BlockFlow.Security;

/// <summary>
/// Provides the schema's chain key: the HMAC key that links ledger entries. It's generated once,
/// stored wrapped by the master key, and cached in memory after the first unwrap.
/// </summary>
/// <remarks>
/// If the stored chain key were deleted, writers would create a new one and chain later entries with
/// it; verification would then report the deletion.
/// </remarks>
internal sealed class ChainKeyStore(BlockFlowModel model, IBlockFlowStorage storage, IBlockFlowKeyProvider keyProvider)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private byte[]? _key;

    /// <summary>Returns the chain key, creating it if the schema has none yet.</summary>
    /// <exception cref="DataIntegrityException">The stored chain key can't be decrypted.</exception>
    public async ValueTask<byte[]> GetAsync(CancellationToken cancellationToken) =>
        (await LoadAsync(create: true, cancellationToken).ConfigureAwait(false))!;

    /// <summary>Returns the chain key, or <see langword="null"/> if the schema has none.</summary>
    /// <exception cref="DataIntegrityException">The stored chain key can't be decrypted.</exception>
    public ValueTask<byte[]?> TryGetExistingAsync(CancellationToken cancellationToken) =>
        LoadAsync(create: false, cancellationToken);

    private async ValueTask<byte[]?> LoadAsync(bool create, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _key) is { } cached)
        {
            return cached;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_key is { } loaded)
            {
                return loaded;
            }

            var stored = await storage.ReadChainKeyAsync(cancellationToken).ConfigureAwait(false);
            if (stored is null)
            {
                if (!create)
                {
                    return null;
                }

                stored = await CreateAsync(cancellationToken).ConfigureAwait(false);
            }

            byte[] key;
            try
            {
                key = await keyProvider.UnwrapKeyAsync(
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

            Volatile.Write(ref _key, key);
            return key;
        }
        finally
        {
            _gate.Release();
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
}
