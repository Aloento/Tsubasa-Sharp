namespace TsubasaSharp.FakeTcp;

/// <summary>Family-agnostic view of a validated TCP segment on an IPv4 or IPv6 packet.</summary>
internal readonly ref struct ParsedTcpSegment
{
    private readonly ReadOnlySpan<byte> _options;
    private readonly ReadOnlySpan<byte> _payload;

    internal ParsedTcpSegment(
        TcpAddress sourceAddress,
        TcpAddress destinationAddress,
        ushort sourcePort,
        ushort destinationPort,
        uint sequenceNumber,
        uint acknowledgmentNumber,
        TcpFlags flags,
        ushort window,
        ReadOnlySpan<byte> options,
        ReadOnlySpan<byte> payload)
    {
        SourceAddress = sourceAddress;
        DestinationAddress = destinationAddress;
        SourcePort = sourcePort;
        DestinationPort = destinationPort;
        SequenceNumber = sequenceNumber;
        AcknowledgmentNumber = acknowledgmentNumber;
        Flags = flags;
        Window = window;
        _options = options;
        _payload = payload;
    }

    public TcpAddress SourceAddress { get; }
    public TcpAddress DestinationAddress { get; }
    public ushort SourcePort { get; }
    public ushort DestinationPort { get; }
    public uint SequenceNumber { get; }
    public uint AcknowledgmentNumber { get; }
    public TcpFlags Flags { get; }
    public ushort Window { get; }
    public ReadOnlySpan<byte> Options => _options;
    public ReadOnlySpan<byte> Payload => _payload;

    public bool HasFlag(TcpFlags flag) => (Flags & flag) == flag;

}

/// <summary>Dispatches a raw buffer by IP version nibble to the matching strict codec.</summary>
internal static class TcpPacketCodec
{
    public static bool TryParse(ReadOnlySpan<byte> packet, out ParsedTcpSegment segment, out FakeTcpParseError error)
    {
        segment = default;
        if (packet.Length == 0)
        {
            error = FakeTcpParseError.PacketTooShort;
            return false;
        }
        int version = packet[0] >> 4;
        if (version == 6)
        {
            if (Ipv6Tcp.TryParse(packet, out ParsedIpv6TcpPacket v6, out error))
            {
                // Slice the caller's buffer directly; spans exposed from the out parameter
                // cannot be returned safely from a static helper.
                int tcpOffset = Ipv6Tcp.Ipv6HeaderLength;
                int payloadOffset = tcpOffset + v6.TcpHeaderLength;
                segment = new ParsedTcpSegment(
                    TcpAddress.From(v6.SourceAddress),
                    TcpAddress.From(v6.DestinationAddress),
                    v6.SourcePort,
                    v6.DestinationPort,
                    v6.SequenceNumber,
                    v6.AcknowledgmentNumber,
                    v6.Flags,
                    v6.Window,
                    packet.Slice(tcpOffset + Ipv6Tcp.TcpHeaderLength, v6.TcpHeaderLength - Ipv6Tcp.TcpHeaderLength),
                    packet.Slice(payloadOffset, v6.TotalLength - payloadOffset));
                return true;
            }
            return false;
        }
        // Version 4 and everything else stay with the IPv4 codec so its error taxonomy is unchanged.
        if (Ipv4Tcp.TryParse(packet, out ParsedTcpPacket v4, out error))
        {
            int payloadOffset = v4.IpHeaderLength + v4.TcpHeaderLength;
            segment = new ParsedTcpSegment(
                TcpAddress.From(v4.SourceAddress),
                TcpAddress.From(v4.DestinationAddress),
                v4.SourcePort,
                v4.DestinationPort,
                v4.SequenceNumber,
                v4.AcknowledgmentNumber,
                v4.Flags,
                v4.Window,
                packet.Slice(v4.IpHeaderLength + 20, v4.TcpHeaderLength - 20),
                packet.Slice(payloadOffset, v4.TotalLength - payloadOffset));
            return true;
        }
        return false;
    }
}
