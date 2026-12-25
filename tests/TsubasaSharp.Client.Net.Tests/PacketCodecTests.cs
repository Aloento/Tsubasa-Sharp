using System.Buffers.Binary;

namespace TsubasaSharp.Client.Net.Tests;

public class PacketCodecTests
{
    private static readonly IpAddress Src4 = IpAddress.Parse("192.0.2.10");
    private static readonly IpAddress Dst4 = IpAddress.Parse("198.51.100.7");
    private static readonly IpAddress Src6 = IpAddress.Parse("2001:db8::1");
    private static readonly IpAddress Dst6 = IpAddress.Parse("2001:db8::53");

    private static void AssertIpError(byte[] packet, PacketError expected)
    {
        Assert.False(IpPacketCodec.TryParse(packet, out _, out PacketError error));
        Assert.Equal(expected, error);
        PacketFormatException ex = Assert.Throws<PacketFormatException>(() => IpPacketCodec.Parse(packet));
        Assert.Equal(expected, ex.Error);
    }

    private static byte[] BuildUdpWithIPv4Options(byte[] payload, byte[] options, byte trafficClass = 0, byte hopLimit = 64)
    {
        byte[] udp = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt16BigEndian(udp, 1234);
        BinaryPrimitives.WriteUInt16BigEndian(udp.AsSpan(2), 5678);
        BinaryPrimitives.WriteUInt16BigEndian(udp.AsSpan(4), (ushort)udp.Length);
        payload.CopyTo(udp.AsSpan(8));
        BinaryPrimitives.WriteUInt16BigEndian(udp.AsSpan(6), UdpCodec.ComputeChecksum(AddressFamily.InterNetwork, Src4, Dst4, udp));
        byte[] packet = new byte[20 + options.Length + udp.Length];
        int headerLength = IpPacketCodec.WriteIPv4Header(packet, Src4, Dst4, IpProtocol.Udp, udp.Length, hopLimit, trafficClass: trafficClass, options: options);
        udp.CopyTo(packet.AsSpan(headerLength));
        return packet;
    }

    private static byte[] BuildIpv6WithExtensions(byte firstNextHeader, byte[] extensions, IpAddress source, IpAddress destination, int sourcePort, int destinationPort, byte[] payload)
    {
        byte[] udp = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt16BigEndian(udp, (ushort)sourcePort);
        BinaryPrimitives.WriteUInt16BigEndian(udp.AsSpan(2), (ushort)destinationPort);
        BinaryPrimitives.WriteUInt16BigEndian(udp.AsSpan(4), (ushort)udp.Length);
        payload.CopyTo(udp.AsSpan(8));
        BinaryPrimitives.WriteUInt16BigEndian(udp.AsSpan(6), UdpCodec.ComputeChecksum(AddressFamily.InterNetworkV6, source, destination, udp));
        byte[] packet = new byte[40 + extensions.Length + udp.Length];
        IpPacketCodec.WriteIPv6Header(packet, source, destination, firstNextHeader, extensions.Length + udp.Length, hopLimit: 63);
        extensions.CopyTo(packet.AsSpan(40));
        udp.CopyTo(packet.AsSpan(40 + extensions.Length));
        return packet;
    }

    [Fact]
    public void ParsesIpv4UdpPacket()
    {
        byte[] payload = Packets.Bytes(13, 7);
        byte[] packet = IpPacketWriter.BuildUdp(IpVersion.IPv4, Src4, 1234, Dst4, 4444, payload, hopLimit: 55, trafficClass: 0x2E);

        ParsedIpPacket ip = IpPacketCodec.Parse(packet);
        Assert.Equal(IpVersion.IPv4, ip.Version);
        Assert.Equal(AddressFamily.InterNetwork, ip.AddressFamily);
        Assert.Equal(20, ip.HeaderLength);
        Assert.Equal(20, ip.PayloadOffset);
        Assert.Equal(packet.Length, ip.TotalLength);
        Assert.Equal(packet.Length - 20, ip.PayloadLength);
        Assert.Equal(55, ip.HopLimit);
        Assert.Equal(IpProtocol.Udp, ip.Protocol);
        Assert.Equal(Src4, ip.Source);
        Assert.Equal(Dst4, ip.Destination);
        Assert.Equal((byte)0x2E, ip.TrafficClass);
        Assert.Equal((byte)0x0B, ip.Dscp);
        Assert.Equal((byte)0x02, ip.Ecn);
        Assert.Equal(0u, ip.FlowLabel);
        Assert.Equal(0u, ip.Identification);
        Assert.True(ip.DontFragment);
        Assert.False(ip.MoreFragments);
        Assert.Equal(0, ip.FragmentOffset);
        Assert.False(ip.IsFragmented);
        Assert.False(ip.HasIpv6ExtensionHeaders);

        ParsedUdpDatagram udp = UdpCodec.Parse(packet, ip);
        Assert.Equal(1234, udp.SourcePort);
        Assert.Equal(4444, udp.DestinationPort);
        Assert.Equal(8 + payload.Length, udp.Length);
        Assert.Equal(payload.Length, udp.PayloadLength);
        Assert.Equal(20 + 8, udp.PayloadOffset);
        Assert.Equal(payload, udp.GetPayload(packet).ToArray());
    }

    [Fact]
    public void ParsesIpv4OptionsAndTrafficClass()
    {
        byte[] payload = Packets.Bytes(16, 5);
        byte[] options = { 1, 1, 1, 0 };
        byte[] packet = BuildUdpWithIPv4Options(payload, options, trafficClass: 0x7B, hopLimit: 42);

        ParsedIpPacket ip = IpPacketCodec.Parse(packet);
        Assert.Equal(24, ip.HeaderLength);
        Assert.Equal(24, ip.PayloadOffset);
        Assert.Equal(42, ip.HopLimit);
        Assert.Equal((byte)0x7B, ip.TrafficClass);
        Assert.Equal((byte)0x1E, ip.Dscp);
        Assert.Equal((byte)0x03, ip.Ecn);
        Assert.Equal(packet.Length - 24, ip.PayloadLength);
        Assert.Equal(options, packet.AsSpan(20, 4).ToArray());
        ParsedUdpDatagram udp = UdpCodec.Parse(packet, ip);
        Assert.Equal(payload, udp.GetPayload(packet).ToArray());
        Assert.Equal(24 + 8, udp.PayloadOffset);
    }

    [Fact]
    public void ParsesIpv6UdpAndTrafficFields()
    {
        byte[] payload = Packets.Bytes(21, 9);
        byte[] packet = IpPacketWriter.BuildUdp(IpVersion.IPv6, Src6, 1234, Dst6, 53, payload, hopLimit: 55, trafficClass: 0xB8, flowLabel: 0xABCDE);

        ParsedIpPacket ip = IpPacketCodec.Parse(packet);
        Assert.Equal(IpVersion.IPv6, ip.Version);
        Assert.Equal(AddressFamily.InterNetworkV6, ip.AddressFamily);
        Assert.Equal(40, ip.HeaderLength);
        Assert.Equal(40, ip.PayloadOffset);
        Assert.Equal(packet.Length, ip.TotalLength);
        Assert.Equal(packet.Length - 40, ip.PayloadLength);
        Assert.Equal((byte)0xB8, ip.TrafficClass);
        Assert.Equal((byte)0x2E, ip.Dscp);
        Assert.Equal((byte)0x00, ip.Ecn);
        Assert.Equal(0xABCDEu, ip.FlowLabel);
        Assert.Equal(55, ip.HopLimit);
        Assert.Equal(IpProtocol.Udp, ip.Protocol);
        Assert.Equal(Src6, ip.Source);
        Assert.Equal(Dst6, ip.Destination);
        Assert.False(ip.IsFragmented);
        Assert.False(ip.HasIpv6ExtensionHeaders);
        Assert.False(ip.DontFragment);

        ParsedUdpDatagram udp = UdpCodec.Parse(packet, ip);
        Assert.Equal(1234, udp.SourcePort);
        Assert.Equal(53, udp.DestinationPort);
        Assert.Equal(payload, udp.GetPayload(packet).ToArray());
    }

    [Fact]
    public void ParsesIpv6HopByHopAndDestinationOptions()
    {
        byte[] extensions = new byte[16];
        extensions[0] = 60; // hop-by-hop -> destination options
        extensions[1] = 0;  // 8 bytes
        extensions[8] = IpProtocol.Udp;
        extensions[9] = 0;  // 8 bytes
        byte[] payload = Packets.Bytes(11, 3);
        byte[] packet = BuildIpv6WithExtensions(0, extensions, Src6, Dst6, 1111, 2222, payload);

        ParsedIpPacket ip = IpPacketCodec.Parse(packet);
        Assert.Equal(IpVersion.IPv6, ip.Version);
        Assert.Equal(40, ip.HeaderLength);
        Assert.Equal(56, ip.PayloadOffset);
        Assert.Equal(8 + payload.Length, ip.PayloadLength);
        Assert.Equal(packet.Length, ip.TotalLength);
        Assert.Equal(IpProtocol.Udp, ip.Protocol);
        Assert.True(ip.HasIpv6ExtensionHeaders);
        Assert.False(ip.IsFragmented);
        Assert.Equal((byte)63, ip.HopLimit);

        ParsedUdpDatagram udp = UdpCodec.Parse(packet, ip);
        Assert.Equal(1111, udp.SourcePort);
        Assert.Equal(2222, udp.DestinationPort);
        Assert.Equal(payload, udp.GetPayload(packet).ToArray());
    }

    [Fact]
    public void ParsesIpv6AtomicFragmentAndContinuesToUdp()
    {
        byte[] extension = new byte[8];
        extension[0] = IpProtocol.Udp;
        extension[1] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(extension.AsSpan(2), 0); // offset 0, M=0: atomic fragment
        BinaryPrimitives.WriteUInt32BigEndian(extension.AsSpan(4), 0x01020304);
        byte[] payload = Packets.Bytes(6, 2);
        byte[] packet = BuildIpv6WithExtensions(44, extension, Src6, Dst6, 1234, 4444, payload);

        ParsedIpPacket ip = IpPacketCodec.Parse(packet);
        Assert.True(ip.HasIpv6ExtensionHeaders);
        Assert.False(ip.IsFragmented);
        Assert.Equal(0, ip.FragmentOffset);
        Assert.False(ip.MoreFragments);
        Assert.Equal(0x01020304u, ip.Identification);
        Assert.Equal(IpProtocol.Udp, ip.Protocol);
        Assert.Equal(48, ip.PayloadOffset);
        ParsedUdpDatagram udp = UdpCodec.Parse(packet, ip);
        Assert.Equal(payload, udp.GetPayload(packet).ToArray());
    }

    [Fact]
    public void Ipv6NonFirstFragmentStopsWalkingAndIsRejectedByUdpCodec()
    {
        byte[] extension = new byte[8];
        extension[0] = IpProtocol.Udp;
        extension[1] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(extension.AsSpan(2), (ushort)(1 << 3)); // offset 8 bytes, M=0
        BinaryPrimitives.WriteUInt32BigEndian(extension.AsSpan(4), 0x0A0B0C0D);
        byte[] payload = Packets.Bytes(24, 4);
        byte[] packet = BuildIpv6WithExtensions(44, extension, Src6, Dst6, 1234, 4444, payload);

        ParsedIpPacket ip = IpPacketCodec.Parse(packet);
        Assert.True(ip.IsFragmented);
        Assert.Equal(8, ip.FragmentOffset);
        Assert.False(ip.MoreFragments);
        Assert.Equal(48, ip.PayloadOffset);
        Assert.Equal(0x0A0B0C0Du, ip.Identification);
        Assert.Equal(IpProtocol.Udp, ip.Protocol);
        Assert.False(UdpCodec.TryParse(packet, ip, out _, out PacketError error));
        Assert.Equal(PacketError.Fragmented, error);
        Assert.False(UdpCodec.TryParse(packet, ip, out _, out error, verifyChecksum: false));
        Assert.Equal(PacketError.Fragmented, error);
    }

    [Fact]
    public void Ipv6MoreFragmentsFlagIsFragmented()
    {
        byte[] extension = new byte[8];
        extension[0] = IpProtocol.Udp;
        BinaryPrimitives.WriteUInt16BigEndian(extension.AsSpan(2), 1); // M=1, offset 0
        byte[] packet = BuildIpv6WithExtensions(44, extension, Src6, Dst6, 1234, 4444, Packets.Bytes(8, 1));
        ParsedIpPacket ip = IpPacketCodec.Parse(packet);
        Assert.True(ip.IsFragmented);
        Assert.True(ip.MoreFragments);
        Assert.Equal(0, ip.FragmentOffset);
    }

    [Fact]
    public void Ipv6ExtensionChainTooLongIsRejected()
    {
        byte[] packet = new byte[40 + 9 * 8];
        IpPacketCodec.WriteIPv6Header(packet, Src6, Dst6, 0, 9 * 8);
        for (int i = 0; i < 9; i++) packet[40 + i * 8] = 0; // each hop-by-hop -> next hop-by-hop
        AssertIpError(packet, PacketError.ExtensionChainTooLong);
    }

    [Fact]
    public void Ipv6TruncatedExtensionHeaderIsRejected()
    {
        byte[] packet = new byte[42];
        IpPacketCodec.WriteIPv6Header(packet, Src6, Dst6, 0, 2);
        packet[40] = IpProtocol.Udp;
        packet[41] = 0; // declares an 8-byte extension but only 2 bytes exist
        AssertIpError(packet, PacketError.TruncatedHeader);

        byte[] fragment = new byte[44];
        IpPacketCodec.WriteIPv6Header(fragment, Src6, Dst6, 44, 4);
        fragment[40] = IpProtocol.Udp;
        AssertIpError(fragment, PacketError.TruncatedHeader);
    }

    [Fact]
    public void Ipv6EmptyPayloadAcceptedButTrailingBytesAreTreatedAsJumbogram()
    {
        byte[] packet = new byte[40];
        IpPacketCodec.WriteIPv6Header(packet, Src6, Dst6, IpProtocol.NoNextHeader, 0);
        Assert.True(IpPacketCodec.TryParse(packet, out ParsedIpPacket ip, out PacketError error));
        Assert.Equal(PacketError.None, error);
        Assert.Equal(40, ip.TotalLength);
        Assert.Equal(0, ip.PayloadLength);
        Assert.Equal(IpProtocol.NoNextHeader, ip.Protocol);

        byte[] withTrailing = new byte[41];
        packet.CopyTo(withTrailing, 0);
        AssertIpError(withTrailing, PacketError.JumboPayloadUnsupported);
    }

    [Fact]
    public void Ipv4MalformedHeadersReturnTypedErrors()
    {
        byte[] valid = Packets.Udp4(Src4, 1234, Dst4, 4444, Packets.Bytes(8, 1));

        AssertIpError(Array.Empty<byte>(), PacketError.TooShort);

        byte[] shortHeader = new byte[19];
        shortHeader[0] = 0x45;
        AssertIpError(shortHeader, PacketError.TooShort);

        byte[] wrongVersion = (byte[])valid.Clone();
        wrongVersion[0] = 0x55;
        AssertIpError(wrongVersion, PacketError.UnsupportedVersion);

        byte[] ihlTooSmall = (byte[])valid.Clone();
        ihlTooSmall[0] = 0x44;
        AssertIpError(ihlTooSmall, PacketError.InvalidHeaderLength);

        byte[] ihlBeyondBuffer = (byte[])valid.Clone();
        ihlBeyondBuffer[0] = 0x4F; // IHL 15 => 60 bytes, packet is much shorter
        AssertIpError(ihlBeyondBuffer, PacketError.TruncatedHeader);

        byte[] totalSmallerThanHeader = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt16BigEndian(totalSmallerThanHeader.AsSpan(2), 19);
        Packets.FixIPv4HeaderChecksum(totalSmallerThanHeader);
        AssertIpError(totalSmallerThanHeader, PacketError.InvalidTotalLength);

        byte[] totalLargerThanBuffer = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt16BigEndian(totalLargerThanBuffer.AsSpan(2), (ushort)(valid.Length + 1));
        Packets.FixIPv4HeaderChecksum(totalLargerThanBuffer);
        AssertIpError(totalLargerThanBuffer, PacketError.TruncatedPacket);

        byte[] badChecksum = (byte[])valid.Clone();
        badChecksum[10] ^= 0x01;
        AssertIpError(badChecksum, PacketError.BadHeaderChecksum);

        byte[] oversized = new byte[65536];
        oversized[0] = 0x45;
        AssertIpError(oversized, PacketError.PacketTooLarge);
    }

    [Fact]
    public void Ipv4HeaderChecksumVerificationCanBeDisabled()
    {
        byte[] packet = Packets.Udp4(Src4, 1234, Dst4, 4444, Packets.Bytes(4, 1));
        packet[8] = 5; // mutate TTL without fixing the header checksum
        Assert.False(IpPacketCodec.TryParse(packet, out _, out PacketError error));
        Assert.Equal(PacketError.BadHeaderChecksum, error);
        Assert.True(IpPacketCodec.TryParse(packet, out ParsedIpPacket ip, out error, verifyHeaderChecksum: false));
        Assert.Equal(PacketError.None, error);
        Assert.Equal((byte)5, ip.HopLimit);
    }

    [Fact]
    public void Ipv6MalformedHeadersReturnTypedErrors()
    {
        byte[] valid = Packets.Udp6(Src6, 1234, Dst6, 4444, Packets.Bytes(8, 1));

        byte[] shortHeader = new byte[39];
        shortHeader[0] = 0x60;
        AssertIpError(shortHeader, PacketError.TooShort);

        byte[] badVersion = (byte[])valid.Clone();
        badVersion[0] = 0x50;
        AssertIpError(badVersion, PacketError.UnsupportedVersion);

        byte[] truncated = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt16BigEndian(truncated.AsSpan(4), (ushort)(valid.Length - 40 + 1));
        AssertIpError(truncated, PacketError.TruncatedPacket);

        byte[] oversized = new byte[IpPacketCodec.MaxPacketLength + 1];
        oversized[0] = 0x60;
        AssertIpError(oversized, PacketError.PacketTooLarge);
    }

    [Fact]
    public void TrailingBufferBytesBeyondDeclaredLengthAreIgnored()
    {
        byte[] payload = Packets.Bytes(9, 6);
        byte[] original = Packets.Udp4(Src4, 1234, Dst4, 4444, payload);
        byte[] padded = new byte[original.Length + 10];
        original.CopyTo(padded, 0);
        padded.AsSpan(original.Length).Fill(0xEE);

        Assert.True(IpPacketCodec.TryParse(padded, out ParsedIpPacket ip, out PacketError error));
        Assert.Equal(PacketError.None, error);
        Assert.Equal(original.Length, ip.TotalLength);
        Assert.Equal(payload.Length + UdpCodec.HeaderLength, ip.PayloadLength);
        ParsedUdpDatagram udp = UdpCodec.Parse(padded, ip);
        Assert.Equal(payload, udp.GetPayload(padded).ToArray());
    }

    [Fact]
    public void Ipv4FragmentsAreFlaggedAndTransportParsersRejectThem()
    {
        byte[] valid = Packets.Udp4(Src4, 1234, Dst4, 4444, Packets.Bytes(24, 2));

        byte[] moreFragments = Packets.WithIPv4Fragment(valid, moreFragments: true, fragmentOffset: 0);
        ParsedIpPacket ip = IpPacketCodec.Parse(moreFragments);
        Assert.True(ip.IsFragmented);
        Assert.True(ip.MoreFragments);
        Assert.Equal(0, ip.FragmentOffset);
        Assert.False(ip.DontFragment);
        Assert.False(UdpCodec.TryParse(moreFragments, ip, out _, out PacketError error));
        Assert.Equal(PacketError.Fragmented, error);

        byte[] offsetOnly = Packets.WithIPv4Fragment(valid, moreFragments: false, fragmentOffset: 16);
        ip = IpPacketCodec.Parse(offsetOnly);
        Assert.True(ip.IsFragmented);
        Assert.False(ip.MoreFragments);
        Assert.Equal(16, ip.FragmentOffset);
        Assert.False(UdpCodec.TryParse(offsetOnly, ip, out _, out error, verifyChecksum: false));
        Assert.Equal(PacketError.Fragmented, error);

        byte[] unfragmented = Packets.WithIPv4Fragment(valid, moreFragments: false, fragmentOffset: 0);
        ip = IpPacketCodec.Parse(unfragmented);
        Assert.False(ip.IsFragmented);
        Assert.False(ip.DontFragment);
        Assert.True(UdpCodec.TryParse(unfragmented, ip, out _, out error));
        Assert.Equal(PacketError.None, error);
    }

    [Fact]
    public void UdpMalformedDatagramsReturnTypedErrors()
    {
        byte[] payload = Packets.Bytes(12, 3);
        byte[] valid = Packets.Udp4(Src4, 1234, Dst4, 4444, payload);
        ParsedIpPacket ip = IpPacketCodec.Parse(valid);
        ParsedUdpDatagram udp = UdpCodec.Parse(valid, ip);

        // Transport payload shorter than the UDP header.
        byte[] tiny = new byte[24];
        IpPacketCodec.WriteIPv4Header(tiny, Src4, Dst4, IpProtocol.Udp, 4);
        ParsedIpPacket tinyIp = IpPacketCodec.Parse(tiny);
        Assert.False(UdpCodec.TryParse(tiny, tinyIp, out _, out PacketError error));
        Assert.Equal(PacketError.TooShort, error);

        byte[] wrongLength = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt16BigEndian(wrongLength.AsSpan(ip.PayloadOffset + 4), (ushort)(udp.Length - 1));
        Assert.False(UdpCodec.TryParse(wrongLength, ip, out _, out error));
        Assert.Equal(PacketError.InvalidUdpLength, error);

        byte[] zeroLength = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt16BigEndian(zeroLength.AsSpan(ip.PayloadOffset + 4), 7);
        Assert.False(UdpCodec.TryParse(zeroLength, ip, out _, out error));
        Assert.Equal(PacketError.InvalidUdpLength, error);

        byte[] corrupted = Packets.CorruptUdpPayload(valid);
        Assert.False(UdpCodec.TryParse(corrupted, ip, out _, out error));
        Assert.Equal(PacketError.BadTransportChecksum, error);
        Assert.True(UdpCodec.TryParse(corrupted, ip, out ParsedUdpDatagram lenient, out error, verifyChecksum: false));
        Assert.Equal(PacketError.None, error);
        Assert.Equal(udp.PayloadLength, lenient.PayloadLength);
        Assert.False(UdpCodec.VerifyChecksum(AddressFamily.InterNetwork, ip.Source, ip.Destination, corrupted.AsSpan(ip.PayloadOffset, ip.PayloadLength)));

        // A parsed IP header used against a shorter buffer must be rejected, not read past the end.
        Assert.False(UdpCodec.TryParse(valid.AsSpan(0, ip.PayloadOffset + 4), ip, out _, out error));
        Assert.Equal(PacketError.TruncatedPacket, error);

        PacketFormatException ex = Assert.Throws<PacketFormatException>(() => UdpCodec.Parse(tiny, tinyIp));
        Assert.Equal(PacketError.TooShort, ex.Error);
    }

    [Fact]
    public void UdpChecksumZeroIsAcceptedForIPv4AndRejectedForIPv6()
    {
        byte[] v4 = Packets.Udp4(Src4, 1234, Dst4, 4444, Packets.Bytes(10, 8));
        ParsedIpPacket ip4 = IpPacketCodec.Parse(v4);
        v4.AsSpan(ip4.PayloadOffset + 6, 2).Clear();
        Assert.True(UdpCodec.TryParse(v4, ip4, out ParsedUdpDatagram udp4, out PacketError error));
        Assert.Equal(PacketError.None, error);
        Assert.Equal(0, udp4.Checksum);
        Assert.True(UdpCodec.VerifyChecksum(AddressFamily.InterNetwork, ip4.Source, ip4.Destination, v4.AsSpan(ip4.PayloadOffset, ip4.PayloadLength)));

        byte[] v6 = Packets.Udp6(Src6, 1234, Dst6, 4444, Packets.Bytes(10, 8));
        ParsedIpPacket ip6 = IpPacketCodec.Parse(v6);
        v6.AsSpan(ip6.PayloadOffset + 6, 2).Clear();
        Assert.False(UdpCodec.TryParse(v6, ip6, out _, out error));
        Assert.Equal(PacketError.BadTransportChecksum, error);
        Assert.False(UdpCodec.VerifyChecksum(AddressFamily.InterNetworkV6, ip6.Source, ip6.Destination, v6.AsSpan(ip6.PayloadOffset, ip6.PayloadLength)));
        Assert.True(UdpCodec.TryParse(v6, ip6, out _, out error, verifyChecksum: false));
        Assert.Equal(PacketError.None, error);
    }

    [Fact]
    public void ParsesTcpHeaderOptionsPayloadAndPacketInfo()
    {
        byte[] options = Convert.FromHexString("0101080a0001020300000400");
        byte[] packet = IpPacketWriter.BuildTcp(IpVersion.IPv4, Src4, 40000, Dst4, 443, 100, 200, TcpFlags.Psh | TcpFlags.Ack,
            window: 502, "GET / HTTP/1.1\r\n"u8, options, hopLimit: 57, trafficClass: 0x28);

        ParsedIpPacket ip = IpPacketCodec.Parse(packet);
        ParsedTcpSegment tcp = TcpCodec.Parse(packet, ip);
        Assert.Equal(40000, tcp.SourcePort);
        Assert.Equal(443, tcp.DestinationPort);
        Assert.Equal(100u, tcp.SequenceNumber);
        Assert.Equal(200u, tcp.AcknowledgmentNumber);
        Assert.Equal(TcpFlags.Psh | TcpFlags.Ack, tcp.Flags);
        Assert.Equal((ushort)502, tcp.Window);
        Assert.Equal((ushort)0, tcp.UrgentPointer);
        Assert.Equal(32, tcp.HeaderLength);
        Assert.Equal(options, tcp.GetOptions(packet).ToArray());
        Assert.Equal("GET / HTTP/1.1\r\n"u8.ToArray(), tcp.GetPayload(packet).ToArray());
        Assert.Equal(20 + 32, tcp.PayloadOffset);

        var info = new TcpPacketInfo(packet, ip, tcp);
        Assert.Equal(IpVersion.IPv4, info.Version);
        Assert.Equal(AddressFamily.InterNetwork, info.AddressFamily);
        Assert.Equal(Src4, info.SourceAddress);
        Assert.Equal(Dst4, info.DestinationAddress);
        Assert.Equal(40000, info.SourcePort);
        Assert.Equal(443, info.DestinationPort);
        Assert.Equal(new FlowKey(AddressFamily.InterNetwork, IpProtocol.Tcp, Src4, 40000, Dst4, 443), info.Flow);
        Assert.Equal(100u, info.SequenceNumber);
        Assert.Equal(200u, info.AcknowledgmentNumber);
        Assert.Equal(TcpFlags.Psh | TcpFlags.Ack, info.Flags);
        Assert.Equal((ushort)502, info.Window);
        Assert.Equal(32, info.HeaderLength);
        Assert.Equal((byte)57, info.HopLimit);
        Assert.Equal((byte)0x28, info.TrafficClass);
        Assert.Equal(options, info.Options.ToArray());
        Assert.Equal("GET / HTTP/1.1\r\n"u8.ToArray(), info.Payload.ToArray());
        Assert.Equal(packet.Length, info.RawPacket.Length);
    }

    [Fact]
    public void TcpMalformedSegmentsReturnTypedErrors()
    {
        byte[] valid = Packets.Tcp4(Src4, 40000, Dst4, 443, 100, 200, TcpFlags.Ack | TcpFlags.Psh, Packets.Bytes(9, 5));
        ParsedIpPacket ip = IpPacketCodec.Parse(valid);
        ParsedTcpSegment tcp = TcpCodec.Parse(valid, ip);

        byte[] smallOffset = (byte[])valid.Clone();
        smallOffset[ip.PayloadOffset + 12] = 0x40; // data offset 4 => 16 bytes
        Assert.False(TcpCodec.TryParse(smallOffset, ip, out _, out PacketError error));
        Assert.Equal(PacketError.InvalidTcpHeaderLength, error);

        byte[] hugeOffset = (byte[])valid.Clone();
        hugeOffset[ip.PayloadOffset + 12] = 0xF0; // 60 bytes, larger than the 29-byte TCP payload
        Assert.False(TcpCodec.TryParse(hugeOffset, ip, out _, out error));
        Assert.Equal(PacketError.InvalidTcpHeaderLength, error);

        byte[] truncatedHeader = new byte[20 + 19];
        IpPacketCodec.WriteIPv4Header(truncatedHeader, Src4, Dst4, IpProtocol.Tcp, 19);
        ParsedIpPacket truncatedIp = IpPacketCodec.Parse(truncatedHeader);
        Assert.False(TcpCodec.TryParse(truncatedHeader, truncatedIp, out _, out error));
        Assert.Equal(PacketError.TooShort, error);

        byte[] corrupted = (byte[])valid.Clone();
        corrupted[ip.PayloadOffset + tcp.HeaderLength] ^= 0x5A;
        Assert.False(TcpCodec.TryParse(corrupted, ip, out _, out error));
        Assert.Equal(PacketError.BadTransportChecksum, error);
        Assert.True(TcpCodec.TryParse(corrupted, ip, out ParsedTcpSegment lenient, out error, verifyChecksum: false));
        Assert.Equal(PacketError.None, error);
        Assert.Equal(tcp.PayloadLength, lenient.PayloadLength);
        Assert.False(TcpCodec.VerifyChecksum(AddressFamily.InterNetwork, ip.Source, ip.Destination, corrupted.AsSpan(ip.PayloadOffset, ip.PayloadLength)));

        Assert.False(TcpCodec.TryParse(valid.AsSpan(0, ip.PayloadOffset + 10), ip, out _, out error));
        Assert.Equal(PacketError.TruncatedPacket, error);

        PacketFormatException ex = Assert.Throws<PacketFormatException>(() => TcpCodec.Parse(truncatedHeader, truncatedIp));
        Assert.Equal(PacketError.TooShort, ex.Error);
    }

    [Fact]
    public void TcpZeroChecksumIsAlwaysRejected()
    {
        byte[] v4 = Packets.Tcp4(Src4, 40000, Dst4, 443, 1, 0, TcpFlags.Syn);
        ParsedIpPacket ip4 = IpPacketCodec.Parse(v4);
        v4.AsSpan(ip4.PayloadOffset + 16, 2).Clear();
        Assert.False(TcpCodec.TryParse(v4, ip4, out _, out PacketError error));
        Assert.Equal(PacketError.BadTransportChecksum, error);
        Assert.True(TcpCodec.TryParse(v4, ip4, out _, out error, verifyChecksum: false));

        byte[] v6 = Packets.Tcp6(Src6, 40000, Dst6, 443, 1, 0, TcpFlags.Syn);
        ParsedIpPacket ip6 = IpPacketCodec.Parse(v6);
        v6.AsSpan(ip6.PayloadOffset + 16, 2).Clear();
        Assert.False(TcpCodec.TryParse(v6, ip6, out _, out error));
        Assert.Equal(PacketError.BadTransportChecksum, error);
    }

    [Fact]
    public void Ipv4SuggestFragmentedTcpIsAlsoRejected()
    {
        byte[] tcp = Packets.Tcp4(Src4, 40000, Dst4, 443, 100, 200, TcpFlags.Ack, Packets.Bytes(8, 2));
        byte[] fragmented = Packets.WithIPv4Fragment(tcp, moreFragments: true, fragmentOffset: 0);
        ParsedIpPacket ip = IpPacketCodec.Parse(fragmented);
        Assert.False(TcpCodec.TryParse(fragmented, ip, out _, out PacketError error));
        Assert.Equal(PacketError.Fragmented, error);
    }

    [Fact]
    public void IPv4HeaderWriterValidatesArguments()
    {
        byte[] buffer = new byte[64];
        Assert.Throws<ArgumentException>(() => IpPacketCodec.WriteIPv4Header(buffer, Src6, Dst4, IpProtocol.Udp, 8));
        Assert.Throws<ArgumentException>(() => IpPacketCodec.WriteIPv4Header(buffer, Src4, Dst6, IpProtocol.Udp, 8));
        Assert.Throws<ArgumentException>(() => IpPacketCodec.WriteIPv4Header(buffer, Src4, Dst4, IpProtocol.Udp, 8, options: new byte[3]));
        Assert.Throws<ArgumentOutOfRangeException>(() => IpPacketCodec.WriteIPv4Header(buffer, Src4, Dst4, IpProtocol.Udp, 8, fragmentOffset: 7));
        Assert.Throws<ArgumentOutOfRangeException>(() => IpPacketCodec.WriteIPv4Header(buffer, Src4, Dst4, IpProtocol.Udp, 8, fragmentOffset: 0x10000));
        Assert.Throws<ArgumentOutOfRangeException>(() => IpPacketCodec.WriteIPv4Header(buffer, Src4, Dst4, IpProtocol.Udp, ushort.MaxValue - 19));
        Assert.Throws<ArgumentException>(() => IpPacketCodec.WriteIPv4Header(buffer.AsSpan(0, 19), Src4, Dst4, IpProtocol.Udp, 8));
    }

    [Fact]
    public void Ipv6HeaderWriterValidatesArguments()
    {
        byte[] buffer = new byte[64];
        Assert.Throws<ArgumentException>(() => IpPacketCodec.WriteIPv6Header(buffer, Src4, Dst6, IpProtocol.Udp, 8));
        Assert.Throws<ArgumentException>(() => IpPacketCodec.WriteIPv6Header(buffer, Src6, Dst4, IpProtocol.Udp, 8));
        Assert.Throws<ArgumentOutOfRangeException>(() => IpPacketCodec.WriteIPv6Header(buffer, Src6, Dst6, IpProtocol.Udp, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => IpPacketCodec.WriteIPv6Header(buffer, Src6, Dst6, IpProtocol.Udp, ushort.MaxValue + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => IpPacketCodec.WriteIPv6Header(buffer, Src6, Dst6, IpProtocol.Udp, 8, flowLabel: 0x100000));
        Assert.Throws<ArgumentException>(() => IpPacketCodec.WriteIPv6Header(buffer.AsSpan(0, 39), Src6, Dst6, IpProtocol.Udp, 8));
    }

    [Fact]
    public void UdpAndTcpWritersValidateArguments()
    {
        Assert.Throws<ArgumentException>(() => IpPacketWriter.BuildUdp(IpVersion.IPv4, Src6, 1, Dst4, 2, ReadOnlySpan<byte>.Empty));
        Assert.Throws<ArgumentException>(() => IpPacketWriter.BuildUdp(IpVersion.IPv6, Src6, 1, Dst4, 2, ReadOnlySpan<byte>.Empty));
        Assert.Throws<ArgumentOutOfRangeException>(() => IpPacketWriter.BuildUdp(IpVersion.IPv4, Src4, 65536, Dst4, 2, ReadOnlySpan<byte>.Empty));
        Assert.Throws<ArgumentOutOfRangeException>(() => IpPacketWriter.BuildUdp(IpVersion.IPv4, Src4, 1, Dst4, -1, ReadOnlySpan<byte>.Empty));
        Assert.Throws<ArgumentOutOfRangeException>(() => IpPacketWriter.BuildUdp(IpVersion.IPv4, Src4, 1, Dst4, 2, new byte[UdpCodec.MaxPayloadIPv4 + 1]));
        Assert.Throws<ArgumentException>(() => IpPacketWriter.BuildTcp(IpVersion.IPv4, Src4, 1, Dst4, 2, 0, 0, TcpFlags.Syn, options: new byte[3]));
        Assert.Throws<ArgumentException>(() => IpPacketWriter.BuildTcp(IpVersion.IPv4, Src4, 1, Dst4, 2, 0, 0, TcpFlags.Syn, options: new byte[44]));
        Assert.Throws<ArgumentException>(() => IpPacketWriter.BuildTcp(IpVersion.IPv4, Src6, 1, Dst4, 2, 0, 0, TcpFlags.Syn));
        Assert.Throws<ArgumentOutOfRangeException>(() => IpPacketWriter.BuildTcp(IpVersion.IPv4, Src4, 65536, Dst4, 2, 0, 0, TcpFlags.Syn));
    }
}
