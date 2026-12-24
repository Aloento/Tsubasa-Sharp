namespace TsubasaSharp.FakeTcp;

/// <summary>All fields of an IPv4/TCP packet to be built.</summary>
/// <remarks>
/// A ref struct so options and payload can be borrowed spans. IPv4 options are not
/// produced (the header is always 20 bytes); TCP options must be a multiple of four.
/// TimeToLive and Identification are passed straight to the IPv4 header.
/// </remarks>
public ref struct TcpPacketSpec
{
    public Ipv4Address SourceAddress;
    public Ipv4Address DestinationAddress;
    public ushort SourcePort;
    public ushort DestinationPort;
    public uint SequenceNumber;
    public uint AcknowledgmentNumber;
    public TcpFlags Flags;
    public ushort Window;
    public ushort Identification;
    public byte TimeToLive;
    public ReadOnlySpan<byte> Options;
    public ReadOnlySpan<byte> Payload;
}

