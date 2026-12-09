namespace Semavex.BlockFlow;

/// <summary>A key encrypted ("wrapped") by an <see cref="IBlockFlowKeyProvider"/>.</summary>
public sealed class WrappedKey
{
    /// <summary>Creates a wrapped key.</summary>
    /// <param name="keyId">The ID of the master key that wrapped it.</param>
    /// <param name="ciphertext">The wrapped key bytes.</param>
    public WrappedKey(string keyId, ReadOnlyMemory<byte> ciphertext)
    {
        ArgumentException.ThrowIfNullOrEmpty(keyId);

        if (ciphertext.IsEmpty)
        {
            throw new ArgumentException("The wrapped key can't be empty.", nameof(ciphertext));
        }

        KeyId = keyId;
        Ciphertext = ciphertext;
    }

    /// <summary>The ID of the master key that wrapped this key.</summary>
    public string KeyId { get; }

    /// <summary>The wrapped key bytes.</summary>
    public ReadOnlyMemory<byte> Ciphertext { get; }
}
