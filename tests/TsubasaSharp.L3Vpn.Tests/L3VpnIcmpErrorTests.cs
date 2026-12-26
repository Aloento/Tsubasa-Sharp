using System.Net;
using System.Net.Sockets;
using TsubasaSharp.L3Vpn;
using Xunit;

namespace TsubasaSharp.L3Vpn.Tests;

public sealed class L3VpnIcmpErrorTests
{
    [Theory]
    [InlineData(false, L3VpnIcmpErrorKind.DestinationUnreachable, 3, 0)]
    [InlineData(false, L3VpnIcmpErrorKind.TimeExceeded, 11, 0)]
    [InlineData(false, L3VpnIcmpErrorKind.ProtocolUnreachable, 3, 2)]
    [InlineData(false, L3VpnIcmpErrorKind.PortUnreachable, 3, 3)]
    [InlineData(false, L3VpnIcmpErrorKind.AdministrativelyProhibited, 3, 13)]
    [InlineData(true, L3VpnIcmpErrorKind.DestinationUnreachable, 1, 0)]
    [InlineData(true, L3VpnIcmpErrorKind.TimeExceeded, 3, 0)]
    [InlineData(true, L3VpnIcmpErrorKind.ProtocolUnreachable, 4, 1)]
    [InlineData(true, L3VpnIcmpErrorKind.PortUnreachable, 1, 4)]
    [InlineData(true, L3VpnIcmpErrorKind.AdministrativelyProhibited, 1, 1)]
    public void TryCreateIcmpError_QuotesOriginalAndUsesCorrectCodes(bool ipv6, L3VpnIcmpErrorKind kind, int type, int code)
    {
        IPAddress client = ipv6 ? L3VpnTestPackets.ClientV6 : L3VpnTestPackets.ClientV4;
        IPAddress server = ipv6 ? L3VpnTestPackets.ServerV6 : L3VpnTestPackets.ServerV4;
        byte[] original = L3VpnTestPackets.Udp(client, 40000, server, 5000, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });

        Assert.True(L3VpnPacketCodec.TryCreateIcmpError(original, kind, out byte[] reply));
        Assert.True(L3VpnPacketCodec.TryParse(reply, out L3VpnPacket parsed, out string? error), error);
        Assert.Equal(ipv6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork, parsed.AddressFamily);
        Assert.Equal(ipv6 ? (byte)58 : (byte)1, parsed.Protocol);
        Assert.Equal(server, parsed.Source);
        Assert.Equal(client, parsed.Destination);
        Assert.Equal(type, reply[parsed.TransportOffset]);
        Assert.Equal(code, reply[parsed.TransportOffset + 1]);
        int quoted = reply.Length - parsed.TransportOffset - 8;
        Assert.Equal(ipv6 ? original.Length : Math.Min(original.Length, 28), quoted);
        Assert.True(reply.AsSpan(parsed.TransportOffset + 8).SequenceEqual(original.AsSpan(0, quoted)));
        Assert.True(L3VpnPacketCodec.IsIcmpError(reply, parsed));
        // ICMP errors never generate another ICMP error.
        Assert.False(L3VpnPacketCodec.TryCreateIcmpError(reply, L3VpnIcmpErrorKind.TimeExceeded, out _));
    }

    [Fact]
    public void TryCreateIcmpError_Ipv6Quote_IsCappedAtMinimumMtu()
    {
        byte[] original = L3VpnTestPackets.Udp(L3VpnTestPackets.ClientV6, 40000, L3VpnTestPackets.ServerV6, 5000, new byte[2000]);
        Assert.True(L3VpnPacketCodec.TryCreateIcmpError(original, L3VpnIcmpErrorKind.TimeExceeded, out byte[] reply));
        Assert.Equal(1280, reply.Length);
        Assert.True(L3VpnPacketCodec.TryParse(reply, out L3VpnPacket parsed, out string? error), error);
        Assert.True(L3VpnPacketCodec.IsIcmpError(reply, parsed));
        Assert.Equal(1280 - 40 - 8, reply.Length - parsed.TransportOffset - 8);
        Assert.True(reply.AsSpan(parsed.TransportOffset + 8).SequenceEqual(original.AsSpan(0, 1280 - 40 - 8)));
    }

    [Fact]
    public void TryCreateIcmpError_RejectsFragmentsMalformedPacketsAndUnknownKinds()
    {
        byte[] fragment = L3VpnTestPackets.FragmentIpv4(L3VpnTestPackets.ClientV4, L3VpnTestPackets.ServerV4, 17, 0x4242, 0, true, new byte[16]);
        Assert.False(L3VpnPacketCodec.TryCreateIcmpError(fragment, L3VpnIcmpErrorKind.TimeExceeded, out _));
        Assert.False(L3VpnPacketCodec.TryCreateIcmpError(new byte[] { 0x45, 0, 0 }, L3VpnIcmpErrorKind.TimeExceeded, out _));
        byte[] udp = L3VpnTestPackets.Udp(L3VpnTestPackets.ClientV4, 1, L3VpnTestPackets.ServerV4, 2, new byte[4]);
        Assert.False(L3VpnPacketCodec.TryCreateIcmpError(udp, (L3VpnIcmpErrorKind)99, out _));
    }

    [Fact]
    public void EchoRequests_AreNotTreatedAsIcmpErrors_AndCanReceiveSynthesizedErrors()
    {
        byte[] echo = L3VpnTestPackets.IcmpEcho(L3VpnTestPackets.ClientV4, L3VpnTestPackets.ServerV4, 7, 1, new byte[] { 9, 8, 7 });
        Assert.True(L3VpnPacketCodec.TryParse(echo, out L3VpnPacket parsed, out string? error), error);
        Assert.True(parsed.IsIcmpEchoRequest);
        Assert.False(L3VpnPacketCodec.IsIcmpError(echo, parsed));
        Assert.True(L3VpnPacketCodec.TryCreateIcmpError(echo, L3VpnIcmpErrorKind.TimeExceeded, out byte[] reply));
        Assert.True(L3VpnPacketCodec.TryParse(reply, out L3VpnPacket replyParsed, out _));
        Assert.Equal((byte)11, reply[replyParsed.TransportOffset]);
        Assert.Equal(L3VpnTestPackets.ServerV4, replyParsed.Source);
        Assert.Equal(L3VpnTestPackets.ClientV4, replyParsed.Destination);
        Assert.True(L3VpnPacketCodec.IsIcmpError(reply, replyParsed));
    }
}
