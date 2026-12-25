using System.Buffers.Binary;
using System.Net.Sockets;

namespace TsubasaSharp.Client.Net;

/// <summary>
/// Builds complete IPv4/IPv6 UDP, TCP and ICMP-unreachable packets with valid checksums.
/// Intended for tests, DNS/NAT reply construction and adapters that synthesize packets.
/// </summary>
public static class IpPacketWriter
{
    private static void ValidateAddresses(IpVersion version, IpAddress source, IpAddress destination)
    {
        if (version == IpVersion.IPv4)
        {
            if (!source.IsIPv4 || !destination.IsIPv4) throw new ArgumentException("IPv4 packets require IPv4 addresses.");
        }
        else if (version == IpVersion.IPv6)
        {
            if (!source.IsIPv6 || !destination.IsIPv6) throw new ArgumentException("IPv6 packets require IPv6 addresses.");
        }
        else
        {
            throw new ArgumentOutOfRangeException(nameof(version));
        }
    }

    private static void ValidatePort(int port, string parameterName)
    {
        if ((uint)port > ushort.MaxValue) throw new ArgumentOutOfRangeException(parameterName, "Port must be in 0..65535.");
    }

    private static int HeaderLength(IpVersion version) => version == IpVersion.IPv4 ? IpPacketCodec.MinIPv4HeaderLength : IpPacketCodec.MinIPv6HeaderLength;

    public static byte[] BuildUdp(
        IpVersion version,
        IpAddress source,
        int sourcePort,
        IpAddress destination,
        int destinationPort,
        ReadOnlySpan<byte> payload,
        byte hopLimit = 64,
        byte trafficClass = 0,
        uint flowLabel = 0)
    {
        ValidateAddresses(version, source, destination);
        ValidatePort(sourcePort, nameof(sourcePort));
        ValidatePort(destinationPort, nameof(destinationPort));
        int maxPayload = version == IpVersion.IPv4 ? UdpCodec.MaxPayloadIPv4 : UdpCodec.MaxPayloadIPv6;
        if (payload.Length > maxPayload) throw new ArgumentOutOfRangeException(nameof(payload), "UDP payload exceeds the IP maximum.");

        var packet = new byte[HeaderLength(version) + UdpCodec.HeaderLength + payload.Length];
        int written = WriteUdp(packet, version, source, sourcePort, destination, destinationPort, payload, hopLimit, trafficClass, flowLabel);
        return written == packet.Length ? packet : packet[..written];
    }

    /// <summary>Writes a complete UDP packet and returns its length.</summary>
    public static int WriteUdp(
        Span<byte> destination,
        IpVersion version,
        IpAddress source,
        int sourcePort,
        IpAddress destinationAddress,
        int destinationPort,
        ReadOnlySpan<byte> payload,
        byte hopLimit = 64,
        byte trafficClass = 0,
        uint flowLabel = 0)
    {
        ValidateAddresses(version, source, destinationAddress);
        ValidatePort(sourcePort, nameof(sourcePort));
        ValidatePort(destinationPort, nameof(destinationPort));
        int ipHeaderLength = HeaderLength(version);
        int udpLength = UdpCodec.HeaderLength + payload.Length;
        int totalLength = ipHeaderLength + udpLength;
        if (udpLength > ushort.MaxValue || (version == IpVersion.IPv4 && totalLength > ushort.MaxValue))
            throw new ArgumentOutOfRangeException(nameof(payload), "UDP datagram exceeds the IP maximum.");
        if (destination.Length < totalLength) throw new ArgumentException("Destination is too short for the packet.", nameof(destination));

        if (version == IpVersion.IPv4)
            IpPacketCodec.WriteIPv4Header(destination, source, destinationAddress, IpProtocol.Udp, udpLength, hopLimit, trafficClass: trafficClass);
        else
            IpPacketCodec.WriteIPv6Header(destination, source, destinationAddress, IpProtocol.Udp, udpLength, hopLimit, trafficClass, flowLabel);

        Span<byte> udp = destination.Slice(ipHeaderLength, udpLength);
        BinaryPrimitives.WriteUInt16BigEndian(udp, (ushort)sourcePort);
        BinaryPrimitives.WriteUInt16BigEndian(udp[2..], (ushort)destinationPort);
        BinaryPrimitives.WriteUInt16BigEndian(udp[4..], (ushort)udpLength);
        udp[6] = 0;
        udp[7] = 0;
        payload.CopyTo(udp[UdpCodec.HeaderLength..]);
        ushort checksum = UdpCodec.ComputeChecksum(source.Family, source, destinationAddress, udp);
        BinaryPrimitives.WriteUInt16BigEndian(udp[6..], checksum);
        return totalLength;
    }

    public static byte[] BuildTcp(
        IpVersion version,
        IpAddress source,
        int sourcePort,
        IpAddress destination,
        int destinationPort,
        uint sequenceNumber,
        uint acknowledgmentNumber,
        TcpFlags flags,
        ushort window = ushort.MaxValue,
        ReadOnlySpan<byte> payload = default,
        ReadOnlySpan<byte> options = default,
        byte hopLimit = 64,
        byte trafficClass = 0,
        uint flowLabel = 0,
        ushort urgentPointer = 0)
    {
        ValidateAddresses(version, source, destination);
        ValidatePort(sourcePort, nameof(sourcePort));
        ValidatePort(destinationPort, nameof(destinationPort));
        if (options.Length > IpPacketCodec.MaxIPv4HeaderLength - TcpCodec.MinHeaderLength || (options.Length & 3) != 0)
            throw new ArgumentException("TCP options must be 0..40 bytes and a multiple of 4.", nameof(options));
        int headerLength = TcpCodec.MinHeaderLength + options.Length;
        int tcpLength = headerLength + payload.Length;
        int totalLength = HeaderLength(version) + tcpLength;
        if (tcpLength > ushort.MaxValue || (version == IpVersion.IPv4 && totalLength > ushort.MaxValue))
            throw new ArgumentOutOfRangeException(nameof(payload), "TCP segment exceeds the IP maximum.");

        var packet = new byte[totalLength];
        int written = WriteTcp(packet, version, source, sourcePort, destination, destinationPort, sequenceNumber, acknowledgmentNumber, flags,
            window, payload, options, hopLimit, trafficClass, flowLabel, urgentPointer);
        return written == packet.Length ? packet : packet[..written];
    }

    /// <summary>Writes a complete TCP packet and returns its length.</summary>
    public static int WriteTcp(
        Span<byte> destination,
        IpVersion version,
        IpAddress source,
        int sourcePort,
        IpAddress destinationAddress,
        int destinationPort,
        uint sequenceNumber,
        uint acknowledgmentNumber,
        TcpFlags flags,
        ushort window = ushort.MaxValue,
        ReadOnlySpan<byte> payload = default,
        ReadOnlySpan<byte> options = default,
        byte hopLimit = 64,
        byte trafficClass = 0,
        uint flowLabel = 0,
        ushort urgentPointer = 0)
    {
        ValidateAddresses(version, source, destinationAddress);
        ValidatePort(sourcePort, nameof(sourcePort));
        ValidatePort(destinationPort, nameof(destinationPort));
        if (options.Length > 40 || (options.Length & 3) != 0) throw new ArgumentException("TCP options must be 0..40 bytes and a multiple of 4.", nameof(options));
        int ipHeaderLength = HeaderLength(version);
        int tcpHeaderLength = TcpCodec.MinHeaderLength + options.Length;
        int tcpLength = tcpHeaderLength + payload.Length;
        int totalLength = ipHeaderLength + tcpLength;
        if (tcpLength > ushort.MaxValue || (version == IpVersion.IPv4 && totalLength > ushort.MaxValue))
            throw new ArgumentOutOfRangeException(nameof(payload), "TCP segment exceeds the IP maximum.");
        if (destination.Length < totalLength) throw new ArgumentException("Destination is too short for the packet.", nameof(destination));

        if (version == IpVersion.IPv4)
            IpPacketCodec.WriteIPv4Header(destination, source, destinationAddress, IpProtocol.Tcp, tcpLength, hopLimit, trafficClass: trafficClass);
        else
            IpPacketCodec.WriteIPv6Header(destination, source, destinationAddress, IpProtocol.Tcp, tcpLength, hopLimit, trafficClass, flowLabel);

        Span<byte> tcp = destination.Slice(ipHeaderLength, tcpLength);
        BinaryPrimitives.WriteUInt16BigEndian(tcp, (ushort)sourcePort);
        BinaryPrimitives.WriteUInt16BigEndian(tcp[2..], (ushort)destinationPort);
        BinaryPrimitives.WriteUInt32BigEndian(tcp[4..], sequenceNumber);
        BinaryPrimitives.WriteUInt32BigEndian(tcp[8..], acknowledgmentNumber);
        tcp[12] = (byte)(tcpHeaderLength >> 2 << 4);
        tcp[13] = (byte)flags;
        BinaryPrimitives.WriteUInt16BigEndian(tcp[14..], window);
        tcp[16] = 0;
        tcp[17] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(tcp[18..], urgentPointer);
        if (!options.IsEmpty) options.CopyTo(tcp[TcpCodec.MinHeaderLength..]);
        if (!payload.IsEmpty) payload.CopyTo(tcp[tcpHeaderLength..]);
        ushort checksum = TcpCodec.ComputeChecksum(source.Family, source, destinationAddress, tcp);
        BinaryPrimitives.WriteUInt16BigEndian(tcp[16..], checksum);
        return totalLength;
    }

    /// <summary>
    /// Builds an ICMPv4 Destination Unreachable / Port Unreachable (type 3, code 3) or the ICMPv6
    /// equivalent (type 1, code 4) addressing <paramref name="destination"/>, quoting the invoking
    /// packet header plus its first 8 payload bytes as required by RFC 792 / RFC 4443.
    /// </summary>
    public static byte[] BuildIcmpUnreachable(IpVersion version, IpAddress source, IpAddress destination, ReadOnlySpan<byte> invokingPacket, byte hopLimit = 64)
    {
        ValidateAddresses(version, source, destination);
        if (version == IpVersion.IPv4)
        {
            if (invokingPacket.Length < IpPacketCodec.MinIPv4HeaderLength || (invokingPacket[0] >> 4) != 4)
                throw new ArgumentException("Invoking packet must start with a complete IPv4 header.", nameof(invokingPacket));
            int invokingHeaderLength = (invokingPacket[0] & 0x0F) * 4;
            if (invokingHeaderLength < IpPacketCodec.MinIPv4HeaderLength || invokingHeaderLength > invokingPacket.Length)
                throw new ArgumentException("Invoking IPv4 header length is invalid.", nameof(invokingPacket));
            int quoteLength = Math.Min(invokingPacket.Length, invokingHeaderLength + 8);
            int icmpLength = 8 + quoteLength;
            var packet = new byte[IpPacketCodec.MinIPv4HeaderLength + icmpLength];
            IpPacketCodec.WriteIPv4Header(packet, source, destination, IpProtocol.Icmp, icmpLength, hopLimit);
            Span<byte> icmp = packet.AsSpan(IpPacketCodec.MinIPv4HeaderLength, icmpLength);
            icmp[0] = 3;
            icmp[1] = 3;
            icmp[2] = 0;
            icmp[3] = 0;
            icmp[4] = 0; icmp[5] = 0; icmp[6] = 0; icmp[7] = 0;
            invokingPacket[..quoteLength].CopyTo(icmp[8..]);
            BinaryPrimitives.WriteUInt16BigEndian(icmp[2..], InternetChecksum.Compute(icmp));
            return packet;
        }
        else if (version == IpVersion.IPv6)
        {
            if (invokingPacket.Length < IpPacketCodec.MinIPv6HeaderLength || (invokingPacket[0] >> 4) != 6)
                throw new ArgumentException("Invoking packet must start with a complete IPv6 header.", nameof(invokingPacket));
            int quoteLength = Math.Min(invokingPacket.Length, IpPacketCodec.MinIPv6HeaderLength + 8);
            int icmpLength = 8 + quoteLength;
            var packet = new byte[IpPacketCodec.MinIPv6HeaderLength + icmpLength];
            IpPacketCodec.WriteIPv6Header(packet, source, destination, IpProtocol.IcmpV6, icmpLength, hopLimit);
            Span<byte> icmp = packet.AsSpan(IpPacketCodec.MinIPv6HeaderLength, icmpLength);
            icmp[0] = 1;
            icmp[1] = 4;
            icmp[2] = 0;
            icmp[3] = 0;
            icmp[4] = 0; icmp[5] = 0; icmp[6] = 0; icmp[7] = 0;
            invokingPacket[..quoteLength].CopyTo(icmp[8..]);
            uint sum = TransportChecksum.AccumulatePseudoHeader(0, AddressFamily.InterNetworkV6, source, destination, IpProtocol.IcmpV6, icmpLength);
            sum = TransportChecksum.AccumulateTransport(sum, icmp, 2);
            BinaryPrimitives.WriteUInt16BigEndian(icmp[2..], InternetChecksum.Finish(sum));
            return packet;
        }

        throw new ArgumentOutOfRangeException(nameof(version));
    }
}
