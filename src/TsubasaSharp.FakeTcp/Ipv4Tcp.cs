using System.Buffers.Binary;

namespace TsubasaSharp.FakeTcp;

/// <summary>
/// Portable IPv4 + TCP wire codec: RFC 1071 one's-complement checksums and an
/// IPv4/TCP packet builder/parser with strict length and checksum validation.
/// </summary>
public static class Ipv4Tcp
{
    public const int Ipv4HeaderLength = 20;
    public const int TcpHeaderLength = 20;
    public const int HeaderOverhead = Ipv4HeaderLength + TcpHeaderLength;
    public const int MaxPayload = ushort.MaxValue - HeaderOverhead;

    private const byte ProtocolTcp = 6;
    private const byte ProtocolUdp = 17;

    /// <summary>One's-complement Internet checksum (RFC 1071) over a byte span; an odd trailing byte is padded on the right with zero.</summary>
    public static ushort InternetChecksum(ReadOnlySpan<byte> data)
    {
        ulong sum = SumWords(data, 0);
        return Fold(sum);
    }

    /// <summary>TCP checksum over the IPv4 pseudo-header and a TCP header (+ options + payload) segment.</summary>
    public static ushort TcpChecksum(Ipv4Address source, Ipv4Address destination, ReadOnlySpan<byte> tcpSegment)
    {
        if (tcpSegment.Length > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(tcpSegment), "a TCP segment cannot exceed 65535 bytes");
        ulong sum = PseudoHeaderSum(source, destination, ProtocolTcp, tcpSegment.Length) + SumWords(tcpSegment, 0);
        return Fold(sum);
    }

    /// <summary>True when the TCP checksum field in the segment validates over the pseudo-header.</summary>
    public static bool VerifyTcpChecksum(Ipv4Address source, Ipv4Address destination, ReadOnlySpan<byte> tcpSegment) =>
        tcpSegment.Length >= TcpHeaderLength && TcpChecksum(source, destination, tcpSegment) == 0;

    /// <summary>
    /// UDP checksum (IPv4 pseudo-header + the datagram as given, normally with its checksum field zero).
    /// A computed value of zero is transmitted as 0xFFFF, as RFC 768 requires.
    /// </summary>
    public static ushort UdpChecksum(Ipv4Address source, Ipv4Address destination, ReadOnlySpan<byte> udpDatagram)
    {
        if (udpDatagram.Length < 8 || udpDatagram.Length > ushort.MaxValue - Ipv4HeaderLength)
            throw new ArgumentOutOfRangeException(nameof(udpDatagram), "a UDP datagram must be between 8 and 65515 bytes in IPv4");
        ulong sum = PseudoHeaderSum(source, destination, ProtocolUdp, udpDatagram.Length) + SumWords(udpDatagram, 0);
        ushort value = Fold(sum);
        return value == 0 ? (ushort)0xFFFF : value;
    }

    /// <summary>
    /// Validates an IPv4 UDP checksum field: zero means "not supplied" and is accepted;
    /// otherwise the one's-complement sum including the field must be zero.
    /// </summary>
    public static bool VerifyUdpChecksum(Ipv4Address source, Ipv4Address destination, ReadOnlySpan<byte> udpDatagram)
    {
        if (udpDatagram.Length < 8 || udpDatagram.Length > ushort.MaxValue - Ipv4HeaderLength)
            throw new ArgumentOutOfRangeException(nameof(udpDatagram), "a UDP datagram must be between 8 and 65515 bytes in IPv4");
        if (BinaryPrimitives.ReadUInt16BigEndian(udpDatagram[6..]) == 0)
            return true;
        ulong sum = PseudoHeaderSum(source, destination, ProtocolUdp, udpDatagram.Length) + SumWords(udpDatagram, 0);
        return Fold(sum) == 0;
    }

    /// <summary>Builds a complete IPv4/TCP packet with both checksums set; throws on an invalid specification.</summary>
    public static byte[] Build(TcpPacketSpec spec)
    {
        int total = GetTotalLength(spec);
        byte[] packet = new byte[total];
        if (!TryBuild(spec, packet, out int written, out FakeTcpBuildError error))
            throw new ArgumentException($"invalid IPv4/TCP packet specification ({error})", nameof(spec));
        if (written != total)
            throw new InvalidOperationException("packet builder wrote an unexpected length");
        return packet;
    }

    /// <summary>Builds a complete IPv4/TCP packet into destination.</summary>
    public static bool TryBuild(TcpPacketSpec spec, Span<byte> destination, out int written, out FakeTcpBuildError error)
    {
        written = 0;
        int optionLength = spec.Options.Length;
        int payloadLength = spec.Payload.Length;
        if ((optionLength & 3) != 0)
        {
            error = FakeTcpBuildError.OptionsLengthNotAligned;
            return false;
        }
        int tcpLength = TcpHeaderLength + optionLength + payloadLength;
        long totalLong = (long)Ipv4HeaderLength + tcpLength;
        if (totalLong > ushort.MaxValue)
        {
            error = FakeTcpBuildError.PacketTooLarge;
            return false;
        }
        int total = (int)totalLong;
        if (destination.Length < total)
        {
            error = FakeTcpBuildError.DestinationTooSmall;
            return false;
        }

        Span<byte> packet = destination[..total];
        packet.Clear();

        // IPv4 header.
        packet[0] = 0x45; // version 4, IHL 5
        BinaryPrimitives.WriteUInt16BigEndian(packet[2..], (ushort)total);
        BinaryPrimitives.WriteUInt16BigEndian(packet[4..], spec.Identification);
        packet[6] = 0x40; // don't fragment
        packet[8] = spec.TimeToLive;
        packet[9] = ProtocolTcp;
        spec.SourceAddress.WriteTo(packet[12..]);
        spec.DestinationAddress.WriteTo(packet[16..]);
        BinaryPrimitives.WriteUInt16BigEndian(packet[10..], InternetChecksum(packet[..Ipv4HeaderLength]));

        // TCP header.
        Span<byte> tcp = packet[Ipv4HeaderLength..];
        BinaryPrimitives.WriteUInt16BigEndian(tcp[0..], spec.SourcePort);
        BinaryPrimitives.WriteUInt16BigEndian(tcp[2..], spec.DestinationPort);
        BinaryPrimitives.WriteUInt32BigEndian(tcp[4..], spec.SequenceNumber);
        BinaryPrimitives.WriteUInt32BigEndian(tcp[8..], spec.AcknowledgmentNumber);
        tcp[12] = (byte)(((TcpHeaderLength + optionLength) / 4) << 4);
        tcp[13] = (byte)spec.Flags;
        BinaryPrimitives.WriteUInt16BigEndian(tcp[14..], spec.Window);
        spec.Options.CopyTo(tcp[TcpHeaderLength..]);
        spec.Payload.CopyTo(tcp[(TcpHeaderLength + optionLength)..]);
        BinaryPrimitives.WriteUInt16BigEndian(tcp[16..], TcpChecksum(spec.SourceAddress, spec.DestinationAddress, tcp));

        written = total;
        error = FakeTcpBuildError.None;
        return true;
    }

    /// <summary>
    /// Parses an IPv4/TCP packet, validating IPv4 header length and checksum, total length,
    /// TCP header length, and the TCP checksum. Trailing bytes beyond the IP total length are ignored.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> packet, out ParsedTcpPacket parsed, out FakeTcpParseError error)
    {
        parsed = default;
        if (packet.Length < Ipv4HeaderLength)
        {
            error = FakeTcpParseError.PacketTooShort;
            return false;
        }
        if ((packet[0] >> 4) != 4)
        {
            error = FakeTcpParseError.NotIpv4;
            return false;
        }
        if (packet[9] != ProtocolTcp)
        {
            error = FakeTcpParseError.NotTcp;
            return false;
        }
        int ipHeaderLength = (packet[0] & 0x0F) * 4;
        if (ipHeaderLength < Ipv4HeaderLength)
        {
            error = FakeTcpParseError.InvalidIpv4HeaderLength;
            return false;
        }
        if (packet.Length < ipHeaderLength + TcpHeaderLength)
        {
            error = FakeTcpParseError.PacketTooShort;
            return false;
        }
        int totalLength = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
        if (totalLength < ipHeaderLength + TcpHeaderLength || totalLength > packet.Length)
        {
            error = FakeTcpParseError.InvalidTotalLength;
            return false;
        }
        if (InternetChecksum(packet[..ipHeaderLength]) != 0)
        {
            error = FakeTcpParseError.BadIpv4Checksum;
            return false;
        }

        ReadOnlySpan<byte> tcp = packet[ipHeaderLength..totalLength];
        int tcpHeaderLength = (tcp[12] >> 4) * 4;
        if (tcpHeaderLength < TcpHeaderLength || tcpHeaderLength > tcp.Length)
        {
            error = FakeTcpParseError.InvalidTcpHeaderLength;
            return false;
        }

        Ipv4Address sourceAddress = new(packet[12], packet[13], packet[14], packet[15]);
        Ipv4Address destinationAddress = new(packet[16], packet[17], packet[18], packet[19]);
        if (TcpChecksum(sourceAddress, destinationAddress, tcp) != 0)
        {
            error = FakeTcpParseError.BadTcpChecksum;
            return false;
        }

        parsed = new ParsedTcpPacket(
            sourceAddress,
            destinationAddress,
            BinaryPrimitives.ReadUInt16BigEndian(tcp[0..]),
            BinaryPrimitives.ReadUInt16BigEndian(tcp[2..]),
            BinaryPrimitives.ReadUInt32BigEndian(tcp[4..]),
            BinaryPrimitives.ReadUInt32BigEndian(tcp[8..]),
            (TcpFlags)tcp[13],
            BinaryPrimitives.ReadUInt16BigEndian(tcp[14..]),
            BinaryPrimitives.ReadUInt16BigEndian(tcp[16..]),
            BinaryPrimitives.ReadUInt16BigEndian(packet[4..]),
            packet[8],
            ipHeaderLength,
            tcpHeaderLength,
            totalLength,
            tcp[TcpHeaderLength..tcpHeaderLength],
            tcp[tcpHeaderLength..]);
        error = FakeTcpParseError.None;
        return true;
    }

    private static int GetTotalLength(TcpPacketSpec spec)
    {
        long total = (long)Ipv4HeaderLength + TcpHeaderLength + spec.Options.Length + spec.Payload.Length;
        if ((spec.Options.Length & 3) != 0)
            throw new ArgumentException("TCP options must be a multiple of four bytes", nameof(spec));
        if (total > ushort.MaxValue)
            throw new ArgumentException("the IPv4 total length field cannot hold the packet", nameof(spec));
        return (int)total;
    }

    private static ulong SumWords(ReadOnlySpan<byte> data, ulong initial)
    {
        ulong sum = initial;
        int i = 0;
        for (; i + 1 < data.Length; i += 2)
            sum += (uint)((data[i] << 8) | data[i + 1]);
        if (i < data.Length)
            sum += (uint)(data[i] << 8);
        return sum;
    }

    private static ulong PseudoHeaderSum(Ipv4Address source, Ipv4Address destination, byte protocol, int length)
    {
        ulong sum = 0;
        sum += (uint)((source.A << 8) | source.B);
        sum += (uint)((source.C << 8) | source.D);
        sum += (uint)((destination.A << 8) | destination.B);
        sum += (uint)((destination.C << 8) | destination.D);
        sum += protocol;
        sum += (uint)((length >> 8) & 0xFF) << 8;
        sum += (uint)(length & 0xFF);
        return sum;
    }

    private static ushort Fold(ulong sum)
    {
        while ((sum >> 16) != 0)
            sum = (sum & 0xFFFF) + (sum >> 16);
        return (ushort)~(ushort)sum;
    }
}

