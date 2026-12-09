using System.Security.Cryptography;
using Semavex.BlockFlow.Model;
using Semavex.BlockFlow.Storage;

namespace Semavex.BlockFlow.Security;

/// <summary>
/// Provides the schema's chain key: the HMAC key that links ledger entries. It's generated once,
/// stored wrapped by the master key, and cached in memory after the first unwrap.
/// </summary>
/// <remarks>
/// If the stored chain key were deleted, a new one would be created and later entries chained with
/// it; verification of the earlier entries would then fail, so the deletion doesn't go unnoticed.
/// </remarks>
internal sealed class ChainKeyStore(BlockFlowModel model, IBlockFlowStorage storage, IBlockFlowKeyProvider keyProvider)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private byte[]? _key;

    public async ValueTask<byte[]> GetAsync(CancellationToken cancellationToken)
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

            var stored = await storage.ReadChainKeyAsync(cancellationToken).ConfigureAwait(false)
                ?? await CreateAsync(cancellationToken).ConfigureAwait(false);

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
