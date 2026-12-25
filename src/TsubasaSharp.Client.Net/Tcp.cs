using System.Net.Sockets;

namespace TsubasaSharp.Client.Net;

/// <summary>Parsed TCP packet handed to an <see cref="ITcpTerminator"/>.</summary>
public readonly struct TcpPacketInfo
{
    public TcpPacketInfo(ReadOnlyMemory<byte> rawPacket, in ParsedIpPacket ip, in ParsedTcpSegment tcp)
    {
        if (tcp.OptionsOffset < 0 || tcp.OptionsLength < 0 || tcp.OptionsOffset > rawPacket.Length - tcp.OptionsLength)
            throw new ArgumentException("TCP options lie outside the raw packet.", nameof(tcp));
        if (tcp.PayloadOffset < 0 || tcp.PayloadLength < 0 || tcp.PayloadOffset > rawPacket.Length - tcp.PayloadLength)
            throw new ArgumentException("TCP payload lies outside the raw packet.", nameof(tcp));

        RawPacket = rawPacket;
        Version = ip.Version;
        SourceAddress = ip.Source;
        DestinationAddress = ip.Destination;
        SourcePort = tcp.SourcePort;
        DestinationPort = tcp.DestinationPort;
        Flow = new FlowKey(ip.AddressFamily, IpProtocol.Tcp, ip.Source, tcp.SourcePort, ip.Destination, tcp.DestinationPort);
        SequenceNumber = tcp.SequenceNumber;
        AcknowledgmentNumber = tcp.AcknowledgmentNumber;
        Flags = tcp.Flags;
        Window = tcp.Window;
        UrgentPointer = tcp.UrgentPointer;
        HeaderLength = tcp.HeaderLength;
        HopLimit = ip.HopLimit;
        TrafficClass = ip.TrafficClass;
        Options = rawPacket.Slice(tcp.OptionsOffset, tcp.OptionsLength);
        Payload = rawPacket.Slice(tcp.PayloadOffset, tcp.PayloadLength);
    }

    public ReadOnlyMemory<byte> RawPacket { get; }
    public IpVersion Version { get; }
    public AddressFamily AddressFamily => Version == IpVersion.IPv4 ? AddressFamily.InterNetwork : AddressFamily.InterNetworkV6;
    public IpAddress SourceAddress { get; }
    public IpAddress DestinationAddress { get; }
    public int SourcePort { get; }
    public int DestinationPort { get; }
    public FlowKey Flow { get; }
    public uint SequenceNumber { get; }
    public uint AcknowledgmentNumber { get; }
    public TcpFlags Flags { get; }
    public ushort Window { get; }
    public ushort UrgentPointer { get; }
    public int HeaderLength { get; }
    public byte HopLimit { get; }
    public byte TrafficClass { get; }
    public ReadOnlyMemory<byte> Options { get; }
    public ReadOnlyMemory<byte> Payload { get; }
}

/// <summary>Packets returned by a TCP terminator for the pipeline to write back to the TUN.</summary>
public readonly struct TcpTerminationResult
{
    private readonly ReadOnlyMemory<byte>[]? _packets;
    private readonly bool _rejected;

    private TcpTerminationResult(ReadOnlyMemory<byte>[]? packets, bool rejected)
    {
        _packets = packets;
        _rejected = rejected;
    }

    /// <summary>No reply to send.</summary>
    public static TcpTerminationResult Empty => default;

    /// <summary>The adapter explicitly refuses this flow (counted as <see cref="DropReason.TcpRejected"/>).</summary>
    public static TcpTerminationResult Reject => new(null, true);

    /// <summary>Complete IP packets to write back, in order; empty entries are skipped by the pipeline.</summary>
    public ReadOnlySpan<ReadOnlyMemory<byte>> Packets => _packets is null ? ReadOnlySpan<ReadOnlyMemory<byte>>.Empty : _packets;
    public bool IsRejected => _rejected;
    public bool IsEmpty => _packets is null || _packets.Length == 0;

    public static TcpTerminationResult FromPackets(params ReadOnlyMemory<byte>[] packets)
    {
        ArgumentNullException.ThrowIfNull(packets);
        return packets.Length == 0 ? Empty : new(packets, false);
    }

    public static TcpTerminationResult FromPacket(ReadOnlyMemory<byte> packet) => new(new[] { packet }, false);
}

/// <summary>
/// TCP termination boundary. The real user-space TCP stack adapter is a later M7 slice.
/// <para>Contract for an adapter:</para>
/// <list type="bullet">
/// <item>Implement the full TCP state machine (SYN/SYN-ACK/ACK, sequence/ack numbers, window,
/// retransmission, reassembly, FIN/RST/half-close, options such as timestamps/SACK as scoped by
/// the stack ADR). This library only parses and validates headers/checksums and forwards packets.</item>
/// <item>Return zero or more complete IPv4/IPv6 packets for the pipeline to write. The pipeline
/// does not rewrite or re-validate returned packets.</item>
/// <item>Treat <see cref="TcpPacketInfo.Payload"/>, <see cref="TcpPacketInfo.Options"/> and
/// <see cref="TcpPacketInfo.RawPacket"/> as valid only until the returned ValueTask completes;
/// copy anything retained. </item>
/// <item>The adapter may accept an <see cref="ITcpPacketSink"/> to emit asynchronous packets
/// (retransmits, window updates, delayed ACKs) outside of <c>HandlePacketAsync</c>.</item>
/// <item>Never proxy DNS implicitly: TCP port 53 arrives here like any other TCP flow and must be
/// handled by the adapter/resolver wiring, not leaked to a direct socket.</item>
/// </list>
/// </summary>
public interface ITcpTerminator
{
    ValueTask<TcpTerminationResult> HandlePacketAsync(TcpPacketInfo packet, CancellationToken cancellationToken = default);
}
