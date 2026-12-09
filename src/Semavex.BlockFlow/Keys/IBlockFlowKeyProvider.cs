namespace Semavex.BlockFlow;

/// <summary>
/// Protects the keys BlockFlow generates with a master key that never leaves the provider.
/// </summary>
/// <remarks>
/// BlockFlow gives every entity its own random data key and wraps it with the master key
/// (envelope encryption). Destroying an entity's data key erases it. Implement this interface
/// to keep master keys in a key management service; use <see cref="LocalKeyProvider"/> to supply
/// them from your own configuration.
/// </remarks>
public interface IBlockFlowKeyProvider
{
    /// <summary>Encrypts ("wraps") a key with the current master key.</summary>
    /// <param name="key">The key to wrap.</param>
    /// <param name="context">
    /// Bytes that must be passed again to unwrap the key. Providers that can should bind the wrapped
    /// key to them, for example as AES-GCM associated data or an AWS KMS encryption context.
    /// </param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The wrapped key and the ID of the master key that wrapped it.</returns>
    ValueTask<WrappedKey> WrapKeyAsync(
        ReadOnlyMemory<byte> key,
        ReadOnlyMemory<byte> context,
        CancellationToken cancellationToken = default);

    /// <summary>Decrypts ("unwraps") a key wrapped by <see cref="WrapKeyAsync"/>.</summary>
    /// <param name="wrappedKey">The wrapped key.</param>
    /// <param name="context">The same context bytes that were passed when wrapping.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The unwrapped key.</returns>
    /// <exception cref="System.Security.Cryptography.CryptographicException">
    /// The wrapped key is corrupt, was tampered with, or doesn't match the context.
    /// </exception>
    /// <exception cref="KeyNotFoundException">The master key it was wrapped with isn't available.</exception>
    ValueTask<byte[]> UnwrapKeyAsync(
        WrappedKey wrappedKey,
        ReadOnlyMemory<byte> context,
        CancellationToken cancellationToken = default);
}
