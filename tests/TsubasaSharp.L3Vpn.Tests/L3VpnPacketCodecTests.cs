using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Xunit;

namespace TsubasaSharp.L3Vpn.Tests;

public sealed class L3VpnPacketCodecTests
{
    [Fact]
    public void TryParse_ReadsIpv4AndIpv6UdpHeaders()
    {
        byte[] v4 = L3VpnTestPackets.Udp(L3VpnTestPackets.ClientV4, 5000, L3VpnTestPackets.ServerV4, 5353, "abc"u8, hopLimit: 33);
        Assert.True(L3VpnPacketCodec.TryParse(v4, out L3VpnPacket p4, out string? error), error);
        Assert.Equal(AddressFamily.InterNetwork, p4.AddressFamily);
        Assert.Equal((byte)17, p4.Protocol);
        Assert.Equal(L3VpnTestPackets.ClientV4, p4.Source);
        Assert.Equal(L3VpnTestPackets.ServerV4, p4.Destination);
        Assert.Equal((byte)33, p4.HopLimit);
        Assert.Equal(v4.Length, p4.TotalLength);
        Assert.Equal(20, p4.HeaderLength);
        Assert.Equal(20, p4.TransportOffset);
        Assert.Equal(v4.Length - 20, p4.TransportLength);
        Assert.False(p4.IsFragmented);
        Assert.Equal(0, p4.FragmentOffset);
        Assert.False(p4.IsIcmpEchoRequest);

        byte[] v6 = L3VpnTestPackets.Udp(L3VpnTestPackets.ClientV6, 5001, L3VpnTestPackets.ServerV6, 53, "xyz"u8, hopLimit: 55);
        Assert.True(L3VpnPacketCodec.TryParse(v6, out L3VpnPacket p6, out error), error);
        Assert.Equal(AddressFamily.InterNetworkV6, p6.AddressFamily);
        Assert.Equal((byte)17, p6.Protocol);
        Assert.Equal(L3VpnTestPackets.ClientV6, p6.Source);
        Assert.Equal(L3VpnTestPackets.ServerV6, p6.Destination);
        Assert.Equal((byte)55, p6.HopLimit);
        Assert.Equal(40, p6.HeaderLength);
        Assert.Equal(v6.Length, p6.TotalLength);
        Assert.False(p6.IsFragmented);
    }

    [Fact]
    public void TryParse_WalksIpv6ExtensionHeadersBeforeUpperLayer()
    {
        byte[] udp = L3VpnTestPackets.Udp(L3VpnTestPackets.ClientV6, 5001, L3VpnTestPackets.ServerV6, 53, "ext"u8);
        byte[] upper = udp.AsSpan(40).ToArray();
        byte[] hopByHop = [60, 0, 0, 0, 0, 0, 0, 0];
        byte[] destination = [17, 0, 0, 0, 0, 0, 0, 0];
        byte[] extensionChain = [.. hopByHop, .. destination, .. upper];
        byte[] packet = L3VpnTestPackets.RawIpv6(L3VpnTestPackets.ClientV6, L3VpnTestPackets.ServerV6, 0, extensionChain);
        Assert.True(L3VpnPacketCodec.TryParse(packet, out L3VpnPacket parsed, out string? error), error);
        Assert.Equal((byte)17, parsed.Protocol);
        Assert.Equal(40 + 16, parsed.HeaderLength);
        Assert.Equal(packet.Length, parsed.TotalLength);
        Assert.Equal(udp.Length + 16, packet.Length);
        Assert.Equal(upper, packet.AsSpan(parsed.TransportOffset).ToArray());

        byte[] truncatedExtension = packet[..48];
        Assert.False(L3VpnPacketCodec.TryParse(truncatedExtension, out _, out _));
    }

    [Fact]
    public void TryParse_IdentifiesIpv4AndIpv6FragmentsWithByteOffsets()
    {
        byte[] first4 = L3VpnTestPackets.FragmentIpv4(L3VpnTestPackets.ClientV4, L3VpnTestPackets.ServerV4, 17, 77, 0, true, new byte[16]);
        Assert.True(L3VpnPacketCodec.TryParse(first4, out L3VpnPacket parsed4, out string? error), error);
        Assert.True(parsed4.IsFragmented);
        Assert.Equal(0, parsed4.FragmentOffset);
        Assert.Equal((byte)17, parsed4.Protocol);
        Assert.False(parsed4.IsIcmpEchoRequest);

        byte[] last4 = L3VpnTestPackets.FragmentIpv4(L3VpnTestPackets.ClientV4, L3VpnTestPackets.ServerV4, 17, 77, 16, false, new byte[8]);
        Assert.True(L3VpnPacketCodec.TryParse(last4, out L3VpnPacket parsedLast4, out error), error);
        Assert.True(parsedLast4.IsFragmented);
        Assert.Equal(16, parsedLast4.FragmentOffset);
        Assert.Equal(8, last4.Length - 20);

        byte[] first6 = L3VpnTestPackets.FragmentIpv6(L3VpnTestPackets.ClientV6, L3VpnTestPackets.ServerV6, 17, 88, 0, true, new byte[16]);
        Assert.True(L3VpnPacketCodec.TryParse(first6, out L3VpnPacket parsed6, out error), error);
        Assert.True(parsed6.IsFragmented);
        Assert.Equal(0, parsed6.FragmentOffset);
        Assert.Equal((byte)17, parsed6.Protocol);
        Assert.Equal(48, parsed6.HeaderLength);

        byte[] last6 = L3VpnTestPackets.FragmentIpv6(L3VpnTestPackets.ClientV6, L3VpnTestPackets.ServerV6, 17, 88, 16, false, new byte[8]);
        Assert.True(L3VpnPacketCodec.TryParse(last6, out L3VpnPacket parsedLast6, out error), error);
        Assert.True(parsedLast6.IsFragmented);
        Assert.Equal(16, parsedLast6.FragmentOffset);
        Assert.Equal((byte)17, parsedLast6.Protocol);

        byte[] nonFinalNotEight = L3VpnTestPackets.FragmentIpv4(L3VpnTestPackets.ClientV4, L3VpnTestPackets.ServerV4, 17, 77, 0, true, new byte[7]);
        Assert.False(L3VpnPacketCodec.TryParse(nonFinalNotEight, out _, out _));
        byte[] nonFinalNotEight6 = L3VpnTestPackets.FragmentIpv6(L3VpnTestPackets.ClientV6, L3VpnTestPackets.ServerV6, 17, 88, 0, true, new byte[7]);
        Assert.False(L3VpnPacketCodec.TryParse(nonFinalNotEight6, out _, out _));
    }

    [Theory]
    [InlineData("0.0.0.0", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.0.0.2", true)]
    [InlineData("::", false)]
    [InlineData("ff02::1", false)]
    [InlineData("::ffff:10.0.0.2", false)]
    [InlineData("::1", true)]
    [InlineData("fd00::2", true)]
    public void IsUnicast_RejectsMulticastUnspecifiedBroadcastAndMapped(string text, bool expected)
    {
        Assert.Equal(expected, L3VpnPacketCodec.IsUnicast(IPAddress.Parse(text)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TryCreateIcmpEchoReply_SwapsAddressesPreservesPayloadAndHasValidChecksum(bool ipv4)
    {
        IPAddress source = ipv4 ? L3VpnTestPackets.ClientV4 : L3VpnTestPackets.ClientV6;
        IPAddress gateway = ipv4 ? L3VpnTestPackets.GatewayV4 : L3VpnTestPackets.GatewayV6;
        byte[] request = L3VpnTestPackets.IcmpEcho(source, gateway, 0x1234, 7, "echo-payload"u8, hopLimit: 32);
        Assert.True(L3VpnPacketCodec.TryCreateIcmpEchoReply(request, out byte[] reply));
        Assert.True(L3VpnPacketCodec.TryParse(reply, out L3VpnPacket parsed, out string? error), error);
        Assert.Equal(gateway, parsed.Source);
        Assert.Equal(source, parsed.Destination);
        Assert.Equal(64, parsed.HopLimit);
        Assert.Equal(request.Length, reply.Length);
        int offset = parsed.TransportOffset;
        Assert.Equal(ipv4 ? (byte)0 : (byte)129, reply[offset]);
        Assert.Equal(0, reply[offset + 1]);
        Assert.Equal(0x1234, BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(offset + 4)));
        Assert.Equal(7, BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(offset + 6)));
        Assert.Equal("echo-payload"u8.ToArray(), reply.AsSpan(offset + 8).ToArray());
        ushort verify = ipv4
            ? L3VpnPacketCodec.ComputeChecksum(reply.AsSpan(offset))
            : L3VpnTestPackets.TransportChecksum(parsed.Source, parsed.Destination, 58, reply.AsSpan(offset));
        Assert.Equal(0, verify);
    }

    [Fact]
    public void TryCreateIcmpEchoReply_RejectsBadChecksumCodeFragmentsAndNonEcho()
    {
        byte[] request = L3VpnTestPackets.IcmpEcho(L3VpnTestPackets.ClientV4, L3VpnTestPackets.GatewayV4, 1, 2, "bad"u8);
        byte[] corrupt = request.ToArray();
        corrupt[^1] ^= 0x40;
        Assert.False(L3VpnPacketCodec.TryCreateIcmpEchoReply(corrupt, out _));
        byte[] badCode = request.ToArray();
        badCode[20 + 1] = 1;
        Assert.False(L3VpnPacketCodec.TryCreateIcmpEchoReply(badCode, out _));
        byte[] firstFragment = L3VpnTestPackets.FragmentIpv4(L3VpnTestPackets.ClientV4, L3VpnTestPackets.GatewayV4, 1, 5, 0, true, new byte[8]);
        Assert.False(L3VpnPacketCodec.TryCreateIcmpEchoReply(firstFragment, out _));
        byte[] udp = L3VpnTestPackets.Udp(L3VpnTestPackets.ClientV4, 1, L3VpnTestPackets.GatewayV4, 2, "x"u8);
        Assert.False(L3VpnPacketCodec.TryCreateIcmpEchoReply(udp, out _));
        byte[] v6Request = L3VpnTestPackets.IcmpEcho(L3VpnTestPackets.ClientV6, L3VpnTestPackets.GatewayV6, 1, 2, "bad"u8);
        byte[] v6Corrupt = v6Request.ToArray();
        v6Corrupt[^1] ^= 0x40;
        Assert.False(L3VpnPacketCodec.TryCreateIcmpEchoReply(v6Corrupt, out _));
    }

    [Fact]
    public void TryDecrementHopLimit_RewritesTtlAndChecksum_AndRefusesExhaustedHop()
    {
        byte[] v4 = L3VpnTestPackets.Udp(L3VpnTestPackets.ClientV4, 5000, L3VpnTestPackets.ServerV4, 53, "ttl"u8, hopLimit: 64);
        Assert.True(L3VpnPacketCodec.TryDecrementHopLimit(v4, out byte[] forwarded4));
        Assert.True(L3VpnPacketCodec.TryParse(forwarded4, out L3VpnPacket parsed4, out string? error), error);
        Assert.Equal(63, parsed4.HopLimit);
        Assert.Equal(63, forwarded4[8]);
        Assert.NotEqual(v4[10], forwarded4[10]);

        byte[] v6 = L3VpnTestPackets.Udp(L3VpnTestPackets.ClientV6, 5001, L3VpnTestPackets.ServerV6, 53, "ttl6"u8, hopLimit: 2);
        Assert.True(L3VpnPacketCodec.TryDecrementHopLimit(v6, out byte[] forwarded6));
        Assert.True(L3VpnPacketCodec.TryParse(forwarded6, out L3VpnPacket parsed6, out error), error);
        Assert.Equal(1, parsed6.HopLimit);

        byte[] hopOne = L3VpnTestPackets.Udp(L3VpnTestPackets.ClientV4, 5000, L3VpnTestPackets.ServerV4, 53, "ttl"u8, hopLimit: 1);
        Assert.False(L3VpnPacketCodec.TryDecrementHopLimit(hopOne, out _));
        Assert.False(L3VpnPacketCodec.TryDecrementHopLimit(new byte[10], out _));
    }

    [Fact]
    public void TryParse_RejectsTruncationLengthMismatchAndBadIpv4Checksum()
    {
        byte[] packet = L3VpnTestPackets.Udp(L3VpnTestPackets.ClientV4, 5000, L3VpnTestPackets.ServerV4, 53, "bad"u8);
        Assert.False(L3VpnPacketCodec.TryParse(packet[..^1], out _, out _));
        Assert.False(L3VpnPacketCodec.TryParse([.. packet, 0], out _, out _));
        byte[] badChecksum = packet.ToArray();
        badChecksum[10] ^= 0x01;
        Assert.False(L3VpnPacketCodec.TryParse(badChecksum, out _, out _));
        Assert.False(L3VpnPacketCodec.TryParse(new byte[20], out _, out _));
        byte[] v6 = L3VpnTestPackets.Udp(L3VpnTestPackets.ClientV6, 5001, L3VpnTestPackets.ServerV6, 53, "bad"u8);
        Assert.False(L3VpnPacketCodec.TryParse(v6[..^1], out _, out _));
        byte[] hugeV4Header = packet.ToArray();
        hugeV4Header[0] = 0x44;
        Assert.False(L3VpnPacketCodec.TryParse(hugeV4Header, out _, out _));
    }
}
