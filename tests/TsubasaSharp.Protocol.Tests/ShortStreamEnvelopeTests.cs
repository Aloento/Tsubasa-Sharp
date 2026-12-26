namespace TsubasaSharp.Protocol.Tests;

public sealed class ShortStreamEnvelopeTests
{
    private const uint Sid = 0x55667788u;
    private const ulong Cap312 = ProtocolV2.Cap312;
    private static readonly byte[] C2S = TestData.Fill(0x33, 32);
    private static readonly byte[] S2C = TestData.Fill(0x44, 32);

    private static Session NewSession(ulong localCaps, ulong peerCaps, bool initiator = true) =>
        Session.CreateFromKeys(Sid, initiator, 2, localCaps, peerCaps, C2S, S2C);

    [Fact]
    public void NegotiatedCap312_ExpandsSentTokenShortStream_WithCanonicalFields()
    {
        using Session session = NewSession(Cap312, Cap312);
        var envelope = new ShortStreamEnvelope(session);
        Assert.True(envelope.ShortFramesEnabled);
        envelope.RecordSentToken(0x12345678);

        byte[] fields = [0xDE, 0xAD];
        byte[] shortFrame = ShortFrameCodec.BuildStream(0x12345678, "stream-bytes"u8, fields, wantReport: true);
        ParsedPlaintext parsed = envelope.Parse(shortFrame);

        Assert.True(parsed.Success);
        Assert.NotNull(parsed.Frame);
        Assert.True(parsed.Frame!.IsShortForm);
        Assert.Equal((byte)TunnelFrameType.Stream, parsed.Frame.Type);
        Assert.Equal(0x12345678u, parsed.Frame.Token);
        Assert.True(parsed.Frame.WantsReport);
        Assert.Equal(fields, parsed.Split!.FieldsBytes);
        Assert.True(ShortStreamEnvelope.TryGetShortStreamPayload(parsed, out ReadOnlySpan<byte> payload));
        Assert.Equal("stream-bytes"u8.ToArray(), payload.ToArray());
        Assert.True(envelope.TryResolveSentToken(0x78, out uint resolved));
        Assert.Equal(0x12345678u, resolved);
    }

    [Fact]
    public void ShortStream_WithUnknownTokenOrZero_IsRejected()
    {
        using Session session = NewSession(Cap312, Cap312);
        var envelope = new ShortStreamEnvelope(session);
        envelope.RecordSentToken(0); // ignored
        byte[] frame = ShortFrameCodec.BuildStream(0x0000007A, "x"u8);
        ParsedPlaintext parsed = envelope.Parse(frame);
        Assert.Equal(FrameParseError.UnknownShortToken, parsed.Error);
        Assert.Null(parsed.Frame);
        Assert.False(ShortStreamEnvelope.TryGetShortStreamPayload(parsed, out _));

        envelope.RecordSentToken(0x0000077A);
        Assert.True(envelope.Parse(frame).Success);
        // The latest token is resolved by low byte; a low byte not recorded stays unknown.
        envelope.RecordSentToken(0x0000087B);
        Assert.Equal(FrameParseError.UnknownShortToken, envelope.Parse(ShortFrameCodec.BuildStream(0x0000007C, "x"u8)).Error);
    }

    [Fact]
    public void ShortForms_StayDisabledWithoutNegotiatedCap312_EvenWhenPeerAnnouncedIt()
    {
        using Session session = NewSession(0, Cap312);
        Assert.True(session.PeerAnnounced(Cap312));
        Assert.False(session.Has(Cap312));
        var envelope = new ShortStreamEnvelope(session);
        Assert.False(envelope.ShortFramesEnabled);
        envelope.RecordSentToken(0x12345678);
        Assert.False(envelope.TryResolveSentToken(0x78, out _));

        byte[] shortFrame = ShortFrameCodec.BuildStream(0x12345678, "x"u8);
        ParsedPlaintext parsed = envelope.Parse(shortFrame);
        Assert.Equal(FrameParseError.None, parsed.Error);
        Assert.False(parsed.Frame!.IsKnownType);
        Assert.Equal((byte)TunnelFrameType.ShortStream, parsed.Frame.Type);
        Assert.False(ShortStreamEnvelope.TryGetShortStreamPayload(parsed, out _));
    }

    [Fact]
    public void CapCarry_ForbidsShortStream_AndRecordSentTokenIsIgnored()
    {
        ulong caps = Cap312 | ProtocolV2.CapCarry;
        using Session session = NewSession(caps, caps);
        var envelope = new ShortStreamEnvelope(session);
        Assert.True(envelope.ShortFramesEnabled);
        Assert.True(envelope.ChannelTokens);
        envelope.RecordSentToken(0x12345678);
        Assert.False(envelope.TryResolveSentToken(0x78, out _));

        ParsedPlaintext parsed = envelope.Parse(ShortFrameCodec.BuildStream(0x12345678, "x"u8));
        Assert.Equal(FrameParseError.ChannelShortStreamForbidden, parsed.Error);
        Assert.False(ShortStreamEnvelope.TryGetShortStreamPayload(parsed, out _));
    }

    [Fact]
    public void OtherShortFormsAndLongFrames_KeepLegacyParsing()
    {
        using Session session = NewSession(Cap312, Cap312);
        var envelope = new ShortStreamEnvelope(session);

        byte[] shortData = ShortFrameCodec.BuildData(7, "data"u8);
        ParsedPlaintext parsedData = envelope.Parse(shortData);
        Assert.Equal(FrameParseError.None, parsedData.Error);
        Assert.False(parsedData.Frame!.IsKnownType);
        Assert.Equal((byte)TunnelFrameType.ShortData, parsedData.Frame.Type);
        Assert.False(ShortStreamEnvelope.TryGetShortStreamPayload(parsedData, out _));

        byte[] longStream = TunnelFrameCodec.BuildData("payload"u8, 1);
        ParsedPlaintext parsedDataLong = envelope.Parse(longStream);
        Assert.True(parsedDataLong.Success);
        Assert.Equal((byte)TunnelFrameType.Data, parsedDataLong.Frame!.Type);
        Assert.False(ShortStreamEnvelope.TryGetShortStreamPayload(parsedDataLong, out _));
        Assert.Throws<ArgumentNullException>(() => ShortStreamEnvelope.TryGetShortStreamPayload(null!, out _));
    }
}
