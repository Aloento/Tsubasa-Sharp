using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Json;
using TsubasaSharp.Crypto.Fec;

namespace TsubasaSharp.Crypto.Tests;

public sealed class FecEncoderTests
{
    private static byte Pattern(int length, int seed)
    {
        return (byte)((length * 31 + seed * 17 + 7) & 0xFF);
    }

    private static byte[] MakeSource(int length, int seed)
    {
        var source = new byte[length];
        for (var i = 0; i < length; i++) source[i] = Pattern(i, seed);
        return source;
    }

    // Deliberately independent scalar model of the documented repair equation:
    // symbol_j = BE16(len_j) || payload_j, zero-extended to E = max(len_j) + 2;
    // repair_r = sum_j gfMul(coeff_j(repairSeed(gen, r)), symbol_j).
    private static byte[] ScalarRepair(IReadOnlyList<byte[]> sources, uint generation, int repairIndex)
    {
        var symbolLength = sources.Max(s => s.Length) + 2;
        var repair = new byte[symbolLength];
        Span<byte> coefficients = stackalloc byte[sources.Count];
        FecStripeEncoder.FillCoefficients(coefficients, FecStripeEncoder.RepairSeed(generation, repairIndex));
        for (var j = 0; j < sources.Count; j++)
        {
            var symbol = new byte[symbolLength];
            BinaryPrimitives.WriteUInt16BigEndian(symbol, (ushort)sources[j].Length);
            sources[j].CopyTo(symbol, 2);
            for (var i = 0; i < symbolLength; i++)
                repair[i] ^= GaloisField256.Multiply(coefficients[j], symbol[i]);
        }
        return repair;
    }

    [Fact]
    public void Seal_MatchesScalarEquation_ForMixedLengthsAndGenerations()
    {
        const int maxPayload = 1217;
        var encoder = new FecStripeEncoder(maxSources: 16, maxRepairs: 4, maxPayloadLength: maxPayload);
        var lengthsPerRound = new[]
        {
            new[] { 0 },
            new[] { 1, 0, 2 },
            new[] { 31, 32, 33, 1, 0, 63, 64, 65 },
            new[] { 32, 1200, 17, 1217, 16, 33, 0, 1 },
            Enumerable.Repeat(1200, 16).ToArray(),
        };

        for (var round = 0; round < lengthsPerRound.Length * 2; round++)
        {
            var lengths = lengthsPerRound[round % lengthsPerRound.Length];
            var generation = encoder.Generation;
            var sources = new List<byte[]>();
            for (var j = 0; j < lengths.Length; j++)
            {
                var source = MakeSource(lengths[j], round + j);
                var expectedSource = source.ToArray();
                sources.Add(expectedSource);
                Assert.Equal(j, encoder.AddSource(source));
                // Mutating the caller's array after AddSource must not change the encoder.
                Array.Fill(source, (byte)0xA5);
            }
            Assert.Equal(lengths.Length, encoder.Pending);

            var repairCount = round % 3 == 0 ? 4 : 1;
            Assert.Equal(repairCount, encoder.Seal(repairCount));
            Assert.Equal(0, encoder.Pending);
            Assert.Equal(generation + 1, encoder.Generation);

            for (var r = 0; r < repairCount; r++)
            {
                var repair = encoder.GetRepair(r).ToArray();
                Assert.Equal(lengths.Max() + 2, repair.Length);
                Assert.Equal(ScalarRepair(sources, generation, r), repair);
            }
        }
    }

    [Fact]
    public void Seal_MatchesUpstreamGoReference_SymbolForSymbol()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Vectors", "fec-upstream-kat.json");
        var json = File.ReadAllText(path);
        var vector = JsonSerializer.Deserialize<FecUpstreamVector>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var sources = vector.SourcesHex.Select(Convert.FromHexString).ToArray();
        var encoder = new FecStripeEncoder(sources.Length, vector.RepairsHex.Length, sources.Max(s => s.Length));

        for (var j = 0; j < sources.Length; j++) encoder.AddSource(sources[j]);
        // Source from a fresh encoder: generation starts at 0, like upstream NewEncoder().
        Assert.Equal(vector.Generation, encoder.Generation);
        Assert.Equal(vector.RepairsHex.Length, encoder.Seal(vector.RepairsHex.Length));

        for (var r = 0; r < vector.RepairsHex.Length; r++)
            Assert.Equal(vector.RepairsHex[r], Convert.ToHexString(encoder.GetRepair(r)).ToLowerInvariant());
        Assert.Equal(vector.Seeds, vector.RepairsHex.Select((_, r) => FecStripeEncoder.RepairSeed(vector.Generation, r)).ToArray());
    }

    [Fact]
    public void Seal_ZeroRepairs_ConsumesGenerationWithoutWritingAnyRepair()
    {
        var encoder = new FecStripeEncoder(4, 2, 100);
        encoder.AddSource(MakeSource(10, 1));
        Assert.Equal(0, encoder.Seal(0));
        Assert.Equal(0, encoder.Pending);
        Assert.Equal(1u, encoder.Generation);
        Assert.Equal(0, encoder.Seal(1)); // empty generation does not advance again
        Assert.Equal(1u, encoder.Generation);
    }

    [Fact]
    public void AddSource_ValidatesCapacityAndPayloadLimit()
    {
        var encoder = new FecStripeEncoder(1, 1, 8);
        encoder.AddSource(new byte[8]);
        Assert.Throws<InvalidOperationException>(() => encoder.AddSource(new byte[1]));
        Assert.Throws<ArgumentException>(() => new FecStripeEncoder(1, 1, 8).AddSource(new byte[9]));
        Assert.Throws<ArgumentOutOfRangeException>(() => encoder.Seal(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => encoder.Seal(2));
    }

    [Fact]
    public unsafe void AddPrefixedSource_ZeroCopyMatchesCopiedEncoder_AndFitsPaddedStride()
    {
        Assert.Equal(1280, FecStripeEncoder.GetPaddedSymbolLength(1216));
        const int maxPayload = 1200;
        var payloads = new[]
        {
            MakeSource(0, 1), MakeSource(1, 2), MakeSource(17, 3), MakeSource(1200, 4),
            MakeSource(32, 5), MakeSource(64, 6), MakeSource(65, 7), MakeSource(1199, 8),
        };
        var stride = FecStripeEncoder.GetPaddedSymbolLength(maxPayload);
        var encoder = new FecStripeEncoder(payloads.Length, 4, maxPayload);
        var copied = new FecStripeEncoder(payloads.Length, 4, maxPayload);
        var pins = new List<GCHandle>();
        try
        {
            for (var i = 0; i < payloads.Length; i++)
            {
                var symbol = new byte[stride];
                BinaryPrimitives.WriteUInt16BigEndian(symbol, (ushort)payloads[i].Length);
                payloads[i].CopyTo(symbol, 2);
                var pin = GCHandle.Alloc(symbol, GCHandleType.Pinned);
                pins.Add(pin);
                var slot = encoder.AddPrefixedSource((byte*)pin.AddrOfPinnedObject(), payloads[i].Length + 2);
                Assert.Equal(i, slot);
                copied.AddSource(payloads[i]);
            }
            Assert.Equal(4, encoder.Seal(4));
            Assert.Equal(4, copied.Seal(4));
            for (var r = 0; r < 4; r++)
                Assert.Equal(copied.GetRepair(r).ToArray(), encoder.GetRepair(r).ToArray());
        }
        finally
        {
            foreach (var pin in pins) pin.Free();
        }

        var bad = new byte[stride];
        fixed (byte* badPtr = bad)
        {
            AssertPrefixedSourceThrows(encoder, badPtr, 4);
        }
    }

    private static unsafe void AssertPrefixedSourceThrows(FecStripeEncoder encoder, byte* symbol, int length)
    {
        Assert.Throws<ArgumentException>(() => encoder.AddPrefixedSource(symbol, length));
    }

    [Fact]
    public void SteadyState_AddSourceAndSeal_DoNotAllocateManagedMemory()
    {
        var encoder = new FecStripeEncoder(16, 4, 1200);
        var payload = MakeSource(1200, 3);

        for (var warm = 0; warm < 200; warm++)
        {
            for (var j = 0; j < 16; j++) encoder.AddSource(payload);
            encoder.Seal(4);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 500; i++)
        {
            for (var j = 0; j < 16; j++) encoder.AddSource(payload);
            encoder.Seal(4);
            Sink ^= encoder.GetRepair(0)[^1];
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
        Assert.NotEqual(0, Sink); // keeps the repair read observable
    }

    private static byte Sink;

    private sealed record FecUpstreamVector(uint Generation, string[] SourcesHex, string[] RepairsHex, uint[] Seeds);
}
