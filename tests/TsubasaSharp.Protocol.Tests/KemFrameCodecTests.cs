using TsubasaSharp.Protocol;

namespace TsubasaSharp.Protocol.Tests;

public sealed class KemFrameCodecTests
{
    [Fact]
    public void BuildKem_UsesUpstreamHeaderLayout()
    {
        // type=0x0E, kind, n, idx, seed u32 big-endian, data length u8, data
        byte[] expected = [0x0E, 0x01, 0x02, 0x03, 0x01, 0x02, 0x03, 0x04, 0x02, 0xAA, 0xBB];
        byte[] built = TunnelFrameCodec.BuildKem(kind: 1, n: 2, idx: 3, seed: 0x01020304, data: [0xAA, 0xBB]);
        Assert.Equal(expected, built);
        Assert.Equal(TunnelFrameCodec.KemHeaderSize + 2, built.Length);

        ParsedPlaintext parsed = TunnelFrameCodec.ParsePlaintext(built);
        Assert.Equal(FrameParseError.None, parsed.Error);
        TunnelFrame frame = parsed.Frame!;
        Assert.Equal((byte)TunnelFrameType.Kem, frame.Type);
        Assert.True(frame.IsKnownType);
        Assert.False(frame.WantsReport);
        Assert.Equal(1, frame.KemKind);
        Assert.Equal(2, frame.KemN);
        Assert.Equal(3, frame.KemIdx);
        Assert.Equal(0x01020304u, frame.KemSeed);
        Assert.Equal(new byte[] { 0xAA, 0xBB }, frame.Data);
        Assert.Empty(parsed.Split!.FieldsBytes);
    }

    [Fact]
    public void BuildKem_ZeroPadsAndKeepsFieldsBehindTheBody()
    {
        byte[] fields = [0x05, 0x02, 0xCA, 0xFE];
        byte[] wire = TunnelFrameCodec.BuildKem(3, 14, 5, 0xA1B2C3D4, [0x7F, 0x80], padTo: 24, fields: fields, wantReport: true);
        // 24 body bytes + 2-byte trailer length + 4 field bytes; the flag bits ride on byte 0.
        Assert.Equal(30, wire.Length);
        Assert.Equal((byte)(0x0E | TunnelFrameCodec.FlagFields | TunnelFrameCodec.FlagWant), wire[0]);
        Assert.Equal(new byte[] { 0xCE, 3, 14, 5, 0xA1, 0xB2, 0xC3, 0xD4, 2, 0x7F, 0x80 }, wire[..11]);
        Assert.All(wire.AsSpan(11, 13).ToArray(), b => Assert.Equal(0, b));
        Assert.Equal(fields, wire[24..28]);
        Assert.Equal(new byte[] { 0x00, 0x04 }, wire[28..30]);

        ParsedPlaintext parsed = TunnelFrameCodec.ParsePlaintext(wire);
        Assert.Equal(FrameParseError.None, parsed.Error);
        Assert.True(parsed.Split!.WantsReport);
        Assert.Equal(fields, parsed.Split.FieldsBytes);
        Assert.Equal(24, parsed.Split.FrameBytes.Length);
        Assert.Equal(0x0E, parsed.Split.FrameBytes[0]);
        TunnelFrame frame = parsed.Frame!;
        Assert.Equal((byte)TunnelFrameType.Kem, frame.Type);
        Assert.True(frame.WantsReport);
        Assert.Equal(0xA1B2C3D4u, frame.KemSeed);
        Assert.Equal(new byte[] { 0x7F, 0x80 }, frame.Data);
    }

    [Fact]
    public void BuildKem_AcceptsTheMaximumDataLengthAndRejectsMore()
    {
        byte[] data = new byte[TunnelFrameCodec.MaxKemDataLength];
        for (int i = 0; i < data.Length; i++) data[i] = (byte)i;
        byte[] built = TunnelFrameCodec.BuildKem(KemFrameKinds.KeySource, 255, 254, uint.MaxValue, data);
        Assert.Equal(TunnelFrameCodec.KemHeaderSize + 255, built.Length);
        Assert.Equal(255, built[8]);
        ParsedPlaintext parsed = TunnelFrameCodec.ParsePlaintext(built);
        Assert.Equal(FrameParseError.None, parsed.Error);
        Assert.Equal(data, parsed.Frame!.Data);

        Assert.Throws<ArgumentException>(() => TunnelFrameCodec.BuildKem(1, 1, 0, 0, new byte[256]));
    }

    [Fact]
    public void ParsePlaintext_RejectsTruncatedKemHeaderAndData()
    {
        byte[] headerOnly = [0x0E, 1, 1, 0, 0, 0, 0, 1];
        ParsedPlaintext shortHeader = TunnelFrameCodec.ParsePlaintext(headerOnly);
        Assert.Equal(FrameParseError.TooShort, shortHeader.Error);
        Assert.Null(shortHeader.Frame);

        // Header declares n = 10 but only one data byte follows.
        byte[] badLength = [0x0E, 1, 10, 0, 0, 0, 0, 0, 10, 0x42];
        ParsedPlaintext truncated = TunnelFrameCodec.ParsePlaintext(badLength);
        Assert.Equal(FrameParseError.Bounds, truncated.Error);
        Assert.Null(truncated.Frame);

        // A trailer that claims more bytes than the plaintext owns is also rejected.
        byte[] badFields = [0x0E | TunnelFrameCodec.FlagFields, 1, 1, 0, 0, 0, 0, 0, 0, 0x00, 0x0A];
        Assert.Equal(FrameParseError.FieldsOutOfBounds, TunnelFrameCodec.ParsePlaintext(badFields).Error);
    }
}
