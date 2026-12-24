using System.Runtime.InteropServices;
using TsubasaSharp.Crypto;

namespace TsubasaSharp.Crypto.Tests;

public sealed class IpsacMbNativeTests
{
    [Fact]
    public void BackendSelection_ReportsNativeOrBuiltInConsistently()
    {
        var keyBytes = RandomBytes(new Random(0x1234), 32);
        using var auto = new Aes256GcmKey(keyBytes);
        using var forcedBuiltIn = new Aes256GcmKey(keyBytes, allowNative: false);
        Assert.Equal(Aes256GcmKey.BuiltInBackendName, forcedBuiltIn.BackendName);
        if (Aes256GcmKey.NativeAvailable)
        {
            Assert.Equal("Intel IPsec MB", auto.BackendName);
            Assert.Contains("Intel IPsec MB", Aes256GcmKey.ActiveBackend);
        }
        else
        {
            Assert.Equal(Aes256GcmKey.BuiltInBackendName, auto.BackendName);
        }
        Assert.False(string.IsNullOrWhiteSpace(Aes256GcmKey.NativeBackendStatus));
    }

    [Fact]
    public unsafe void SealBatch_MatchesBuiltIn_AcrossLengthsAadAndBurstBoundaries()
    {
        var rng = new Random(0xB47C4);
        var keyBytes = RandomBytes(rng, 32);
        var cases = new List<BatchCase>();
        int[] lengths = [0, 1, 2, 15, 16, 17, 31, 63, 64, 65, 127, 128, 1199, 1200, 1201];
        int[] aadLengths = [0, 1, 15, 16, 17, 33, 64, 65];
        foreach (var length in lengths)
            foreach (var aadLength in aadLengths)
                cases.Add(new BatchCase(RandomBytes(rng, length), RandomBytes(rng, 12), RandomBytes(rng, aadLength)));
        // 120 cases exceed the 64-job burst window and exercise queue wrap/flush.
        for (var i = 0; i < 60; i++)
            cases.Add(new BatchCase(RandomBytes(rng, rng.Next(0, 1800)), RandomBytes(rng, 12), RandomBytes(rng, rng.Next(0, 70))));

        using var auto = new Aes256GcmKey(keyBytes, allowNative: true);
        using var builtIn = new Aes256GcmKey(keyBytes, allowNative: false);
        var actual = SealAll(auto, cases);
        var expected = SealAll(builtIn, cases);
        for (var i = 0; i < cases.Count; i++)
        {
            Assert.Equal(expected[i].Ciphertext, actual[i].Ciphertext);
            Assert.Equal(expected[i].Tag, actual[i].Tag);
            var opened = new byte[cases[i].Plaintext.Length];
            auto.Open(cases[i].Nonce, actual[i].Ciphertext, actual[i].Tag, opened, cases[i].Aad);
            Assert.Equal(cases[i].Plaintext, opened);
        }
    }

    [Fact]
    public unsafe void SealBatch_EmptyBatch_IsNoOp()
    {
        var keyBytes = RandomBytes(new Random(42), 32);
        using var auto = new Aes256GcmKey(keyBytes, allowNative: true);
        auto.SealBatch(ReadOnlySpan<AesGcmBatchItem>.Empty);
    }

    [Fact]
    public unsafe void SealBatch_RejectsInvalidDescriptors()
    {
        var keyBytes = RandomBytes(new Random(43), 32);
        using var key = new Aes256GcmKey(keyBytes, allowNative: false);
        var dummy = new byte[32];
        fixed (byte* p = dummy)
        {
            var bad = new AesGcmBatchItem(p, p, p, p, p, -1, 0);
            Assert.Throws<ArgumentOutOfRangeException>(() => key.SealBatch(new[] { bad }));
            var nullCiphertext = new AesGcmBatchItem(p, p, null, p, p, 1, 0);
            Assert.Throws<ArgumentException>(() => key.SealBatch(new[] { nullCiphertext }));
            var nullNonce = new AesGcmBatchItem(null, p, p, p, p, 1, 0);
            Assert.Throws<ArgumentException>(() => key.SealBatch(new[] { nullNonce }));
        }
    }

    private static unsafe BatchOutput[] SealAll(Aes256GcmKey key, List<BatchCase> cases)
    {
        var pins = new List<GCHandle>(cases.Count * 5);
        var outputs = new BatchOutput[cases.Count];
        var descriptors = new AesGcmBatchItem[cases.Count];
        try
        {
            for (var i = 0; i < cases.Count; i++)
            {
                var c = cases[i];
                var ciphertext = new byte[c.Plaintext.Length];
                var tag = new byte[16];
                var hNonce = GCHandle.Alloc(c.Nonce, GCHandleType.Pinned); pins.Add(hNonce);
                var hPlain = GCHandle.Alloc(c.Plaintext, GCHandleType.Pinned); pins.Add(hPlain);
                var hCipher = GCHandle.Alloc(ciphertext, GCHandleType.Pinned); pins.Add(hCipher);
                var hTag = GCHandle.Alloc(tag, GCHandleType.Pinned); pins.Add(hTag);
                GCHandle hAad = default;
                byte* aadPtr = null;
                if (c.Aad.Length > 0)
                {
                    hAad = GCHandle.Alloc(c.Aad, GCHandleType.Pinned);
                    pins.Add(hAad);
                    aadPtr = (byte*)hAad.AddrOfPinnedObject();
                }
                descriptors[i] = new AesGcmBatchItem(
                    (byte*)hNonce.AddrOfPinnedObject(),
                    c.Plaintext.Length == 0 ? null : (byte*)hPlain.AddrOfPinnedObject(),
                    ciphertext.Length == 0 ? null : (byte*)hCipher.AddrOfPinnedObject(),
                    (byte*)hTag.AddrOfPinnedObject(),
                    aadPtr,
                    c.Plaintext.Length,
                    c.Aad.Length);
                outputs[i] = new BatchOutput(ciphertext, tag);
            }
            key.SealBatch(descriptors);
            return outputs;
        }
        finally
        {
            foreach (var pin in pins) pin.Free();
        }
    }

    private static byte[] RandomBytes(Random rng, int length)
    {
        var bytes = new byte[length];
        rng.NextBytes(bytes);
        return bytes;
    }

    private sealed record BatchCase(byte[] Plaintext, byte[] Nonce, byte[] Aad);
    private sealed record BatchOutput(byte[] Ciphertext, byte[] Tag);
}