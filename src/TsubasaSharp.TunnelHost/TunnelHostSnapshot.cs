using TsubasaSharp.Tun.Runtime;

namespace TsubasaSharp.TunnelHost;

/// <summary>Lifecycle state of one <see cref="TunnelHost"/>.</summary>
public enum TunnelHostState
{
    /// <summary>No host-owned device or OS state is active.</summary>
    Stopped = 0,
    Starting,
    Running,
    Stopping,
    /// <summary>The data plane exited unexpectedly; the host attempted teardown (see the error fields).</summary>
    Degraded,
    /// <summary>Startup was refused or teardown failed. Pending OS state must be recovered before reuse.</summary>
    Blocked,
}

/// <summary>Severity of a bounded host log entry.</summary>
public enum TunnelHostLogLevel
{
    Debug = 0,
    Info,
    Warning,
    Error,
}

/// <summary>One bounded, metadata-only host log entry. It never contains rule text, keys or payloads.</summary>
public readonly record struct TunnelHostLogEntry(
    long Sequence,
    DateTimeOffset TimestampUtc,
    TunnelHostLogLevel Level,
    string Code,
    string Message);

/// <summary>Point-in-time bounded snapshot of the TUN host and its current data plane.</summary>
public readonly record struct TunnelHostSnapshot
{
    public TunnelHostState State { get; init; }
    public string InterfaceName { get; init; }
    public string? PlatformId { get; init; }
    public string JournalPath { get; init; }
    public bool JournalPresent { get; init; }
    public bool OsStateApplied { get; init; }
    public bool DataPlaneStarted { get; init; }
    /// <summary>True when the current session composed direct sockets with an active socket protector.</summary>
    public bool SocketProtectionActive { get; init; }
    public bool DataPlaneCompleted { get; init; }
    public bool PendingRestore { get; init; }
    public TunnelHostErrorCode? LastErrorCode { get; init; }
    public string? LastError { get; init; }
    public long Generation { get; init; }
    public long RecoveryCount { get; init; }
    public long RollbackCount { get; init; }
    public DateTimeOffset TransitionedAtUtc { get; init; }
    public TunDataPlaneSnapshot DataPlane { get; init; }
}
