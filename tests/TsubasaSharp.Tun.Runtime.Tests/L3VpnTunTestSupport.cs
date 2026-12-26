using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using TsubasaSharp.L3Vpn;

namespace TsubasaSharp.Tun.Runtime.Tests;

internal static class L3VpnTunPackets
{
    public static readonly IPAddress ClientV4 = IPAddress.Parse("10.0.0.2");
    public static readonly IPAddress ClientV6 = IPAddress.Parse("fd00::2");
    public static readonly IPAddress GatewayV4 = IPAddress.Parse("10.0.0.254");
    public static readonly IPAddress GatewayV6 = IPAddress.Parse("fd00::254");

    public static IpAddress ToIp(IPAddress address) => IpAddress.Parse(address.ToString());

    public static byte[] IcmpEcho(IPAddress source, IPAddress destination, ushort identifier, ushort sequence, ReadOnlySpan<byte> payload, byte hopLimit = 64)
    {
        bool ipv4 = source.AddressFamily == AddressFamily.InterNetwork;
        if (destination.AddressFamily != source.AddressFamily) throw new ArgumentException("Address families must match.");
        var icmp = new byte[8 + payload.Length];
        icmp[0] = ipv4 ? (byte)8 : (byte)128;
        BinaryPrimitives.WriteUInt16BigEndian(icmp.AsSpan(4), identifier);
        BinaryPrimitives.WriteUInt16BigEndian(icmp.AsSpan(6), sequence);
        payload.CopyTo(icmp.AsSpan(8));
        ushort checksum = ipv4
            ? L3VpnPacketCodec.ComputeChecksum(icmp)
            : TransportChecksum(source, destination, 58, icmp);
        BinaryPrimitives.WriteUInt16BigEndian(icmp.AsSpan(2), checksum);
        return ipv4
            ? RawIpv4(source, destination, 1, icmp, ttl: hopLimit)
            : RawIpv6(source, destination, 58, icmp, hopLimit);
    }

    public static byte[] RawIpv4(IPAddress source, IPAddress destination, byte protocol, ReadOnlySpan<byte> payload, ushort identification = 1, byte ttl = 64, ushort fragmentField = 0)
    {
        if (source.AddressFamily != AddressFamily.InterNetwork || destination.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException("IPv4 addresses are required.");
        var packet = new byte[20 + payload.Length];
        packet[0] = 0x45;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), checked((ushort)packet.Length));
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4), identification);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(6), fragmentField);
        packet[8] = ttl;
        packet[9] = protocol;
        source.GetAddressBytes().CopyTo(packet, 12);
        destination.GetAddressBytes().CopyTo(packet, 16);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(10), L3VpnPacketCodec.ComputeChecksum(packet.AsSpan(0, 20)));
        payload.CopyTo(packet.AsSpan(20));
        return packet;
    }

    public static byte[] RawIpv6(IPAddress source, IPAddress destination, byte nextHeader, ReadOnlySpan<byte> payload, byte hopLimit = 64)
    {
        if (source.AddressFamily != AddressFamily.InterNetworkV6 || destination.AddressFamily != AddressFamily.InterNetworkV6)
            throw new ArgumentException("IPv6 addresses are required.");
        var packet = new byte[40 + payload.Length];
        packet[0] = 0x60;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4), checked((ushort)payload.Length));
        packet[6] = nextHeader;
        packet[7] = hopLimit;
        source.GetAddressBytes().CopyTo(packet, 8);
        destination.GetAddressBytes().CopyTo(packet, 24);
        payload.CopyTo(packet.AsSpan(40));
        return packet;
    }

    public static byte[] FragmentIpv4(IPAddress source, IPAddress destination, byte protocol, ushort identification, int fragmentOffsetBytes, bool moreFragments, ReadOnlySpan<byte> fragmentPayload, byte ttl = 64)
    {
        if (fragmentOffsetBytes < 0 || fragmentOffsetBytes % 8 != 0 || fragmentOffsetBytes / 8 > 0x1FFF)
            throw new ArgumentOutOfRangeException(nameof(fragmentOffsetBytes));
        ushort field = (ushort)((fragmentOffsetBytes / 8) | (moreFragments ? 0x2000 : 0));
        return RawIpv4(source, destination, protocol, fragmentPayload, identification, ttl, field);
    }

    public static byte[] FragmentIpv6(IPAddress source, IPAddress destination, byte nextHeader, uint identification, int fragmentOffsetBytes, bool moreFragments, ReadOnlySpan<byte> fragmentPayload, byte hopLimit = 64)
    {
        if (fragmentOffsetBytes < 0 || fragmentOffsetBytes % 8 != 0 || fragmentOffsetBytes / 8 > 0x1FFF)
            throw new ArgumentOutOfRangeException(nameof(fragmentOffsetBytes));
        var fragment = new byte[8 + fragmentPayload.Length];
        fragment[0] = nextHeader;
        ushort field = (ushort)((fragmentOffsetBytes & 0xFFF8) | (moreFragments ? 1 : 0));
        BinaryPrimitives.WriteUInt16BigEndian(fragment.AsSpan(2), field);
        BinaryPrimitives.WriteUInt32BigEndian(fragment.AsSpan(4), identification);
        fragmentPayload.CopyTo(fragment.AsSpan(8));
        return RawIpv6(source, destination, 44, fragment, hopLimit);
    }

    private static ushort TransportChecksum(IPAddress source, IPAddress destination, byte protocol, ReadOnlySpan<byte> payload)
    {
        var buffer = new byte[40 + payload.Length];
        source.GetAddressBytes().CopyTo(buffer, 0);
        destination.GetAddressBytes().CopyTo(buffer, 16);
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(32), checked((uint)payload.Length));
        buffer[39] = protocol;
        payload.CopyTo(buffer.AsSpan(40));
        return L3VpnPacketCodec.ComputeChecksum(buffer);
    }
}
