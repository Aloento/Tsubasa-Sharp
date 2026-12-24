namespace TsubasaSharp.FakeTcp;

/// <summary>A validated IPv4/TCP packet whose options and payload borrow the input buffer.</summary>
public readonly ref struct ParsedTcpPacket
{
    private readonly ReadOnlySpan<byte> _options;
    private readonly ReadOnlySpan<byte> _payload;

    internal ParsedTcpPacket(
        Ipv4Address sourceAddress,
        Ipv4Address destinationAddress,
        ushort sourcePort,
        ushort destinationPort,
        uint sequenceNumber,
        uint acknowledgmentNumber,
        TcpFlags flags,
        ushort window,
        ushort checksum,
        ushort identification,
        byte timeToLive,
        int ipHeaderLength,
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
        Identification = identification;
        TimeToLive = timeToLive;
        IpHeaderLength = ipHeaderLength;
        TcpHeaderLength = tcpHeaderLength;
        TotalLength = totalLength;
        _options = options;
        _payload = payload;
    }

    public Ipv4Address SourceAddress { get; }
    public Ipv4Address DestinationAddress { get; }
    public ushort SourcePort { get; }
    public ushort DestinationPort { get; }
    public uint SequenceNumber { get; }
    public uint AcknowledgmentNumber { get; }
    public TcpFlags Flags { get; }
    public ushort Window { get; }
    public ushort Checksum { get; }
    public ushort Identification { get; }
    public byte TimeToLive { get; }
    public int IpHeaderLength { get; }
    public int TcpHeaderLength { get; }
    public int TotalLength { get; }
    public ReadOnlySpan<byte> Options => _options;
    public ReadOnlySpan<byte> Payload => _payload;

    public bool HasFlag(TcpFlags flag) => (Flags & flag) == flag;
}

