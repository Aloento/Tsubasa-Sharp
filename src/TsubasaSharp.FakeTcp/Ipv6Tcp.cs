using System.Buffers.Binary;

namespace TsubasaSharp.FakeTcp;

/// <summary>
/// Portable IPv6 + TCP wire codec: RFC 8200 pseudo-header TCP checksums and a fixed
/// 40-byte IPv6 header builder/parser with strict length and checksum validation.
/// Extension headers are not produced or accepted.
/// </summary>
public static class Ipv6Tcp
{
    public const int Ipv6HeaderLength = 40;
    public const int TcpHeaderLength = 20;
    public const int HeaderOverhead = Ipv6HeaderLength + TcpHeaderLength;
    public const int MaxPayload = ushort.MaxValue - HeaderOverhead;

    private const byte ProtocolTcp = 6;
    private const uint FlowLabelMask = 0x000FFFFF;

    /// <summary>One's-complement Internet checksum (RFC 1071) over a byte span; an odd trailing byte is padded on the right with zero.</summary>
    public static ushort InternetChecksum(ReadOnlySpan<byte> data)
    {
        ulong sum = SumWords(data, 0);
        return Fold(sum);
    }

    /// <summary>TCP checksum over the IPv6 pseudo-header (RFC 8200) and a TCP header (+ options + payload) segment.</summary>
    public static ushort TcpChecksum(Ipv6Address source, Ipv6Address destination, ReadOnlySpan<byte> tcpSegment)
    {
        if (tcpSegment.Length > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(tcpSegment), "a TCP segment cannot exceed 65535 bytes");
        ulong sum = PseudoHeaderSum(source, destination, ProtocolTcp, tcpSegment.Length) + SumWords(tcpSegment, 0);
        return Fold(sum);
    }

    /// <summary>True when the TCP checksum field in the segment validates over the IPv6 pseudo-header.</summary>
    public static bool VerifyTcpChecksum(Ipv6Address source, Ipv6Address destination, ReadOnlySpan<byte> tcpSegment) =>
        tcpSegment.Length >= TcpHeaderLength && TcpChecksum(source, destination, tcpSegment) == 0;

    /// <summary>Builds a complete IPv6/TCP packet with the TCP checksum set; throws on an invalid specification.</summary>
    public static byte[] Build(Ipv6TcpPacketSpec spec)
    {
        int total = GetTotalLength(spec);
        byte[] packet = new byte[total];
        if (!TryBuild(spec, packet, out int written, out FakeTcpBuildError error))
            throw new ArgumentException($"invalid IPv6/TCP packet specification ({error})", nameof(spec));
        if (written != total)
            throw new InvalidOperationException("packet builder wrote an unexpected length");
        return packet;
    }

    /// <summary>Builds a complete IPv6/TCP packet into destination.</summary>
    public static bool TryBuild(Ipv6TcpPacketSpec spec, Span<byte> destination, out int written, out FakeTcpBuildError error)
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
        long totalLong = (long)Ipv6HeaderLength + tcpLength;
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

        // IPv6 header: version, traffic class, flow label, payload length, next header, hop limit.
        uint firstWord = 0x60000000u
            | ((uint)spec.TrafficClass << 20)
            | (spec.FlowLabel & FlowLabelMask);
        BinaryPrimitives.WriteUInt32BigEndian(packet, firstWord);
        BinaryPrimitives.WriteUInt16BigEndian(packet[4..], (ushort)tcpLength);
        packet[6] = ProtocolTcp;
        packet[7] = spec.HopLimit;
        spec.SourceAddress.WriteTo(packet[8..]);
        spec.DestinationAddress.WriteTo(packet[24..]);

        // TCP header.
        Span<byte> tcp = packet[Ipv6HeaderLength..];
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
    /// Parses an IPv6/TCP packet, validating the version, next header, payload length,
    /// TCP header length, and the TCP checksum. Trailing bytes beyond the IPv6 payload
    /// length are ignored. Extension headers are rejected rather than skipped.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> packet, out ParsedIpv6TcpPacket parsed, out FakeTcpParseError error)
    {
        parsed = default;
        if (packet.Length < Ipv6HeaderLength)
        {
            error = FakeTcpParseError.PacketTooShort;
            return false;
        }
        if ((packet[0] >> 4) != 6)
        {
            error = FakeTcpParseError.NotIpv6;
            return false;
        }
        if (packet[6] != ProtocolTcp)
        {
            error = IsExtensionHeader(packet[6])
                ? FakeTcpParseError.UnsupportedIpv6ExtensionHeader
                : FakeTcpParseError.NotTcp;
            return false;
        }
        int payloadLength = BinaryPrimitives.ReadUInt16BigEndian(packet[4..]);
        if (payloadLength < TcpHeaderLength || payloadLength > packet.Length - Ipv6HeaderLength)
        {
            error = FakeTcpParseError.InvalidIpv6PayloadLength;
            return false;
        }
        int totalLength = Ipv6HeaderLength + payloadLength;
        ReadOnlySpan<byte> tcp = packet[Ipv6HeaderLength..totalLength];
        int tcpHeaderLength = (tcp[12] >> 4) * 4;
        if (tcpHeaderLength < TcpHeaderLength || tcpHeaderLength > tcp.Length)
        {
            error = FakeTcpParseError.InvalidTcpHeaderLength;
            return false;
        }

        Ipv6Address sourceAddress = Ipv6Address.FromBytes(packet[8..24]);
        Ipv6Address destinationAddress = Ipv6Address.FromBytes(packet[24..40]);
        if (TcpChecksum(sourceAddress, destinationAddress, tcp) != 0)
        {
            error = FakeTcpParseError.BadTcpChecksum;
            return false;
        }

        parsed = new ParsedIpv6TcpPacket(
            sourceAddress,
            destinationAddress,
            BinaryPrimitives.ReadUInt16BigEndian(tcp[0..]),
            BinaryPrimitives.ReadUInt16BigEndian(tcp[2..]),
            BinaryPrimitives.ReadUInt32BigEndian(tcp[4..]),
            BinaryPrimitives.ReadUInt32BigEndian(tcp[8..]),
            (TcpFlags)tcp[13],
            BinaryPrimitives.ReadUInt16BigEndian(tcp[14..]),
            BinaryPrimitives.ReadUInt16BigEndian(tcp[16..]),
            (byte)(((packet[0] & 0x0F) << 4) | (packet[1] >> 4)),
            ((uint)(packet[1] & 0x0F) << 16) | ((uint)packet[2] << 8) | packet[3],
            packet[7],
            tcpHeaderLength,
            totalLength,
            tcp[TcpHeaderLength..tcpHeaderLength],
            tcp[tcpHeaderLength..]);
        error = FakeTcpParseError.None;
        return true;
    }

    private static bool IsExtensionHeader(byte nextHeader) =>
        nextHeader is 0 or 43 or 44 or 50 or 51 or 60 or 135 or 139 or 140 or 253 or 254;

    private static int GetTotalLength(Ipv6TcpPacketSpec spec)
    {
        long total = (long)Ipv6HeaderLength + TcpHeaderLength + spec.Options.Length + spec.Payload.Length;
        if ((spec.Options.Length & 3) != 0)
            throw new ArgumentException("TCP options must be a multiple of four bytes", nameof(spec));
        if (total > ushort.MaxValue)
            throw new ArgumentException("the IPv6 payload length field cannot hold the packet", nameof(spec));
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

    private static ulong PseudoHeaderSum(Ipv6Address source, Ipv6Address destination, byte nextHeader, int length)
    {
        Span<byte> addresses = stackalloc byte[32];
        source.WriteTo(addresses[..16]);
        destination.WriteTo(addresses[16..]);
        Span<byte> trailer = stackalloc byte[8];
        trailer[3] = nextHeader;
        BinaryPrimitives.WriteUInt32BigEndian(trailer[4..], (uint)length);
        return SumWords(addresses, 0) + SumWords(trailer, 0);
    }

    private static ushort Fold(ulong sum)
    {
        while ((sum >> 16) != 0)
            sum = (sum & 0xFFFF) + (sum >> 16);
        return (ushort)~(ushort)sum;
    }
}
