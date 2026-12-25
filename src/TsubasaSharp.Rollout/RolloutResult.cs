namespace TsubasaSharp.Rollout;

public enum RolloutOperationKind
{
    Upgrade,
    Rollback,
    Recover,
    // Appended to keep the numeric values of the existing members stable.
    Bootstrap,
}

public enum RolloutStatus
{
    /// <summary>The requested target release is active and passed its health check.</summary>
    Succeeded,

    /// <summary>An upgrade target with the same version and artifact digest is already active, or a bootstrap found an initialized layout; nothing was overwritten.</summary>
    AlreadyActive,

    /// <summary>The operation failed before activation; the active pointer was not switched.</summary>
    Failed,

    /// <summary>Activation failed after the service was drained; the previous release was restored from backup, restarted and passed its health check.</summary>
    RolledBack,

    /// <summary>An upgrade or explicit rollback failed and the prior release could not be restored to a healthy state. Inspect <see cref="RolloutResult.Recovery"/> and <see cref="RolloutResult.State"/>.</summary>
    RollbackFailed,

    /// <summary>The operation was cancelled before activation; the active pointer was not switched.</summary>
    Cancelled,
}

public enum RolloutStage
{
    Preflight,
    Verify,
    Extract,
    Backup,
    Journal,
    Drain,
    Switch,
    Start,
    HealthCheck,
    Commit,
    Recovery,
}

public enum RolloutFailureCode
{
    OperationInProgress,
    StateCorrupt,
    NoActiveRelease,
    ActivePayloadMissing,
    ManifestRejected,
    ManifestTooLarge,
    ManifestUnreadable,
    RuntimeMismatch,
    VersionConflict,
    DowngradeRefused,
    MinimumVersionNotSatisfied,
    PreflightRejected,
    PreflightFailed,
    ArtifactUnavailable,
    ArtifactHashMismatch,
    ArtifactFormatUnsupported,
    ArchiveUnsafeEntry,
    ArchiveLimitExceeded,
    ArchiveCorrupt,
    RequiredPayloadMissing,
    ExtractFailed,
    BackupFailed,
    JournalWriteFailed,
    DrainFailed,
    SwitchFailed,
    StartFailed,
    HealthCheckFailed,
    CommitFailed,
    NoPreviousRelease,
    BackupMissing,
    BackupCorrupt,
    Cancelled,
    RecoveryFailed,
    /// <summary>A bootstrap version was not a strict SemVer 2.0.0 string.</summary>
    InvalidVersion,
    /// <summary>A bootstrap found an interrupted transaction journal; run recovery before bootstrapping.</summary>
    RecoveryRequired,
    /// <summary>An installed bootstrap payload directory is a link, or the payload contains a symbolic link, junction, other reparse point or an unsafe path.</summary>
    PayloadUnsafe,
    /// <summary>An installed bootstrap payload directory is missing, unreadable, overlaps the rollout root or otherwise cannot be used.</summary>
    PayloadInvalid,
}

public enum RecoveryOutcome
{
    Restored,
    Failed,
}

/// <summary>Describes an attempt to bring a release back to a serving state.</summary>
public sealed record RecoveryReport
{
    public required RecoveryOutcome Outcome { get; init; }

    public string? ReleaseId { get; init; }

    public string? Version { get; init; }

    public string? Detail { get; init; }
}

/// <summary>The structured outcome of an upgrade, rollback or recovery operation.</summary>
public sealed record RolloutResult
{
    public required RolloutOperationKind Operation { get; init; }

    public required RolloutStatus Status { get; init; }

    /// <summary>The step that failed, or the step whose success could not be completed; null on success.</summary>
    public RolloutStage? FailedStage { get; init; }

    public RolloutFailureCode? FailureCode { get; init; }

    /// <summary>The precise manifest verification error when <see cref="FailureCode"/> is <see cref="RolloutFailureCode.ManifestRejected"/>.</summary>
    public ReleaseManifestError? ManifestError { get; init; }

    /// <summary>A human-readable explanation. Do not parse this text; use the structured fields.</summary>
    public string? Detail { get; init; }

    public string? TargetReleaseId { get; init; }

    public string? TargetVersion { get; init; }

    /// <summary>The rollout ledger as observed after the operation finished.</summary>
    public required RolloutState State { get; init; }

    /// <summary>Set when the library attempted to restore or restart a release; null when no such attempt was made.</summary>
    public RecoveryReport? Recovery { get; init; }

    /// <summary>Non-fatal cleanup or finalization problems.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    public bool IsSuccess => Status is RolloutStatus.Succeeded or RolloutStatus.AlreadyActive;
}
