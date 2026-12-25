using System.Buffers.Binary;
using System.Net.Sockets;

namespace TsubasaSharp.Client.Net;

/// <summary>Decoded UDP header with offsets into the enclosing IP packet.</summary>
public readonly struct ParsedUdpDatagram
{
    public int SourcePort { get; internal init; }
    public int DestinationPort { get; internal init; }
    /// <summary>UDP length field (header + payload); validated to equal the IP payload length.</summary>
    public int Length { get; internal init; }
    public ushort Checksum { get; internal init; }
    public int PayloadOffset { get; internal init; }
    public int PayloadLength { get; internal init; }

    public ReadOnlySpan<byte> GetPayload(ReadOnlySpan<byte> ipPacket) => ipPacket.Slice(PayloadOffset, PayloadLength);
}

/// <summary>UDP header parsing and pseudo-header checksums (IPv4 and IPv6).</summary>
public static class UdpCodec
{
    public const int HeaderLength = 8;
    public const int MaxPayloadIPv4 = ushort.MaxValue - IpPacketCodec.MinIPv4HeaderLength - HeaderLength;
    public const int MaxPayloadIPv6 = ushort.MaxValue - HeaderLength;

    public static bool TryParse(ReadOnlySpan<byte> packet, in ParsedIpPacket ip, out ParsedUdpDatagram udp, out PacketError error, bool verifyChecksum = true)
    {
        udp = default;
        error = PacketError.None;
        if (ip.IsFragmented) { error = PacketError.Fragmented; return false; }

        int start = ip.PayloadOffset;
        int length = ip.PayloadLength;
        if (start < 0 || length < 0 || start > packet.Length - length) { error = PacketError.TruncatedPacket; return false; }
        if (length < HeaderLength) { error = PacketError.TooShort; return false; }

        ReadOnlySpan<byte> span = packet.Slice(start, length);
        int sourcePort = BinaryPrimitives.ReadUInt16BigEndian(span);
        int destinationPort = BinaryPrimitives.ReadUInt16BigEndian(span[2..]);
        int datagramLength = BinaryPrimitives.ReadUInt16BigEndian(span[4..]);
        ushort checksum = BinaryPrimitives.ReadUInt16BigEndian(span[6..]);
        if (datagramLength < HeaderLength || datagramLength != length) { error = PacketError.InvalidUdpLength; return false; }

        if (verifyChecksum)
        {
            if (checksum == 0)
            {
                // A zero checksum means "not computed" only for IPv4 UDP. IPv6 requires one.
                if (ip.Version == IpVersion.IPv6) { error = PacketError.BadTransportChecksum; return false; }
            }
            else if (ComputeChecksum(ip.AddressFamily, ip.Source, ip.Destination, span) != checksum)
            {
                error = PacketError.BadTransportChecksum;
                return false;
            }
        }

        udp = new ParsedUdpDatagram
        {
            SourcePort = sourcePort,
            DestinationPort = destinationPort,
            Length = datagramLength,
            Checksum = checksum,
            PayloadOffset = start + HeaderLength,
            PayloadLength = length - HeaderLength,
        };
        return true;
    }

    public static ParsedUdpDatagram Parse(ReadOnlySpan<byte> packet, in ParsedIpPacket ip, bool verifyChecksum = true)
    {
        if (!TryParse(packet, ip, out var udp, out var error, verifyChecksum)) throw new PacketFormatException(error);
        return udp;
    }

    /// <summary>Computes the UDP checksum over the pseudo-header and <paramref name="udpDatagram"/> (checksum field ignored).</summary>
    public static ushort ComputeChecksum(AddressFamily family, IpAddress source, IpAddress destination, ReadOnlySpan<byte> udpDatagram)
    {
        if (udpDatagram.Length < HeaderLength) throw new ArgumentException("UDP datagram is shorter than its header.", nameof(udpDatagram));
        uint sum = TransportChecksum.AccumulatePseudoHeader(0, family, source, destination, IpProtocol.Udp, udpDatagram.Length);
        sum = TransportChecksum.AccumulateTransport(sum, udpDatagram, 6);
        ushort checksum = InternetChecksum.Finish(sum);
        // RFC 768 / RFC 8200: a computed zero is transmitted as all ones.
        return checksum == 0 ? ushort.MaxValue : checksum;
    }

    /// <summary>Verifies the checksum stored at offset 6 of <paramref name="udpDatagram"/>.</summary>
    public static bool VerifyChecksum(AddressFamily family, IpAddress source, IpAddress destination, ReadOnlySpan<byte> udpDatagram)
    {
        if (udpDatagram.Length < HeaderLength) throw new ArgumentException("UDP datagram is shorter than its header.", nameof(udpDatagram));
        ushort checksum = BinaryPrimitives.ReadUInt16BigEndian(udpDatagram[6..]);
        if (checksum == 0) return family == AddressFamily.InterNetwork;
        return ComputeChecksum(family, source, destination, udpDatagram) == checksum;
    }
}

[Flags]
public enum TcpFlags : byte
{
    None = 0x00,
    Fin = 0x01,
    Syn = 0x02,
    Rst = 0x04,
    Psh = 0x08,
    Ack = 0x10,
    Urg = 0x20,
    Ece = 0x40,
    Cwr = 0x80,
}

/// <summary>Decoded TCP header with offsets into the enclosing IP packet.</summary>
public readonly struct ParsedTcpSegment
{
    public int SourcePort { get; internal init; }
    public int DestinationPort { get; internal init; }
    public uint SequenceNumber { get; internal init; }
    public uint AcknowledgmentNumber { get; internal init; }
    /// <summary>TCP header length in bytes (20..60), derived from the data offset field.</summary>
    public int HeaderLength { get; internal init; }
    public TcpFlags Flags { get; internal init; }
    public ushort Window { get; internal init; }
    public ushort Checksum { get; internal init; }
    public ushort UrgentPointer { get; internal init; }
    public int OptionsOffset { get; internal init; }
    public int OptionsLength { get; internal init; }
    public int PayloadOffset { get; internal init; }
    public int PayloadLength { get; internal init; }

    public ReadOnlySpan<byte> GetOptions(ReadOnlySpan<byte> ipPacket) => ipPacket.Slice(OptionsOffset, OptionsLength);
    public ReadOnlySpan<byte> GetPayload(ReadOnlySpan<byte> ipPacket) => ipPacket.Slice(PayloadOffset, PayloadLength);
}

/// <summary>TCP header parsing and pseudo-header checksums (IPv4 and IPv6). No reassembly is done here.</summary>
public static class TcpCodec
{
    public const int MinHeaderLength = 20;
    public const int MaxHeaderLength = 60;

    public static bool TryParse(ReadOnlySpan<byte> packet, in ParsedIpPacket ip, out ParsedTcpSegment tcp, out PacketError error, bool verifyChecksum = true)
    {
        tcp = default;
        error = PacketError.None;
        if (ip.IsFragmented) { error = PacketError.Fragmented; return false; }

        int start = ip.PayloadOffset;
        int length = ip.PayloadLength;
        if (start < 0 || length < 0 || start > packet.Length - length) { error = PacketError.TruncatedPacket; return false; }
        if (length < MinHeaderLength) { error = PacketError.TooShort; return false; }

        ReadOnlySpan<byte> span = packet.Slice(start, length);
        int headerLength = (span[12] >> 4) * 4;
        if (headerLength < MinHeaderLength || headerLength > length) { error = PacketError.InvalidTcpHeaderLength; return false; }

        int sourcePort = BinaryPrimitives.ReadUInt16BigEndian(span);
        int destinationPort = BinaryPrimitives.ReadUInt16BigEndian(span[2..]);
        uint sequenceNumber = BinaryPrimitives.ReadUInt32BigEndian(span[4..]);
        uint acknowledgmentNumber = BinaryPrimitives.ReadUInt32BigEndian(span[8..]);
        TcpFlags flags = (TcpFlags)span[13];
        ushort window = BinaryPrimitives.ReadUInt16BigEndian(span[14..]);
        ushort checksum = BinaryPrimitives.ReadUInt16BigEndian(span[16..]);
        ushort urgentPointer = BinaryPrimitives.ReadUInt16BigEndian(span[18..]);

        if (verifyChecksum && ComputeChecksum(ip.AddressFamily, ip.Source, ip.Destination, span) != checksum)
        {
            error = PacketError.BadTransportChecksum;
            return false;
        }

        tcp = new ParsedTcpSegment
        {
            SourcePort = sourcePort,
            DestinationPort = destinationPort,
            SequenceNumber = sequenceNumber,
            AcknowledgmentNumber = acknowledgmentNumber,
            HeaderLength = headerLength,
            Flags = flags,
            Window = window,
            Checksum = checksum,
            UrgentPointer = urgentPointer,
            OptionsOffset = start + MinHeaderLength,
            OptionsLength = headerLength - MinHeaderLength,
            PayloadOffset = start + headerLength,
            PayloadLength = length - headerLength,
        };
        return true;
    }

    public static ParsedTcpSegment Parse(ReadOnlySpan<byte> packet, in ParsedIpPacket ip, bool verifyChecksum = true)
    {
        if (!TryParse(packet, ip, out var tcp, out var error, verifyChecksum)) throw new PacketFormatException(error);
        return tcp;
    }

    /// <summary>Computes the TCP checksum over the pseudo-header and <paramref name="tcpSegment"/> (checksum field ignored).</summary>
    public static ushort ComputeChecksum(AddressFamily family, IpAddress source, IpAddress destination, ReadOnlySpan<byte> tcpSegment)
    {
        if (tcpSegment.Length < MinHeaderLength) throw new ArgumentException("TCP segment is shorter than its header.", nameof(tcpSegment));
        uint sum = TransportChecksum.AccumulatePseudoHeader(0, family, source, destination, IpProtocol.Tcp, tcpSegment.Length);
        sum = TransportChecksum.AccumulateTransport(sum, tcpSegment, 16);
        return InternetChecksum.Finish(sum);
    }

    /// <summary>Verifies the checksum stored at offset 16 of <paramref name="tcpSegment"/>.</summary>
    public static bool VerifyChecksum(AddressFamily family, IpAddress source, IpAddress destination, ReadOnlySpan<byte> tcpSegment)
    {
        if (tcpSegment.Length < MinHeaderLength) throw new ArgumentException("TCP segment is shorter than its header.", nameof(tcpSegment));
        ushort checksum = BinaryPrimitives.ReadUInt16BigEndian(tcpSegment[16..]);
        return ComputeChecksum(family, source, destination, tcpSegment) == checksum;
    }
}
