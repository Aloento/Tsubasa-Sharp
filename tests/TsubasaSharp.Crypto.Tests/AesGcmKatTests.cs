using System.Security.Cryptography;

namespace TsubasaSharp.Crypto.Tests;

public sealed class AesGcmKatTests
{
    [Fact]
    public void Aes256Gcm_EmptyPlaintext_MatchesNistGcmTest13()
    {
        using var key = new Aes256GcmKey(new byte[32]);
        var nonce = new byte[12];
        Span<byte> ciphertext = Span<byte>.Empty;
        Span<byte> tag = stackalloc byte[16];

        key.Seal(nonce, ReadOnlySpan<byte>.Empty, ciphertext, tag);

        Assert.Equal("530f8afbc74536b9a963b4f1c4cb738b", Convert.ToHexString(tag).ToLowerInvariant());
    }

    [Fact]
    public void Aes256Gcm_64BytePlaintext_MatchesNistGcmTest16()
    {
        const string keyHex = "feffe9928665731c6d6a8f9467308308feffe9928665731c6d6a8f9467308308";
        const string nonceHex = "cafebabefacedbaddecaf888";
        const string plaintextHex =
            "d9313225f88406e5a55909c5aff5269a" +
            "86a7a9531534f7da2e4c303d8a318a72" +
            "1c3c0c95956809532fcf0e2449a6b525" +
            "b16aedf5aa0de657ba637b391aafd255";
        const string expectedCiphertextHex =
            "522dc1f099567d07f47f37a32a84427d" +
            "643a8cdcbfe5c0c97598a2bd2555d1aa" +
            "8cb08e48590dbb3da7b08b1056828838" +
            "c5f61e6393ba7a0abcc9f662898015ad";
        const string expectedTagHex = "b094dac5d93471bdec1a502270e3cc6c";

        var plaintext = Convert.FromHexString(plaintextHex);
        using var key = new Aes256GcmKey(Convert.FromHexString(keyHex));
        var nonce = Convert.FromHexString(nonceHex);
        var ciphertext = new byte[plaintext.Length];
        Span<byte> tag = stackalloc byte[16];

        key.Seal(nonce, plaintext, ciphertext, tag);

        Assert.Equal(expectedCiphertextHex, Convert.ToHexString(ciphertext).ToLowerInvariant());
        Assert.Equal(expectedTagHex, Convert.ToHexString(tag).ToLowerInvariant());

        var opened = new byte[plaintext.Length];
        key.Open(nonce, ciphertext, tag, opened);
        Assert.Equal(plaintext, opened);
    }

    [Fact]
    public void Aes256Gcm_AuthenticatesHeaderAndRejectsTampering()
    {
        using var key = new Aes256GcmKey(Enumerable.Range(0, 32).Select(i => (byte)i).ToArray());
        var nonce = Enumerable.Range(32, 12).Select(i => (byte)i).ToArray();
        var aad = new byte[] { 0xde, 0xad, 0xbe, 0xef, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 };
        var plaintext = "tsubasa-sharp M0 AEAD roundtrip"u8.ToArray();
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];

        key.Seal(nonce, plaintext, ciphertext, tag, aad);

        var badCiphertext = ciphertext.ToArray();
        badCiphertext[0] ^= 0x01;
        var opened = new byte[plaintext.Length];
        Assert.Throws<AuthenticationTagMismatchException>(() => key.Open(nonce, badCiphertext, tag, opened, aad));

        var badTag = tag.ToArray();
        badTag[^1] ^= 0x01;
        Assert.Throws<AuthenticationTagMismatchException>(() => key.Open(nonce, ciphertext, badTag, opened, aad));

        var badAad = (byte[])aad.Clone();
        badAad[^1] ^= 0x01;
        Assert.Throws<AuthenticationTagMismatchException>(() => key.Open(nonce, ciphertext, tag, opened, badAad));

        key.Open(nonce, ciphertext, tag, opened, aad);
        Assert.Equal(plaintext, opened);
    }
}
