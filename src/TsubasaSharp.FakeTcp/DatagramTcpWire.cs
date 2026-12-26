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
    public DatagramTcpDatagram(Ipv4EndPoint remoteEndPoint, byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        RemoteEndPoint = remoteEndPoint;
        Payload = payload;
    }

    /// <summary>The peer flow (address and port) that sent the datagram.</summary>
    public Ipv4EndPoint RemoteEndPoint { get; }

    /// <summary>The payload bytes, already copied out of the receive buffer.</summary>
    public byte[] Payload { get; }

    public int Length => Payload.Length;
}

internal delegate void DatagramTcpSendHandler(ReadOnlySpan<byte> packet, Ipv4Address destination);

/// <summary>
/// Per-thread, lazily grown scratch buffer for building one segment without allocating.
/// Starting at 2 KiB, it reaches only the largest datagram the thread has sent, and is
/// capped by the maximum IPv4/TCP packet (Ipv4Tcp.HeaderOverhead + Ipv4Tcp.MaxPayload).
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
