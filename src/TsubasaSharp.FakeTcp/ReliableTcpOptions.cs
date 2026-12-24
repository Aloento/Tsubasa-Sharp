namespace TsubasaSharp.FakeTcp;

/// <summary>Bounds and timers for <see cref="ReliableTcpEndpoint"/>. All buffers are bounded.</summary>
public sealed record ReliableTcpOptions
{
    /// <summary>Largest single application datagram accepted by TrySend (one PSH+ACK segment).</summary>
    public int MaxSegmentPayload { get; init; } = 1400;

    /// <summary>Maximum unacknowledged data bytes held for retransmission.</summary>
    public int MaxSendBufferedBytes { get; init; } = 64 * 1024;

    /// <summary>Maximum unacknowledged data segments held for retransmission (the FIN unit is extra).</summary>
    public int MaxSendBufferedSegments { get; init; } = 64;

    /// <summary>Maximum bytes held in the out-of-order receive reorder buffer.</summary>
    public int MaxReceiveBufferedBytes { get; init; } = 64 * 1024;

    /// <summary>Maximum segments held in the out-of-order receive reorder buffer.</summary>
    public int MaxReceiveBufferedSegments { get; init; } = 64;

    /// <summary>Maximum in-order datagrams queued for TryReceive before new data is refused (and not ACKed).</summary>
    public int MaxDeliveredDatagrams { get; init; } = 256;

    /// <summary>Maximum internal reply/retransmit packets queued before the caller drains them.</summary>
    public int MaxOutgoingPackets { get; init; } = 1024;

    /// <summary>Retransmission timeout of a segment sent once; doubles per retransmission up to MaxRto.</summary>
    public TimeSpan InitialRto { get; init; } = TimeSpan.FromMilliseconds(300);

    /// <summary>Upper bound of the exponential retransmission backoff.</summary>
    public TimeSpan MaxRto { get; init; } = TimeSpan.FromSeconds(5);

    internal void Validate()
    {
        if (MaxSegmentPayload <= 0 || MaxSegmentPayload > Ipv4Tcp.MaxPayload)
            throw new ArgumentOutOfRangeException(nameof(MaxSegmentPayload), $"MaxSegmentPayload must be in 1..{Ipv4Tcp.MaxPayload}");
        if (MaxSendBufferedBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(MaxSendBufferedBytes), "MaxSendBufferedBytes must be positive");
        if (MaxSendBufferedSegments <= 0)
            throw new ArgumentOutOfRangeException(nameof(MaxSendBufferedSegments), "MaxSendBufferedSegments must be positive");
        if (MaxReceiveBufferedBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(MaxReceiveBufferedBytes), "MaxReceiveBufferedBytes must be positive");
        if (MaxReceiveBufferedSegments <= 0)
            throw new ArgumentOutOfRangeException(nameof(MaxReceiveBufferedSegments), "MaxReceiveBufferedSegments must be positive");
        if (MaxDeliveredDatagrams <= 0)
            throw new ArgumentOutOfRangeException(nameof(MaxDeliveredDatagrams), "MaxDeliveredDatagrams must be positive");
        if (MaxOutgoingPackets <= 0)
            throw new ArgumentOutOfRangeException(nameof(MaxOutgoingPackets), "MaxOutgoingPackets must be positive");
        if (InitialRto <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(InitialRto), "InitialRto must be positive");
        if (MaxRto < InitialRto)
            throw new ArgumentOutOfRangeException(nameof(MaxRto), "MaxRto must be at least InitialRto");
    }
}

/// <summary>Immutable counters snapshot of one <see cref="ReliableTcpEndpoint"/>.</summary>
public sealed record ReliableTcpStatistics
{
    /// <summary>New data/FIN/SYN/SYN-ACK packets handed to the caller by TrySend, Close, Open or OnPacket.</summary>
    public long SegmentsSent { get; init; }

    /// <summary>Every packet retransmitted because its RTO expired (data, FIN, SYN, SYN-ACK).</summary>
    public long Retransmissions { get; init; }

    /// <summary>Pure ACK packets generated in response to handshake, data, FIN, duplicates or RST probes.</summary>
    public long AcksSent { get; init; }

    /// <summary>Data-bearing segments accepted into the receiver (in order or buffered for reassembly).</summary>
    public long DataSegmentsReceived { get; init; }

    /// <summary>Segments that were entirely old or overlapped an already-buffered unit.</summary>
    public long DuplicateSegments { get; init; }

    /// <summary>Segments buffered ahead of the next expected sequence number.</summary>
    public long OutOfOrderSegments { get; init; }

    /// <summary>Segments rejected because a receive buffer or the delivery queue was full, or the overlap was inconsistent.</summary>
    public long ReassemblyDrops { get; init; }

    /// <summary>TrySend refusals caused by state or bounded send-buffer exhaustion.</summary>
    public long SendRejections { get; init; }

    /// <summary>In-order datagrams made available through TryReceive.</summary>
    public long DeliveredDatagrams { get; init; }

    /// <summary>Payload bytes made available through TryReceive.</summary>
    public long DeliveredBytes { get; init; }

    /// <summary>Reply/retransmit packets discarded because MaxOutgoingPackets was full.</summary>
    public long OutgoingDrops { get; init; }
}
