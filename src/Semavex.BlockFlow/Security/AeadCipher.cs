using System.Security.Cryptography;

namespace Semavex.BlockFlow.Security;

/// <summary>
/// AES-256-GCM with a random 96-bit nonce per message.
/// Output layout: [format version: 1 byte][nonce: 12 bytes][ciphertext][tag: 16 bytes].
/// </summary>
/// <remarks>
/// Random nonces are safe for up to about 2^32 messages per key. Data keys encrypt only a
/// handful of messages each; a master key wraps one key per entity, so rotate master keys
/// long before they wrap billions of keys.
/// </remarks>
internal static class AeadCipher
{
    public const int KeySize = 32;
    public const int Overhead = 1 + NonceSize + TagSize;

    private const byte FormatVersion = 1;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    public static byte[] Encrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData)
    {
        var output = new byte[Overhead + plaintext.Length];
        output[0] = FormatVersion;

        var nonce = output.AsSpan(1, NonceSize);
        var ciphertext = output.AsSpan(1 + NonceSize, plaintext.Length);
        var tag = output.AsSpan(1 + NonceSize + plaintext.Length, TagSize);

        RandomNumberGenerator.Fill(nonce);

        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, associatedData);
        return output;
    }

    /// <exception cref="CryptographicException">
    /// The data is malformed, was tampered with, or the key or associated data is wrong.
    /// </exception>
    public static byte[] Decrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> data, ReadOnlySpan<byte> associatedData)
    {
        if (data.Length < Overhead || data[0] != FormatVersion)
        {
            throw new CryptographicException("The encrypted data is truncated or in an unknown format.");
        }

        var nonce = data.Slice(1, NonceSize);
        var ciphertext = data.Slice(1 + NonceSize, data.Length - Overhead);
        var tag = data[^TagSize..];
        var plaintext = new byte[ciphertext.Length];

        using var aes = new AesGcm(key, TagSize);
        aes.Decrypt(nonce, ciphertext, tag, plaintext, associatedData);
        return plaintext;
    }
}
