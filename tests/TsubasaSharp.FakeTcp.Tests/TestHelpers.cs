using System.Buffers.Binary;
using TsubasaSharp.FakeTcp;
using Xunit;

namespace TsubasaSharp.FakeTcp.Tests;

internal static class TestHelpers
{
    public static readonly Ipv4Address ClientIp = Ipv4Address.Parse("10.0.0.1");
    public static readonly Ipv4Address ServerIp = Ipv4Address.Parse("10.0.0.2");
    public static readonly Ipv6Address ClientIp6 = Ipv6Address.Parse("2001:db8::1");
    public static readonly Ipv6Address ServerIp6 = Ipv6Address.Parse("2001:db8::2");

    public static byte[] Hex(string text) => Convert.FromHexString(text);
    public static string ToHex(ReadOnlySpan<byte> bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
    public static string ToHex(byte[]? bytes) => bytes is null ? string.Empty : ToHex(bytes.AsSpan());

    public static byte[] BuildPacket(
        TcpFlags flags,
        uint seq,
        uint ack,
        ReadOnlySpan<byte> payload = default,
        ReadOnlySpan<byte> options = default,
        ushort window = 0,
        ushort id = 0,
        byte ttl = 64,
        ushort srcPort = 40000,
        ushort dstPort = 443,
        bool fromClient = true,
        Ipv4Address? source = null,
        Ipv4Address? destination = null)
    {
        Ipv4Address src = source ?? (fromClient ? ClientIp : ServerIp);
        Ipv4Address dst = destination ?? (fromClient ? ServerIp : ClientIp);
        TcpPacketSpec spec = new()
        {
            SourceAddress = src,
            DestinationAddress = dst,
            SourcePort = srcPort,
            DestinationPort = dstPort,
            SequenceNumber = seq,
            AcknowledgmentNumber = ack,
            Flags = flags,
            Window = window,
            Identification = id,
            TimeToLive = ttl,
            Options = options,
            Payload = payload,
        };
        return Ipv4Tcp.Build(spec);
    }


    public static byte[] BuildIpv6Packet(
        TcpFlags flags,
        uint seq,
        uint ack,
        ReadOnlySpan<byte> payload = default,
        ReadOnlySpan<byte> options = default,
        ushort window = 0,
        byte hopLimit = 64,
        ushort srcPort = 40000,
        ushort dstPort = 443,
        bool fromClient = true,
        Ipv6Address? source = null,
        Ipv6Address? destination = null,
        uint flowLabel = 0x12345,
        byte trafficClass = 0x2E)
    {
        Ipv6Address src = source ?? (fromClient ? ClientIp6 : ServerIp6);
        Ipv6Address dst = destination ?? (fromClient ? ServerIp6 : ClientIp6);
        Ipv6TcpPacketSpec spec = new()
        {
            SourceAddress = src,
            DestinationAddress = dst,
            SourcePort = srcPort,
            DestinationPort = dstPort,
            SequenceNumber = seq,
            AcknowledgmentNumber = ack,
            Flags = flags,
            Window = window,
            TrafficClass = trafficClass,
            FlowLabel = flowLabel,
            HopLimit = hopLimit,
            Options = options,
            Payload = payload,
        };
        return Ipv6Tcp.Build(spec);
    }

    public static byte[] WithIpv4Options(ReadOnlySpan<byte> original)
    {
        // Insert four NOPs at the end of the fixed header, then fix IHL, total length and IP checksum.
        int newLength = original.Length + 4;
        byte[] packet = new byte[newLength];
        original[..20].CopyTo(packet);
        packet[0] = 0x46;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)newLength);
        packet[20] = 1;
        packet[21] = 1;
        packet[22] = 1;
        packet[23] = 1;
        original[20..].CopyTo(packet.AsSpan(24));
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(10), 0);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(10), Ipv4Tcp.InternetChecksum(packet.AsSpan(0, 24)));
        return packet;
    }

    public static byte[] UdpDatagram(ushort srcPort, ushort dstPort, ReadOnlySpan<byte> payload)
    {
        byte[] datagram = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(0), srcPort);
        BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(2), dstPort);
        BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(4), (ushort)datagram.Length);
        payload.CopyTo(datagram.AsSpan(8));
        return datagram;
    }

    public static byte[] Pattern(int length, int seed = 0)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < length; i++)
            data[i] = unchecked((byte)(i * 37 + seed * 53 + 11));
        return data;
    }
}
