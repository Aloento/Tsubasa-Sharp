namespace TsubasaSharp.Streams;

internal enum StreamState : byte
{
    Opening,
    AwaitingAccept,
    AwaitingDecision,
    Accepted,
    Closing,
    Completed,
    Reset,
}

/// <summary>Which side of a mux this endpoint is. Client-opened stream IDs are odd; server-opened IDs are even.</summary>
public enum StreamMuxRole
{
    Client = 0,
    Server = 1,
}

/// <summary>Reason carried by OPEN_REJECT. Unknown wire values decode as <see cref="Other"/>.</summary>
public enum StreamRejectReason : byte
{
    Refused = 1,
    HostUnreachable = 2,
    ServerBusy = 3,
    TooManyStreams = 4,
    InvalidTarget = 5,
    UnknownStream = 254,
    Other = 255,
}

/// <summary>Reason carried by RESET. Unknown wire values decode as <see cref="Other"/>.</summary>
public enum StreamResetReason : byte
{
    Cancelled = 1,
    Disposed = 2,
    ProtocolError = 3,
    UnknownStream = 4,
    ReceiveWindowExceeded = 5,
    InternalError = 6,
    Other = 255,
}

/// <summary>A snapshot of one stream's data-plane counters (control packets are not counted).</summary>
/// <param name="BytesSent">Unique application payload bytes transmitted at least once.</param>
/// <param name="BytesReceived">Unique in-window payload bytes accepted for delivery.</param>
/// <param name="PacketsSent">DATA packets emitted, including retransmissions.</param>
/// <param name="PacketsReceived">Valid DATA/FIN packets observed for this stream, including duplicates.</param>
/// <param name="Retransmits">DATA/FIN retransmissions emitted.</param>
public readonly record struct StreamStatistics(
    long BytesSent,
    long BytesReceived,
    long PacketsSent,
    long PacketsReceived,
    long Retransmits);

/// <summary>Options for a <see cref="StreamMux"/>. Instances are treated as immutable after construction.</summary>
public sealed class StreamMuxOptions
{
    /// <summary>Client streams use odd IDs and accept server-even IDs; server is the reverse.</summary>
    public StreamMuxRole Role { get; init; } = StreamMuxRole.Client;

    /// <summary>Maximum encoded TSMS packet bytes handed to the tunnel, including the 14-byte header.</summary>
    public int MaxPacketBytes { get; init; } = StreamMux.DefaultMaxPacketBytes;

    /// <summary>Maximum unacknowledged/unreleased chunks the sender may put in flight per stream (1..256).</summary>
    public int WindowChunks { get; init; } = 64;

    /// <summary>Maximum application payload bytes buffered per stream until acknowledged (at least one chunk).</summary>
    public int MaxSendBufferBytes { get; init; } = 256 * 1024;

    /// <summary>Maximum number of live/pending/closing streams in this mux (1..1024).</summary>
    public int MaxStreams { get; init; } = 64;

    /// <summary>Maximum received OPEN requests waiting for AcceptStreamAsync (1..MaxStreams).</summary>
    public int MaxPendingAccepts { get; init; } = 16;

    /// <summary>Initial retransmission timeout for OPEN and DATA/FIN chunks.</summary>
    public TimeSpan RetransmitTimeout { get; init; } = TimeSpan.FromMilliseconds(200);

    /// <summary>Upper bound of exponential retransmission backoff.</summary>
    public TimeSpan MaxRetransmitTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Period of the single background maintenance timer.</summary>
    public TimeSpan TickInterval { get; init; } = TimeSpan.FromMilliseconds(20);

    /// <summary>Time an outgoing OPEN may wait for OPEN_ACK/OPEN_REJECT. InfiniteTimeSpan disables it.</summary>
    public TimeSpan OpenTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Time source for timers and retransmission timestamps; injectable for deterministic tests.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}
