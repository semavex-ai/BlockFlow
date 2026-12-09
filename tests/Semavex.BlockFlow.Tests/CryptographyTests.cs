using System.Security.Cryptography;
using System.Text;
using Semavex.BlockFlow.Security;

namespace Semavex.BlockFlow.Tests;

public sealed class AeadCipherTests
{
    private static readonly byte[] Key = RandomNumberGenerator.GetBytes(AeadCipher.KeySize);
    private static readonly byte[] Plaintext = "4111 1111 1111 1111"u8.ToArray();
    private static readonly byte[] Context = "blockflow:test"u8.ToArray();

    [Fact]
    public void Decrypt_returns_what_was_encrypted()
    {
        var ciphertext = AeadCipher.Encrypt(Key, Plaintext, Context);

        Assert.Equal(Plaintext, AeadCipher.Decrypt(Key, ciphertext, Context));
        Assert.Equal(Plaintext.Length + AeadCipher.Overhead, ciphertext.Length);
    }

    [Fact]
    public void Encrypt_uses_a_fresh_nonce_every_time()
    {
        Assert.NotEqual(AeadCipher.Encrypt(Key, Plaintext, Context), AeadCipher.Encrypt(Key, Plaintext, Context));
    }

    [Fact]
    public void Empty_plaintext_round_trips()
    {
        Assert.Empty(AeadCipher.Decrypt(Key, AeadCipher.Encrypt(Key, [], Context), Context));
    }

    [Fact]
    public void Changing_any_byte_is_detected()
    {
        var ciphertext = AeadCipher.Encrypt(Key, Plaintext, Context);

        // Byte 0 is the format version; every other byte is nonce, ciphertext or tag.
        for (var index = 0; index < ciphertext.Length; index++)
        {
            var tampered = (byte[])ciphertext.Clone();
            tampered[index] ^= 0x01;

            Assert.ThrowsAny<CryptographicException>(() => AeadCipher.Decrypt(Key, tampered, Context));
        }
    }

    [Fact]
    public void Decrypting_with_a_different_context_fails()
    {
        var ciphertext = AeadCipher.Encrypt(Key, Plaintext, Context);

        Assert.ThrowsAny<CryptographicException>(() => AeadCipher.Decrypt(Key, ciphertext, "blockflow:other"u8));
    }

    [Fact]
    public void Decrypting_with_a_different_key_fails()
    {
        var ciphertext = AeadCipher.Encrypt(Key, Plaintext, Context);
        var otherKey = RandomNumberGenerator.GetBytes(AeadCipher.KeySize);

        Assert.ThrowsAny<CryptographicException>(() => AeadCipher.Decrypt(otherKey, ciphertext, Context));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(AeadCipher.Overhead - 1)]
    public void Truncated_data_is_rejected(int length)
    {
        var ciphertext = AeadCipher.Encrypt(Key, Plaintext, Context);

        Assert.ThrowsAny<CryptographicException>(() => AeadCipher.Decrypt(Key, ciphertext.AsSpan(0, length), Context));
    }
}

public sealed class LocalKeyProviderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly byte[] DataKey = RandomNumberGenerator.GetBytes(32);
    private static readonly byte[] Context = "blockflow:data-key:s:t:1"u8.ToArray();

    [Fact]
    public async Task Unwrap_returns_the_wrapped_key()
    {
        var provider = new LocalKeyProvider("2026-12", LocalKeyProvider.GenerateKey());

        var wrapped = await provider.WrapKeyAsync(DataKey, Context, Ct);

        Assert.Equal("2026-12", wrapped.KeyId);
        Assert.NotEqual(DataKey, wrapped.Ciphertext.ToArray());
        Assert.Equal(DataKey, await provider.UnwrapKeyAsync(wrapped, Context, Ct));
    }

    [Fact]
    public async Task A_key_wrapped_for_one_context_does_not_unwrap_for_another()
    {
        var provider = new LocalKeyProvider("k1", LocalKeyProvider.GenerateKey());
        var wrapped = await provider.WrapKeyAsync(DataKey, Context, Ct);

        await Assert.ThrowsAnyAsync<CryptographicException>(
            async () => await provider.UnwrapKeyAsync(wrapped, "blockflow:data-key:s:t:2"u8.ToArray(), Ct));
    }

    [Fact]
    public async Task After_rotation_new_keys_use_the_new_master_key_and_old_ones_still_unwrap()
    {
        var oldMasterKey = LocalKeyProvider.GenerateKey();
        var before = new LocalKeyProvider("2026-01", oldMasterKey);
        var wrappedBefore = await before.WrapKeyAsync(DataKey, Context, Ct);

        var after = new LocalKeyProvider("2026-12", LocalKeyProvider.GenerateKey()).AddRetiredKey("2026-01", oldMasterKey);
        var wrappedAfter = await after.WrapKeyAsync(DataKey, Context, Ct);

        Assert.Equal("2026-12", wrappedAfter.KeyId);
        Assert.Equal(DataKey, await after.UnwrapKeyAsync(wrappedBefore, Context, Ct));
        Assert.Equal(DataKey, await after.UnwrapKeyAsync(wrappedAfter, Context, Ct));
    }

    [Fact]
    public async Task Unwrapping_with_an_unknown_master_key_id_says_which_key_is_missing()
    {
        var wrapped = await new LocalKeyProvider("old", LocalKeyProvider.GenerateKey()).WrapKeyAsync(DataKey, Context, Ct);
        var provider = new LocalKeyProvider("new", LocalKeyProvider.GenerateKey());

        var error = await Assert.ThrowsAsync<KeyNotFoundException>(
            async () => await provider.UnwrapKeyAsync(wrapped, Context, Ct));

        Assert.Contains("'old'", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(16)]
    [InlineData(31)]
    [InlineData(33)]
    public void Master_keys_must_be_32_bytes(int size)
    {
        Assert.Throws<ArgumentException>(() => new LocalKeyProvider("k", new byte[size]));
    }

    [Fact]
    public void Key_ids_must_be_unique_and_non_blank()
    {
        var key = LocalKeyProvider.GenerateKey();

        Assert.ThrowsAny<ArgumentException>(() => new LocalKeyProvider(" ", key));
        Assert.Throws<ArgumentException>(() => new LocalKeyProvider("k", key).AddRetiredKey("k", key));
    }

    [Fact]
    public async Task The_provider_keeps_its_own_copy_of_the_master_key()
    {
        var key = LocalKeyProvider.GenerateKey();
        var provider = new LocalKeyProvider("k", key);
        var wrapped = await provider.WrapKeyAsync(DataKey, Context, Ct);

        Array.Clear(key);

        Assert.Equal(DataKey, await provider.UnwrapKeyAsync(wrapped, Context, Ct));
    }
}

public sealed class LedgerHasherTests
{
    // Expected values were computed by an independent Python implementation of the documented
    // encoding. If these change, existing ledgers stop verifying: version the encoding instead.
    private const string Key = "3f2504e0-4f89-11d3-9a0c-0305e82c3301";
    private static readonly DateTimeOffset RecordedAt = new DateTimeOffset(2026, 12, 9, 10, 11, 12, TimeSpan.Zero).AddTicks(3_456_780);
    private static readonly byte[] ChainKey = Enumerable.Repeat((byte)0x0b, 32).ToArray();

    private static byte[] FirstEntry() =>
        LedgerHasher.ComputeEntryHash("blockflow", "payment", 1, Key, 1, ChangeKind.Insert, RecordedAt, [1, 2, 3]);

    private static byte[] SecondEntry() =>
        LedgerHasher.ComputeEntryHash("blockflow", "payment", 2, Key, 2, ChangeKind.Delete, RecordedAt, payload: null);

    [Fact]
    public void Entry_hashes_match_the_documented_encoding()
    {
        Assert.Equal("34AC661C35295476994D38188162C6365DD0F112CB39C141AF4F015C8FEFC10C", Convert.ToHexString(FirstEntry()));
        Assert.Equal("3F955D180A2811E662D03F4EDFA6749E31DEB41BE6C551AB0EFC8D6E0CBFC3B9", Convert.ToHexString(SecondEntry()));
    }

    [Fact]
    public void Chain_values_match_the_documented_encoding()
    {
        var first = LedgerHasher.ComputeChainValue(ChainKey, LedgerHasher.CreateGenesisChainValue(), FirstEntry());
        var second = LedgerHasher.ComputeChainValue(ChainKey, first, SecondEntry());

        Assert.Equal("7F10E56513D7788FEC2CF289D95DF0665B167EF004E4A294BAF2D787576985F4", Convert.ToHexString(first));
        Assert.Equal("554663E8A28D8F63A07E100984A0508F0A5BBAAF757C5B2DCF24876F73E7B211", Convert.ToHexString(second));
    }

    [Fact]
    public void Every_field_affects_the_entry_hash()
    {
        var baseline = Convert.ToHexString(FirstEntry());
        byte[][] variants =
        [
            LedgerHasher.ComputeEntryHash("other", "payment", 1, Key, 1, ChangeKind.Insert, RecordedAt, [1, 2, 3]),
            LedgerHasher.ComputeEntryHash("blockflow", "other", 1, Key, 1, ChangeKind.Insert, RecordedAt, [1, 2, 3]),
            LedgerHasher.ComputeEntryHash("blockflow", "payment", 2, Key, 1, ChangeKind.Insert, RecordedAt, [1, 2, 3]),
            LedgerHasher.ComputeEntryHash("blockflow", "payment", 1, "other", 1, ChangeKind.Insert, RecordedAt, [1, 2, 3]),
            LedgerHasher.ComputeEntryHash("blockflow", "payment", 1, Key, 2, ChangeKind.Insert, RecordedAt, [1, 2, 3]),
            LedgerHasher.ComputeEntryHash("blockflow", "payment", 1, Key, 1, ChangeKind.Update, RecordedAt, [1, 2, 3]),
            LedgerHasher.ComputeEntryHash("blockflow", "payment", 1, Key, 1, ChangeKind.Insert, RecordedAt.AddTicks(10), [1, 2, 3]),
            LedgerHasher.ComputeEntryHash("blockflow", "payment", 1, Key, 1, ChangeKind.Insert, RecordedAt, [1, 2, 4]),
            LedgerHasher.ComputeEntryHash("blockflow", "payment", 1, Key, 1, ChangeKind.Insert, RecordedAt, []),
            LedgerHasher.ComputeEntryHash("blockflow", "payment", 1, Key, 1, ChangeKind.Insert, RecordedAt, payload: null),
        ];

        Assert.All(variants, variant => Assert.NotEqual(baseline, Convert.ToHexString(variant)));
        Assert.Equal(variants.Length, variants.Select(Convert.ToHexString).Distinct().Count());
    }

    [Fact]
    public void Length_prefixes_keep_adjacent_strings_apart()
    {
        var a = LedgerHasher.ComputeEntryHash("ab", "c", 1, Key, 1, ChangeKind.Insert, RecordedAt, null);
        var b = LedgerHasher.ComputeEntryHash("a", "bc", 1, Key, 1, ChangeKind.Insert, RecordedAt, null);

        Assert.NotEqual(a, b);
    }

    [Fact]
    public void Chain_values_depend_on_the_chain_key()
    {
        var otherKey = Enumerable.Repeat((byte)0x0c, 32).ToArray();

        Assert.NotEqual(
            LedgerHasher.ComputeChainValue(ChainKey, LedgerHasher.CreateGenesisChainValue(), FirstEntry()),
            LedgerHasher.ComputeChainValue(otherKey, LedgerHasher.CreateGenesisChainValue(), FirstEntry()));
    }

    [Fact]
    public void Timestamps_are_truncated_to_microseconds_in_utc()
    {
        var value = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.FromHours(2)).AddTicks(1_234_567);

        var truncated = LedgerHasher.TruncateToMicroseconds(value);

        Assert.Equal(TimeSpan.Zero, truncated.Offset);
        Assert.Equal(value.UtcTicks - 7, truncated.UtcTicks);
    }

    [Fact]
    public void Contexts_are_distinct_per_purpose_and_location()
    {
        string[] contexts =
        [
            Encoding.UTF8.GetString(KeyContexts.ChainKey("s")),
            Encoding.UTF8.GetString(KeyContexts.DataKey("s", "t", "1")),
            Encoding.UTF8.GetString(KeyContexts.LedgerPayload("s", "t", 1, "1")),
            Encoding.UTF8.GetString(KeyContexts.CurrentSecrets("s", "t", 1, "1")),
            Encoding.UTF8.GetString(KeyContexts.LedgerPayload("s", "t", 2, "1")),
            Encoding.UTF8.GetString(KeyContexts.LedgerPayload("s", "t", 1, "2")),
        ];

        Assert.Equal(contexts.Length, contexts.Distinct().Count());
    }
}
