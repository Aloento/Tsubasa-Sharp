namespace TsubasaSharp.UpstreamStreams;

/// <summary>
/// Configuration for one upstream stream connection. Local defaults are a 32 MiB stream
/// window, 64 MiB connection window, 32 MiB application send buffer, 1200-byte packets, and
/// 4096 streams. These are local policy and are negotiated on the wire through MAXDATA/WINDOWS;
/// they do not advertise a new capability. Buffers grow on demand rather than preallocating
/// the whole window per stream.
/// </summary>
public sealed class StreamConnectionOptions
{
    public bool IsClient { get; init; } = true;
    public ulong StreamWindow { get; init; } = StreamProtocol.DefaultStreamWindow;
    public ulong ConnectionWindow { get; init; } = StreamProtocol.DefaultConnectionWindow;
    public int MaxPacketSize { get; init; } = StreamProtocol.DefaultMaxPacketSize;
    public int MaxStreams { get; init; } = StreamProtocol.DefaultMaxStreams;
    public int SendBuffer { get; init; } = StreamProtocol.DefaultSendBuffer;
    public int RetransmitMilliseconds { get; init; } = 200;

    /// <summary>
    /// True when the peer negotiated Cap312 and reads the latest compact stream-layer forms:
    /// LAST/MEMBER tails, LREPAIR, brief member/repair forms, and extended TALLY trail reports.
    /// The caller derives this from the session's negotiated capabilities; it is not advertised here.
    /// </summary>
    public bool Reads312 { get; init; }

    /// <summary>
    /// True when the peer reads the Cap310 report extensions (AGAIN). Cap312 implies this.
    /// The caller derives this from the session's negotiated capabilities.
    /// </summary>
    public bool Reads310 { get; init; }

    /// <summary>Optional monotonic millisecond clock (defaults to Environment.TickCount64); used by Tick to age unacknowledged packets.</summary>
    public Func<long>? NowMilliseconds { get; init; }

    /// <summary>
    /// Optional send scheduler supplied for this connection. The default is a bounded latency-first
    /// scheduler. Do not share a scheduler instance between connections if their path ids are unrelated.
    /// </summary>
    public IStreamSendScheduler? SendScheduler { get; init; }

    internal void Validate()
    {
        if (StreamWindow == 0) throw new ArgumentOutOfRangeException(nameof(StreamWindow), "the stream window must be positive");
        if (ConnectionWindow == 0) throw new ArgumentOutOfRangeException(nameof(ConnectionWindow), "the connection window must be positive");
        if (MaxPacketSize < 128 || MaxPacketSize > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(MaxPacketSize), "packet size must be in 128..65535");
        if (MaxStreams < 1) throw new ArgumentOutOfRangeException(nameof(MaxStreams), "at least one stream must be allowed");
        if (SendBuffer < 1) throw new ArgumentOutOfRangeException(nameof(SendBuffer), "the send buffer must be positive");
        if (RetransmitMilliseconds < 1) throw new ArgumentOutOfRangeException(nameof(RetransmitMilliseconds), "the retransmit interval must be positive");
    }
}
