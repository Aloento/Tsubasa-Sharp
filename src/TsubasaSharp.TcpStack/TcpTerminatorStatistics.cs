namespace TsubasaSharp.TcpStack;

/// <summary>A consistent-enough point-in-time snapshot of adapter counters.</summary>
/// <remarks>
/// Every counter except <see cref="ActiveConnections"/> is cumulative since construction.
/// Counters are read independently with atomic operations; flows changing state during the
/// read may be reflected in one field but not another.
/// </remarks>
public readonly record struct TcpTerminatorStatistics
{
    /// <summary>Clients returned by the accept loop, including clients rejected by the concurrency limit.</summary>
    public long AcceptedConnections { get; init; }

    /// <summary>Flows currently holding a concurrency slot.</summary>
    public long ActiveConnections { get; init; }

    /// <summary>Flows whose relays reached orderly completion.</summary>
    public long CompletedConnections { get; init; }

    /// <summary>Flows closed for an error, timeout, or cancellation (including disposal).</summary>
    public long FailedConnections { get; init; }

    /// <summary>New clients rejected because the concurrency limit was full.</summary>
    public long RejectedConnections { get; init; }

    /// <summary>Client-to-upstream payload bytes successfully written.</summary>
    public long BytesClientToUpstream { get; init; }

    /// <summary>Upstream-to-client payload bytes successfully written.</summary>
    public long BytesUpstreamToClient { get; init; }

    /// <summary>Emitted packets accepted into the bounded queue.</summary>
    public long EmittedPacketsQueued { get; init; }

    /// <summary>Emitted packets written to the sink.</summary>
    public long EmittedPacketsWritten { get; init; }

    /// <summary>Emitted packets disposed without being written to the sink.</summary>
    public long EmittedPacketsDropped { get; init; }

    /// <summary>Emitted packets dropped because the queue packet or byte limit was full.</summary>
    public long EmittedOverflowDrops { get; init; }

    /// <summary>Emitted packets dropped because the terminator was stopping or already disposed.</summary>
    public long EmittedPacketsDroppedAfterStop { get; init; }

    /// <summary>Emitted packets dropped because the sink threw while writing them.</summary>
    public long EmittedWriteFailures { get; init; }

    /// <summary>Unexpected errors that ended the emit-writer task.</summary>
    public long EmitWriterErrors { get; init; }

    /// <summary>Errors that ended the accept-loop task.</summary>
    public long AcceptLoopErrors { get; init; }

    /// <summary>Exceptions thrown by connection handlers (including null returns and the client stream).</summary>
    public long HandlerExceptions { get; init; }

    /// <summary>Handler calls that did not return an upstream stream before the handler timeout.</summary>
    public long HandlerTimeouts { get; init; }

    /// <summary>Relay read/write/flush failures, plus cleanup failures. Cancellation is not counted.</summary>
    public long RelayErrors { get; init; }

    /// <summary>TCP packets parsed and handed to the VpnHood stack.</summary>
    public long TcpPacketsProcessed { get; init; }

    /// <summary>Inputs ignored because parsing showed they were not TCP.</summary>
    public long NonTcpPacketsIgnored { get; init; }

    /// <summary>Inputs ignored because the VpnHood packet parser rejected them.</summary>
    public long InvalidPacketsIgnored { get; init; }

    /// <summary>TCP packets for which VpnHood threw during ProcessIncoming; isolated from the pipeline.</summary>
    public long StackProcessingErrors { get; init; }

    /// <summary>Inputs ignored because the terminator was already disposed.</summary>
    public long PacketsAfterDispose { get; init; }
}
