namespace TsubasaSharp.Rollout;

/// <summary>A release that can be handed to a service manager or launcher.</summary>
public sealed record ReleaseTarget
{
    public required string ReleaseId { get; init; }

    public required SemanticVersion Version { get; init; }

    public required string Sha256 { get; init; }

    /// <summary>The absolute payload directory of the release (for an upgrade, where it will be installed).</summary>
    public required string PayloadDirectory { get; init; }

    /// <summary>The absolute local artifact path; only set for upgrade targets.</summary>
    public string? ArtifactPath { get; init; }

    /// <summary>The verified manifest; only set for upgrade targets.</summary>
    public VerifiedReleaseManifest? VerifiedManifest { get; init; }
}

/// <summary>Passed to <see cref="IRolloutPlatform.PreflightAsync"/> before any file or service is touched.</summary>
public sealed record RolloutPreflightContext
{
    public required RolloutOperationKind Operation { get; init; }

    public required RolloutLayout Layout { get; init; }

    public required RolloutState State { get; init; }

    public required ReleaseTarget Target { get; init; }
}

/// <summary>Passed to <see cref="IRolloutPlatform.DrainAsync"/> after the backup and journal are safely written.</summary>
public sealed record RolloutDrainContext
{
    public required RolloutOperationKind Operation { get; init; }

    public required RolloutLayout Layout { get; init; }

    public required RolloutState State { get; init; }

    public required ReleaseTarget Target { get; init; }
}

/// <summary>Passed to <see cref="IRolloutPlatform.StartAsync"/>.</summary>
public sealed record RolloutStartContext
{
    public required RolloutOperationKind Operation { get; init; }

    public required RolloutLayout Layout { get; init; }

    public required ReleaseTarget Target { get; init; }

    /// <summary>True when the release is started to restore service after a failure or interrupted transaction.</summary>
    public required bool IsRecovery { get; init; }
}

/// <summary>Passed to <see cref="IRolloutPlatform.HealthCheckAsync"/>.</summary>
public sealed record RolloutHealthContext
{
    public required RolloutOperationKind Operation { get; init; }

    public required RolloutLayout Layout { get; init; }

    public required ReleaseTarget Target { get; init; }

    /// <summary>True when the health check verifies a release started to restore service after a failure.</summary>
    public required bool IsRecovery { get; init; }
}

public sealed record RolloutPreflightDecision
{
    public required bool Allowed { get; init; }

    public string? Reason { get; init; }

    public static RolloutPreflightDecision Allow { get; } = new() { Allowed = true };

    public static RolloutPreflightDecision Reject(string reason) => new() { Allowed = false, Reason = reason };
}

public sealed record RolloutHealthDecision
{
    public required bool IsHealthy { get; init; }

    public string? Detail { get; init; }

    public static RolloutHealthDecision Ok { get; } = new() { IsHealthy = true };

    public static RolloutHealthDecision Unhealthy(string? detail = null) => new() { IsHealthy = false, Detail = detail };
}

/// <summary>
/// The platform/service seam. All callbacks may be asynchronous. Implementations must not assume the library
/// runs as root and must not depend on real services in tests.
/// </summary>
public interface IRolloutPlatform
{
    /// <summary>Checks installation-specific preconditions (disk space, permissions, service manager availability). Return <see cref="RolloutPreflightDecision.Reject"/> to abort before anything is changed.</summary>
    Task<RolloutPreflightDecision> PreflightAsync(RolloutPreflightContext context, CancellationToken cancellationToken);

    /// <summary>Stops/drains the currently running service. Must be idempotent: draining when nothing is running succeeds. If this throws or its token is cancelled, the library does not switch releases and attempts to restart the recorded active release.</summary>
    Task DrainAsync(RolloutDrainContext context, CancellationToken cancellationToken);

    /// <summary>Starts the given release. Must be idempotent (starting an already running release is not an error). Health is checked separately. The library passes <see cref="CancellationToken.None"/> because starting happens only after draining succeeded.</summary>
    Task StartAsync(RolloutStartContext context, CancellationToken cancellationToken);

    /// <summary>Verifies that the running release is healthy (for example a local handshake and one data round-trip). The library passes <see cref="CancellationToken.None"/>.</summary>
    Task<RolloutHealthDecision> HealthCheckAsync(RolloutHealthContext context, CancellationToken cancellationToken);
}

/// <summary>An offline upgrade request: a local manifest file plus the directory that contains the relative artifact path named by the manifest.</summary>
public sealed record UpgradeRequest
{
    public required string ManifestFilePath { get; init; }

    public required string ArtifactDirectory { get; init; }
}
