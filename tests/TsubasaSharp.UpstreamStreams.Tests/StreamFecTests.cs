using System.Text.Json;
using Xunit;

namespace TsubasaSharp.UpstreamStreams.Tests;

public sealed class StreamFecTests
{
    private static JsonElement Root => JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Vectors", "stream-fec-kat.json"))).RootElement;

    private static byte[] Bytes(string hex) => Convert.FromHexString(hex);
    private static string Hex(ReadOnlySpan<byte> bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    private static ReadOnlyMemory<byte>[] Sources(JsonElement vector)
    {
        JsonElement list = vector.GetProperty("sourcesHex");
        ReadOnlyMemory<byte>[] sources = new ReadOnlyMemory<byte>[list.GetArrayLength()];
        for (int i = 0; i < sources.Length; i++) sources[i] = Bytes(list[i].GetString()!);
        return sources;
    }

    [Fact]
    public void Metadata_IsTheIndependentVectorSet()
    {
        JsonElement root = Root;
        Assert.Equal(1, root.GetProperty("schema").GetInt32());
        Assert.Equal(5, root.GetProperty("cases").GetArrayLength());
    }

    [Fact]
    public void RepairVectors_MatchSeedsAndCodedSymbols()
    {
        foreach (JsonElement vector in Root.GetProperty("cases").EnumerateArray())
        {
            string name = vector.GetProperty("name").GetString()!;
            ReadOnlyMemory<byte>[] sources = Sources(vector);
            int symbolLength = vector.GetProperty("symbolLength").GetInt32();
            Assert.Equal(symbolLength, StreamFec.SymbolLength(sources));
            JsonElement indices = vector.GetProperty("repairIndices");
            JsonElement seeds = vector.GetProperty("seeds");
            JsonElement repairs = vector.GetProperty("repairsHex");
            for (int r = 0; r < indices.GetArrayLength(); r++)
            {
                uint expectedSeed = seeds[r].GetUInt32();
                Assert.Equal(expectedSeed, StreamFec.RepairSeed(indices[r].GetInt32()));
                byte[] coded = StreamFec.EncodeRepair(sources, symbolLength, expectedSeed);
                Assert.Equal(repairs[r].GetString(), Hex(coded));
            }
        }
    }

    [Fact]
    public void EncodeRepairs_UsesRepairSeedSequence()
    {
        ReadOnlyMemory<byte>[] sources = [Bytes("01020304"), Bytes("0506"), Bytes("")];
        int e = StreamFec.SymbolLength(sources);
        StreamFecRepair[] repairs = StreamFec.EncodeRepairs(sources, e, 3, 4);
        Assert.Equal(4, repairs.Length);
        for (int i = 0; i < repairs.Length; i++)
        {
            Assert.Equal(StreamFec.RepairSeed(3 + i), repairs[i].Seed);
            Assert.Equal(StreamFec.EncodeRepair(sources, e, repairs[i].Seed), repairs[i].Coded);
        }
    }

    [Fact]
    public void Coefficients_AreNonZeroAndDeterministic()
    {
        byte[] first = new byte[1024];
        byte[] second = new byte[1024];
        StreamFec.FillCoefficients(first, 0x12345678u);
        StreamFec.FillCoefficients(second, 0x12345678u);
        Assert.Equal(first, second);
        Assert.All(first, value => Assert.NotEqual(0, value));
        Assert.NotEqual(Hex(first), Hex(new byte[1024]));
        byte[] other = new byte[1024];
        StreamFec.FillCoefficients(other, 0x12345679u);
        Assert.NotEqual(Hex(first), Hex(other));
        byte[] tail = new byte[3];
        StreamFec.FillCoefficients(tail, 0x12345678u);
        Assert.Equal(first.AsSpan(0, 3).ToArray(), tail);
    }

    [Fact]
    public void RebuildVectors_RecoverDroppedSourcesAndKeepPresent()
    {
        foreach (JsonElement vector in Root.GetProperty("cases").EnumerateArray())
        {
            string name = vector.GetProperty("name").GetString()!;
            ReadOnlyMemory<byte>[] sources = Sources(vector);
            int symbolLength = vector.GetProperty("symbolLength").GetInt32();
            HashSet<int> dropped = new();
            foreach (JsonElement index in vector.GetProperty("dropped").EnumerateArray()) dropped.Add(index.GetInt32());
            ReadOnlyMemory<byte>?[] have = new ReadOnlyMemory<byte>?[sources.Length];
            for (int i = 0; i < sources.Length; i++) if (!dropped.Contains(i)) have[i] = sources[i];
            JsonElement seeds = vector.GetProperty("seeds");
            JsonElement repairsHex = vector.GetProperty("repairsHex");
            List<StreamFecRepair> repairs = new();
            for (int r = 0; r < seeds.GetArrayLength(); r++) repairs.Add(new StreamFecRepair(seeds[r].GetUInt32(), Bytes(repairsHex[r].GetString()!)));

            Assert.True(StreamFec.TryRebuild(have, repairs, symbolLength, out byte[]?[]? recovered), name);
            Assert.NotNull(recovered);
            for (int i = 0; i < sources.Length; i++) Assert.Equal(sources[i].ToArray(), recovered![i]);
            JsonElement expected = vector.GetProperty("recoveredHex");
            foreach (JsonProperty pair in expected.EnumerateObject())
                Assert.Equal(pair.Value.GetString(), Hex(recovered![int.Parse(pair.Name)]!));

            // One repair fewer than there are missing sources cannot determine them.
            int missing = dropped.Count;
            if (missing > 1)
            {
                Assert.False(StreamFec.TryRebuild(have, repairs.GetRange(0, missing - 1), symbolLength, out _));
            }

            // A duplicated repair adds no independent equation.
            if (missing > 1)
            {
                List<StreamFecRepair> duplicated = new();
                for (int r = 0; r < missing - 1; r++) duplicated.Add(repairs[r]);
                duplicated.Add(repairs[0]);
                Assert.False(StreamFec.TryRebuild(have, duplicated, symbolLength, out _));
                duplicated.Add(repairs[missing - 1]);
                Assert.True(StreamFec.TryRebuild(have, duplicated, symbolLength, out byte[]?[]? solved));
                Assert.Equal(sources[Array.FindIndex(have, p => p is null)].ToArray(), solved![Array.FindIndex(have, p => p is null)]);
            }
        }
    }

    [Fact]
    public void Rebuild_RejectsTruncatedOrCorruptSymbols()
    {
        ReadOnlyMemory<byte>[] sources = [Bytes("aabb"), Bytes("ccddeeff")];
        int e = StreamFec.SymbolLength(sources);
        StreamFecRepair[] repairs = StreamFec.EncodeRepairs(sources, e, 0, 2);
        ReadOnlyMemory<byte>?[] have = [null, sources[1]];
        Assert.True(StreamFec.TryRebuild(have, repairs, e, out _));

        StreamFecRepair shortOne = new(repairs[0].Seed, repairs[0].Coded.AsSpan(0, e - 1).ToArray());
        Assert.False(StreamFec.TryRebuild(have, [shortOne, shortOne], e, out _));

        byte[] corruptBytes = (byte[])repairs[0].Coded.Clone();
        corruptBytes[0] = 0xFF;
        corruptBytes[1] = 0xFF;
        StreamFecRepair corrupt = new(repairs[0].Seed, corruptBytes);
        Assert.False(StreamFec.TryRebuild(have, [corrupt, repairs[1]], e, out _));
    }

    [Fact]
    public void Rebuild_WithAllSourcesPresentReturnsCopies()
    {
        ReadOnlyMemory<byte>[] sources = [Bytes("01"), Bytes(""), Bytes("0203")];
        ReadOnlyMemory<byte>?[] have = [sources[0], sources[1], sources[2]];
        Assert.True(StreamFec.TryRebuild(have, Array.Empty<StreamFecRepair>(), StreamFec.SymbolLength(sources), out byte[]?[]? recovered));
        Assert.Equal(3, recovered!.Length);
        Assert.Equal(sources[2].ToArray(), recovered[2]);
        byte[] copy = Assert.IsType<byte[]>(recovered[2]);
        copy[0] ^= 0xFF;
        Assert.Equal(0x02, sources[2].Span[0]);
    }
}