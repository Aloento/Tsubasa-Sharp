using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.FakeTcp;

/// <summary>
/// Reset-delimited traffic counters for the unreliable fake-TCP datagram wire.
/// Every sent segment counts as one packet; a datagram is one payload segment.
/// </summary>
public readonly record struct DatagramTcpStatistics(
    long PacketsSent,
    long PacketsReceived,
    long DatagramsSent,
    long DatagramsReceived,
    long BytesSent,
    long BytesReceived,
    long HandshakeRetransmissions,
    long ReceiveDrops);

/// <summary>A payload datagram received by <see cref="DatagramTcpListener"/> together with its remote peer.</summary>
public sealed class DatagramTcpDatagram
{
    private readonly TcpAddress _remoteAddress;
    private readonly ushort _remotePort;

    public DatagramTcpDatagram(Ipv4EndPoint remoteEndPoint, byte[] payload, bool push = true)
        : this(TcpAddress.From(remoteEndPoint.Address), remoteEndPoint.Port, payload, push)
    {
    }

    public DatagramTcpDatagram(Ipv6EndPoint remoteEndPoint, byte[] payload, bool push = true)
        : this(TcpAddress.From(remoteEndPoint.Address), remoteEndPoint.Port, payload, push)
    {
    }

    internal DatagramTcpDatagram(TcpAddress remoteAddress, ushort remotePort, byte[] payload, bool push = true)
    {
        ArgumentNullException.ThrowIfNull(payload);
        _remoteAddress = remoteAddress;
        _remotePort = remotePort;
        Payload = payload;
        Push = push;
    }

    /// <summary>The address family of the remote peer.</summary>
    public AddressFamily AddressFamily => _remoteAddress.AddressFamily;

    /// <summary>The IPv4 peer flow (address and port); throws for an IPv6 peer (use <see cref="RemoteIpv6EndPoint"/> or <see cref="RemoteIPEndPoint"/>).</summary>
    public Ipv4EndPoint RemoteEndPoint => AddressFamily == AddressFamily.InterNetwork
        ? new(_remoteAddress.AsIpv4, _remotePort)
        : throw new InvalidOperationException("an IPv6 datagram has no IPv4 remote endpoint; use RemoteIpv6EndPoint or RemoteIPEndPoint");

    /// <summary>The IPv6 peer flow (address and port); throws for an IPv4 peer.</summary>
    public Ipv6EndPoint RemoteIpv6EndPoint => AddressFamily == AddressFamily.InterNetworkV6
        ? new(_remoteAddress.AsIpv6, _remotePort)
        : throw new InvalidOperationException("an IPv4 datagram has no IPv6 remote endpoint; use RemoteEndPoint or RemoteIPEndPoint");

    /// <summary>The peer flow (address and port) in either address family.</summary>
    public IPEndPoint RemoteIPEndPoint => new(_remoteAddress.ToIPAddress(), _remotePort);

    /// <summary>The payload bytes, already copied out of the receive buffer.</summary>
    public byte[] Payload { get; }

    /// <summary>True when the segment's PSH flag ended a Cap312 push run.</summary>
    public bool Push { get; }

    public int Length => Payload.Length;
}

/// <summary>A received client-side datagram plus whether its TCP segment set PSH.</summary>
public sealed class DatagramTcpFrame
{
    public DatagramTcpFrame(byte[] payload, bool push)
    {
        ArgumentNullException.ThrowIfNull(payload);
        Payload = payload;
        Push = push;
    }

    public byte[] Payload { get; }
    public bool Push { get; }
    public int Length => Payload.Length;
}

internal delegate void DatagramTcpSendHandler(ReadOnlySpan<byte> packet, Ipv4Address destination);

/// <summary>
/// Per-thread, lazily grown scratch buffer for building one segment without allocating.
/// Starting at 2 KiB, it reaches only the largest datagram the thread has sent, and is
/// capped by the maximum IPv4/TCP or IPv6/TCP packet (both have a 65535-byte limit).
/// </summary>
internal static class DatagramTcpSendScratch
{
    public const int MaximumPacketLength = Ipv4Tcp.HeaderOverhead + Ipv4Tcp.MaxPayload;
    private const int InitialLength = 2048;

    [ThreadStatic]
    private static byte[]? t_scratch;

    public static byte[] Get(int requiredLength)
    {
        byte[]? scratch = t_scratch;
        if (scratch is null || scratch.Length < requiredLength)
        {
            scratch = new byte[Math.Max(requiredLength, InitialLength)];
            t_scratch = scratch;
        }
        return scratch;
    }
}
