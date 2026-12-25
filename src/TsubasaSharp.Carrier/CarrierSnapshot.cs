namespace TsubasaSharp.Carrier;

/// <summary>Public stage of the coordinator. Steady/Probing/Trial/Confirm are the running selector phases.</summary>
public enum CarrierStage
{
    /// <summary>Not started, or stopped after cleanup.</summary>
    Stopped = 0,

    /// <summary>Initial carrier selection is in progress.</summary>
    Starting = 1,

    /// <summary>Running on <see cref="CarrierSnapshot.ActiveCarrier"/> with no pending selector experiment.</summary>
    Steady = 2,

    /// <summary>Auto mode is probing the candidate (fake-TCP) for reachability.</summary>
    Probing = 3,

    /// <summary>Auto mode is trialing the newly activated carrier for at least four better ticks.</summary>
    Trial = 4,

    /// <summary>Auto mode is back on the kept carrier, confirming that the trial wire is clearly better.</summary>
    Confirm = 5,

    /// <summary>A carrier switch (or rollback/recovery switch) is being executed by the switch executor.</summary>
    Switching = 6,

    /// <summary>Fail-closed: no carrier is usable. Traffic must be rejected until a carrier is recovered.</summary>
    Blocked = 7,

    /// <summary>Shutdown cleanup is in progress.</summary>
    Stopping = 8,
}

/// <summary>Why the coordinator is fail-closed, or <see cref="None"/> when it is not Blocked.</summary>
public enum CarrierBlockReason
{
    None = 0,

    /// <summary>fake-TCP is not supported on this platform or lacks privilege, so it cannot be used at all.</summary>
    FakeTcpUnsupported = 1,

    /// <summary>A fixed-mode coordinator observed its configured carrier go silent.</summary>
    ConfiguredCarrierUnavailable = 2,

    /// <summary>Auto mode has no usable carrier: the current carrier is silent and the alternative probe failed or was refused.</summary>
    AllCarriersUnavailable = 3,

    /// <summary>The switch executor failed and the previous carrier was not available to roll back to.</summary>
    SwitchFailed = 4,

    /// <summary>The switch executor failed and the explicit rollback switch also failed.</summary>
    RollbackFailed = 5,

    /// <summary>The initial switch at start-up failed.</summary>
    InitialSwitchFailed = 6,

    /// <summary>An injected port failed (for example sampling threw), so the coordinator cannot prove a carrier is usable.</summary>
    PortFailure = 7,
}

/// <summary>Kind of a meaningful coordinator decision recorded in <see cref="CarrierSnapshot.LastDecision"/>.</summary>
public enum CarrierDecisionKind
{
    None = 0,

    /// <summary>Initial carrier activation succeeded.</summary>
    Start = 1,

    /// <summary>The coordinator decided to keep the current carrier (after a probe, trial confirmation or backoff).</summary>
    Keep = 2,

    /// <summary>A fake-TCP probe was started for the candidate.</summary>
    Probe = 3,

    /// <summary>A carrier switch succeeded.</summary>
    Switch = 4,

    /// <summary>A switch failed and the coordinator rolled back to the previous carrier.</summary>
    Rollback = 5,

    /// <summary>No carrier is usable; the coordinator entered Blocked (fail-closed).</summary>
    Block = 6,

    /// <summary>The coordinator left Blocked after a recovery switch succeeded.</summary>
    Recover = 7,

    /// <summary>The coordinator was stopped.</summary>
    Stop = 8,
}

/// <summary>Latest observation window applied to the selector.</summary>
/// <param name="Carrier">Carrier the sample described (active carrier, or recovery candidate while Blocked).</param>
/// <param name="DeliveredBytesDelta">Application bytes delivered during that window.</param>
/// <param name="RttNanoseconds">RTT in nanoseconds; 0 means unmeasured.</param>
/// <param name="Lossy">Whether the window was reported lossy.</param>
/// <param name="Silent">Whether the sampled carrier was reported silent.</param>
/// <param name="ProbeUp">Whether a candidate probe was reported up in that window.</param>
public readonly record struct CarrierMeasurement(
    CarrierKind Carrier,
    ulong DeliveredBytesDelta,
    long RttNanoseconds,
    bool Lossy,
    bool Silent,
    bool ProbeUp);

/// <summary>One recorded coordinator decision with the carriers involved.</summary>
/// <param name="Sequence">Monotonically increasing decision sequence for the coordinator lifetime.</param>
/// <param name="Timestamp">Virtual/UTC time from the injected <see cref="TimeProvider"/>.</param>
/// <param name="Kind">Decision category.</param>
/// <param name="From">Carrier the decision started from: left carrier, failed target for rollback, or null.</param>
/// <param name="To">Resulting carrier, or null when blocked/stopped.</param>
/// <param name="Reason">Human-readable explanation for status/doctor display.</param>
public sealed record CarrierDecision(
    long Sequence,
    DateTimeOffset Timestamp,
    CarrierDecisionKind Kind,
    CarrierKind? From,
    CarrierKind? To,
    string Reason);

/// <summary>
/// Immutable view of the coordinator. <see cref="Revision"/> increases for every published
/// snapshot so consumers can discard out-of-order updates, and <see cref="BlockReason"/> is only
/// populated while <see cref="Stage"/> is <see cref="CarrierStage.Blocked"/>.
/// </summary>
/// <param name="Revision">Monotonically increasing snapshot revision.</param>
/// <param name="Stage">Lifecycle/selector stage.</param>
/// <param name="Mode">Carrier policy selected at construction.</param>
/// <param name="FakeTcpSupported">Platform/privilege capability supplied at construction.</param>
/// <param name="ActiveCarrier">Carrier confirmed by the executor; null while starting, blocked, stopping or stopped.</param>
/// <param name="TargetCarrier">Carrier being probed, trialed, confirmed or switched to; null otherwise.</param>
/// <param name="BlockReason">Fail-closed reason while Blocked; <see cref="CarrierBlockReason.None"/> otherwise.</param>
/// <param name="BlockDetail">Detailed fail-closed explanation while Blocked; null otherwise.</param>
/// <param name="LastMeasurement">Latest observation window, or null before the first sample.</param>
/// <param name="LastDecision">Most recent meaningful decision, or null before the first one.</param>
/// <param name="LastError">Most recent injected-port error text; cleared at start and by successful recovery.</param>
/// <param name="TickCount">Number of decision ticks performed in the current run.</param>
/// <param name="UpdatedAt">Time this snapshot was built from the injected <see cref="TimeProvider"/>.</param>
public sealed record CarrierSnapshot(
    long Revision,
    CarrierStage Stage,
    CarrierSelectionMode Mode,
    bool FakeTcpSupported,
    CarrierKind? ActiveCarrier,
    CarrierKind? TargetCarrier,
    CarrierBlockReason BlockReason,
    string? BlockDetail,
    CarrierMeasurement? LastMeasurement,
    CarrierDecision? LastDecision,
    string? LastError,
    long TickCount,
    DateTimeOffset UpdatedAt)
{
    /// <summary>True while the coordinator is fail-closed (no usable carrier).</summary>
    public bool IsBlocked => Stage == CarrierStage.Blocked;
}
