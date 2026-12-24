using System.Buffers.Binary;
using System.Text.Json;

namespace TsubasaSharp.Protocol.Tests;

public sealed class FecFrameTests
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private static byte[] Hex(string value) => Convert.FromHexString(value);
    private static string ToHex(ReadOnlySpan<byte> value) => Convert.ToHexString(value).ToLowerInvariant();

    private static M2FecFrameKatVectors LoadKat() =>
        JsonSerializer.Deserialize<M2FecFrameKatVectors>(TestVectors.Read("m2-fec-frames-kat.json"), JsonOptions)
        ?? throw new InvalidOperationException("m2-fec-frames-kat.json is missing or empty");

    private static void AssertZeroPadding(ReadOnlySpan<byte> bytes)
    {
        for (int i = 0; i < bytes.Length; i++) Assert.Equal((byte)0, bytes[i]);
    }

    private static void AssertNacksEqual(NackEntry[] expected, NackEntry[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++) Assert.Equal(expected[i], actual[i]);
    }

    [Fact]
    public void KatVectors_MatchUpstreamBuildersAndParseFields()
    {
        var v = LoadKat();
        Assert.Equal(1, v.Schema);
        Assert.Equal("github.com/AFK-in-RL/tsubasa", v.UpstreamModule);
        Assert.Equal("808c8d6b231d4e1fc29f75843717d72ce63227ff", v.UpstreamCommit);
        Assert.NotEmpty(v.FecData);
        Assert.NotEmpty(v.FecRepair);
        Assert.NotEmpty(v.Nack);

        foreach (var c in v.FecData)
        {
            var inner = Hex(c.InnerHex);
            var wire = TunnelFrameCodec.BuildFecData(c.Gen, c.Idx, inner);
            Assert.Equal(c.WireHex, ToHex(wire));
            Assert.Equal(TunnelFrameCodec.FecDataHeaderSize + inner.Length, wire.Length);

            var parsed = TunnelFrameCodec.ParsePlaintext(wire);
            Assert.True(parsed.Success);
            Assert.NotNull(parsed.Split);
            Assert.NotNull(parsed.Frame);
            var frame = parsed.Frame!;
            Assert.Equal((byte)TunnelFrameType.FecData, frame.Type);
            Assert.True(frame.IsKnownType);
            Assert.Equal(c.Gen, frame.FecGen);
            Assert.Equal(c.Idx, frame.FecIdx);
            Assert.Equal(inner, frame.Data);
            Assert.Empty(frame.Nacks);
            Assert.Equal(wire.Length, parsed.Split!.FrameBytes.Length);
            if (inner.Length != 0)
            {
                var innerParsed = TunnelFrameCodec.ParsePlaintext(inner);
                Assert.True(innerParsed.Success);
                Assert.NotEqual((byte)TunnelFrameType.FecData, innerParsed.Frame!.Type);
            }
        }

        foreach (var c in v.FecRepair)
        {
            var coded = Hex(c.CodedHex);
            Assert.True(coded.Length >= c.E);
            var wire = TunnelFrameCodec.BuildFecRepair(c.Gen, c.K, c.E, c.Seed, coded, c.PadTo);
            Assert.Equal(c.WireHex, ToHex(wire));
            Assert.True(wire.Length >= TunnelFrameCodec.FecRepairHeaderSize + c.E);

            var parsed = TunnelFrameCodec.ParsePlaintext(wire);
            Assert.True(parsed.Success);
            Assert.NotNull(parsed.Split);
            Assert.NotNull(parsed.Frame);
            var frame = parsed.Frame!;
            Assert.Equal((byte)TunnelFrameType.FecRepair, frame.Type);
            Assert.True(frame.IsKnownType);
            Assert.Equal(c.Gen, frame.FecGen);
            Assert.Equal(c.K, frame.FecK);
            Assert.Equal(c.E, frame.FecE);
            Assert.Equal(c.Seed, frame.FecSeed);
            Assert.Equal(coded.AsSpan(0, c.E).ToArray(), frame.Data);
            Assert.Empty(frame.Nacks);
            Assert.Equal(wire.Length, parsed.Split!.FrameBytes.Length);
            if (wire.Length > TunnelFrameCodec.FecRepairHeaderSize + coded.Length)
                AssertZeroPadding(wire.AsSpan(TunnelFrameCodec.FecRepairHeaderSize + coded.Length));
        }

        foreach (var c in v.Nack)
        {
            var entries = c.Entries.Select(e => new NackEntry(e.Gen, e.Have, e.Try)).ToArray();
            var wire = TunnelFrameCodec.BuildNack(entries, c.PadTo);
            Assert.Equal(c.WireHex, ToHex(wire));
            Assert.True(wire.Length >= TunnelFrameCodec.NackHeaderSize + TunnelFrameCodec.NackEntrySize * entries.Length);
            Assert.Equal((byte)entries.Length, wire[1]);

            var parsed = TunnelFrameCodec.ParsePlaintext(wire);
            Assert.True(parsed.Success);
            Assert.NotNull(parsed.Split);
            Assert.NotNull(parsed.Frame);
            var frame = parsed.Frame!;
            Assert.Equal((byte)TunnelFrameType.Nack, frame.Type);
            Assert.True(frame.IsKnownType);
            AssertNacksEqual(entries, frame.Nacks);
            Assert.Empty(frame.Data);
            Assert.Equal(wire.Length, parsed.Split!.FrameBytes.Length);
            if (wire.Length > TunnelFrameCodec.NackHeaderSize + TunnelFrameCodec.NackEntrySize * entries.Length)
                AssertZeroPadding(wire.AsSpan(TunnelFrameCodec.NackHeaderSize + TunnelFrameCodec.NackEntrySize * entries.Length));
        }
    }

    [Fact]
    public void FecFrames_RoundTripThroughJoinFieldsAndParsePlaintext_WithAndWithoutFields()
    {
        var inner = TunnelFrameCodec.BuildData("payload"u8, 0x01020304, padTo: 50);
        var rawFecData = TunnelFrameCodec.BuildFecData(0x11223344, 7, inner);
        AssertFieldsRoundTrip(
            rawFecData,
            (fields, wantReport) => TunnelFrameCodec.BuildFecData(0x11223344, 7, inner, fields, wantReport),
            (byte)TunnelFrameType.FecData,
            frame =>
            {
                Assert.Equal(0x11223344u, frame.FecGen);
                Assert.Equal((ushort)7, frame.FecIdx);
                Assert.Equal(inner, frame.Data);
                var innerParsed = TunnelFrameCodec.ParsePlaintext(frame.Data);
                Assert.True(innerParsed.Success);
                Assert.Equal("payload"u8.ToArray(), innerParsed.Frame!.Data);
            });

        var coded = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x99 };
        var rawFecRepair = TunnelFrameCodec.BuildFecRepair(42, 8, 3, 0xCAFEBABE, coded, padTo: 64);
        AssertFieldsRoundTrip(
            rawFecRepair,
            (fields, wantReport) => TunnelFrameCodec.BuildFecRepair(42, 8, 3, 0xCAFEBABE, coded, 64, fields, wantReport),
            (byte)TunnelFrameType.FecRepair,
            frame =>
            {
                Assert.Equal(42u, frame.FecGen);
                Assert.Equal((ushort)8, frame.FecK);
                Assert.Equal((ushort)3, frame.FecE);
                Assert.Equal(0xCAFEBABEu, frame.FecSeed);
                Assert.Equal(coded.AsSpan(0, 3).ToArray(), frame.Data);
            });

        var entries = new[]
        {
            new NackEntry(0xFFFFFFFEu, 15, 0),
            new NackEntry(7u, 0, 2),
            new NackEntry(8u, 1023, 255),
        };
        var rawNack = TunnelFrameCodec.BuildNack(entries, padTo: 64);
        AssertFieldsRoundTrip(
            rawNack,
            (fields, wantReport) => TunnelFrameCodec.BuildNack(entries, 64, fields, wantReport),
            (byte)TunnelFrameType.Nack,
            frame => AssertNacksEqual(entries, frame.Nacks));

        // FECDATA also accepts fields and a report request directly on the outer frame.
        var outerWithFields = TunnelFrameCodec.BuildFecData(9, 1, inner, new byte[] { 0x7F, 0x01, 0xAA }, wantReport: true);
        Assert.Equal((byte)((byte)TunnelFrameType.FecData | TunnelFrameCodec.FlagFields | TunnelFrameCodec.FlagWant), outerWithFields[0]);
        var outerParsed = TunnelFrameCodec.ParsePlaintext(outerWithFields);
        Assert.True(outerParsed.Success);
        Assert.Equal(inner, outerParsed.Frame!.Data);
        Assert.Equal(new byte[] { 0x7F, 0x01, 0xAA }, outerParsed.Split!.FieldsBytes);
    }

    [Fact]
    public void FecData_PreservesInnerFrameIncludingPaddingAndFlags()
    {
        var inner = TunnelFrameCodec.BuildData("payload"u8, 0x01020304, padTo: 50);
        var wire = TunnelFrameCodec.BuildFecData(0x11223344, 7, inner);
        Assert.Equal(TunnelFrameCodec.FecDataHeaderSize + 50, wire.Length);

        var parsed = TunnelFrameCodec.ParsePlaintext(wire);
        Assert.True(parsed.Success);
        var frame = parsed.Frame!;
        Assert.Equal(50, frame.Data.Length);
        Assert.Equal(inner, frame.Data);
        AssertZeroPadding(frame.Data.AsSpan(TunnelFrameCodec.DataHeaderSize + "payload"u8.Length));

        var innerParsed = TunnelFrameCodec.ParsePlaintext(frame.Data);
        Assert.True(innerParsed.Success);
        Assert.Equal((byte)TunnelFrameType.Data, innerParsed.Frame!.Type);
        Assert.Equal(0x01020304u, innerParsed.Frame.Seq);
        Assert.Equal("payload"u8.ToArray(), innerParsed.Frame.Data);

        // An inner frame may itself carry fields/report flags; wrapping must preserve its bytes verbatim.
        var innerWithFields = TunnelFrameCodec.JoinFields(
            TunnelFrameCodec.BuildData("x"u8, 5), new byte[] { 0x7F, 0x01, 0xAA }, wantReport: true);
        var wrapped = TunnelFrameCodec.ParsePlaintext(TunnelFrameCodec.BuildFecData(9, 1, innerWithFields));
        Assert.True(wrapped.Success);
        Assert.Equal(innerWithFields, wrapped.Frame!.Data);
        var reparse = TunnelFrameCodec.ParsePlaintext(wrapped.Frame.Data);
        Assert.True(reparse.Success);
        Assert.Equal("x"u8.ToArray(), reparse.Frame!.Data);
        Assert.True(reparse.Split!.HasFields);
        Assert.True(reparse.Split.WantsReport);
        Assert.Equal(new byte[] { 0x7F, 0x01, 0xAA }, reparse.Split.FieldsBytes);

        // FECDATA does not validate the inner frame; arbitrary bytes after the header remain Data.
        var arbitraryInner = new byte[] { 0xFF, 0x01, 0x02 };
        var arbitrary = TunnelFrameCodec.ParsePlaintext(TunnelFrameCodec.BuildFecData(3, 4, arbitraryInner));
        Assert.True(arbitrary.Success);
        Assert.Equal(arbitraryInner, arbitrary.Frame!.Data);
        Assert.Equal(TunnelFrameCodec.FecDataHeaderSize, TunnelFrameCodec.BuildFecData(1, 2, ReadOnlySpan<byte>.Empty).Length);
    }

    [Fact]
    public void FecRepair_UsesEForDataAndIgnoresTrailingPaddingAndExcess()
    {
        var coded = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x99 };
        var wire = TunnelFrameCodec.BuildFecRepair(11, 4, 3, 0x01020304, coded, padTo: 32);
        Assert.Equal(32, wire.Length);
        var parsed = TunnelFrameCodec.ParsePlaintext(wire);
        Assert.True(parsed.Success);
        var frame = parsed.Frame!;
        Assert.Equal(coded.AsSpan(0, 3).ToArray(), frame.Data);
        Assert.Equal(3, frame.Data.Length);
        Assert.Equal(32, parsed.Split!.FrameBytes.Length);
        AssertZeroPadding(wire.AsSpan(TunnelFrameCodec.FecRepairHeaderSize + coded.Length));

        // Padding after the E coded bytes is ignored even if its bytes are not zero.
        var nonzeroTail = wire.ToArray();
        nonzeroTail[30] = 0x77;
        var parsedTail = TunnelFrameCodec.ParsePlaintext(nonzeroTail);
        Assert.True(parsedTail.Success);
        Assert.Equal(coded.AsSpan(0, 3).ToArray(), parsedTail.Frame!.Data);

        Assert.Equal(18, TunnelFrameCodec.BuildFecRepair(1, 2, 3, 4, coded, padTo: 3).Length);

        // The builder mirrors upstream and does not require coded.Length == E.
        // If fewer than E bytes are supplied, parsing reports Bounds instead of overreading.
        var shortCoded = TunnelFrameCodec.BuildFecRepair(1, 2, 5, 3, new byte[] { 1, 2, 3 });
        Assert.Equal(TunnelFrameCodec.FecRepairHeaderSize + 3, shortCoded.Length);
        var shortParsed = TunnelFrameCodec.ParsePlaintext(shortCoded);
        Assert.False(shortParsed.Success);
        Assert.Equal(FrameParseError.Bounds, shortParsed.Error);
        Assert.NotNull(shortParsed.Split);
        Assert.Null(shortParsed.Frame);

        var zeroRepair = TunnelFrameCodec.BuildFecRepair(1, 2, 0, 3, ReadOnlySpan<byte>.Empty);
        Assert.Equal(TunnelFrameCodec.FecRepairHeaderSize, zeroRepair.Length);
        Assert.True(TunnelFrameCodec.ParsePlaintext(zeroRepair).Success);
    }

    [Fact]
    public void Nack_DuplicateAndZeroEntries_AreAcceptedPreservedAndCountLimited()
    {
        var entries = new[]
        {
            new NackEntry(0, 0, 0),
            new NackEntry(7, 3, 1),
            new NackEntry(7, 3, 1),
            new NackEntry(0, ushort.MaxValue, byte.MaxValue),
        };
        var wire = TunnelFrameCodec.BuildNack(entries, padTo: 32);
        Assert.Equal(32, wire.Length);
        Assert.Equal((byte)4, wire[1]);
        AssertZeroPadding(wire.AsSpan(TunnelFrameCodec.NackHeaderSize + TunnelFrameCodec.NackEntrySize * entries.Length));
        var parsed = TunnelFrameCodec.ParsePlaintext(wire);
        Assert.True(parsed.Success);
        AssertNacksEqual(entries, parsed.Frame!.Nacks);
        Assert.Empty(parsed.Frame.Data);

        // Upstream performs no duplicate/zero validation at the frame layer.
        var minimal = TunnelFrameCodec.BuildNack(entries, padTo: 0);
        Assert.Equal(TunnelFrameCodec.NackHeaderSize + TunnelFrameCodec.NackEntrySize * entries.Length, minimal.Length);
        var minimalParsed = TunnelFrameCodec.ParsePlaintext(minimal);
        Assert.True(minimalParsed.Success);
        AssertNacksEqual(entries, minimalParsed.Frame!.Nacks);

        var empty = TunnelFrameCodec.BuildNack(Array.Empty<NackEntry>());
        Assert.Equal(new byte[] { (byte)TunnelFrameType.Nack, 0 }, empty);
        var emptyParsed = TunnelFrameCodec.ParsePlaintext(empty);
        Assert.True(emptyParsed.Success);
        Assert.Empty(emptyParsed.Frame!.Nacks);
        var emptyPadded = TunnelFrameCodec.BuildNack(Array.Empty<NackEntry>(), padTo: 16);
        Assert.Equal(16, emptyPadded.Length);
        AssertZeroPadding(emptyPadded.AsSpan(TunnelFrameCodec.NackHeaderSize));

        var maxEntries = Enumerable.Range(0, 255)
            .Select(i => new NackEntry((uint)i, (ushort)(i * 17), (byte)i))
            .ToArray();
        var maxWire = TunnelFrameCodec.BuildNack(maxEntries);
        Assert.Equal(TunnelFrameCodec.NackHeaderSize + TunnelFrameCodec.NackEntrySize * 255, maxWire.Length);
        Assert.Equal(byte.MaxValue, maxWire[1]);
        var maxParsed = TunnelFrameCodec.ParsePlaintext(maxWire);
        Assert.True(maxParsed.Success);
        AssertNacksEqual(maxEntries, maxParsed.Frame!.Nacks);

        var tooMany = Assert.Throws<ArgumentException>(() => TunnelFrameCodec.BuildNack(new NackEntry[256]));
        Assert.Equal("entries", tooMany.ParamName);
    }

    [Fact]
    public void FecFrames_TruncatedAndMalformed_ReturnErrorsWithoutThrowing()
    {
        Assert.Equal(FrameParseError.Empty, TunnelFrameCodec.ParsePlaintext(ReadOnlySpan<byte>.Empty).Error);

        for (int len = 1; len < TunnelFrameCodec.FecDataHeaderSize; len++)
        {
            var bytes = new byte[len];
            bytes[0] = (byte)TunnelFrameType.FecData;
            var parsed = TunnelFrameCodec.ParsePlaintext(bytes);
            Assert.False(parsed.Success);
            Assert.Equal(FrameParseError.TooShort, parsed.Error);
            Assert.NotNull(parsed.Split);
            Assert.Null(parsed.Frame);
        }
        Assert.True(TunnelFrameCodec.ParsePlaintext(new byte[] { 0x07, 0, 0, 0, 0, 0, 0 }).Success);

        for (int len = 1; len < TunnelFrameCodec.FecRepairHeaderSize; len++)
        {
            var bytes = new byte[len];
            bytes[0] = (byte)TunnelFrameType.FecRepair;
            var parsed = TunnelFrameCodec.ParsePlaintext(bytes);
            Assert.False(parsed.Success);
            Assert.Equal(FrameParseError.TooShort, parsed.Error);
            Assert.NotNull(parsed.Split);
            Assert.Null(parsed.Frame);
        }
        var repairHeaderOnly = new byte[TunnelFrameCodec.FecRepairHeaderSize];
        repairHeaderOnly[0] = (byte)TunnelFrameType.FecRepair;
        BinaryPrimitives.WriteUInt16BigEndian(repairHeaderOnly.AsSpan(7), 1);
        var repairBounds = TunnelFrameCodec.ParsePlaintext(repairHeaderOnly);
        Assert.Equal(FrameParseError.Bounds, repairBounds.Error);
        Assert.NotNull(repairBounds.Split);
        Assert.Null(repairBounds.Frame);
        BinaryPrimitives.WriteUInt16BigEndian(repairHeaderOnly.AsSpan(7), ushort.MaxValue);
        Assert.Equal(FrameParseError.Bounds, TunnelFrameCodec.ParsePlaintext(repairHeaderOnly).Error);
        BinaryPrimitives.WriteUInt16BigEndian(repairHeaderOnly.AsSpan(7), 0);
        Assert.True(TunnelFrameCodec.ParsePlaintext(repairHeaderOnly).Success);

        var nackHeaderOnly = new byte[] { (byte)TunnelFrameType.Nack };
        Assert.Equal(FrameParseError.TooShort, TunnelFrameCodec.ParsePlaintext(nackHeaderOnly).Error);
        for (int len = 2; len < 9; len++)
        {
            var bytes = new byte[len];
            bytes[0] = (byte)TunnelFrameType.Nack;
            bytes[1] = 1;
            var parsed = TunnelFrameCodec.ParsePlaintext(bytes);
            Assert.False(parsed.Success);
            Assert.Equal(FrameParseError.Bounds, parsed.Error);
            Assert.NotNull(parsed.Split);
            Assert.Null(parsed.Frame);
        }
        Assert.Equal(FrameParseError.Bounds, TunnelFrameCodec.ParsePlaintext(new byte[] { 0x0D, 0xFF }).Error);
        var oneNack = new byte[9];
        oneNack[0] = (byte)TunnelFrameType.Nack;
        oneNack[1] = 1;
        var oneNackParsed = TunnelFrameCodec.ParsePlaintext(oneNack);
        Assert.True(oneNackParsed.Success);
        Assert.Equal(new[] { new NackEntry(0, 0, 0) }, oneNackParsed.Frame!.Nacks);

        foreach (byte type in new byte[] { (byte)TunnelFrameType.FecData, (byte)TunnelFrameType.FecRepair, (byte)TunnelFrameType.Nack })
        {
            var shortTrailer = TunnelFrameCodec.ParsePlaintext(new byte[] { (byte)(type | TunnelFrameCodec.FlagFields), 0x00 });
            Assert.Equal(FrameParseError.FieldsOutOfBounds, shortTrailer.Error);
            Assert.Null(shortTrailer.Split);
            Assert.Null(shortTrailer.Frame);

            var longTrailer = TunnelFrameCodec.ParsePlaintext(new byte[] { (byte)(type | TunnelFrameCodec.FlagFields), 0, 0, 0, 0x00, 0x05 });
            Assert.Equal(FrameParseError.FieldsOutOfBounds, longTrailer.Error);

            var bodyTooShort = TunnelFrameCodec.ParsePlaintext(new byte[] { (byte)(type | TunnelFrameCodec.FlagFields), 0x00, 0x00 });
            Assert.Equal(FrameParseError.TooShort, bodyTooShort.Error);
            Assert.NotNull(bodyTooShort.Split);
            Assert.Empty(bodyTooShort.Split!.FieldsBytes);
            Assert.Null(bodyTooShort.Frame);
        }
    }

    [Fact]
    public void FecFrames_TruncatedPrefixesAndRandomBytes_NeverThrow()
    {
        var v = LoadKat();
        var wires = v.FecData.Select(c => Hex(c.WireHex))
            .Concat(v.FecRepair.Select(c => Hex(c.WireHex)))
            .Concat(v.Nack.Select(c => Hex(c.WireHex)))
            .ToArray();
        foreach (var wire in wires)
        {
            for (int len = 0; len <= wire.Length; len++)
            {
                var parsed = TunnelFrameCodec.ParsePlaintext(wire.AsSpan(0, len));
                if (parsed.Success)
                {
                    Assert.NotNull(parsed.Split);
                    Assert.NotNull(parsed.Frame);
                    Assert.True(parsed.Frame!.IsKnownType);
                }
                else
                {
                    Assert.Null(parsed.Frame);
                }
            }
        }

        var rng = new Random(0x5EED);
        var types = new byte[] { (byte)TunnelFrameType.FecData, (byte)TunnelFrameType.FecRepair, (byte)TunnelFrameType.Nack };
        for (int i = 0; i < 1500; i++)
        {
            int len = rng.Next(0, 96);
            var bytes = new byte[len];
            rng.NextBytes(bytes);
            if (len != 0)
            {
                byte flags = 0;
                if (i % 4 == 1) flags = TunnelFrameCodec.FlagFields;
                else if (i % 4 == 2) flags = TunnelFrameCodec.FlagWant;
                else if (i % 4 == 3) flags = (byte)(TunnelFrameCodec.FlagFields | TunnelFrameCodec.FlagWant);
                bytes[0] = (byte)(types[i % types.Length] | flags);
            }
            var parsed = TunnelFrameCodec.ParsePlaintext(bytes);
            if (parsed.Success)
            {
                Assert.NotNull(parsed.Split);
                Assert.NotNull(parsed.Frame);
                Assert.True(parsed.Frame!.IsKnownType);
                Assert.Equal(types[i % types.Length], parsed.Frame.Type);
                    Assert.Equal(parsed.Split!.WantsReport, parsed.Frame.WantsReport);
                Assert.NotNull(parsed.Frame.Data);
                Assert.NotNull(parsed.Frame.Nacks);
            }
            else
            {
                Assert.Null(parsed.Frame);
            }
        }
    }

    private static void AssertFieldsRoundTrip(
        byte[] raw,
        Func<byte[], bool, byte[]> buildWithFields,
        byte type,
        Action<TunnelFrame> assertPayload)
    {
        var fields = FieldCodec.EncodeFields(new[]
        {
            new TunnelField(0x7F, new byte[] { 0x10, 0x20, 0x30 }),
            new TunnelField(0x81, Array.Empty<byte>()),
            new TunnelField(0xFF, new byte[] { 0xAA }),
        });

        foreach (bool wantReport in new[] { false, true })
        {
            var direct = buildWithFields(fields, wantReport);
            var joined = TunnelFrameCodec.JoinFields(raw, fields, wantReport);
            Assert.Equal(joined, direct);
            Assert.Equal(raw.Length + fields.Length + 2, direct.Length);
            byte expectedFirst = (byte)((type & TunnelFrameCodec.TypeBits) | TunnelFrameCodec.FlagFields | (wantReport ? TunnelFrameCodec.FlagWant : 0));
            Assert.Equal(expectedFirst, direct[0]);

            var parsed = TunnelFrameCodec.ParsePlaintext(direct);
            Assert.True(parsed.Success);
            Assert.NotNull(parsed.Split);
            Assert.NotNull(parsed.Frame);
            var split = parsed.Split!;
            var frame = parsed.Frame!;
            Assert.True(split.HasFields);
            Assert.Equal(wantReport, split.WantsReport);
            Assert.Equal(type, split.Type);
            Assert.Equal(fields, split.FieldsBytes);
            Assert.Equal(raw, split.FrameBytes);
            Assert.Equal(type, frame.Type);
            Assert.True(frame.IsKnownType);
            Assert.Equal(wantReport, frame.WantsReport);
            Assert.Empty(frame.Body);
            var decoded = FieldCodec.DecodeFields(split.FieldsBytes);
            Assert.True(decoded.Complete);
            Assert.Equal(fields.Length, decoded.BytesConsumed);
            Assert.Equal(3, decoded.Fields.Count);
            assertPayload(frame);
        }

        var reportOnly = TunnelFrameCodec.JoinFields(raw, Array.Empty<byte>(), wantReport: true);
        Assert.Equal(raw.Length, reportOnly.Length);
        Assert.Equal((byte)(type | TunnelFrameCodec.FlagWant), reportOnly[0]);
        Assert.Equal(raw.AsSpan(1).ToArray(), reportOnly.AsSpan(1).ToArray());
        var parsedReportOnly = TunnelFrameCodec.ParsePlaintext(reportOnly);
        Assert.True(parsedReportOnly.Success);
        Assert.NotNull(parsedReportOnly.Split);
        Assert.NotNull(parsedReportOnly.Frame);
        Assert.False(parsedReportOnly.Split!.HasFields);
        Assert.True(parsedReportOnly.Split.WantsReport);
        Assert.Empty(parsedReportOnly.Split.FieldsBytes);
        Assert.Equal(raw, parsedReportOnly.Split.FrameBytes);
        Assert.True(parsedReportOnly.Frame!.WantsReport);
        assertPayload(parsedReportOnly.Frame);

        var parsedRaw = TunnelFrameCodec.ParsePlaintext(raw);
        Assert.True(parsedRaw.Success);
        Assert.NotNull(parsedRaw.Split);
        Assert.NotNull(parsedRaw.Frame);
        Assert.False(parsedRaw.Split!.HasFields);
        Assert.False(parsedRaw.Split.WantsReport);
        assertPayload(parsedRaw.Frame!);
    }
}

internal sealed class M2FecFrameKatVectors
{
    public int Schema { get; set; }
    public string Description { get; set; } = "";
    public string UpstreamModule { get; set; } = "";
    public string UpstreamCommit { get; set; } = "";
    public string GeneratedAtUtc { get; set; } = "";
    public M2FecFrameKatData[] FecData { get; set; } = Array.Empty<M2FecFrameKatData>();
    public M2FecFrameKatRepair[] FecRepair { get; set; } = Array.Empty<M2FecFrameKatRepair>();
    public M2FecFrameKatNack[] Nack { get; set; } = Array.Empty<M2FecFrameKatNack>();
}

internal sealed class M2FecFrameKatData
{
    public string Name { get; set; } = "";
    public uint Gen { get; set; }
    public ushort Idx { get; set; }
    public string InnerHex { get; set; } = "";
    public string WireHex { get; set; } = "";
}

internal sealed class M2FecFrameKatRepair
{
    public string Name { get; set; } = "";
    public uint Gen { get; set; }
    public ushort K { get; set; }
    public ushort E { get; set; }
    public uint Seed { get; set; }
    public string CodedHex { get; set; } = "";
    public int PadTo { get; set; }
    public string WireHex { get; set; } = "";
}

internal sealed class M2FecFrameKatNack
{
    public string Name { get; set; } = "";
    public M2FecFrameKatEntry[] Entries { get; set; } = Array.Empty<M2FecFrameKatEntry>();
    public int PadTo { get; set; }
    public string WireHex { get; set; } = "";
}

internal sealed class M2FecFrameKatEntry
{
    public uint Gen { get; set; }
    public ushort Have { get; set; }
    public byte Try { get; set; }
}
