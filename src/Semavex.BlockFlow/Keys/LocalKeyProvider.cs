using System.Security.Cryptography;
using Semavex.BlockFlow.Security;

namespace Semavex.BlockFlow;

/// <summary>
/// A key provider that holds master keys in application memory. You supply the keys, typically
/// from a secret store or configuration that's kept out of the database and its backups.
/// </summary>
/// <remarks>
/// Keys are wrapped with AES-256-GCM. To rotate, create the provider with the new key as the
/// current key and add the old one with <see cref="AddRetiredKey"/>: new keys are then wrapped
/// with the new master key, and existing ones can still be unwrapped.
/// </remarks>
public sealed class LocalKeyProvider : IBlockFlowKeyProvider
{
    /// <summary>The required master key size: 32 bytes (256 bits).</summary>
    public const int KeySizeInBytes = 32;

    private const int MaxKeyIdLength = 128;

    private readonly Dictionary<string, byte[]> _keys = new(StringComparer.Ordinal);

    /// <summary>Creates a provider that wraps new keys with <paramref name="currentKey"/>.</summary>
    /// <param name="currentKeyId">
    /// A name for the key, such as <c>2026-12</c>. It's stored next to every wrapped key, so the
    /// right master key can be found after rotation. Don't put secrets in it.
    /// </param>
    /// <param name="currentKey">A random 32-byte key, for example from <see cref="GenerateKey"/>.</param>
    public LocalKeyProvider(string currentKeyId, ReadOnlySpan<byte> currentKey)
    {
        AddKey(currentKeyId, currentKey);
        CurrentKeyId = currentKeyId;
    }

    /// <summary>The ID of the master key used to wrap new keys.</summary>
    public string CurrentKeyId { get; }

    /// <summary>Creates a new random 32-byte master key.</summary>
    /// <returns>The key. Store it securely; data can't be read without it.</returns>
    public static byte[] GenerateKey() => RandomNumberGenerator.GetBytes(KeySizeInBytes);

    /// <summary>
    /// Adds an older master key, so keys wrapped with it can still be unwrapped after rotating
    /// to a new current key.
    /// </summary>
    /// <param name="keyId">The old key's ID.</param>
    /// <param name="key">The old key.</param>
    /// <returns>This provider, for chaining.</returns>
    public LocalKeyProvider AddRetiredKey(string keyId, ReadOnlySpan<byte> key)
    {
        AddKey(keyId, key);
        return this;
    }

    /// <inheritdoc />
    public ValueTask<WrappedKey> WrapKeyAsync(
        ReadOnlyMemory<byte> key,
        ReadOnlyMemory<byte> context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var ciphertext = AeadCipher.Encrypt(_keys[CurrentKeyId], key.Span, context.Span);
        return ValueTask.FromResult(new WrappedKey(CurrentKeyId, ciphertext));
    }

    /// <inheritdoc />
    public ValueTask<byte[]> UnwrapKeyAsync(
        WrappedKey wrappedKey,
        ReadOnlyMemory<byte> context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(wrappedKey);
        cancellationToken.ThrowIfCancellationRequested();

        if (!_keys.TryGetValue(wrappedKey.KeyId, out var masterKey))
        {
            throw new KeyNotFoundException(
                $"Master key '{wrappedKey.KeyId}' isn't configured in this LocalKeyProvider. " +
                "If it was rotated out, add it back with AddRetiredKey.");
        }

        return ValueTask.FromResult(AeadCipher.Decrypt(masterKey, wrappedKey.Ciphertext.Span, context.Span));
    }

    private void AddKey(string keyId, ReadOnlySpan<byte> key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyId);

        if (keyId.Length > MaxKeyIdLength)
        {
            throw new ArgumentException($"Key IDs can be at most {MaxKeyIdLength} characters.", nameof(keyId));
        }

        if (key.Length != KeySizeInBytes)
        {
            throw new ArgumentException(
                $"Master keys must be exactly {KeySizeInBytes} bytes; this one is {key.Length}.", nameof(key));
        }

        if (!_keys.TryAdd(keyId, key.ToArray()))
        {
            throw new ArgumentException($"A key with ID '{keyId}' was already added.", nameof(keyId));
        }
    }
}
