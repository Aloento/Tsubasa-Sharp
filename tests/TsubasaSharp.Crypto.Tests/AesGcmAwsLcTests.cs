using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace TsubasaSharp.Crypto.Tests;

/// <summary>
/// AWS-LC EVP AEAD backend coverage. Native-only cases return early when the
/// library is unavailable; setting TSUBASA_AEAD_REQUIRE_NATIVE=1 turns that skip into a
/// failure so a native CI run cannot silently exercise only the fallback.
/// </summary>
public sealed unsafe class AesGcmAwsLcTests
{
    private static bool RequireNativeOrSkip()
    {
        if (AesGcmAwsLc.Available) return true;
        if (Environment.GetEnvironmentVariable("TSUBASA_AEAD_REQUIRE_NATIVE") == "1")
            Assert.True(AesGcmAwsLc.Available, $"AWS-LC native backend is required but unavailable: {AesGcmAwsLc.Diagnostic}");
        return false; // xunit 2.x has no dynamic skip; mirrors the existing SIMD tests.
    }

    [Fact]
    public void ExpectedBackend_FromEnvironment_MatchesRuntimeSelection()
    {
        string? expected = Environment.GetEnvironmentVariable("TSUBASA_AEAD_EXPECT_BACKEND");
        if (string.IsNullOrEmpty(expected)) return;
        if (expected == "awslc")
        {
            Assert.True(AesGcmAwsLc.Available, AesGcmAwsLc.Diagnostic);
            Assert.StartsWith("AWS-LC EVP AEAD ", Aes256GcmKey.ActiveBackend);
            using var key = new Aes256GcmKey(new byte[32]);
            Assert.Equal(AesGcmAwsLc.BackendName, key.BackendName);
        }
        else if (expected == "bcl")
        {
            Assert.False(AesGcmAwsLc.Available, AesGcmAwsLc.Diagnostic);
            Assert.Equal(Aes256GcmKey.BuiltInBackendName, Aes256GcmKey.ActiveBackend);
            using var key = new Aes256GcmKey(new byte[32]);
            Assert.Equal(Aes256GcmKey.BuiltInBackendName, key.BackendName);
        }
        else throw new InvalidOperationException("TSUBASA_AEAD_EXPECT_BACKEND must be awslc or bcl");
    }

    [Fact]
    public void BackendStatus_IsConsistentWithSelection()
    {
        Assert.False(string.IsNullOrWhiteSpace(Aes256GcmKey.NativeBackendStatus));
        Assert.Equal(AesGcmAwsLc.Available, Aes256GcmKey.NativeAvailable);
        if (!AesGcmAwsLc.Available)
        {
            Assert.Equal(Aes256GcmKey.BuiltInBackendName, Aes256GcmKey.ActiveBackend);
            Assert.Equal(string.Empty, AesGcmAwsLc.Version);
            Assert.Equal(string.Empty, AesGcmAwsLc.LibraryPath);
            using var fallback = new Aes256GcmKey(new byte[32]);
            Assert.Equal(Aes256GcmKey.BuiltInBackendName, fallback.BackendName);
            return;
        }

        Assert.StartsWith("AWS-LC EVP AEAD ", Aes256GcmKey.ActiveBackend);
        Assert.Equal(
            $"{AesGcmAwsLc.BackendName} {AesGcmAwsLc.Version} ({AesGcmAwsLc.FeatureSummary})",
            Aes256GcmKey.ActiveBackend);
        Assert.False(string.IsNullOrWhiteSpace(AesGcmAwsLc.Version));
        Assert.DoesNotContain("AWS-LC", AesGcmAwsLc.Version);
        Assert.True(AesGcmAwsLc.Diagnostic.Contains("AWS-LC", StringComparison.Ordinal));
        Assert.True(File.Exists(AesGcmAwsLc.LibraryPath), $"loaded library path does not exist: {AesGcmAwsLc.LibraryPath}");
        using var key = new Aes256GcmKey(new byte[32]);
        Assert.Equal(AesGcmAwsLc.BackendName, key.BackendName);
    }

    [Fact]
    public void AllowNativeFalse_UsesBuiltInBackend()
    {
        var keyBytes = Enumerable.Range(0, 32).Select(i => (byte)(i * 7 + 3)).ToArray();
        var nonce = Enumerable.Range(0, 12).Select(i => (byte)(i + 40)).ToArray();
        var aad = "header"u8.ToArray();
        var plaintext = "forced builtin AEAD path"u8.ToArray();
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        using var key = new Aes256GcmKey(keyBytes, allowNative: false);
        Assert.Equal(Aes256GcmKey.BuiltInBackendName, key.BackendName);
        key.Seal(nonce, plaintext, ciphertext, tag, aad);
        using var bcl = new AesGcm(keyBytes, 16);
        var expectedCiphertext = new byte[plaintext.Length];
        var expectedTag = new byte[16];
        bcl.Encrypt(nonce, plaintext, expectedCiphertext, expectedTag, aad);
        Assert.Equal(expectedCiphertext, ciphertext);
        Assert.Equal(expectedTag, tag);
        var opened = new byte[plaintext.Length];
        key.Open(nonce, ciphertext, tag, opened, aad);
        Assert.Equal(plaintext, opened);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("aws-lc", false)]
    [InlineData("bclx", false)]
    [InlineData("bcl", true)]
    [InlineData("BCL", true)]
    [InlineData(" builtin ", true)]
    [InlineData("BuiltIn", true)]
    public void IsNativeDisabled_ParsesBackendSelector(string? value, bool expected)
    {
        Assert.Equal(expected, AesGcmAwsLc.IsNativeDisabled(value));
    }

    [Fact]
    public void EnvironmentOverride_Bcl_DisablesNativeForFreshProcess()
    {
        // In a normal run this is a no-op: the static backend is chosen once per
        // process. Run the suite with TSUBASA_AEAD_BACKEND=bcl (a documented
        // verification command) to exercise the environment gate for real.
        string? requested = Environment.GetEnvironmentVariable("TSUBASA_AEAD_BACKEND");
        if (!AesGcmAwsLc.IsNativeDisabled(requested)) return;

        Assert.False(AesGcmAwsLc.Available, "TSUBASA_AEAD_BACKEND=bcl|builtin must disable AWS-LC");
        Assert.Equal(Aes256GcmKey.BuiltInBackendName, Aes256GcmKey.ActiveBackend);
        Assert.Contains("TSUBASA_AEAD_BACKEND", AesGcmAwsLc.Diagnostic);
        using var key = new Aes256GcmKey(new byte[32]);
        Assert.Equal(Aes256GcmKey.BuiltInBackendName, key.BackendName);
        var nonce = new byte[12];
        var plaintext = "bcl override"u8.ToArray();
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        key.Seal(nonce, plaintext, ciphertext, tag);
        using var bcl = new AesGcm(new byte[32], 16);
        var expectedCiphertext = new byte[plaintext.Length];
        var expectedTag = new byte[16];
        bcl.Encrypt(nonce, plaintext, expectedCiphertext, expectedTag);
        Assert.Equal(expectedCiphertext, ciphertext);
        Assert.Equal(expectedTag, tag);
        var opened = new byte[plaintext.Length];
        key.Open(nonce, ciphertext, tag, opened);
        Assert.Equal(plaintext, opened);
    }

    [Fact]
    public void NativeDifferential_SealOpen_AcrossLengthsAndAad()
    {
        if (!RequireNativeOrSkip()) return;
        var rng = new Random(0xA51C);
        int[] lengths = [0, 1, 2, 15, 16, 17, 31, 32, 33, 63, 64, 65, 127, 128, 129, 255, 256, 257, 511, 512, 1023, 1024, 4096];
        int[] aadLengths = [0, 1, 15, 16, 17, 33];
        foreach (int length in lengths)
        {
            foreach (int aadLength in aadLengths)
            {
                var keyBytes = RandomBytes(rng, 32);
                var nonce = RandomBytes(rng, 12);
                var plaintext = RandomBytes(rng, length);
                var aad = RandomBytes(rng, aadLength);
                var ourCiphertext = new byte[length];
                var ourTag = new byte[16];
                var bclCiphertext = new byte[length];
                var bclTag = new byte[16];
                using var ours = new Aes256GcmKey(keyBytes);
                using var bcl = new AesGcm(keyBytes, 16);
                Assert.Equal(AesGcmAwsLc.BackendName, ours.BackendName);
                ours.Seal(nonce, plaintext, ourCiphertext, ourTag, aad);
                bcl.Encrypt(nonce, plaintext, bclCiphertext, bclTag, aad);
                Assert.Equal(bclCiphertext, ourCiphertext);
                Assert.Equal(bclTag, ourTag);

                var opened = new byte[length];
                ours.Open(nonce, bclCiphertext, bclTag, opened, aad);
                Assert.Equal(plaintext, opened);
                var openedByBcl = new byte[length];
                bcl.Decrypt(nonce, ourCiphertext, ourTag, openedByBcl, aad);
                Assert.Equal(plaintext, openedByBcl);

                var badTag = (byte[])ourTag.Clone();
                badTag[rng.Next(badTag.Length)] ^= 0x01;
                var destination = Enumerable.Repeat((byte)0xA5, length).ToArray();
                Assert.Throws<AuthenticationTagMismatchException>(() => ours.Open(nonce, ourCiphertext, badTag, destination, aad));
                Assert.All(destination, b => Assert.Equal((byte)0, b));

                if (length > 0)
                {
                    var badCiphertext = (byte[])ourCiphertext.Clone();
                    badCiphertext[rng.Next(length)] ^= 0x20;
                    destination.AsSpan().Fill(0xA5);
                    Assert.Throws<AuthenticationTagMismatchException>(() => ours.Open(nonce, badCiphertext, ourTag, destination, aad));
                    Assert.All(destination, b => Assert.Equal((byte)0, b));
                }

                if (aadLength > 0)
                {
                    var badAad = (byte[])aad.Clone();
                    badAad[rng.Next(aadLength)] ^= 0x04;
                    destination.AsSpan().Fill(0xA5);
                    Assert.Throws<AuthenticationTagMismatchException>(() => ours.Open(nonce, ourCiphertext, ourTag, destination, badAad));
                    Assert.All(destination, b => Assert.Equal((byte)0, b));
                }
            }
        }
    }

    [Fact]
    public void NativeDifferential_RandomMessages_Seeded()
    {
        if (!RequireNativeOrSkip()) return;
        var rng = new Random(0xC0FFEE);
        for (int i = 0; i < 100; i++)
        {
            var keyBytes = RandomBytes(rng, 32);
            var nonce = RandomBytes(rng, 12);
            var plaintext = RandomBytes(rng, rng.Next(0, 4100));
            var aad = RandomBytes(rng, rng.Next(0, 130));
            var ourCiphertext = new byte[plaintext.Length];
            var ourTag = new byte[16];
            var bclCiphertext = new byte[plaintext.Length];
            var bclTag = new byte[16];
            using var ours = new Aes256GcmKey(keyBytes);
            using var bcl = new AesGcm(keyBytes, 16);
            ours.Seal(nonce, plaintext, ourCiphertext, ourTag, aad);
            bcl.Encrypt(nonce, plaintext, bclCiphertext, bclTag, aad);
            Assert.Equal(bclCiphertext, ourCiphertext);
            Assert.Equal(bclTag, ourTag);
            var opened = new byte[plaintext.Length];
            ours.Open(nonce, ourCiphertext, ourTag, opened, aad);
            Assert.Equal(plaintext, opened);
        }
    }

    [Fact]
    public void SealBatch_NativeAndBuiltIn_AgreeWithBcl()
    {
        var rng = new Random(0xBA7C4);
        int[] lengths = [0, 1, 2, 15, 16, 17, 31, 32, 33, 64, 127, 128, 129, 255, 256, 511, 1024, 1500];
        int count = lengths.Length;
        var keyBytes = RandomBytes(rng, 32);
        var nonces = new byte[count][];
        var plains = new byte[count][];
        var aads = new byte[count][];
        for (int i = 0; i < count; i++)
        {
            nonces[i] = RandomBytes(rng, 12);
            plains[i] = RandomBytes(rng, lengths[i]);
            aads[i] = i % 4 == 0 ? [] : RandomBytes(rng, i * 3 + 1);
        }

        using var bcl = new AesGcm(keyBytes, 16);
        var expectedCiphertexts = new byte[count][];
        var expectedTags = new byte[count][];
        for (int i = 0; i < count; i++)
        {
            expectedCiphertexts[i] = new byte[lengths[i]];
            expectedTags[i] = new byte[16];
            bcl.Encrypt(nonces[i], plains[i], expectedCiphertexts[i], expectedTags[i], aads[i]);
        }

        if (AesGcmAwsLc.Available)
        {
            using var nativeKey = new Aes256GcmKey(keyBytes);
            Assert.Equal(AesGcmAwsLc.BackendName, nativeKey.BackendName);
            var (ciphertexts, tags) = SealBatchWith(nativeKey, nonces, plains, aads);
            for (int i = 0; i < count; i++)
            {
                Assert.Equal(expectedCiphertexts[i], ciphertexts[i]);
                Assert.Equal(expectedTags[i], tags[i]);
            }
        }
        else
        {
            Assert.True(Environment.GetEnvironmentVariable("TSUBASA_AEAD_REQUIRE_NATIVE") != "1", AesGcmAwsLc.Diagnostic);
        }

        using var forcedBuiltIn = new Aes256GcmKey(keyBytes, allowNative: false);
        var (bclCiphertexts, bclTags) = SealBatchWith(forcedBuiltIn, nonces, plains, aads);
        for (int i = 0; i < count; i++)
        {
            Assert.Equal(expectedCiphertexts[i], bclCiphertexts[i]);
            Assert.Equal(expectedTags[i], bclTags[i]);
        }

        // An empty batch is a no-op on both paths.
        forcedBuiltIn.SealBatch(ReadOnlySpan<AesGcmBatchItem>.Empty);
        using var nativeOrBuiltIn = new Aes256GcmKey(keyBytes);
        nativeOrBuiltIn.SealBatch(ReadOnlySpan<AesGcmBatchItem>.Empty);
    }

    [Fact]
    public void SealBatch_ValidatesPointersAndLengths()
    {
        using var key = new Aes256GcmKey(new byte[32]);
        byte[] buffer = new byte[32];
        fixed (byte* p = buffer)
        {
            var nullNonce = new[] { new AesGcmBatchItem(null, p, p, p, null, 1, 0) };
            Assert.Throws<ArgumentException>(() => key.SealBatch(nullNonce));
            var nullTag = new[] { new AesGcmBatchItem(p, p, p, null, null, 1, 0) };
            Assert.Throws<ArgumentException>(() => key.SealBatch(nullTag));
            var negativeLength = new[] { new AesGcmBatchItem(p, p, p, p, null, -1, 0) };
            Assert.Throws<ArgumentOutOfRangeException>(() => key.SealBatch(negativeLength));
            var nullPlaintext = new[] { new AesGcmBatchItem(p, null, p, p, null, 1, 0) };
            Assert.Throws<ArgumentException>(() => key.SealBatch(nullPlaintext));
        }
    }

    private static (byte[][] ciphertexts, byte[][] tags) SealBatchWith(
        Aes256GcmKey key, byte[][] nonces, byte[][] plains, byte[][] aads)
    {
        int count = plains.Length;
        var ciphertexts = new byte[count][];
        var tags = new byte[count][];
        var handles = new List<GCHandle>();
        try
        {
            var items = new AesGcmBatchItem[count];
            for (int i = 0; i < count; i++)
            {
                ciphertexts[i] = new byte[plains[i].Length];
                tags[i] = new byte[Aes256GcmKey.TagSize];
                items[i] = new AesGcmBatchItem(
                    Pin(nonces[i]), Pin(plains[i]), Pin(ciphertexts[i]), Pin(tags[i]), Pin(aads[i]),
                    plains[i].Length, aads[i].Length);
            }
            key.SealBatch(items);
        }
        finally
        {
            foreach (GCHandle handle in handles) handle.Free();
        }
        return (ciphertexts, tags);

        byte* Pin(byte[] array)
        {
            if (array.Length == 0) return null;
            GCHandle handle = GCHandle.Alloc(array, GCHandleType.Pinned);
            handles.Add(handle);
            return (byte*)handle.AddrOfPinnedObject();
        }
    }

    private static byte[] RandomBytes(Random rng, int length)
    {
        var bytes = new byte[length];
        rng.NextBytes(bytes);
        return bytes;
    }
}
