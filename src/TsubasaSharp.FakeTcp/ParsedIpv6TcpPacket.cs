namespace TsubasaSharp.FakeTcp;

/// <summary>A validated IPv6/TCP packet whose options and payload borrow the input buffer.</summary>
public readonly ref struct ParsedIpv6TcpPacket
{
    private readonly ReadOnlySpan<byte> _options;
    private readonly ReadOnlySpan<byte> _payload;

    internal ParsedIpv6TcpPacket(
        Ipv6Address sourceAddress,
        Ipv6Address destinationAddress,
        ushort sourcePort,
        ushort destinationPort,
        uint sequenceNumber,
        uint acknowledgmentNumber,
        TcpFlags flags,
        ushort window,
        ushort checksum,
        byte trafficClass,
        uint flowLabel,
        byte hopLimit,
        int tcpHeaderLength,
        int totalLength,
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
        Checksum = checksum;
        TrafficClass = trafficClass;
        FlowLabel = flowLabel;
        HopLimit = hopLimit;
        TcpHeaderLength = tcpHeaderLength;
        TotalLength = totalLength;
        _options = options;
        _payload = payload;
    }

    public Ipv6Address SourceAddress { get; }
    public Ipv6Address DestinationAddress { get; }
    public ushort SourcePort { get; }
    public ushort DestinationPort { get; }
    public uint SequenceNumber { get; }
    public uint AcknowledgmentNumber { get; }
    public TcpFlags Flags { get; }
    public ushort Window { get; }
    public ushort Checksum { get; }
    public byte TrafficClass { get; }
    public uint FlowLabel { get; }
    public byte HopLimit { get; }
    public int IpHeaderLength => Ipv6Tcp.Ipv6HeaderLength;
    public int TcpHeaderLength { get; }
    public int TotalLength { get; }
    public ReadOnlySpan<byte> Options => _options;
    public ReadOnlySpan<byte> Payload => _payload;

    public bool HasFlag(TcpFlags flag) => (Flags & flag) == flag;
}
