namespace TsubasaSharp.UpstreamStreams;

/// <summary>Malformed stream-layer bytes. Messages follow upstream internal/stream error strings.</summary>
public sealed class StreamWireException : Exception
{
    public StreamWireException(string message) : base(message) { }
}

/// <summary>A stream was reset by this end or by the peer.</summary>
public sealed class StreamResetException : IOException
{
    public StreamResetException(byte code) : base($"stream reset (code {code})") { Code = code; }
    public byte Code { get; }
}

/// <summary>The stream connection was closed locally or by a peer GONE report.</summary>
public sealed class StreamConnectionClosedException : IOException
{
    public StreamConnectionClosedException() : base("stream connection is closed") { }
}
