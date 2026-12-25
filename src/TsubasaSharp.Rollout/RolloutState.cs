namespace TsubasaSharp.Rollout;

/// <summary>
/// The durable rollout ledger. <see cref="ActiveReleaseId"/> and <see cref="PreviousReleaseId"/> identify directories
/// below <see cref="RolloutLayout.ReleasesDirectory"/>. While a transaction is in flight the active pointer includes a
/// <see cref="PendingTransactionId"/> that ties it to the journal; recovery rolls such a switch back until it is committed.
/// </summary>
public sealed record RolloutState
{
    public static RolloutState Empty { get; } = new();

    public string? ActiveReleaseId { get; init; }

    public string? ActiveVersion { get; init; }

    public string? ActiveSha256 { get; init; }

    /// <summary>The release that <see cref="RolloutOrchestrator.RollbackAsync"/> would restore, if any.</summary>
    public string? PreviousReleaseId { get; init; }

    public string? PreviousVersion { get; init; }

    public string? PreviousSha256 { get; init; }

    /// <summary>The backup directory holding the known-good payload of the previous release.</summary>
    public string? PreviousBackupId { get; init; }

    /// <summary>Non-null while the active pointer belongs to an uncommitted transaction.</summary>
    public string? PendingTransactionId { get; init; }

    /// <summary>Monotonically increasing counter advanced by every pointer write.</summary>
    public long Generation { get; init; }

    public DateTimeOffset UpdatedAt { get; init; }
}

/// <summary>Raised when the rollout ledger, journal, backup metadata or a payload is malformed or inconsistent.</summary>
public sealed class RolloutStateException : Exception
{
    public RolloutStateException(string message)
        : base(message)
    {
    }

    public RolloutStateException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
