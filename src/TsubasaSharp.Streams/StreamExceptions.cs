namespace TsubasaSharp.Streams;

/// <summary>Base failure for a mux transport fault or exhausted stream resources.</summary>
public class StreamMuxException : IOException
{
    public StreamMuxException(string message) : base(message) { }
    public StreamMuxException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>The local mux has reached MaxStreams or exhausted its stream identifier space.</summary>
public sealed class StreamLimitException : StreamMuxException
{
    public StreamLimitException(string message) : base(message) { }
}

/// <summary>The remote side replied OPEN_REJECT to an OPEN request.</summary>
public sealed class StreamOpenRejectedException : IOException
{
    public StreamOpenRejectedException(uint streamId, string targetHost, int targetPort, StreamRejectReason reason)
        : base($"Remote endpoint rejected stream {streamId} to {targetHost}:{targetPort} ({reason}).")
    {
        StreamId = streamId;
        TargetHost = targetHost;
        TargetPort = targetPort;
        Reason = reason;
    }

    public uint StreamId { get; }
    public string TargetHost { get; }
    public int TargetPort { get; }
    public StreamRejectReason Reason { get; }
}

/// <summary>An outgoing OPEN was not acknowledged before the configured OpenTimeout.</summary>
public sealed class StreamOpenTimeoutException : TimeoutException
{
    public StreamOpenTimeoutException(uint streamId, string targetHost, int targetPort, TimeSpan timeout)
        : base($"Opening stream {streamId} to {targetHost}:{targetPort} timed out after {timeout}.")
    {
        StreamId = streamId;
        TargetHost = targetHost;
        TargetPort = targetPort;
        Timeout = timeout;
    }

    public uint StreamId { get; }
    public string TargetHost { get; }
    public int TargetPort { get; }
    public TimeSpan Timeout { get; }
}

/// <summary>The stream was reset by the peer, by local ResetAsync, or failed because the send callback faulted.</summary>
public sealed class StreamResetException : IOException
{
    public StreamResetException(uint streamId, StreamResetReason reason)
        : base($"Stream {streamId} was reset ({reason}).")
    {
        StreamId = streamId;
        Reason = reason;
    }

    public uint StreamId { get; }
    public StreamResetReason Reason { get; }
}
