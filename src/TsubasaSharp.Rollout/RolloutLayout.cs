namespace TsubasaSharp.Rollout;

/// <summary>
/// Describes where rollout data lives. The root is injected by the host; every other location is derived from it.
/// Active payloads are selected through the atomic pointer in <see cref="StateFilePath"/>; the payload directory
/// of the active release is <c>releases/&lt;releaseId&gt;</c>. The state and all release directories must be on the same
/// filesystem for activation to be atomic.
/// </summary>
public sealed class RolloutLayout
{
    public RolloutLayout(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        RootDirectory = Path.GetFullPath(rootDirectory);
    }

    public string RootDirectory { get; }

    /// <summary>The atomic pointer and ledger. Replacing this file activates a release.</summary>
    public string StateFilePath => Path.Combine(RootDirectory, "state.json");

    /// <summary>The journal that records an in-flight transaction until it is committed or rolled back.</summary>
    public string TransactionFilePath => Path.Combine(RootDirectory, "transaction.json");

    public string LockFilePath => Path.Combine(RootDirectory, ".rollout.lock");

    public string ReleasesDirectory => Path.Combine(RootDirectory, "releases");

    public string StagingDirectory => Path.Combine(RootDirectory, "staging");

    public string BackupsDirectory => Path.Combine(RootDirectory, "backups");

    /// <summary>Returns the directory that holds the payload of a release id.</summary>
    public string GetReleaseDirectory(string releaseId)
    {
        if (!PathRules.IsSafeId(releaseId))
        {
            throw new ArgumentException("The release id is not a safe path segment.", nameof(releaseId));
        }

        return Path.Combine(ReleasesDirectory, releaseId);
    }

    /// <summary>Returns the directory that holds a backup and its metadata.</summary>
    public string GetBackupDirectory(string backupId)
    {
        if (!PathRules.IsSafeId(backupId))
        {
            throw new ArgumentException("The backup id is not a safe path segment.", nameof(backupId));
        }

        return Path.Combine(BackupsDirectory, backupId);
    }

    public override string ToString() => RootDirectory;
}
