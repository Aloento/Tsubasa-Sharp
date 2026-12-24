using System.Security.Cryptography;
using TsubasaSharp.Crypto;

// Exercises the experimental internal SIMD backend directly. It is not wired into
// Aes256GcmKey because M0 benchmarks showed no gain over the BCL AesGcm baseline.
namespace TsubasaSharp.Crypto.Tests;

public sealed class AesGcmDifferentialTests
{
    [Fact]
    public void SimdAndBcl_AgreeAcrossLengthsAadAndRandomKeys()
    {
        // The experimental backend is x86 AES/PCLMUL/GFNI-specific; hosted runners may lack GFNI.
        if (!AesGcmSimd.IsSupported) return;
        var rng = new Random(0x5A17);
        int[] lengths = [0, 1, 2, 15, 16, 17, 31, 32, 33, 63, 64, 65, 127, 128, 129, 255, 1200];
        int[] aadLengths = [0, 1, 15, 16, 17, 33];
        foreach (var length in lengths)
        {
            foreach (var aadLength in aadLengths)
            {
                var keyBytes = RandomBytes(rng, 32);
                var nonce = RandomBytes(rng, 12);
                var plaintext = RandomBytes(rng, length);
                var aad = RandomBytes(rng, aadLength);
                var ourCiphertext = new byte[length];
                var ourTag = new byte[16];
                var bclCiphertext = new byte[length];
                var bclTag = new byte[16];
                using var our = new Aes256GcmKey(keyBytes);
                using var bcl = new AesGcm(keyBytes, 16);
                var simd = new AesGcmSimd(keyBytes);
                simd.Seal(nonce, plaintext, ourCiphertext, ourTag, aad);
                bcl.Encrypt(nonce, plaintext, bclCiphertext, bclTag, aad);
                Assert.Equal(bclCiphertext, ourCiphertext);
                Assert.Equal(bclTag, ourTag);
                var opened = new byte[length];
                simd.Open(nonce, ourCiphertext, ourTag, opened, aad);
                Assert.Equal(plaintext, opened);
            }
        }
    }

    [Fact]
    public void RandomDifferential_WithSeededGenerator()
    {
        if (!AesGcmSimd.IsSupported) return;
        var rng = new Random(0xC0FFEE);
        for (var i = 0; i < 120; i++)
        {
            var keyBytes = RandomBytes(rng, 32);
            var nonce = RandomBytes(rng, 12);
            var length = rng.Next(0, 1800);
            var aadLength = rng.Next(0, 70);
            var plaintext = RandomBytes(rng, length);
            var aad = RandomBytes(rng, aadLength);
            var ourCiphertext = new byte[length];
            var ourTag = new byte[16];
            var bclCiphertext = new byte[length];
            var bclTag = new byte[16];
            using var our = new Aes256GcmKey(keyBytes);
            using var bcl = new AesGcm(keyBytes, 16);
            var simd = new AesGcmSimd(keyBytes);
            simd.Seal(nonce, plaintext, ourCiphertext, ourTag, aad);
            bcl.Encrypt(nonce, plaintext, bclCiphertext, bclTag, aad);
            Assert.Equal(bclCiphertext, ourCiphertext);
            Assert.Equal(bclTag, ourTag);
            var opened = new byte[length];
            simd.Open(nonce, ourCiphertext, ourTag, opened, aad);
            Assert.Equal(plaintext, opened);
        }
    }

    [Fact]
    public void Open_WithBadTag_ThrowsAndSimdLeavesDestinationUntouched()
    {
        if (!AesGcmSimd.IsSupported) return;
        var keyBytes = RandomBytes(new Random(7), 32);
        var nonce = RandomBytes(new Random(8), 12);
        var aad = RandomBytes(new Random(9), 17);
        var plaintext = RandomBytes(new Random(10), 137);
        using var key = new Aes256GcmKey(keyBytes);
        var simd = new AesGcmSimd(keyBytes);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        key.Seal(nonce, plaintext, ciphertext, tag, aad);
        tag[0] ^= 0x80;
        var destination = Enumerable.Repeat((byte)0xA5, plaintext.Length).ToArray();
        Assert.Throws<AuthenticationTagMismatchException>(() => key.Open(nonce, ciphertext, tag, destination, aad));
        // The BCL backend zeroes the destination buffer on authentication failure; only
        // the experimental SIMD backend promises not to touch it before tag verification.
        var simdDestination = Enumerable.Repeat((byte)0x5A, plaintext.Length).ToArray();
        Assert.Throws<AuthenticationTagMismatchException>(() => simd.Open(nonce, ciphertext, tag, simdDestination, aad));
        Assert.All(simdDestination, value => Assert.Equal((byte)0x5A, value));
    }

    private static byte[] RandomBytes(Random rng, int length)
    {
        var bytes = new byte[length];
        rng.NextBytes(bytes);
        return bytes;
    }
}
