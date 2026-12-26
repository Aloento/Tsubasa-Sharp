using System.Buffers.Binary;
using System.Net;
using Xunit;

namespace TsubasaSharp.RelayPaths.Tests;

public sealed class WireCodecTests
{
    [Fact]
    public void FrameFieldJoinAndSplitPreserveTypeAndFlags()
    {
        byte[] fields = FieldBlockCodec.Encode([new RelayWireField(RelayFieldTag.WantHops, ReadOnlySpan<byte>.Empty)]);
        byte[] joined = RelayFrameFieldCodec.Join([0x43, 0xAA], fields);
        Assert.Equal(0xC3, joined[0]);
        Assert.Equal(fields.Length, (joined[^2] << 8) | joined[^1]);
        DecodedRelayFrame frame = Assert.IsType<DecodedRelayFrame>(RelayFrameFieldCodec.Split(joined));
        Assert.Equal([0x03, 0xAA], frame.Body);
        Assert.Equal(fields, frame.Fields);
        Assert.True(frame.WantsReport);
        Assert.Equal(0x03, frame.FrameType);
    }

    [Fact]
    public void FrameWithoutFieldsIsPlainBodyAndClearsFlagBits()
    {
        DecodedRelayFrame frame = Assert.IsType<DecodedRelayFrame>(RelayFrameFieldCodec.Split([0x43, 0x99]));
        Assert.Equal([0x03, 0x99], frame.Body);
        Assert.Empty(frame.Fields);
        Assert.True(frame.WantsReport);
    }

    [Fact]
    public void FrameWithEmptyFieldsBlockIsAccepted()
    {
        DecodedRelayFrame frame = Assert.IsType<DecodedRelayFrame>(RelayFrameFieldCodec.Split([0x80, 0x00, 0x00]));
        Assert.Equal([0x00], frame.Body);
        Assert.Empty(frame.Fields);
    }

    [Theory]
    [MemberData(nameof(MalformedPlaintexts))]
    public void MalformedFramesReturnNull(byte[] plaintext)
    {
        Assert.Null(RelayFrameFieldCodec.Split(plaintext));
    }

    public static TheoryData<byte[]> MalformedPlaintexts() =>
    [
        [],
        [0x80],
        [0x80, 0x01],
        [0x80, 0x03, 0x00, 0x02],
        [0x80, 0x00, 0x01],
    ];

    [Fact]
    public void FieldBlockRoundTripsUnknownTagsAndStopsAtTruncation()
    {
        byte[] block = [0x55, 0x02, 0xAA, 0xBB, 0x04, 0x01, 0x07];
        IReadOnlyList<RelayWireField> all = FieldBlockCodec.Decode(block, out bool complete);
        Assert.True(complete);
        Assert.Equal(2, all.Count);
        Assert.Equal(0x55, all[0].Tag);
        Assert.Equal([0xAA, 0xBB], all[0].Value);
        Assert.Equal(0x04, all[1].Tag);
        Assert.Equal([0x07], all[1].Value);

        IReadOnlyList<RelayWireField> truncated = FieldBlockCodec.Decode(block.AsSpan(0, block.Length - 1), out complete);
        Assert.False(complete);
        Assert.Single(truncated);
        Assert.Equal(0x55, truncated[0].Tag);

        IReadOnlyList<RelayWireField> shortHeader = FieldBlockCodec.Decode([0x55, 0x00, 0x04], out complete);
        Assert.False(complete);
        Assert.Single(shortHeader);
    }

    [Fact]
    public void WireFieldEncodeIsTagLengthValue()
    {
        var field = new RelayWireField(0xFE, [0x01, 0x02]);
        Assert.Equal([0xFE, 0x02, 0x01, 0x02], field.Encode());
        Assert.False(field.IsKnown);
        Assert.True(new RelayWireField(RelayFieldTag.Carry, ReadOnlySpan<byte>.Empty).IsKnown);
        Assert.Throws<ArgumentOutOfRangeException>(() => new RelayWireField(0x01, new byte[256]));
    }

    [Fact]
    public void PathReportHasExactLatestLayoutAndAcceptsTrailingBytes()
    {
        var report = new PathReport(3, 0x0102030405060708, 0x1112131415161718, 0x2122232425262728, 0x3132333435363738, 0x41424344);
        byte[] value = RelayWireCodec.EncodePathReport(report);
        Assert.Equal(37, value.Length);
        Assert.Equal(
            [0x03, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08,
             0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17, 0x18,
             0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28,
             0x31, 0x32, 0x33, 0x34, 0x35, 0x36, 0x37, 0x38,
             0x41, 0x42, 0x43, 0x44],
            value);
        Assert.True(RelayWireCodec.TryReadPathReport(value, out PathReport decoded));
        Assert.Equal(report, decoded);
        Assert.True(RelayWireCodec.TryReadPathReport([.. value, 0xCA, 0xFE], out _));
        Assert.False(RelayWireCodec.TryReadPathReport(value.AsSpan(0, 36), out _));
    }

    [Fact]
    public void HopFieldQuantizesClampsAndDecodesExactly()
    {
        byte[] value = RelayWireCodec.EncodeHops(
        [
            new HopStatus(300, TimeSpan.FromMilliseconds(12.9), 0.5, 1000, -5, 70000),
            new HopStatus(-4, TimeSpan.FromMilliseconds(-2), -0.1, -1, 65535, 0),
        ]);
        Assert.Equal(26, value.Length);
        Assert.Equal([0xFF, 0, 12, 0x80, 0, 0, 0, 0, 8, 0, 0, 0xFF, 0xFF], value[..13]);
        IReadOnlyList<HopStatus> decoded = RelayWireCodec.DecodeHops(value);
        Assert.Equal(2, decoded.Count);
        Assert.Equal(255, decoded[0].Hop);
        Assert.Equal(TimeSpan.FromMilliseconds(12), decoded[0].RoundTrip);
        Assert.Equal(32768d / 65535d, decoded[0].Loss, 15);
        Assert.Equal(1000, decoded[0].RateBytesPerSecond);
        Assert.Equal(0, decoded[0].WindowLow);
        Assert.Equal(65535, decoded[0].WindowHigh);
        Assert.Equal(0, decoded[1].Hop);
        Assert.Equal(TimeSpan.Zero, decoded[1].RoundTrip);
        Assert.Equal(0, decoded[1].Loss);
        Assert.Equal(0, decoded[1].RateBytesPerSecond);
        Assert.Equal(65535, decoded[1].WindowLow);
        Assert.Equal(0, decoded[1].WindowHigh);

        IReadOnlyList<HopStatus> saturated = RelayWireCodec.DecodeHops(RelayWireCodec.EncodeHops(
            [new HopStatus(1, TimeSpan.FromMilliseconds(999999), 1, double.MaxValue, 0, 0)]));
        Assert.Equal(TimeSpan.FromMilliseconds(65535), saturated[0].RoundTrip);
        Assert.Equal(1, saturated[0].Loss);
        Assert.Equal(uint.MaxValue * 125d, saturated[0].RateBytesPerSecond);
    }

    [Fact]
    public void HopFieldAllowsNineteenStatusesAndIgnoresTrailingBytes()
    {
        var hops = Enumerable.Range(0, 20).Select(i => new HopStatus(i, TimeSpan.FromMilliseconds(i), 0, 0, 0, 0)).ToArray();
        Assert.Throws<ArgumentOutOfRangeException>(() => RelayWireCodec.EncodeHops(hops));
        IReadOnlyList<HopStatus> decoded = RelayWireCodec.DecodeHops(new byte[20 * 13]);
        Assert.Equal(19, decoded.Count);
        Assert.Equal(19, RelayWireCodec.DecodeHops(new byte[19 * 13 + 5]).Count);
    }

    [Fact]
    public void SeenDeclarationsRoundTripAndIgnoreIncompleteTail()
    {
        var seen = new[] { new SeenDeclaration(0x12, 0x1234), new SeenDeclaration(0x17, 1) };
        byte[] value = RelayWireCodec.EncodeSeenDeclarations(seen);
        Assert.Equal([0x12, 0x12, 0x34, 0x17, 0x00, 0x01], value);
        Assert.Equal(seen, RelayWireCodec.DecodeSeenDeclarations([.. value, 0x12, 0x01]));
        Assert.Equal(85 * 3, RelayWireCodec.EncodeSeenDeclarations(Enumerable.Repeat(seen[0], 85).ToArray()).Length);
        Assert.Throws<ArgumentOutOfRangeException>(() => RelayWireCodec.EncodeSeenDeclarations(Enumerable.Repeat(seen[0], 86).ToArray()));
    }

    [Fact]
    public void CarryDeclarationBitsAreParsedAndValidated()
    {
        var carry = RelayCarryDeclaration.FromOptions(alone: true, few: true, pathLimit: 5);
        Assert.Equal(0xC5, carry.Raw);
        Assert.True(carry.Alone);
        Assert.True(carry.Few);
        Assert.Equal(5, carry.PathLimit);
        Assert.Throws<ArgumentOutOfRangeException>(() => RelayCarryDeclaration.FromOptions(false, false, 64));
        Assert.Throws<ArgumentOutOfRangeException>(() => RelayCarryDeclaration.FromOptions(false, false, -1));
    }

    [Fact]
    public void PortsAreBigEndianAndCappedAtSixtyFour()
    {
        byte[] value = RelayWireCodec.EncodePorts([1, 65535]);
        Assert.Equal([0x00, 0x01, 0xFF, 0xFF], value);
        Assert.Equal([1, 65535], RelayWireCodec.DecodePorts(value));
        Assert.Equal([1, 65535], RelayWireCodec.DecodePorts([.. value, 0xEE]));
        var sixtyFive = Enumerable.Repeat((ushort)7, 65).ToArray();
        Assert.Throws<ArgumentOutOfRangeException>(() => RelayWireCodec.EncodePorts(sixtyFive));
        Assert.Equal(64, RelayWireCodec.DecodePorts(RelayWireCodec.EncodePorts(sixtyFive[..64])).Count);
    }

    [Fact]
    public void AddressFieldsNormaliseSkipInvalidPrefixesAndRespectWireCaps()
    {
        var addresses = new[]
        {
            new RelayAddressPrefix(IPAddress.Parse("10.0.0.1"), 24),
            new RelayAddressPrefix(IPAddress.Parse("192.0.2.9"), 32),
        };
        byte[] v4 = RelayWireCodec.EncodeReceivedAddresses(RelayFieldTag.Addresses4, addresses);
        Assert.Equal([10, 0, 0, 1, 24, 192, 0, 2, 9, 32], v4);
        Assert.Equal(addresses, RelayWireCodec.DecodeReceivedAddresses(RelayFieldTag.Addresses4, v4));
        byte[] mixedPrefixes = [10, 0, 0, 1, 33, 10, 0, 0, 2, 24, 10, 0, 0, 3];
        IReadOnlyList<RelayAddressPrefix> decoded = RelayWireCodec.DecodeReceivedAddresses(RelayFieldTag.Addresses4, mixedPrefixes);
        Assert.Single(decoded);
        Assert.Equal(IPAddress.Parse("10.0.0.2"), decoded[0].Address);

        var v6 = new[] { new RelayAddressPrefix(IPAddress.Parse("2001:db8::1"), 64) };
        byte[] bytes6 = RelayWireCodec.EncodeReceivedAddresses(RelayFieldTag.Addresses6, v6);
        Assert.Equal(17, bytes6.Length);
        Assert.Equal(v6, RelayWireCodec.DecodeReceivedAddresses(RelayFieldTag.Addresses6, bytes6));
        Assert.Empty(RelayWireCodec.DecodeReceivedAddresses(RelayFieldTag.Addresses6, [.. Enumerable.Repeat((byte)0, 16), 129]));

        var fiftyOneV4 = Enumerable.Range(0, 51).Select(i => new RelayAddressPrefix(new IPAddress(new byte[] { 10, 0, 0, (byte)i }), 24)).ToArray();
        byte[] capped4 = RelayWireCodec.EncodeReceivedAddresses(RelayFieldTag.Addresses4, fiftyOneV4);
        Assert.Equal(250, capped4.Length);
        Assert.Equal(50, RelayWireCodec.DecodeReceivedAddresses(RelayFieldTag.Addresses4, capped4).Count);
        var fifteenV6 = Enumerable.Range(0, 15).Select(i => new RelayAddressPrefix(IPAddress.Parse("2001:db8::" + i.ToString("x")), 48)).ToArray();
        byte[] capped6 = RelayWireCodec.EncodeReceivedAddresses(RelayFieldTag.Addresses6, fifteenV6);
        Assert.Equal(238, capped6.Length);
        Assert.Equal(14, RelayWireCodec.DecodeReceivedAddresses(RelayFieldTag.Addresses6, capped6).Count);
        Assert.Throws<ArgumentException>(() => RelayWireCodec.EncodeReceivedAddresses(RelayFieldTag.Addresses4, v6));
        Assert.Throws<ArgumentException>(() => RelayWireCodec.DecodeReceivedAddresses(RelayFieldTag.Ports, bytes6));
    }

    [Fact]
    public void Ipv4MappedAddressBecomesIpv4WithSameBits()
    {
        var mapped = new RelayAddressPrefix(IPAddress.Parse("::ffff:192.0.2.4"), 24);
        Assert.True(mapped.IsIPv4);
        Assert.Equal(IPAddress.Parse("192.0.2.4"), mapped.Address);
        Assert.Throws<ArgumentOutOfRangeException>(() => new RelayAddressPrefix(IPAddress.Parse("10.0.0.1"), 33));
    }

    [Fact]
    public void DeclarationVersionAndEveryUseBigEndian()
    {
        byte[] value = RelayWireCodec.EncodeDeclarationValue(0x1234, [0xAB, 0xCD]);
        Assert.Equal([0x12, 0x34, 0xAB, 0xCD], value);
        Assert.True(RelayWireCodec.TryReadDeclarationValue(value, out ushort version, out byte[] payload));
        Assert.Equal(0x1234, version);
        Assert.Equal([0xAB, 0xCD], payload);
        Assert.False(RelayWireCodec.TryReadDeclarationValue([0x12], out _, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => RelayWireCodec.EncodeDeclarationValue(0, new byte[254]));
        Assert.Equal(255, RelayWireCodec.EncodeDeclarationValue(0, new byte[253]).Length);
        byte[] wanted = RelayWireCodec.EncodeEveryMicroseconds(0x01020304);
        Assert.Equal([1, 2, 3, 4], wanted);
        Assert.True(RelayWireCodec.TryReadEveryMicroseconds([.. wanted, 9], out uint interval));
        Assert.Equal(0x01020304u, interval);
        Assert.False(RelayWireCodec.TryReadEveryMicroseconds([1, 2, 3], out _));
    }

    [Fact]
    public void MovedKeepaliveBodyIsSixBytesAndPaddedPlaintextStillNamesSession()
    {
        byte[] body = RelayWireCodec.EncodeMovedKeepaliveBody(0xA1B2C3D4);
        Assert.Equal([0x03, 0x01, 0xA1, 0xB2, 0xC3, 0xD4], body);
        Assert.True(RelayWireCodec.TryReadMovedKeepaliveBody(body, out uint newSession));
        Assert.Equal(0xA1B2C3D4u, newSession);
        Assert.True(RelayWireCodec.TryReadMovedKeepaliveBody([.. body, 0, 0, 0], out uint paddedSession));
        Assert.Equal(newSession, paddedSession);
        Assert.False(RelayWireCodec.TryReadMovedKeepaliveBody([0x02, 0x01, 0, 0, 0, 1], out _));
        Assert.False(RelayWireCodec.TryReadMovedKeepaliveBody(body[..5], out _));
        byte[] plaintext = RelayFrameFieldCodec.Join(body, [0x04, 0x00]);
        Assert.True(RelayWireCodec.TryReadMovedKeepalivePlaintext(plaintext, out uint fromFramed));
        Assert.Equal(newSession, fromFramed);
        Assert.True(RelayWireCodec.TryReadMovedKeepalivePlaintext([.. body, 0x55, 0xAA], out uint fromPadded));
        Assert.Equal(newSession, fromPadded);
        Assert.False(RelayWireCodec.TryReadMovedKeepalivePlaintext([0x03, 0x00, 0, 0, 0, 1], out _));
    }
}
