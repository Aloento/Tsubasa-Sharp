namespace TsubasaSharp.Protocol.Tests;

public sealed class ShortFrameCodecTests
{
    private const uint Sid = 0x11223344u;
    private const ulong Cap312 = ProtocolV2.Cap312;
    private static readonly byte[] C2S = TestData.Fill(0x11, 32);
    private static readonly byte[] S2C = TestData.Fill(0x22, 32);

    private static ShortFrameParseContext Context(
        uint dataAnchor = 0,
        uint fecAnchor = 0,
        ShortStreamTokenTable? tokens = null,
        bool channels = false,
        bool peer312 = true) =>
        new()
        {
            PeerAnnounced312 = peer312,
            ChannelTokens = channels,
            DataSequenceAnchor = dataAnchor,
            FecGenerationAnchor = fecAnchor,
            ResolveSentStreamToken = tokens is null
                ? null
                : last => tokens.TryResolve(last, out uint token) ? token : null,
        };

    [Fact]
    public void ShortData_RoundTripsWithoutLengthOrPadding_AndExpandsSequence()
    {
        byte[] body = ShortFrameCodec.BuildData(0x00ABCDEFu, new byte[] { 0x10, 0x20, 0x30 });
        Assert.Equal(new byte[] { 0x14, 0xAB, 0xCD, 0xEF, 0x10, 0x20, 0x30 }, body);
        Assert.Equal(FrameParseError.None, ShortFrameCodec.TryParseFrame(body, false, Context(dataAnchor: 0x00ABCDEF), out var frame));
        Assert.NotNull(frame);
        Assert.Equal((byte)TunnelFrameType.Data, frame!.Type);
        Assert.Equal((byte)TunnelFrameType.ShortData, 0x14);
        Assert.True(frame.IsKnownType);
        Assert.True(frame.IsShortForm);
        Assert.False(frame.WantsReport);
        Assert.Equal(0x00ABCDEFu, frame.Seq);
        Assert.Equal(new byte[] { 0x10, 0x20, 0x30 }, frame.Data);

        // Rows read to the frame end, with no length and no padding: trailing zero bytes are data.
        byte[] zeroEnded = ShortFrameCodec.BuildData(7u, new byte[] { 1, 2, 0, 0 });
        Assert.Equal(new byte[] { 0x14, 0, 0, 7, 1, 2, 0, 0 }, zeroEnded);
        Assert.Equal(FrameParseError.None, ShortFrameCodec.TryParseFrame(zeroEnded, false, Context(dataAnchor: 7), out var zeroFrame));
        Assert.Equal(new byte[] { 1, 2, 0, 0 }, zeroFrame!.Data);

        // The anchor is the next expected sequence (highest seen + 1), so wrap goes both ways.
        byte[] old = ShortFrameCodec.BuildData(0x00FFFFFFu, "old"u8);
        Assert.Equal(FrameParseError.None, ShortFrameCodec.TryParseFrame(old, false, Context(dataAnchor: 0x01000000), out var oldFrame));
        Assert.Equal(0x00FFFFFFu, oldFrame!.Seq);
        byte[] ahead = ShortFrameCodec.BuildData(0x01000005u, "new"u8);
        Assert.Equal(FrameParseError.None, ShortFrameCodec.TryParseFrame(ahead, false, Context(dataAnchor: 0x01000000), out var aheadFrame));
        Assert.Equal(0x01000005u, aheadFrame!.Seq);
        byte[] atAnchor = ShortFrameCodec.BuildData(0x01000000u, "at"u8);
        Assert.Equal(FrameParseError.None, ShortFrameCodec.TryParseFrame(atAnchor, false, Context(dataAnchor: 0x01000000), out var atFrame));
        Assert.Equal(0x01000000u, atFrame!.Seq);
    }

    [Fact]
    public void ShortData_FieldsTrailerAndWantReport_ArePreservedWithoutPadding()
    {
        byte[] fields = { 0xAA, 0x02, 0x99 };
        byte[] framed = ShortFrameCodec.BuildData(0x01000010u, new byte[] { 1, 2, 3 }, fields, wantReport: true);
        Assert.Equal(0xD4, framed[0]);
        var parsed = TunnelFrameCodec.ParsePlaintext(framed, Context(dataAnchor: 0x01000010));
        Assert.Equal(FrameParseError.None, parsed.Error);
        Assert.True(parsed.Success);
        Assert.Equal(fields, parsed.Split!.FieldsBytes);
        Assert.True(parsed.Split.HasFields);
        Assert.True(parsed.Split.WantsReport);
        Assert.Equal(new byte[] { 0x14, 0x00, 0x00, 0x10, 1, 2, 3 }, parsed.Split.FrameBytes);
        Assert.True(parsed.Frame!.WantsReport);
        Assert.True(parsed.Frame.IsShortForm);
        Assert.Equal(0x01000010u, parsed.Frame.Seq);
        Assert.Equal(new byte[] { 1, 2, 3 }, parsed.Frame.Data);

        byte[] noFields = ShortFrameCodec.BuildData(0x01000010u, new byte[] { 1, 2, 3 }, wantReport: true);
        Assert.Equal(0x54, noFields[0]);
        var parsedNoFields = TunnelFrameCodec.ParsePlaintext(noFields, Context(dataAnchor: 0x01000010));
        Assert.True(parsedNoFields.Success);
        Assert.True(parsedNoFields.Frame!.WantsReport);
        Assert.Equal(new byte[] { 0x14, 0x00, 0x00, 0x10, 1, 2, 3 }, parsedNoFields.Split!.FrameBytes);
        Assert.Empty(parsedNoFields.Split.FieldsBytes);

        byte[] badTrailer = { 0x94, 0, 0, 0, 0x80, 0x00, 0x05 };
        Assert.Equal(FrameParseError.FieldsOutOfBounds, TunnelFrameCodec.ParsePlaintext(badTrailer, Context()).Error);
    }

    [Fact]
    public void ShortStream_ResolvesSentTokenLowByte_AndHonoursCapFlags()
    {
        const uint token = 0x12345678u;
        byte[] body = ShortFrameCodec.BuildStream(token, new byte[] { 0xAA, 0xBB });
        Assert.Equal(new byte[] { 0x13, 0x78, 0xAA, 0xBB }, body);
        var tokens = new ShortStreamTokenTable();
        tokens.RecordSent(token);
        Assert.Equal(FrameParseError.None, ShortFrameCodec.TryParseFrame(body, false, Context(tokens: tokens), out var frame));
        Assert.NotNull(frame);
        Assert.Equal((byte)TunnelFrameType.Stream, frame!.Type);
        Assert.True(frame.IsKnownType);
        Assert.True(frame.IsShortForm);
        Assert.Equal(token, frame.Token);
        Assert.Equal(new byte[] { 0xAA, 0xBB }, frame.Data);

        Assert.Equal(FrameParseError.ChannelShortStreamForbidden,
            ShortFrameCodec.TryParseFrame(body, false, Context(tokens: tokens, channels: true), out var blocked));
        Assert.Null(blocked);
        Assert.Equal(FrameParseError.UnknownShortToken,
            ShortFrameCodec.TryParseFrame(body, false, Context(), out var missing));
        Assert.Null(missing);
        Assert.Equal(FrameParseError.UnknownShortToken,
            ShortFrameCodec.TryParseFrame(body, false, Context(tokens: new ShortStreamTokenTable()), out _));
        Assert.Equal(FrameParseError.ShortFormsUnavailable,
            ShortFrameCodec.TryParseFrame(body, false, Context(tokens: tokens, peer312: false), out _));
        Assert.Equal(FrameParseError.ShortFormsUnavailable,
            ShortFrameCodec.TryParseFrame(body, false, null, out _));

        var wrongToken = new ShortFrameParseContext { PeerAnnounced312 = true, ResolveSentStreamToken = _ => 0x12345679u };
        Assert.Equal(FrameParseError.UnknownShortToken, ShortFrameCodec.TryParseFrame(body, false, wrongToken, out _));
        var zeroToken = new ShortFrameParseContext { PeerAnnounced312 = true, ResolveSentStreamToken = _ => 0u };
        Assert.Equal(FrameParseError.UnknownShortToken, ShortFrameCodec.TryParseFrame(body, false, zeroToken, out _));
        var nullToken = new ShortFrameParseContext { PeerAnnounced312 = true, ResolveSentStreamToken = _ => null };
        Assert.Equal(FrameParseError.UnknownShortToken, ShortFrameCodec.TryParseFrame(body, false, nullToken, out _));

        // A non-zero token whose last byte is zero is a valid short STREAM name.
        var zeroLow = new ShortStreamTokenTable();
        zeroLow.RecordSent(0x00000100u);
        byte[] zeroByteBody = ShortFrameCodec.BuildStream(0x00000100u, "z"u8);
        Assert.Equal(new byte[] { 0x13, 0x00, 0x7A }, zeroByteBody);
        Assert.Equal(FrameParseError.None, ShortFrameCodec.TryParseFrame(zeroByteBody, false, Context(tokens: zeroLow), out var zeroLowFrame));
        Assert.Equal(0x00000100u, zeroLowFrame!.Token);
        Assert.Throws<ArgumentOutOfRangeException>(() => ShortFrameCodec.BuildStream(0, "x"u8));
    }

    [Fact]
    public void SentTokenTable_KeepsNewestEight_NewestMatchingLowByteWins()
    {
        var table = new ShortStreamTokenTable();
        Assert.Equal(0, table.Count);
        Assert.False(table.TryResolve(0x7F, out uint token));
        Assert.Equal(0u, token);
        table.RecordSent(0x000001FFu);
        table.RecordSent(0x000002FFu);
        Assert.True(table.TryResolve(0xFF, out token));
        Assert.Equal(0x000002FFu, token);
        table.RecordSent(0x000001FFu);
        Assert.True(table.TryResolve(0xFF, out token));
        Assert.Equal(0x000002FFu, token); // duplicates do not move to the front
        Assert.Equal(2, table.Count);
        table.RecordSent(0x00000100u);
        Assert.True(table.TryResolve(0x00, out token));
        Assert.Equal(0x00000100u, token);
        Assert.Throws<ArgumentOutOfRangeException>(() => table.RecordSent(0));

        for (int i = 0; i < 8; i++) table.RecordSent(0x10000000u + (uint)i + 1u);
        Assert.Equal(8, table.Count);
        Assert.True(table.TryResolve(0x08, out token));
        Assert.Equal(0x10000008u, token);
        Assert.False(table.TryResolve(0xFF, out token));
        Assert.Equal(0u, token);
        table.RecordSent(0x10000001u);
        Assert.True(table.TryResolve(0x08, out token));
        Assert.Equal(0x10000008u, token);
        Assert.Equal(8, table.Count);
        table.Clear();
        Assert.Equal(0, table.Count);
        Assert.False(table.TryResolve(0x08, out _));
    }

    [Fact]
    public void ShortFecData_RoundTrips_AndReconstructsGenerationAroundAnchor()
    {
        byte[] inner = { 0x14, 0x00, 0x00, 0x01, 0xAB };
        byte[] body = ShortFrameCodec.BuildFecData(0x0001FFFEu, 7, inner);
        Assert.Equal(new byte[] { 0x15, 0xFF, 0xFE, 0x07, 0x14, 0x00, 0x00, 0x01, 0xAB }, body);
        Assert.Equal(FrameParseError.None, ShortFrameCodec.TryParseFrame(body, false, Context(fecAnchor: 0x0001FFFE), out var frame));
        Assert.NotNull(frame);
        Assert.Equal((byte)TunnelFrameType.FecData, frame!.Type);
        Assert.True(frame.IsKnownType);
        Assert.True(frame.IsShortForm);
        Assert.Equal(0x0001FFFEu, frame.FecGen);
        Assert.Equal(7, frame.FecIdx);
        Assert.Equal(inner, frame.Data);
        Assert.Equal(ShortFrameCodec.RepairSeed(0x0001FFFEu, 7), frame.FecSeed);
        Assert.Equal(0x317D3066u, frame.FecSeed);

        byte[] forward = ShortFrameCodec.BuildFecData(0x00020001u, 0, inner);
        Assert.Equal(FrameParseError.None, ShortFrameCodec.TryParseFrame(forward, false, Context(fecAnchor: 0x00020000), out var forwardFrame));
        Assert.Equal(0x00020001u, forwardFrame!.FecGen);
        byte[] backward = ShortFrameCodec.BuildFecData(0x0001FFFFu, 1, inner);
        Assert.Equal(FrameParseError.None, ShortFrameCodec.TryParseFrame(backward, false, Context(fecAnchor: 0x00020000), out var backwardFrame));
        Assert.Equal(0x0001FFFFu, backwardFrame!.FecGen);
        Assert.Equal(0x00030000u, ShortCounterReconstruction.ReconstructGeneration(0x0002FFFFu, 0x0000u));
    }

    [Fact]
    public void ShortFecRepair_StoresRepairOrdinal_DerivesSeed_AndRoundTripsKBoundaries()
    {
        byte[] coded = { 1, 2, 3, 4, 5 };
        byte[] body = ShortFrameCodec.BuildFecRepair(0x0001FFFEu, 256, 5, coded);
        Assert.Equal(new byte[] { 0x16, 0xFF, 0xFE, 0xFF, 0x05, 1, 2, 3, 4, 5 }, body);
        Assert.Equal(FrameParseError.None, ShortFrameCodec.TryParseFrame(body, false, Context(fecAnchor: 0x0001FFFE), out var frame));
        Assert.NotNull(frame);
        Assert.Equal((byte)TunnelFrameType.FecRepair, frame!.Type);
        Assert.True(frame.IsKnownType);
        Assert.True(frame.IsShortForm);
        Assert.Equal(0x0001FFFEu, frame.FecGen);
        Assert.Equal(256, frame.FecK);
        Assert.Equal(256, (int)frame.FecK);
        Assert.Equal(5, frame.FecRepairIndex);
        Assert.Equal(5, (int)frame.FecIdx);
        Assert.Equal(5, (int)frame.FecE);
        Assert.Equal(coded, frame.Data);
        Assert.Equal(0x5483DF10u, frame.FecSeed);
        Assert.Equal(ShortFrameCodec.RepairSeed(0x0001FFFEu, 5), frame.FecSeed);

        byte[] one = ShortFrameCodec.BuildFecRepair(0x00020001u, 1, 0, "x"u8);
        Assert.Equal(new byte[] { 0x16, 0x00, 0x01, 0x00, 0x00, 0x78 }, one);
        Assert.Equal(FrameParseError.None, ShortFrameCodec.TryParseFrame(one, false, Context(fecAnchor: 0x00020000), out var oneFrame));
        Assert.Equal(0x00020001u, oneFrame!.FecGen);
        Assert.Equal(1, (int)oneFrame.FecK);
        Assert.Equal(0, (int)oneFrame.FecRepairIndex);
        Assert.Equal(0, (int)oneFrame.FecIdx);
        Assert.Equal(1, (int)oneFrame.FecE);
        Assert.Equal(ShortFrameCodec.RepairSeed(0x00020001u, 0), oneFrame.FecSeed);
        Assert.Equal(new byte[] { 0x78 }, oneFrame.Data);

        Assert.Throws<ArgumentOutOfRangeException>(() => ShortFrameCodec.BuildFecRepair(0, 0, 0, coded));
        Assert.Throws<ArgumentOutOfRangeException>(() => ShortFrameCodec.BuildFecRepair(0, 257, 0, coded));
    }

    [Theory]
    [InlineData(0u, 0, 0x00000000u)]
    [InlineData(1u, 0, 0x0A5F1419u)]
    [InlineData(0x12345678u, 9, 0x1A114A80u)]
    [InlineData(0xFFFFFFFFu, 255, 0xA4D7C247u)]
    [InlineData(0x0001FFFEu, 7, 0x317D3066u)]
    public void RepairSeed_MatchesIndependentSplitMixFinalizerVectors(uint generation, int repairIndex, uint expected)
    {
        Assert.Equal(expected, ShortFrameCodec.RepairSeed(generation, (byte)repairIndex));
    }

    [Fact]
    public void ShortFrames_RejectTruncatedHeaders_AndEmptyBody()
    {
        var tokens = new ShortStreamTokenTable();
        tokens.RecordSent(0x00000078u);
        var context = Context(tokens: tokens);
        int[] headerSizes = { 0, 2, 4, 4, 5 };
        for (int kind = 0; kind < 4; kind++)
        {
            byte type = (byte)(0x13 + kind);
            for (int length = 1; length < headerSizes[kind + 1]; length++)
            {
                var body = new byte[length];
                body[0] = type;
                Assert.Equal(FrameParseError.TooShort, ShortFrameCodec.TryParseFrame(body, false, context, out var frame));
                Assert.Null(frame);
            }
        }
        Assert.Equal(FrameParseError.Empty, ShortFrameCodec.TryParseFrame(ReadOnlySpan<byte>.Empty, false, context, out var empty));
        Assert.Null(empty);
    }

    [Theory]
    [InlineData(0x13)]
    [InlineData(0x14)]
    [InlineData(0x15)]
    [InlineData(0x16)]
    public void WithoutContextOrPeerCap312_ShortFormsAreUnavailable_AndLegacyParserKeepsUnknownBehavior(int type)
    {
        var tokens = new ShortStreamTokenTable();
        tokens.RecordSent(0x78);
        byte[] body = type switch
        {
            0x13 => ShortFrameCodec.BuildStream(0x78, "abc"u8),
            0x14 => ShortFrameCodec.BuildData(1, "abc"u8),
            0x15 => ShortFrameCodec.BuildFecData(1, 0, "abc"u8),
            _ => ShortFrameCodec.BuildFecRepair(1, 1, 0, "abc"u8),
        };
        Assert.Equal(type, body[0]);
        Assert.Equal(FrameParseError.ShortFormsUnavailable, ShortFrameCodec.TryParseFrame(body, false, Context(tokens: tokens, peer312: false), out var unavailable));
        Assert.Null(unavailable);
        Assert.Equal(FrameParseError.ShortFormsUnavailable, ShortFrameCodec.TryParseFrame(body, false, null, out var noContext));
        Assert.Null(noContext);

        var legacy = TunnelFrameCodec.ParsePlaintext(body);
        Assert.Equal(FrameParseError.None, legacy.Error);
        Assert.NotNull(legacy.Frame);
        Assert.False(legacy.Frame!.IsKnownType);
        Assert.False(legacy.Frame.IsShortForm);
        Assert.Equal(type, legacy.Frame.Type);
        Assert.Equal(body, legacy.Frame.Body);

        var gated = TunnelFrameCodec.ParsePlaintext(body, Context(tokens: tokens, peer312: false));
        Assert.Equal(FrameParseError.ShortFormsUnavailable, gated.Error);
        Assert.Null(gated.Frame);
    }

    [Fact]
    public void ParseContext_ForSession_MirrorsCapabilitiesAndTokenTable()
    {
        using (var peerAnnounced = Session.CreateFromKeys(Sid, true, 2, 0, Cap312, C2S, S2C))
        {
            Assert.True(ShortFrameCodec.PeerReadsShortForms(peerAnnounced));
            Assert.True(ShortFrameCodec.PeerReadsShortStream(peerAnnounced));
            var context = ShortFrameParseContext.ForSession(peerAnnounced, 12, 34);
            Assert.True(context.PeerAnnounced312);
            Assert.False(context.ChannelTokens);
            Assert.Equal(12u, context.DataSequenceAnchor);
            Assert.Equal(34u, context.FecGenerationAnchor);
            Assert.Null(context.ResolveSentStreamToken);
        }
        using (var both = Session.CreateFromKeys(Sid, true, 2, Cap312 | ProtocolV2.CapCarry, Cap312 | ProtocolV2.CapCarry, C2S, S2C))
        {
            Assert.True(ShortFrameCodec.PeerReadsShortForms(both));
            Assert.False(ShortFrameCodec.PeerReadsShortStream(both));
            Assert.True(both.Has(ProtocolV2.CapCarry));
            var tokens = new ShortStreamTokenTable();
            tokens.RecordSent(0x010203FFu);
            var context = ShortFrameParseContext.ForSession(both, 0, 0, tokens);
            Assert.True(context.PeerAnnounced312);
            Assert.True(context.ChannelTokens);
            Assert.Equal(0x010203FFu, context.ResolveSentStreamToken!(0xFF));
            Assert.Null(context.ResolveSentStreamToken!(0x01));
            Assert.Equal(FrameParseError.ChannelShortStreamForbidden,
                ShortFrameCodec.TryParseFrame(ShortFrameCodec.BuildStream(0x010203FFu, "x"u8), false, context, out _));
        }
        using (var localOnly = Session.CreateFromKeys(Sid, true, 2, Cap312, 0, C2S, S2C))
        {
            Assert.False(ShortFrameCodec.PeerReadsShortForms(localOnly));
            Assert.False(ShortFrameCodec.PeerReadsShortStream(localOnly));
            Assert.False(ShortFrameParseContext.ForSession(localOnly, 0, 0).PeerAnnounced312);
        }
    }
}
