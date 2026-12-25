using TsubasaSharp.Crypto.Fec;

namespace TsubasaSharp.Crypto.Tests;

public sealed class FecDecoderTests
{
    private const int MaxSourceCount = 1024;
    private const int MaxSymbolLength = 65535;

    private static byte[] MakeSource(int length, int seed)
    {
        var data = new byte[length];
        var state = (uint)(seed * 31 + 17) | 1U;
        for (var i = 0; i < length; i++)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            data[i] = (byte)(state >> 24);
        }
        return data;
    }

    private static byte[] MakeRepair(IReadOnlyList<byte[]> sources, uint seed)
    {
        var symbolLength = sources.Max(source => source.Length) + 2;
        var repair = new byte[symbolLength];
        Span<byte> coefficients = stackalloc byte[sources.Count];
        FecStripeEncoder.FillCoefficients(coefficients, seed);
        for (var sourceIndex = 0; sourceIndex < sources.Count; sourceIndex++)
        {
            var factor = coefficients[sourceIndex];
            var payload = sources[sourceIndex];
            repair[0] ^= GaloisField256.Multiply(factor, (byte)(payload.Length >> 8));
            repair[1] ^= GaloisField256.Multiply(factor, (byte)payload.Length);
            for (var i = 0; i < payload.Length; i++)
                repair[2 + i] ^= GaloisField256.Multiply(factor, payload[i]);
        }
        return repair;
    }

    private static ushort NormalizedPair(uint seed)
    {
        Span<byte> coefficients = stackalloc byte[2];
        FecStripeEncoder.FillCoefficients(coefficients, seed);
        if (coefficients[0] == 0)
            return coefficients[1];
        var inverse = GaloisField256.Inverse(coefficients[0]);
        return (ushort)(0x100 | GaloisField256.Multiply(coefficients[1], inverse));
    }

    private static (uint First, uint Second) FindDependentSeedPair()
    {
        var classes = new Dictionary<ushort, uint>();
        for (uint seed = 0; seed < 10000; seed++)
        {
            var normalized = NormalizedPair(seed);
            if (classes.TryGetValue(normalized, out var first))
                return (first, seed);
            classes.Add(normalized, seed);
        }
        throw new InvalidOperationException("could not find dependent two-column seeds");
    }

    private static (uint[] DependentSeeds, uint IndependentSeed) FindDependentSeeds(int count)
    {
        var classes = new Dictionary<ushort, List<uint>>();
        for (uint seed = 0; seed < 200000; seed++)
        {
            var normalized = NormalizedPair(seed);
            if (!classes.TryGetValue(normalized, out var seeds))
            {
                seeds = [];
                classes.Add(normalized, seeds);
            }
            seeds.Add(seed);
            if (seeds.Count < count)
                continue;

            for (uint candidate = 0; ; candidate++)
            {
                if (NormalizedPair(candidate) != normalized)
                    return (seeds.Take(count).ToArray(), candidate);
            }
        }
        throw new InvalidOperationException("could not find enough dependent two-column seeds");
    }

    private static void CollectSymbols(
        IEnumerable<FecRecoveredSymbol> emitted,
        Dictionary<(uint Generation, int SourceIndex), FecRecoveredSymbol> collected)
    {
        foreach (var symbol in emitted)
        {
            Assert.True(
                collected.TryAdd((symbol.Generation, symbol.SourceIndex), symbol),
                $"duplicate emission for generation {symbol.Generation} source {symbol.SourceIndex}");
        }
    }

    [Fact]
    public void UpstreamOracleVectors_ReplayExactlyWithoutDuplicateEmissions()
    {
        var file = VectorLoader.Load<FecDecoderKatFile>("fec-decoder-kat.json");
        Assert.Equal(1, file.Schema);
        Assert.Equal("808c8d6b231d4e1fc29f75843717d72ce63227ff", file.UpstreamCommit);
        Assert.Equal("benchmarks/oracle-upstream/fec/fec_decoder_kat_test.go", file.Generator);
        Assert.Equal(5, file.Scenarios.Length);

        var requiredNames = new[]
        {
            "varied-lengths-losses-1-2-3",
            "all-sources-lost-k-repairs",
            "mixed-order-duplicates",
            "multiple-generations-interleaved",
            "k-256-varied-lengths-partial-loss",
        };
        foreach (var name in requiredNames)
            Assert.True(file.Scenarios.Any(scenario => scenario.Name == name), $"missing KAT scenario {name}");

        foreach (var scenario in file.Scenarios)
        {
            var decoder = new FecStripeDecoder(scenario.MaxGenerations);
            var sourcePayloads = scenario.Sources.Select(source => Convert.FromHexString(source.PayloadHex)).ToArray();
            var repairPayloads = scenario.Repairs.Select(repair => Convert.FromHexString(repair.CodedHex)).ToArray();
            var emitted = new HashSet<(uint Generation, int SourceIndex)>();
            var opened = new HashSet<uint>();

            foreach (var step in scenario.Events)
            {
                IReadOnlyList<FecRecoveredSymbol> actual;
                if (step.Kind == "source")
                {
                    var source = scenario.Sources[step.Index];
                    opened.Add(source.Generation);
                    actual = decoder.AddSource(source.Generation, source.SourceIndex, sourcePayloads[step.Index]);
                }
                else if (step.Kind == "repair")
                {
                    var repair = scenario.Repairs[step.Index];
                    opened.Add(repair.Generation);
                    actual = decoder.AddRepair(
                        repair.Generation,
                        repair.SourceCount,
                        repair.RepairIndex,
                        repair.Seed,
                        repairPayloads[step.Index]);
                }
                else
                {
                    throw new InvalidOperationException($"unknown KAT event kind {step.Kind}");
                }

                Assert.True(step.Expected.Length == actual.Count, $"{scenario.Name}: kind={step.Kind} index={step.Index} expected={step.Expected.Length} actual={actual.Count}");
                for (var i = 0; i < actual.Count; i++)
                {
                    var expected = step.Expected[i];
                    var got = actual[i];
                    Assert.Equal(expected.Generation, got.Generation);
                    Assert.Equal(expected.SourceIndex, got.SourceIndex);
                    Assert.Equal(expected.Reconstructed, got.Reconstructed);
                    Assert.Equal(expected.PayloadHex, Convert.ToHexString(got.Payload).ToLowerInvariant());
                    Assert.True(
                        emitted.Add((got.Generation, got.SourceIndex)),
                        $"{scenario.Name}: duplicate emission generation {got.Generation} source {got.SourceIndex}");
                }
            }

            var reconstructedCount = scenario.Events.Sum(step => step.Expected.Count(expected => expected.Reconstructed));
            Assert.True(reconstructedCount > 0, $"{scenario.Name}: expected at least one reconstructed emission");
            Assert.Equal(opened.Count, decoder.OpenGenerations);
        }
    }

    [Fact]
    public void ExistingEncoder_DropPatternsRoundTripThroughDecoder()
    {
        const int sourceCount = 8;
        const int repairCount = sourceCount + 8;
        var lengths = new[] { 0, 1, 2, 31, 32, 33, 257, 1200 };
        var dropPatterns = new[]
        {
            Array.Empty<int>(),
            new[] { 0 },
            new[] { 2, 7 },
            new[] { 0, 3, 5 },
            new[] { 1, 2, 4, 6, 7 },
            Enumerable.Range(0, sourceCount).ToArray(),
        };

        var encoder = new FecStripeEncoder(sourceCount, repairCount, 1200);
        var decoder = new FecStripeDecoder(8);

        for (var round = 0; round < dropPatterns.Length; round++)
        {
            var payloads = new byte[sourceCount][];
            for (var index = 0; index < sourceCount; index++)
            {
                var length = lengths[(index + round) % sourceCount];
                payloads[index] = MakeSource(length, round * 31 + index + 1);
                Assert.Equal(index, encoder.AddSource(payloads[index]));
            }

            var generation = encoder.Generation;
            Assert.Equal(repairCount, encoder.Seal(repairCount));
            var repairs = new byte[repairCount][];
            var seeds = new uint[repairCount];
            for (var repairIndex = 0; repairIndex < repairCount; repairIndex++)
            {
                repairs[repairIndex] = encoder.GetRepair(repairIndex).ToArray();
                seeds[repairIndex] = FecStripeEncoder.RepairSeed(generation, repairIndex);
            }

            var missing = dropPatterns[round].ToHashSet();
            var collected = new Dictionary<(uint Generation, int SourceIndex), FecRecoveredSymbol>();
            for (var offset = 0; offset < sourceCount; offset++)
            {
                var index = (offset * 3 + round) % sourceCount;
                if (missing.Contains(index))
                    continue;
                CollectSymbols(decoder.AddSource(generation, index, payloads[index]), collected);
            }

            for (var offset = 0; offset < repairCount; offset++)
            {
                var repairIndex = (offset * 5 + round) % repairCount;
                CollectSymbols(
                    decoder.AddRepair(generation, sourceCount, repairIndex, seeds[repairIndex], repairs[repairIndex]),
                    collected);
            }

            Assert.Empty(decoder.AddSource(generation, 0, payloads[0]));
            Assert.Empty(decoder.AddRepair(generation, sourceCount, 99, seeds[0], repairs[0]));
            Assert.Equal(sourceCount, collected.Count);
            for (var index = 0; index < sourceCount; index++)
            {
                var symbol = collected[(generation, index)];
                Assert.Equal(generation, symbol.Generation);
                Assert.Equal(index, symbol.SourceIndex);
                Assert.Equal(payloads[index], symbol.Payload);
                Assert.Equal(missing.Contains(index), symbol.Reconstructed);
            }
        }
    }

    [Fact]
    public void ReceivedEmptyPayload_IsPresentAndDoesNotNeedAnExtraRepair()
    {
        var sources = new[] { Array.Empty<byte>(), MakeSource(20, 5) };
        const uint seed = 0x89ABCDEFU;
        var decoder = new FecStripeDecoder();

        var first = decoder.AddSource(3, 0, sources[0]);
        Assert.Single(first);
        Assert.Empty(first[0].Payload);
        Assert.False(first[0].Reconstructed);

        var got = decoder.AddRepair(3, 2, 0, seed, MakeRepair(sources, seed));
        Assert.Single(got);
        Assert.True(got[0].Reconstructed);
        Assert.Equal(1, got[0].SourceIndex);
        Assert.Equal(sources[1], got[0].Payload);
        Assert.Empty(decoder.AddSource(3, 0, sources[0]));
        Assert.Empty(decoder.AddRepair(3, 2, 1, seed, MakeRepair(sources, seed)));
    }

    [Fact]
    public void RankDeficientRepairs_AreNotSolvedUntilRankBecomesSufficient()
    {
        var (seedA, seedB) = FindDependentSeedPair();
        var dependentClass = NormalizedPair(seedA);
        uint seedC = 0;
        while (NormalizedPair(seedC) == dependentClass)
            seedC++;

        var sources = new[] { MakeSource(40, 1), MakeSource(17, 2) };
        var repairA = MakeRepair(sources, seedA);
        var repairB = MakeRepair(sources, seedB);
        var repairC = MakeRepair(sources, seedC);

        var decoder = new FecStripeDecoder();
        Assert.Empty(decoder.AddRepair(7, 2, 0, seedA, repairA));
        Assert.Empty(decoder.AddRepair(7, 2, 1, seedB, repairB));
        Assert.Equal(1, decoder.OpenGenerations);

        var solved = decoder.AddRepair(7, 2, 2, seedC, repairC);
        Assert.Equal(2, solved.Count);
        Assert.Equal(new[] { 0, 1 }, solved.Select(symbol => symbol.SourceIndex).ToArray());
        Assert.All(solved, symbol => Assert.True(symbol.Reconstructed));
        Assert.Equal(sources[0], solved[0].Payload);
        Assert.Equal(sources[1], solved[1].Payload);
        Assert.Empty(decoder.AddRepair(7, 2, 3, seedC, repairC));
        Assert.Empty(decoder.AddSource(7, 0, sources[0]));

        var decoderAfterSource = new FecStripeDecoder();
        Assert.Empty(decoderAfterSource.AddRepair(7, 2, 0, seedA, repairA));
        Assert.Empty(decoderAfterSource.AddRepair(7, 2, 1, seedB, repairB));
        var emitted = decoderAfterSource.AddSource(7, 0, sources[0]);
        Assert.Equal(2, emitted.Count);
        Assert.False(emitted[0].Reconstructed);
        Assert.Equal(0, emitted[0].SourceIndex);
        Assert.Equal(sources[0], emitted[0].Payload);
        Assert.True(emitted[1].Reconstructed);
        Assert.Equal(1, emitted[1].SourceIndex);
        Assert.Equal(sources[1], emitted[1].Payload);
        Assert.Empty(decoderAfterSource.AddRepair(7, 2, 2, seedC, repairC));
    }

    [Fact]
    public void RepairDeduplication_UsesSeedAndKeepsOnlyKPlusEightRows()
    {
        var (dependentSeeds, independentSeed) = FindDependentSeeds(10);
        var sources = new[] { MakeSource(12, 1), MakeSource(7, 2) };

        // Repeated seed calls consume no repair rows: nine distinct equations
        // leave room for the independent tenth equation that solves the pair.
        var dedup = new FecStripeDecoder();
        var repeated = MakeRepair(sources, dependentSeeds[0]);
        for (var repeat = 0; repeat < 5; repeat++)
            Assert.Empty(dedup.AddRepair(11, 2, 100 + repeat, dependentSeeds[0], repeated));
        for (var i = 1; i < 9; i++)
            Assert.Empty(dedup.AddRepair(11, 2, i, dependentSeeds[i], MakeRepair(sources, dependentSeeds[i])));
        var solved = dedup.AddRepair(11, 2, 99, independentSeed, MakeRepair(sources, independentSeed));
        Assert.Equal(new[] { 0, 1 }, solved.Select(symbol => symbol.SourceIndex).ToArray());
        Assert.All(solved, symbol => Assert.True(symbol.Reconstructed));
        Assert.Equal(sources[0], solved[0].Payload);
        Assert.Equal(sources[1], solved[1].Payload);

        // Ten distinct dependent equations fill k+8; an eleventh independent
        // repair is rejected, and recovery still follows when a source arrives.
        var capped = new FecStripeDecoder();
        for (var i = 0; i < 10; i++)
            Assert.Empty(capped.AddRepair(11, 2, i, dependentSeeds[i], MakeRepair(sources, dependentSeeds[i])));
        Assert.Empty(capped.AddRepair(11, 2, 10, independentSeed, MakeRepair(sources, independentSeed)));
        var emitted = capped.AddSource(11, 0, sources[0]);
        Assert.Equal(2, emitted.Count);
        Assert.False(emitted[0].Reconstructed);
        Assert.True(emitted[1].Reconstructed);
        Assert.Equal(1, emitted[1].SourceIndex);
        Assert.Equal(sources[1], emitted[1].Payload);
    }

    [Fact]
    public void Decoder_ReconcilesEarlySourcesAndRejectsInconsistentRepairs()
    {
        var sources = new[] { MakeSource(8, 1), MakeSource(4, 2), MakeSource(0, 3) };
        var seeds = Enumerable.Range(0, 3).Select(index => FecStripeEncoder.RepairSeed(1, index)).ToArray();
        var repairs = seeds.Select(seed => MakeRepair(sources, seed)).ToArray();
        var decoder = new FecStripeDecoder();

        var early = decoder.AddSource(1, 99, new byte[] { 0xEE });
        Assert.Single(early);
        Assert.False(early[0].Reconstructed);
        Assert.Equal(99, early[0].SourceIndex);

        Assert.Empty(decoder.AddRepair(1, 3, 0, seeds[0], repairs[0]));
        Assert.Empty(decoder.AddSource(1, 3, new byte[] { 1, 2, 3 }));
        var direct = decoder.AddSource(1, 0, sources[0]);
        Assert.Single(direct);
        Assert.Equal(sources[0], direct[0].Payload);

        Assert.Empty(decoder.AddRepair(1, 3, 1, seeds[1], new byte[repairs[0].Length + 1]));
        Assert.Empty(decoder.AddRepair(1, 4, 1, seeds[1], new byte[repairs[0].Length]));
        Assert.Empty(decoder.AddRepair(1, 3, 1, seeds[0], repairs[0]));

        var reconstructed = new List<FecRecoveredSymbol>();
        for (var repairIndex = 1; repairIndex < 3; repairIndex++)
        {
            var emitted = decoder.AddRepair(1, 3, repairIndex, seeds[repairIndex], repairs[repairIndex]);
            Assert.All(emitted, symbol => Assert.True(symbol.Reconstructed));
            Assert.Equal(
                emitted.Select(symbol => symbol.SourceIndex).OrderBy(index => index).ToArray(),
                emitted.Select(symbol => symbol.SourceIndex).ToArray());
            reconstructed.AddRange(emitted);
        }

        Assert.Equal(new[] { 1, 2 }, reconstructed.Select(symbol => symbol.SourceIndex).ToArray());
        Assert.Equal(sources[1], reconstructed[0].Payload);
        Assert.Empty(sources[2]);
        Assert.Empty(reconstructed[1].Payload);
        Assert.Empty(decoder.AddSource(1, 0, sources[0]));
        Assert.Empty(decoder.AddRepair(1, 3, 0, seeds[0], repairs[0]));
        Assert.Equal(1, decoder.OpenGenerations);
    }

    [Fact]
    public void Decoder_RejectsMalformedInputsWithoutOpeningGenerations()
    {
        var decoder = new FecStripeDecoder();
        Assert.Empty(decoder.AddSource(5, -1, new byte[] { 1 }));
        Assert.Empty(decoder.AddSource(5, MaxSourceCount, new byte[] { 1 }));
        Assert.Empty(decoder.AddRepair(5, 0, 0, 1, new byte[4]));
        Assert.Empty(decoder.AddRepair(5, MaxSourceCount + 1, 0, 2, new byte[4]));
        Assert.Empty(decoder.AddRepair(5, 1, 0, 3, ReadOnlySpan<byte>.Empty));
        Assert.Empty(decoder.AddRepair(5, 1, 0, 4, new byte[MaxSymbolLength + 1]));
        Assert.Equal(0, decoder.OpenGenerations);
        Assert.Equal(-1, decoder.OldestGeneration);

        var boundary = new FecStripeDecoder();
        Assert.Empty(boundary.AddRepair(6, MaxSourceCount, 0, 9, new byte[MaxSymbolLength]));
        Assert.Equal(1, boundary.OpenGenerations);
        Assert.Equal(6, boundary.OldestGeneration);
        Assert.Empty(boundary.AddRepair(6, MaxSourceCount, 1, 10, new byte[1]));

        // e=1 passes the upstream-style dimension check but cannot contain a
        // two-byte length prefix, so it stays unsolved rather than throwing.
        var oneByteSymbols = new FecStripeDecoder();
        Assert.Empty(oneByteSymbols.AddRepair(8, 1, 0, 123, new byte[] { 0xAA }));
        Assert.Equal(1, oneByteSymbols.OpenGenerations);
    }

    [Fact]
    public void Decoder_RetiresGenerationsInOpenOrder_AndSilencesSolvedOrRetiredGenerations()
    {
        var decoder = new FecStripeDecoder(maxGenerations: 2);
        Assert.Single(decoder.AddSource(7, 0, new byte[] { 0x07 }));
        Assert.Equal(1, decoder.OpenGenerations);
        Assert.Equal(7, decoder.OldestGeneration);
        Assert.Single(decoder.AddSource(2, 0, new byte[] { 0x02 }));
        Assert.Equal(2, decoder.OpenGenerations);
        Assert.Equal(7, decoder.OldestGeneration);

        Assert.Single(decoder.AddSource(9, 0, new byte[] { 0x09 }));
        Assert.Equal(2, decoder.OpenGenerations);
        Assert.Equal(2, decoder.OldestGeneration);

        var retiredSources = new[] { new byte[] { 0x07 }, new byte[] { 0x70 } };
        var retiredSeed = 0x12345678U;
        Assert.Empty(decoder.AddRepair(7, 2, 0, retiredSeed, MakeRepair(retiredSources, retiredSeed)));
        Assert.Empty(decoder.AddSource(7, 1, retiredSources[1]));
        Assert.Equal(2, decoder.OpenGenerations);
        Assert.Equal(2, decoder.OldestGeneration);

        Assert.Single(decoder.AddSource(3, 0, new byte[] { 0x03 }));
        Assert.Equal(2, decoder.OpenGenerations);
        Assert.Equal(9, decoder.OldestGeneration);
        Assert.Empty(decoder.AddSource(2, 1, new byte[] { 0x22 }));
        Assert.Equal(2, decoder.OpenGenerations);
        Assert.Equal(9, decoder.OldestGeneration);

        var solved = new FecStripeDecoder(2);
        var payloads = new[] { MakeSource(5, 1), MakeSource(9, 2) };
        Assert.Single(solved.AddSource(4, 0, payloads[0]));
        Assert.Single(solved.AddSource(4, 1, payloads[1]));
        Assert.Empty(solved.AddRepair(4, 2, 0, retiredSeed, MakeRepair(payloads, retiredSeed)));
        Assert.Equal(1, solved.OpenGenerations);
        Assert.Equal(4, solved.OldestGeneration);
        Assert.Empty(solved.AddSource(4, 0, payloads[0]));
        const uint laterSeed = 0x12345679U;
        Assert.Empty(solved.AddRepair(4, 2, 1, laterSeed, MakeRepair(payloads, laterSeed)));

        solved.Clear();
        Assert.Equal(0, solved.OpenGenerations);
        Assert.Equal(-1, solved.OldestGeneration);
        Assert.Single(solved.AddSource(4, 0, payloads[0]));

        decoder.Clear();
        Assert.Equal(0, decoder.OpenGenerations);
        Assert.Equal(-1, decoder.OldestGeneration);
        Assert.Single(decoder.AddSource(7, 0, new byte[] { 0x07 }));
    }

    [Fact]
    public void Decoder_SequentiallyRetiredGenerationsStayRetiredWithoutMemoryGrowth()
    {
        var decoder = new FecStripeDecoder(1);
        for (uint generation = 0; generation < 128; generation++)
            Assert.Single(decoder.AddSource(generation, 0, new byte[] { (byte)generation }));

        Assert.Equal(1, decoder.OpenGenerations);
        Assert.Equal(127, decoder.OldestGeneration);
        Assert.Empty(decoder.AddSource(0, 1, new byte[] { 0xAA }));
        Assert.Empty(decoder.AddRepair(0, 2, 0, 123, new byte[] { 0, 0 }));
        Assert.Equal(1, decoder.OpenGenerations);
        Assert.Equal(127, decoder.OldestGeneration);

        Assert.Single(decoder.AddSource(128, 0, new byte[] { 0x80 }));
        Assert.Equal(128, decoder.OldestGeneration);
        Assert.Empty(decoder.AddSource(0, 1, new byte[] { 0xAA }));
    }

    [Fact]
    public void Constructor_RequiresPositiveGenerationCapacity()
    {
        var defaultDecoder = new FecStripeDecoder();
        Assert.Equal(0, defaultDecoder.OpenGenerations);
        Assert.Equal(-1, defaultDecoder.OldestGeneration);
        Assert.Throws<ArgumentOutOfRangeException>(() => new FecStripeDecoder(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FecStripeDecoder(-1));
    }

    [Fact]
    public void Decoder_CopiesCallerBuffers_AndUsesExplicitSeeds()
    {
        var sources = new[] { MakeSource(21, 11), MakeSource(0, 12), MakeSource(65, 13) };
        var seeds = new[] { 0xDEADBEEFU, 0x13579BDFU, 0x2468ACE0U };
        var decoder = new FecStripeDecoder();

        var incoming = sources[0].ToArray();
        var first = decoder.AddSource(42, 0, incoming);
        Assert.Single(first);
        Assert.Equal(sources[0], first[0].Payload);
        Array.Fill(incoming, (byte)0xAA);
        Array.Fill(first[0].Payload, (byte)0xBB);

        var recovered = new Dictionary<int, FecRecoveredSymbol>();
        for (var repairIndex = 0; repairIndex < seeds.Length; repairIndex++)
        {
            var scratch = MakeRepair(sources, seeds[repairIndex]);
            var emitted = decoder.AddRepair(42, 3, 100 + repairIndex, seeds[repairIndex], scratch);
            Array.Fill(scratch, (byte)0xCC);
            foreach (var symbol in emitted)
            {
                Assert.True(symbol.Reconstructed);
                Assert.True(recovered.TryAdd(symbol.SourceIndex, symbol));
            }
        }
        Assert.Equal(2, recovered.Count);
        Assert.False(recovered.ContainsKey(0));
        Assert.Equal(sources[1], recovered[1].Payload);
        Assert.Equal(sources[2], recovered[2].Payload);
        Assert.Equal(42U, recovered[2].Generation);

        var dedup = new FecStripeDecoder();
        var repair0 = MakeRepair(sources, seeds[0]);
        Assert.Empty(dedup.AddRepair(9, 3, 5, seeds[0], repair0));
        Assert.Empty(dedup.AddRepair(9, 3, 77, seeds[0], new byte[repair0.Length]));
        var emittedAll = new List<FecRecoveredSymbol>();
        for (var repairIndex = 1; repairIndex < seeds.Length; repairIndex++)
        {
            emittedAll.AddRange(dedup.AddRepair(
                9,
                3,
                100 + repairIndex,
                seeds[repairIndex],
                MakeRepair(sources, seeds[repairIndex])));
        }
        Assert.Equal(new[] { 0, 1, 2 }, emittedAll.Select(symbol => symbol.SourceIndex).ToArray());
        Assert.All(emittedAll, symbol => Assert.True(symbol.Reconstructed));
        Assert.Equal(sources[0], emittedAll[0].Payload);
        Assert.Empty(emittedAll[1].Payload);
        Assert.Equal(sources[2], emittedAll[2].Payload);
    }

    private sealed record FecDecoderKatFile(
        int Schema,
        string Description,
        string UpstreamCommit,
        string Generator,
        FecDecoderKatScenario[] Scenarios);

    private sealed record FecDecoderKatScenario(
        string Name,
        string Description,
        int MaxGenerations,
        FecDecoderKatSource[] Sources,
        FecDecoderKatRepair[] Repairs,
        FecDecoderKatEvent[] Events);

    private sealed record FecDecoderKatSource(uint Generation, int SourceIndex, string PayloadHex);

    private sealed record FecDecoderKatRepair(
        uint Generation,
        int SourceCount,
        int RepairIndex,
        uint Seed,
        string CodedHex);

    private sealed record FecDecoderKatEvent(string Kind, int Index, FecDecoderKatEmission[] Expected);

    private sealed record FecDecoderKatEmission(
        uint Generation,
        int SourceIndex,
        string PayloadHex,
        bool Reconstructed);
}
