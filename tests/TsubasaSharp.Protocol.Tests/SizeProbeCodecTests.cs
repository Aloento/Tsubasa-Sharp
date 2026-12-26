namespace TsubasaSharp.Protocol.Tests;

public class SizeProbeCodecTests
{
    [Fact]
    public void ProbeRequest_KnownVector_MatchesUpstreamControlTest()
    {
        SizeProbeSpec[] specs = [new(128, 3), new(600, 2), new(1400, 1)];
        byte[] bytes = SizeProbeCodec.BuildProbeRequest(0xDEADBEEF, specs, 60);
        Assert.Equal(60, bytes.Length);
        byte[] prefix = [0x04, 0xDE, 0xAD, 0xBE, 0xEF, 0x03, 0x00, 0x80, 0x03, 0x02, 0x58, 0x02, 0x05, 0x78, 0x01];
        Assert.Equal(prefix, bytes[..prefix.Length]);
        Assert.All(bytes[prefix.Length..], b => Assert.Equal(0, b));

        Assert.True(SizeProbeCodec.TryParseProbeRequest(bytes, out var request));
        Assert.NotNull(request);
        Assert.Equal(0xDEADBEEF, request!.Generation);
        Assert.Equal(specs, request.Specs);

        // A padTo shorter than header+specs is raised to the minimum, as upstream does.
        byte[] tight = SizeProbeCodec.BuildProbeRequest(7, specs, 1);
        Assert.Equal(SizeProbeCodec.ProbeRequestHeaderSize + 3 * specs.Length, tight.Length);
    }

    [Fact]
    public void Probe_KnownVector_MatchesUpstreamControlTest()
    {
        byte[] bytes = SizeProbeCodec.BuildProbe(42, 533, 505);
        Assert.Equal(505, bytes.Length);
        byte[] prefix = [0x05, 0x00, 0x00, 0x00, 0x2A, 0x02, 0x15];
        Assert.Equal(prefix, bytes[..prefix.Length]);
        Assert.All(bytes[prefix.Length..], b => Assert.Equal(0, b));
        Assert.True(SizeProbeCodec.TryParseProbe(bytes, out var probe));
        Assert.Equal(new SizeProbeFrame(42, 533), probe);
        Assert.Equal(7, SizeProbeCodec.BuildProbe(1, 1, 1).Length);
    }

    [Fact]
    public void ProbeCodec_RejectsBadBoundsAndWrongTypes()
    {
        Assert.Throws<ArgumentException>(() => SizeProbeCodec.BuildProbeRequest(1, new SizeProbeSpec[256]));
        Assert.False(SizeProbeCodec.TryParseProbeRequest(new byte[5], out _));
        Assert.False(SizeProbeCodec.TryParseProbeRequest([0x04, 0, 0, 0, 1, 2, 0, 1, 1], out _)); // claims 2 specs, only 1 present
        Assert.False(SizeProbeCodec.TryParseProbeRequest([0x05, 0, 0, 0, 1, 0, 0], out _));
        Assert.False(SizeProbeCodec.TryParseProbe(new byte[6], out _));
        Assert.False(SizeProbeCodec.TryParseProbe([0x04, 0, 0, 0, 1, 0, 0], out _));
    }

    [Fact]
    public void ProbeRequest_RoundTrips255Specs()
    {
        var specs = new SizeProbeSpec[255];
        for (int i = 0; i < specs.Length; i++) specs[i] = new((ushort)(48 + i), (byte)(1 + i % 3));
        byte[] bytes = SizeProbeCodec.BuildProbeRequest(0x01020304, specs, 1000);
        Assert.Equal(1000, bytes.Length);
        Assert.True(SizeProbeCodec.TryParseProbeRequest(bytes, out var request));
        Assert.Equal(specs, request!.Specs);
    }

    [Fact]
    public void ShapeField_KnownVector_IsSixValueBytesBigEndian()
    {
        var shape = new SizeShapeField(new SizeWindow(312, 532), 1452);
        byte[] bytes = SizeProbeCodec.EncodeShapeField(shape);
        byte[] expected = [0x11, 0x06, 0x01, 0x38, 0x02, 0x14, 0x05, 0xAC];
        Assert.Equal(expected, bytes);
        Assert.Equal(SizeProbeCodec.ShapeFieldSize, bytes.Length);
        Assert.True(SizeProbeCodec.TryDecodeShapeField(bytes, out var field, out int consumed));
        Assert.Equal(8, consumed);
        Assert.Equal(shape, field);
        Assert.Equal(new byte[] { 0x01, 0x38, 0x02, 0x14, 0x05, 0xAC }, SizeProbeCodec.EncodeShapeFieldValue(shape));
        Assert.True(SizeProbeCodec.TryDecodeShapeFieldValue(SizeProbeCodec.EncodeShapeFieldValue(shape), out var valueField));
        Assert.Equal(shape, valueField);
        TunnelField tf = SizeProbeCodec.EncodeShapeTunnelField(shape);
        Assert.Equal(LinkFieldTags.SizesDeclaration, tf.Tag);
        Assert.Equal(6, tf.Value.Length);
        Assert.True(SizeProbeCodec.TryDecodeShapeField(tf, out var tunnelField));
        Assert.Equal(shape, tunnelField);
        Assert.False(SizeProbeCodec.TryDecodeShapeField(new TunnelField(LinkFieldTags.FecDeclaration, tf.Value), out _));
    }

    [Fact]
    public void ShapeField_ClampsToU16_AndDecodesPrefixOfLaterFields()
    {
        byte[] fieldBytes = SizeProbeCodec.EncodeShapeField(new SizeShapeField(new SizeWindow(-5, 70000), 0));
        Assert.Equal(new byte[] { 0x11, 0x06, 0, 0, 0xFF, 0xFF, 0, 0 }, fieldBytes);
        byte[] withNext = [.. fieldBytes, 0x12, 0x01, 0x02];
        Assert.True(SizeProbeCodec.TryDecodeShapeField(withNext, out var parsed, out int consumed));
        Assert.Equal(8, consumed);
        Assert.Equal(new SizeShapeField(new SizeWindow(0, 65535), 0), parsed);
    }

    [Fact]
    public void ShapeField_RejectsCutShortOrWrongTagOrLength()
    {
        byte[] valid = SizeProbeCodec.EncodeShapeField(new SizeShapeField(new SizeWindow(312, 532), 1452));
        Assert.False(SizeProbeCodec.TryDecodeShapeField(valid.AsSpan(0, 7), out _, out _));
        byte[] wrongTag = (byte[])valid.Clone(); wrongTag[0] = 0x12;
        Assert.False(SizeProbeCodec.TryDecodeShapeField(wrongTag, out _, out _));
        byte[] wrongLen = (byte[])valid.Clone(); wrongLen[1] = 8;
        Assert.False(SizeProbeCodec.TryDecodeShapeField(wrongLen, out _, out _));
        Assert.False(SizeProbeCodec.TryDecodeShapeFieldValue(valid.AsSpan(0, 4), out _));
    }
}
