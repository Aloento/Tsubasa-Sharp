namespace TsubasaSharp.Client.Net;

/// <summary>Reasons a packet was dropped or not forwarded. Counters stay bounded by this enum.</summary>
public enum DropReason : byte
{
    Malformed = 0,
    BadChecksum = 1,
    Fragmented = 2,
    Ipv6Disabled = 3,
    Protected = 4,
    UnsupportedProtocol = 5,
    Icmp = 6,
    DnsFailed = 7,
    DnsUnavailable = 8,
    RouteRejected = 9,
    NoTransport = 10,
    DatagramTooLarge = 11,
    NatTableFull = 12,
    TcpUnavailable = 13,
    TcpRejected = 14,
    TcpFailed = 15,
    TransportFailed = 16,
    WriteFailed = 17,
}

/// <summary>Bounded, allocation-cheap snapshot of pipeline counters.</summary>
public readonly struct PipelineSnapshot
{
    public long PacketsIn { get; init; }
    public long PacketsOut { get; init; }
    public long BytesIn { get; init; }
    public long BytesOut { get; init; }
    public long Dropped { get; init; }
    public long Malformed { get; init; }
    public long BadChecksum { get; init; }
    public long Fragmented { get; init; }
    public long Ipv6Disabled { get; init; }
    public long Protected { get; init; }
    public long UnsupportedProtocol { get; init; }
    public long Icmp { get; init; }
    public long DnsFailed { get; init; }
    public long DnsUnavailable { get; init; }
    public long RouteRejected { get; init; }
    public long NoTransport { get; init; }
    public long DatagramTooLarge { get; init; }
    public long NatTableFull { get; init; }
    public long TcpUnavailable { get; init; }
    public long TcpRejected { get; init; }
    public long TcpFailed { get; init; }
    public long TransportFailed { get; init; }
    public long WriteFailed { get; init; }
    public long DnsIntercepted { get; init; }
    public long DnsReplied { get; init; }
    public long TcpDelegated { get; init; }
    public long TcpReplyPackets { get; init; }
    public long UdpForwarded { get; init; }
    public long DeviceReadErrors { get; init; }
}

/// <summary>Thread-safe counters for one pipeline. Reads are lock-free via Interlocked.</summary>
public sealed class TunPipelineCounters
{
    internal const int ReasonCount = 18;

    private long _packetsIn;
    private long _packetsOut;
    private long _bytesIn;
    private long _bytesOut;
    private long _dnsIntercepted;
    private long _dnsReplied;
    private long _tcpDelegated;
    private long _tcpReplyPackets;
    private long _udpForwarded;
    private long _deviceReadErrors;
    private readonly long[] _drops = new long[ReasonCount];

    internal void RecordPacketIn(int bytes)
    {
        Interlocked.Increment(ref _packetsIn);
        Interlocked.Add(ref _bytesIn, bytes);
    }

    internal void RecordPacketOut(int bytes)
    {
        Interlocked.Increment(ref _packetsOut);
        Interlocked.Add(ref _bytesOut, bytes);
    }

    internal void RecordDrop(DropReason reason) => Interlocked.Increment(ref _drops[(int)reason]);
    internal void RecordDnsIntercepted() => Interlocked.Increment(ref _dnsIntercepted);
    internal void RecordDnsReplied() => Interlocked.Increment(ref _dnsReplied);
    internal void RecordTcpDelegated() => Interlocked.Increment(ref _tcpDelegated);
    internal void RecordTcpReplyPacket() => Interlocked.Increment(ref _tcpReplyPackets);
    internal void RecordUdpForwarded() => Interlocked.Increment(ref _udpForwarded);
    internal void RecordDeviceReadError() => Interlocked.Increment(ref _deviceReadErrors);

    /// <summary>Current count for one drop reason.</summary>
    public long GetDropCount(DropReason reason)
    {
        if ((uint)reason >= ReasonCount) throw new ArgumentOutOfRangeException(nameof(reason));
        return Interlocked.Read(ref _drops[(int)reason]);
    }

    public PipelineSnapshot GetSnapshot()
    {
        long dropped = 0;
        var drops = new long[ReasonCount];
        for (int i = 0; i < drops.Length; i++)
        {
            drops[i] = Interlocked.Read(ref _drops[i]);
            dropped += drops[i];
        }

        return new PipelineSnapshot
        {
            PacketsIn = Interlocked.Read(ref _packetsIn),
            PacketsOut = Interlocked.Read(ref _packetsOut),
            BytesIn = Interlocked.Read(ref _bytesIn),
            BytesOut = Interlocked.Read(ref _bytesOut),
            Dropped = dropped,
            Malformed = drops[(int)DropReason.Malformed],
            BadChecksum = drops[(int)DropReason.BadChecksum],
            Fragmented = drops[(int)DropReason.Fragmented],
            Ipv6Disabled = drops[(int)DropReason.Ipv6Disabled],
            Protected = drops[(int)DropReason.Protected],
            UnsupportedProtocol = drops[(int)DropReason.UnsupportedProtocol],
            Icmp = drops[(int)DropReason.Icmp],
            DnsFailed = drops[(int)DropReason.DnsFailed],
            DnsUnavailable = drops[(int)DropReason.DnsUnavailable],
            RouteRejected = drops[(int)DropReason.RouteRejected],
            NoTransport = drops[(int)DropReason.NoTransport],
            DatagramTooLarge = drops[(int)DropReason.DatagramTooLarge],
            NatTableFull = drops[(int)DropReason.NatTableFull],
            TcpUnavailable = drops[(int)DropReason.TcpUnavailable],
            TcpRejected = drops[(int)DropReason.TcpRejected],
            TcpFailed = drops[(int)DropReason.TcpFailed],
            TransportFailed = drops[(int)DropReason.TransportFailed],
            WriteFailed = drops[(int)DropReason.WriteFailed],
            DnsIntercepted = Interlocked.Read(ref _dnsIntercepted),
            DnsReplied = Interlocked.Read(ref _dnsReplied),
            TcpDelegated = Interlocked.Read(ref _tcpDelegated),
            TcpReplyPackets = Interlocked.Read(ref _tcpReplyPackets),
            UdpForwarded = Interlocked.Read(ref _udpForwarded),
            DeviceReadErrors = Interlocked.Read(ref _deviceReadErrors),
        };
    }
}

public sealed class TunPipelineOptions
{
    /// <summary>Read buffer size; must be between 40 and <see cref="IpPacketCodec.MaxPacketLength"/>.</summary>
    public int MaxPacketLength { get; init; } = IpPacketCodec.MaxPacketLength;
    public bool VerifyIpv4HeaderChecksum { get; init; } = true;
    /// <summary>Verify UDP/TCP checksums before routing. Disable only for devices with checksum offload.</summary>
    public bool VerifyTransportChecksums { get; init; } = true;
    /// <summary>IPv6 is off by default; received IPv6 packets are dropped and counted.</summary>
    public bool AllowIpv6 { get; init; }
    /// <summary>Intercept UDP destination port 53 and hand it to <see cref="IDnsInterceptor"/>.</summary>
    public bool InterceptDns { get; init; } = true;
    /// <summary>
    /// Allow loopback, link-local and other non-public destinations to reach the configured direct
    /// transport. Leave false for ordinary client TUNs; only an embedding gateway that already
    /// enforces an explicit destination allowlist should set it.
    /// </summary>
    public bool AllowProtectedDestinations { get; init; }
    /// <summary>Hop limit for synthesized DNS replies.</summary>
    public byte ReplyHopLimit { get; init; } = 64;
    public UdpNatOptions Nat { get; init; } = new();

    internal void Validate()
    {
        if (MaxPacketLength < IpPacketCodec.MinIPv6HeaderLength || MaxPacketLength > IpPacketCodec.MaxPacketLength)
            throw new ArgumentOutOfRangeException(nameof(MaxPacketLength), $"MaxPacketLength must be in {IpPacketCodec.MinIPv6HeaderLength}..{IpPacketCodec.MaxPacketLength}.");
        if (ReplyHopLimit == 0) throw new ArgumentOutOfRangeException(nameof(ReplyHopLimit), "ReplyHopLimit must be 1..255.");
        ArgumentNullException.ThrowIfNull(Nat);
    }
}
