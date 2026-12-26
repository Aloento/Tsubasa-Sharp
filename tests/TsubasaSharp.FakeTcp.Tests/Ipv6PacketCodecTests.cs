using System.Buffers.Binary;
using TsubasaSharp.FakeTcp;
using Xunit;

namespace TsubasaSharp.FakeTcp.Tests;

public sealed class Ipv6PacketCodecTests
{
    private static readonly Ipv6Address Source = Ipv6Address.Parse("2001:db8::1");
    private static readonly Ipv6Address Destination = Ipv6Address.Parse("2001:db8:0:1::dead:beef");

    private const string PythonVector =
        "6ab12345002a064020010db800000000000000000000000120010db80000000100000000deadbeef" +
        "9c4001bb11223344556677888018faf0afbc00000101080a000000010000000268656c6c6f2069707636";

    private static Ipv6TcpPacketSpec VectorSpec() => new()
    {
        SourceAddress = Source,
        DestinationAddress = Destination,
        SourcePort = 40000,
        DestinationPort = 443,
        SequenceNumber = 0x11223344,
        AcknowledgmentNumber = 0x55667788,
        Flags = TcpFlags.Psh | TcpFlags.Ack,
        Window = 64240,
        TrafficClass = 0xAB,
        FlowLabel = 0x12345,
        HopLimit = 64,
        Options = new byte[] { 1, 1, 8, 10, 0, 0, 0, 1, 0, 0, 0, 2 },
        Payload = "hello ipv6"u8,
    };

    private static byte[] BuildVector() => Ipv6Tcp.Build(VectorSpec());

    [Fact]
    public void Build_MatchesIndependentPythonVector_AndRoundTrips()
    {
        byte[] packet = BuildVector();

        Assert.Equal(82, packet.Length);
        Assert.Equal(PythonVector, TestHelpers.ToHex(packet));
        Assert.Equal((ushort)0xAFBC, BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(56)));
        Assert.Equal(Source, Ipv6Address.FromBytes(packet.AsSpan(8, 16)));
        Assert.Equal(Destination, Ipv6Address.FromBytes(packet.AsSpan(24, 16)));

        Assert.True(Ipv6Tcp.TryParse(packet, out ParsedIpv6TcpPacket parsed, out FakeTcpParseError error), error.ToString());
        Assert.Equal(FakeTcpParseError.None, error);
        Assert.Equal(Source, parsed.SourceAddress);
        Assert.Equal(Destination, parsed.DestinationAddress);
        Assert.Equal((ushort)40000, parsed.SourcePort);
        Assert.Equal((ushort)443, parsed.DestinationPort);
        Assert.Equal(0x11223344u, parsed.SequenceNumber);
        Assert.Equal(0x55667788u, parsed.AcknowledgmentNumber);
        Assert.Equal(TcpFlags.Psh | TcpFlags.Ack, parsed.Flags);
        Assert.True(parsed.HasFlag(TcpFlags.Ack));
        Assert.False(parsed.HasFlag(TcpFlags.Syn));
        Assert.Equal((ushort)64240, parsed.Window);
        Assert.Equal((ushort)0xAFBC, parsed.Checksum);
        Assert.Equal((byte)0xAB, parsed.TrafficClass);
        Assert.Equal(0x12345u, parsed.FlowLabel);
        Assert.Equal((byte)64, parsed.HopLimit);
        Assert.Equal(40, parsed.IpHeaderLength);
        Assert.Equal(32, parsed.TcpHeaderLength);
        Assert.Equal(82, parsed.TotalLength);
        Assert.Equal(VectorSpec().Options.ToArray(), parsed.Options.ToArray());
        Assert.Equal("hello ipv6"u8.ToArray(), parsed.Payload.ToArray());
    }

    [Fact]
    public void TryParse_FollowsFamilyVersionAndLengthRules()
    {
        byte[] packet = BuildVector();

        Assert.False(Ipv6Tcp.TryParse(packet.AsSpan(0, 39), out _, out FakeTcpParseError tooShort));
        Assert.Equal(FakeTcpParseError.PacketTooShort, tooShort);

        byte[] wrongVersion = packet.ToArray();
        wrongVersion[0] = 0x4B;
        Assert.False(Ipv6Tcp.TryParse(wrongVersion, out _, out FakeTcpParseError notV6));
        Assert.Equal(FakeTcpParseError.NotIpv6, notV6);

        byte[] truncated = packet.AsSpan(0, packet.Length - 1).ToArray();
        Assert.False(Ipv6Tcp.TryParse(truncated, out _, out FakeTcpParseError truncatedError));
        Assert.Equal(FakeTcpParseError.InvalidIpv6PayloadLength, truncatedError);

        byte[] zeroPayloadLength = packet.ToArray();
        zeroPayloadLength[4] = 0;
        zeroPayloadLength[5] = 0;
        Assert.False(Ipv6Tcp.TryParse(zeroPayloadLength, out _, out FakeTcpParseError zeroError));
        Assert.Equal(FakeTcpParseError.InvalidIpv6PayloadLength, zeroError);

        byte[] shortPayloadLength = packet.ToArray();
        shortPayloadLength[5] = 19;
        Assert.False(Ipv6Tcp.TryParse(shortPayloadLength, out _, out FakeTcpParseError shortError));
        Assert.Equal(FakeTcpParseError.InvalidIpv6PayloadLength, shortError);

        byte[] tooLongPayloadLength = packet.ToArray();
        tooLongPayloadLength[5] = 63; // packet has 62 bytes after the IPv6 header
        Assert.False(Ipv6Tcp.TryParse(tooLongPayloadLength, out _, out FakeTcpParseError longError));
        Assert.Equal(FakeTcpParseError.InvalidIpv6PayloadLength, longError);
    }

    [Fact]
    public void TryParse_RejectsNonTcpAndExtensionHeaders()
    {
        byte[] packet = BuildVector();

        byte[] udp = packet.ToArray();
        udp[6] = 17;
        Assert.False(Ipv6Tcp.TryParse(udp, out _, out FakeTcpParseError udpError));
        Assert.Equal(FakeTcpParseError.NotTcp, udpError);

        byte[] none = packet.ToArray();
        none[6] = 59;
        Assert.False(Ipv6Tcp.TryParse(none, out _, out FakeTcpParseError noneError));
        Assert.Equal(FakeTcpParseError.NotTcp, noneError);

        foreach (byte nextHeader in new byte[] { 0, 43, 44, 50, 51, 60, 135, 139, 140 })
        {
            byte[] extension = packet.ToArray();
            extension[6] = nextHeader;
            Assert.False(Ipv6Tcp.TryParse(extension, out _, out FakeTcpParseError extensionError));
            Assert.Equal(FakeTcpParseError.UnsupportedIpv6ExtensionHeader, extensionError);
        }
    }

    [Fact]
    public void TryParse_RejectsChecksumDamageAndInvalidTcpHeaderLengths()
    {
        byte[] packet = BuildVector();

        byte[] damagedPayload = packet.ToArray();
        damagedPayload[^1] ^= 1;
        Assert.False(Ipv6Tcp.TryParse(damagedPayload, out _, out FakeTcpParseError payloadChecksum));
        Assert.Equal(FakeTcpParseError.BadTcpChecksum, payloadChecksum);

        byte[] damagedSource = packet.ToArray();
        damagedSource[8] ^= 0x01;
        Assert.False(Ipv6Tcp.TryParse(damagedSource, out _, out FakeTcpParseError sourceChecksum));
        Assert.Equal(FakeTcpParseError.BadTcpChecksum, sourceChecksum);

        byte[] damagedDestination = packet.ToArray();
        damagedDestination[39] ^= 0x01;
        Assert.False(Ipv6Tcp.TryParse(damagedDestination, out _, out FakeTcpParseError destinationChecksum));
        Assert.Equal(FakeTcpParseError.BadTcpChecksum, destinationChecksum);

        byte[] damagedChecksum = packet.ToArray();
        damagedChecksum[56] ^= 0x01;
        Assert.False(Ipv6Tcp.TryParse(damagedChecksum, out _, out FakeTcpParseError checksumError));
        Assert.Equal(FakeTcpParseError.BadTcpChecksum, checksumError);

        byte[] undersizedTcpHeader = packet.ToArray();
        undersizedTcpHeader[40 + 12] = 4 << 4;
        Assert.False(Ipv6Tcp.TryParse(undersizedTcpHeader, out _, out FakeTcpParseError headerSmall));
        Assert.Equal(FakeTcpParseError.InvalidTcpHeaderLength, headerSmall);

        byte[] oversizedTcpHeader = packet.ToArray();
        oversizedTcpHeader[40 + 12] = 15 << 4;
        Assert.False(Ipv6Tcp.TryParse(oversizedTcpHeader, out _, out FakeTcpParseError headerLarge));
        Assert.Equal(FakeTcpParseError.InvalidTcpHeaderLength, headerLarge);
    }

    [Fact]
    public void TryParse_IgnoresTrailingBytesAfterTheIpv6Payload()
    {
        byte[] packet = BuildVector();
        byte[] padded = new byte[packet.Length + 9];
        packet.CopyTo(padded, 0);
        padded[^1] = 0xAA;
        padded[^2] = 0x55;

        Assert.True(Ipv6Tcp.TryParse(padded, out ParsedIpv6TcpPacket parsed, out FakeTcpParseError error), error.ToString());
        Assert.Equal(packet.Length, parsed.TotalLength);
        Assert.Equal("hello ipv6"u8.ToArray(), parsed.Payload.ToArray());
        Assert.Equal(VectorSpec().Options.ToArray(), parsed.Options.ToArray());
    }

    [Fact]
    public void TryParse_DoesNotConfuseAddressFamilies()
    {
        byte[] v4 = TestHelpers.BuildPacket(TcpFlags.Ack, 1, 2, "v4"u8);
        Assert.False(Ipv6Tcp.TryParse(v4, out _, out FakeTcpParseError v4Error));
        Assert.Equal(FakeTcpParseError.NotIpv6, v4Error);

        byte[] v6 = BuildVector();
        Assert.False(Ipv4Tcp.TryParse(v6, out _, out FakeTcpParseError v6Error));
        Assert.Equal(FakeTcpParseError.NotIpv4, v6Error);
    }

    [Fact]
    public void Build_MasksFlowLabelAndWritesTrafficClassInTheRightBits()
    {
        Ipv6TcpPacketSpec spec = VectorSpec();
        spec.FlowLabel = 0xFFF12345;
        byte[] packet = Ipv6Tcp.Build(spec);

        Assert.Equal(0x6AB12345u, BinaryPrimitives.ReadUInt32BigEndian(packet));
        Assert.True(Ipv6Tcp.TryParse(packet, out ParsedIpv6TcpPacket parsed, out FakeTcpParseError error), error.ToString());
        Assert.Equal(0x12345u, parsed.FlowLabel);
        Assert.Equal((byte)0xAB, parsed.TrafficClass);
        Assert.Equal((byte)64, packet[7]);
        Assert.Equal((byte)6, packet[6]);
        Assert.Equal((ushort)(packet.Length - 40), BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(4)));
    }

    [Fact]
    public void Build_SupportsEmptyPayloadsAndRawTcpOptions()
    {
        Ipv6TcpPacketSpec spec = new()
        {
            SourceAddress = Source,
            DestinationAddress = Destination,
            SourcePort = 443,
            DestinationPort = 40000,
            SequenceNumber = 7,
            AcknowledgmentNumber = 9,
            Flags = TcpFlags.Ack | TcpFlags.Syn,
            Window = 64240,
            TrafficClass = 0xFF,
            FlowLabel = 0xFFFFF,
            HopLimit = 255,
            Options = new byte[] { 2, 4, 5, 180 },
            Payload = ReadOnlySpan<byte>.Empty,
        };
        byte[] packet = Ipv6Tcp.Build(spec);

        Assert.Equal(64, packet.Length);
        Assert.Equal(24, (packet[40 + 12] >> 4) * 4);
        Assert.True(Ipv6Tcp.TryParse(packet, out ParsedIpv6TcpPacket parsed, out FakeTcpParseError error), error.ToString());
        Assert.Equal(0, parsed.Payload.Length);
        Assert.Equal(new byte[] { 2, 4, 5, 180 }, parsed.Options.ToArray());
        Assert.Equal((byte)255, parsed.TrafficClass);
        Assert.Equal(0xFFFFFu, parsed.FlowLabel);
        Assert.Equal((byte)255, parsed.HopLimit);
        Assert.Equal(64, parsed.TotalLength);
    }

    [Fact]
    public void Build_AcceptsMaximumPayloadAndRejectsOversizedOrUnalignedPackets()
    {
        Assert.Equal(65475, Ipv6Tcp.MaxPayload);
        Assert.Equal(60, Ipv6Tcp.HeaderOverhead);

        byte[] payload = new byte[Ipv6Tcp.MaxPayload];
        for (int i = 0; i < payload.Length; i += 997)
            payload[i] = (byte)(i + 1);
        Ipv6TcpPacketSpec spec = new()
        {
            SourceAddress = Source,
            DestinationAddress = Destination,
            SourcePort = 1234,
            DestinationPort = 443,
            Flags = TcpFlags.Psh | TcpFlags.Ack,
            HopLimit = 64,
            Payload = payload,
        };
        byte[] max = Ipv6Tcp.Build(spec);
        Assert.Equal(65535, max.Length);
        Assert.Equal((ushort)65495, BinaryPrimitives.ReadUInt16BigEndian(max.AsSpan(4)));
        Assert.True(Ipv6Tcp.TryParse(max, out ParsedIpv6TcpPacket parsed, out FakeTcpParseError parseError), parseError.ToString());
        Assert.Equal(payload, parsed.Payload.ToArray());

        Ipv6TcpPacketSpec tooLarge = spec;
        tooLarge.Payload = new byte[Ipv6Tcp.MaxPayload + 1];
        byte[] destination = new byte[70000];
        Assert.False(Ipv6Tcp.TryBuild(tooLarge, destination, out _, out FakeTcpBuildError tooLargeError));
        Assert.Equal(FakeTcpBuildError.PacketTooLarge, tooLargeError);
        Assert.Throws<ArgumentException>(() => BuildOversized());

        Ipv6TcpPacketSpec unaligned = spec;
        unaligned.Payload = ReadOnlySpan<byte>.Empty;
        unaligned.Options = new byte[] { 1, 2, 3 };
        Assert.False(Ipv6Tcp.TryBuild(unaligned, destination, out _, out FakeTcpBuildError alignmentError));
        Assert.Equal(FakeTcpBuildError.OptionsLengthNotAligned, alignmentError);
        Assert.Throws<ArgumentException>(() => BuildUnaligned());

        Ipv6TcpPacketSpec small = spec;
        small.Payload = "hi"u8;
        byte[] packet = Ipv6Tcp.Build(small);
        byte[] tooSmall = new byte[packet.Length - 1];
        Assert.False(Ipv6Tcp.TryBuild(small, tooSmall, out _, out FakeTcpBuildError sizeError));
        Assert.Equal(FakeTcpBuildError.DestinationTooSmall, sizeError);

        byte[] exact = new byte[packet.Length];
        Assert.True(Ipv6Tcp.TryBuild(small, exact, out int written, out FakeTcpBuildError exactError));
        Assert.Equal(FakeTcpBuildError.None, exactError);
        Assert.Equal(packet.Length, written);
        Assert.Equal(packet, exact);
    }

    [Fact]
    public void Checksum_MatchesIndependentOddLengthVectorAndPseudoHeaderRules()
    {
        Assert.Equal((ushort)0xFFFF, Ipv6Tcp.InternetChecksum(ReadOnlySpan<byte>.Empty));
        Assert.Equal((ushort)0x220D, Ipv6Tcp.InternetChecksum(new byte[] { 0x00, 0x01, 0xF2, 0x03, 0xF4, 0xF5, 0xF6, 0xF7 }));
        Assert.Equal((ushort)64509, Ipv6Tcp.InternetChecksum(new byte[] { 0x01, 0x02, 0x03 }));
        Assert.Equal((ushort)64509, Ipv6Tcp.InternetChecksum(new byte[] { 0x01, 0x02, 0x03, 0x00 }));

        byte[] packet = BuildVector();
        ReadOnlySpan<byte> tcp = packet.AsSpan(40);
        byte[] tcpWithZeroChecksum = tcp.ToArray();
        BinaryPrimitives.WriteUInt16BigEndian(tcpWithZeroChecksum.AsSpan(16), 0);
        Assert.Equal((ushort)0xAFBC, Ipv6Tcp.TcpChecksum(Source, Destination, tcpWithZeroChecksum));
        Assert.Equal((ushort)0, Ipv6Tcp.TcpChecksum(Source, Destination, tcp));
        Assert.True(Ipv6Tcp.VerifyTcpChecksum(Source, Destination, tcp));
        Assert.False(Ipv6Tcp.VerifyTcpChecksum(Source, Ipv6Address.Parse("2001:db8::2"), tcp));
        Assert.False(Ipv6Tcp.VerifyTcpChecksum(Ipv6Address.Parse("2001:db8::2"), Destination, tcp));
        Assert.False(Ipv6Tcp.VerifyTcpChecksum(Source, Destination, tcp[..19]));
        Assert.Throws<ArgumentOutOfRangeException>(() => Ipv6Tcp.TcpChecksum(Source, Destination, new byte[ushort.MaxValue + 1]));

        // Same TCP bytes, different IPv6 address: the 128-bit pseudo-header participates.
        byte[] otherSource = BuildVector();
        otherSource[8] ^= 0x80;
        Assert.NotEqual(Ipv6Tcp.TcpChecksum(Source, Destination, tcp), Ipv6Tcp.TcpChecksum(Ipv6Address.Parse("2001:db8::81"), Destination, tcp));
    }

    [Fact]
    public void Checksums_MatchBytewiseReferenceAcrossLengths()
    {
        var rng = new Random(1729);
        for (int length = 0; length <= 260; length++)
        {
            byte[] data = new byte[length];
            rng.NextBytes(data);
            Assert.Equal(ReferenceChecksum(data), Ipv6Tcp.InternetChecksum(data));
            byte[] padded = length == 0 ? new byte[2] : new byte[length + (length & 1) + 2];
            data.CopyTo(padded, 0);
            BinaryPrimitives.WriteUInt16BigEndian(padded.AsSpan((length + 1) & ~1), Ipv6Tcp.InternetChecksum(data));
            Assert.Equal((ushort)0, Ipv6Tcp.InternetChecksum(padded));
        }
    }

    private static void BuildOversized()
    {
        Ipv6TcpPacketSpec spec = new();
        spec.Payload = new byte[Ipv6Tcp.MaxPayload + 1];
        Ipv6Tcp.Build(spec);
    }

    private static void BuildUnaligned()
    {
        Ipv6TcpPacketSpec spec = new();
        spec.Options = new byte[] { 1, 2, 3 };
        Ipv6Tcp.Build(spec);
    }

    private static ushort ReferenceChecksum(ReadOnlySpan<byte> data)
    {
        uint sum = 0;
        int i = 0;
        for (; i + 1 < data.Length; i += 2)
            sum += (uint)((data[i] << 8) | data[i + 1]);
        if (i < data.Length)
            sum += (uint)(data[i] << 8);
        while ((sum >> 16) != 0)
            sum = (sum & 0xFFFF) + (sum >> 16);
        return (ushort)~sum;
    }
}
