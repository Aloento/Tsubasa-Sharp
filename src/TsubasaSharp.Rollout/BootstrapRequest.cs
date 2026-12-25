namespace TsubasaSharp.Rollout;

/// <summary>Initializes an empty rollout layout from an existing installed payload directory.</summary>
public sealed record BootstrapRequest
{
    /// <summary>The installed release version as a strict SemVer 2.0.0 string. Build metadata is preserved in the ledger and ignored in the release id.</summary>
    public required string Version { get; init; }

    /// <summary>
    /// Path (absolute, or relative to the current working directory) of the directory that contains the installed payload.
    /// The bootstrap trusts this directory as the local trust root: it is not signature- or archive-verified. It must exist,
    /// must not be a link or contain links/reparse points, and must be disjoint from the rollout root directory.
    /// </summary>
    public required string PayloadDirectory { get; init; }
}
