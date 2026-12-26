namespace TsubasaSharp.FakeTcp;

/// <summary>All fields of an IPv6/TCP packet to be built.</summary>
/// <remarks>
/// A ref struct so options and payload can be borrowed spans. The IPv6 header is always
/// the fixed 40-byte form without extension headers; TCP options must be a multiple of
/// four bytes. Only the low 20 bits of FlowLabel are transmitted.
/// </remarks>
public ref struct Ipv6TcpPacketSpec
{
    public Ipv6Address SourceAddress;
    public Ipv6Address DestinationAddress;
    public ushort SourcePort;
    public ushort DestinationPort;
    public uint SequenceNumber;
    public uint AcknowledgmentNumber;
    public TcpFlags Flags;
    public ushort Window;
    public byte TrafficClass;
    public uint FlowLabel;
    public byte HopLimit;
    public ReadOnlySpan<byte> Options;
    public ReadOnlySpan<byte> Payload;
}
