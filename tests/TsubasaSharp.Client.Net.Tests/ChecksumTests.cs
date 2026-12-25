namespace TsubasaSharp.Client.Net.Tests;

public class ChecksumTests
{
    private static readonly byte[] DnsLikePayload = Convert.FromHexString("000101000001000000000000076578616d706c650000010001");

    [Fact]
    public void InternetChecksumRfc1071Vector()
    {
        byte[] data = Convert.FromHexString("0001f203f4f5f6f7");
        uint sum = InternetChecksum.Accumulate(0, data);
        Assert.Equal(0xddf2u, InternetChecksum.Fold(sum));
        Assert.Equal((ushort)0x220d, InternetChecksum.Finish(sum));
        Assert.Equal((ushort)0x220d, InternetChecksum.Compute(data));
        byte[] withChecksum = Convert.FromHexString("0001f203f4f5f6f7220d");
        Assert.Equal((ushort)0, InternetChecksum.Compute(withChecksum));
        Assert.True(InternetChecksum.Verify(withChecksum));
        Assert.False(InternetChecksum.Verify(data));
    }

    [Fact]
    public void InternetChecksumOddLengthAndEmpty()
    {
        Assert.Equal((ushort)0xFEFF, InternetChecksum.Compute(new byte[] { 0x01 }));
        Assert.Equal((ushort)0xFFFF, InternetChecksum.Compute(ReadOnlySpan<byte>.Empty));
        Assert.Equal((ushort)0xFEFD, InternetChecksum.Compute(new byte[] { 0x01, 0x02 }));
        Assert.True(InternetChecksum.Verify(new byte[] { 0x01, 0x02, 0xFE, 0xFD }));
        Assert.False(InternetChecksum.Verify(new byte[] { 0x01, 0x02, 0xFE, 0xFC }));
        Assert.Equal(1u, InternetChecksum.Fold(0x1FFFF));
        Assert.Equal(0xFFFFu, InternetChecksum.Fold(0x1FFFE));
    }

    [Fact]
    public void IPv4HeaderKnownVector()
    {
        // Published IPv4 header checksum example (192.168.0.1 -> 192.168.0.199, TTL 64, UDP, 95-byte payload).
        byte[] buffer = new byte[20];
        int written = IpPacketCodec.WriteIPv4Header(
            buffer,
            IpAddress.Parse("192.168.0.1"),
            IpAddress.Parse("192.168.0.199"),
            IpProtocol.Udp,
            payloadLength: 95,
            hopLimit: 64,
            identification: 0,
            dontFragment: true);
        Assert.Equal(20, written);
        Assert.Equal("45000073000040004011b861c0a80001c0a800c7", Convert.ToHexString(buffer).ToLowerInvariant());
        Assert.Equal((ushort)0, InternetChecksum.Compute(buffer));
        Assert.True(InternetChecksum.Verify(buffer));

        // Zeroing the checksum field and recomputing yields the same value.
        buffer[10] = 0;
        buffer[11] = 0;
        Assert.Equal((ushort)0xb861, InternetChecksum.Compute(buffer));
    }

    [Fact]
    public void UdpChecksumKnownVectorsIPv4AndIPv6()
    {
        byte[] v4 = IpPacketWriter.BuildUdp(IpVersion.IPv4, IpAddress.Parse("192.0.2.10"), 12345, IpAddress.Parse("198.51.100.53"), 53, DnsLikePayload);
        Assert.Equal(
            "450000350000400040114e45c000020ac6336435303900350021862c000101000001000000000000076578616d706c650000010001",
            Convert.ToHexString(v4).ToLowerInvariant());
        ParsedIpPacket ip4 = IpPacketCodec.Parse(v4);
        ParsedUdpDatagram udp4 = UdpCodec.Parse(v4, ip4);
        Assert.Equal((ushort)0x862c, udp4.Checksum);
        Assert.Equal((ushort)0x862c, UdpCodec.ComputeChecksum(AddressFamily.InterNetwork, ip4.Source, ip4.Destination, v4.AsSpan(ip4.PayloadOffset, ip4.PayloadLength)));
        Assert.True(UdpCodec.VerifyChecksum(AddressFamily.InterNetwork, ip4.Source, ip4.Destination, v4.AsSpan(ip4.PayloadOffset, ip4.PayloadLength)));

        byte[] v6 = IpPacketWriter.BuildUdp(IpVersion.IPv6, IpAddress.Parse("2001:db8::1"), 12345, IpAddress.Parse("2001:db8::53"), 53, DnsLikePayload);
        Assert.Equal(
            "600000000021114020010db800000000000000000000000120010db800000000000000000000005330390035002116da000101000001000000000000076578616d706c650000010001",
            Convert.ToHexString(v6).ToLowerInvariant());
        ParsedIpPacket ip6 = IpPacketCodec.Parse(v6);
        ParsedUdpDatagram udp6 = UdpCodec.Parse(v6, ip6);
        Assert.Equal((ushort)0x16da, udp6.Checksum);
        Assert.True(UdpCodec.VerifyChecksum(AddressFamily.InterNetworkV6, ip6.Source, ip6.Destination, v6.AsSpan(ip6.PayloadOffset, ip6.PayloadLength)));
    }

    [Fact]
    public void UdpChecksumOddLengthPayloadKnownVector()
    {
        byte[] packet = IpPacketWriter.BuildUdp(IpVersion.IPv4, IpAddress.Parse("192.0.2.10"), 12345, IpAddress.Parse("198.51.100.53"), 53, "hello"u8);
        Assert.Equal(
            "450000210000400040114e59c000020ac633643530390035000d9f2068656c6c6f",
            Convert.ToHexString(packet).ToLowerInvariant());
        ParsedIpPacket ip = IpPacketCodec.Parse(packet);
        ParsedUdpDatagram udp = UdpCodec.Parse(packet, ip);
        Assert.Equal((ushort)0x9f20, udp.Checksum);
        Assert.Equal(new byte[] { (byte)'h', (byte)'e', (byte)'l', (byte)'l', (byte)'o' }, packet.AsSpan(udp.PayloadOffset, udp.PayloadLength).ToArray());
    }

    [Fact]
    public void ComputedZeroUdpChecksumIsTransmittedAsAllOnes()
    {
        byte[] payload = { 0xE2, 0xF8 };
        byte[] packet = IpPacketWriter.BuildUdp(IpVersion.IPv4, IpAddress.Parse("192.0.2.10"), 12345, IpAddress.Parse("198.51.100.53"), 53, payload);
        ParsedIpPacket ip = IpPacketCodec.Parse(packet);
        ParsedUdpDatagram udp = UdpCodec.Parse(packet, ip); // must not be mistaken for "checksum not computed"
        Assert.Equal(ushort.MaxValue, udp.Checksum);
        Assert.Equal(0xFF, packet[ip.PayloadOffset + 6]);
        Assert.Equal(0xFF, packet[ip.PayloadOffset + 7]);
        Assert.Equal(ushort.MaxValue, UdpCodec.ComputeChecksum(AddressFamily.InterNetwork, ip.Source, ip.Destination, packet.AsSpan(ip.PayloadOffset, ip.PayloadLength)));
        Assert.True(UdpCodec.VerifyChecksum(AddressFamily.InterNetwork, ip.Source, ip.Destination, packet.AsSpan(ip.PayloadOffset, ip.PayloadLength)));
    }

    [Fact]
    public void TcpChecksumKnownVectorsIPv4()
    {
        byte[] syn = IpPacketWriter.BuildTcp(IpVersion.IPv4, IpAddress.Parse("192.0.2.10"), 40000, IpAddress.Parse("198.51.100.7"), 443,
            0x01020304, 0, TcpFlags.Syn, window: 64240);
        Assert.Equal(
            "450000280000400040064e8bc000020ac63364079c4001bb01020304000000005002faf026ab0000",
            Convert.ToHexString(syn).ToLowerInvariant());
        ParsedIpPacket ip = IpPacketCodec.Parse(syn);
        ParsedTcpSegment tcp = TcpCodec.Parse(syn, ip);
        Assert.Equal((ushort)0x26ab, tcp.Checksum);
        Assert.Equal(TcpFlags.Syn, tcp.Flags);
        Assert.Equal(0, tcp.PayloadLength);
        Assert.Equal(20, tcp.HeaderLength);
        Assert.Equal(64240, tcp.Window);

        byte[] data = IpPacketWriter.BuildTcp(IpVersion.IPv4, IpAddress.Parse("192.0.2.10"), 40000, IpAddress.Parse("198.51.100.7"), 443,
            100, 200, TcpFlags.Psh | TcpFlags.Ack, window: 502, "GET / HTTP/1.1\r\n"u8, Convert.FromHexString("0101080a0001020300000400"));
        Assert.Equal(
            "450000440000400040064e6fc000020ac63364079c4001bb00000064000000c8801801f611a800000101080a0001020300000400474554202f20485454502f312e310d0a",
            Convert.ToHexString(data).ToLowerInvariant());
        ip = IpPacketCodec.Parse(data);
        tcp = TcpCodec.Parse(data, ip);
        Assert.Equal((ushort)0x11a8, tcp.Checksum);
        Assert.Equal(32, tcp.HeaderLength);
        Assert.Equal(Convert.FromHexString("0101080a0001020300000400"), tcp.GetOptions(data).ToArray());
        Assert.Equal("GET / HTTP/1.1\r\n"u8.ToArray(), tcp.GetPayload(data).ToArray());
        Assert.Equal((uint)100, tcp.SequenceNumber);
        Assert.Equal((uint)200, tcp.AcknowledgmentNumber);
    }

    [Fact]
    public void TcpChecksumKnownVectorIPv6()
    {
        byte[] packet = IpPacketWriter.BuildTcp(IpVersion.IPv6, IpAddress.Parse("2001:db8::1"), 40000, IpAddress.Parse("2001:db8::2"), 443,
            0x11223344, 0x55667788, TcpFlags.Psh | TcpFlags.Ack, window: 65535, "abc"u8);
        Assert.Equal(
            "600000000017064020010db800000000000000000000000120010db80000000000000000000000029c4001bb11223344556677885018ffffe0a10000616263",
            Convert.ToHexString(packet).ToLowerInvariant());
        ParsedIpPacket ip = IpPacketCodec.Parse(packet);
        ParsedTcpSegment tcp = TcpCodec.Parse(packet, ip);
        Assert.Equal((ushort)0xe0a1, tcp.Checksum);
        Assert.Equal((uint)0x11223344, tcp.SequenceNumber);
        Assert.Equal((uint)0x55667788, tcp.AcknowledgmentNumber);
        Assert.Equal("abc"u8.ToArray(), tcp.GetPayload(packet).ToArray());
        Assert.True(TcpCodec.VerifyChecksum(AddressFamily.InterNetworkV6, ip.Source, ip.Destination, packet.AsSpan(ip.PayloadOffset, ip.PayloadLength)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(33)]
    public void UdpChecksumRoundtripsAcrossPayloadLengthsIPv4AndIPv6(int payloadLength)
    {
        byte[] payload = Packets.Bytes(payloadLength, payloadLength + 3);
        foreach (IpVersion version in new[] { IpVersion.IPv4, IpVersion.IPv6 })
        {
            IpAddress source = version == IpVersion.IPv4 ? IpAddress.Parse("192.0.2.10") : IpAddress.Parse("2001:db8::1");
            IpAddress destination = version == IpVersion.IPv4 ? IpAddress.Parse("198.51.100.53") : IpAddress.Parse("2001:db8::53");
            byte[] packet = IpPacketWriter.BuildUdp(version, source, 1000 + payloadLength, destination, 2000, payload);
            ParsedIpPacket ip = IpPacketCodec.Parse(packet);
            Assert.True(UdpCodec.TryParse(packet, ip, out ParsedUdpDatagram udp, out PacketError error));
            Assert.Equal(PacketError.None, error);
            Assert.Equal(payloadLength, udp.PayloadLength);
            Assert.Equal(payload, packet.AsSpan(udp.PayloadOffset, udp.PayloadLength).ToArray());
            Assert.True(UdpCodec.VerifyChecksum(ip.AddressFamily, ip.Source, ip.Destination, packet.AsSpan(ip.PayloadOffset, ip.PayloadLength)));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(8)]
    [InlineData(17)]
    public void TcpChecksumRoundtripsWithOptionsAndPayload(int payloadLength)
    {
        byte[] payload = Packets.Bytes(payloadLength, payloadLength + 11);
        byte[] options = payloadLength % 2 == 0 ? ReadOnlySpan<byte>.Empty.ToArray() : Convert.FromHexString("0101080a0000000100000002");
        foreach (IpVersion version in new[] { IpVersion.IPv4, IpVersion.IPv6 })
        {
            IpAddress source = version == IpVersion.IPv4 ? IpAddress.Parse("192.0.2.10") : IpAddress.Parse("2001:db8::1");
            IpAddress destination = version == IpVersion.IPv4 ? IpAddress.Parse("198.51.100.7") : IpAddress.Parse("2001:db8::2");
            byte[] packet = IpPacketWriter.BuildTcp(version, source, 40000 + payloadLength, destination, 443, 1000, 2000,
                TcpFlags.Ack | TcpFlags.Psh, 4096, payload, options);
            ParsedIpPacket ip = IpPacketCodec.Parse(packet);
            Assert.True(TcpCodec.TryParse(packet, ip, out ParsedTcpSegment tcp, out PacketError error));
            Assert.Equal(PacketError.None, error);
            Assert.Equal(payload, tcp.GetPayload(packet).ToArray());
            Assert.Equal(options, tcp.GetOptions(packet).ToArray());
            Assert.Equal(20 + options.Length, tcp.HeaderLength);
            Assert.True(TcpCodec.VerifyChecksum(ip.AddressFamily, ip.Source, ip.Destination, packet.AsSpan(ip.PayloadOffset, ip.PayloadLength)));
        }
    }
}
