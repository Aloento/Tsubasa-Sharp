using System.Reflection;

namespace TsubasaSharp.Update;

/// <summary>Result categories of an update check. Only Available should lead to a download prompt.</summary>
public enum UpdateCheckStatus
{
    UpToDate,
    Available,
    NoReleaseForPlatform,
    Error,
}

/// <summary>Stable error categories carried by an Error update check result.</summary>
public enum UpdateCheckError
{
    None,
    InvalidCurrentVersion,
    InvalidFeed,
    FeedTooLarge,
    InvalidSignature,
    UnknownSigningKey,
    UnsupportedSignatureAlgorithm,
    InsecureUri,
    RedirectRejected,
    HttpError,
    Timeout,
    NetworkError,
    MinimumVersionNotMet,
    FeedNotConfigured,
    InvalidChannel,
    InvalidFeedUrl,
    ChannelMismatch,
    InternalError,
}

/// <summary>Result of a single update check. Error messages are fixed, sanitized templates; feed bodies are never echoed.</summary>
public sealed record UpdateCheckResult
{
    public required UpdateCheckStatus Status { get; init; }
    public required string CurrentVersion { get; init; }
    public UpdatePlatform? Platform { get; init; }
    public UpdateSemanticVersion? LatestVersion { get; init; }
    /// <summary>The verified feed, available for Available, UpToDate and verified NoReleaseForPlatform outcomes.</summary>
    public VerifiedUpdateFeed? Feed { get; init; }
    /// <summary>The selected compatible asset, when one exists (including when already up to date).</summary>
    public VerifiedUpdateAsset? Asset { get; init; }
    public UpdateCheckError Error { get; init; }
    public string? Message { get; init; }
}

/// <summary>Inputs for <see cref="UpdateChecker"/>. All compatibility inputs can be overridden for tests or non-default channels.</summary>
public sealed record UpdateCheckerOptions
{
    /// <summary>Absolute logical feed location requested by the client. Relative assets resolve against this location, not a redirect target.</summary>
    public required Uri FeedUri { get; init; }

    /// <summary>Current version override. When null the version is read from ProductAssembly or the entry assembly.</summary>
    public string? CurrentVersion { get; init; }

    /// <summary>Assembly used for version fallback when CurrentVersion is null. Defaults to the entry assembly.</summary>
    public Assembly? ProductAssembly { get; init; }

    /// <summary>Target platform override. Defaults to RuntimeInformation-based host detection.</summary>
    public UpdatePlatform? Platform { get; init; }

    /// <summary>Asset kind override. CLI callers should pass Cli. Defaults to a platform-specific preference order.</summary>
    public UpdateAssetKind? AssetKind { get; init; }

    /// <summary>Runtime identifier override for non-Android targets (for example win-x64). Defaults to host detection.</summary>
    public string? RuntimeIdentifier { get; init; }

    /// <summary>Android ABI host override. Defaults to the current process architecture's ABI.</summary>
    public IReadOnlyList<string>? AndroidAbis { get; init; }

    public UpdateTrustStore TrustStore { get; init; } = UpdateTrustStore.Default;

    /// <summary>
    /// Optional in-memory feed fetch seam, mainly for tests or callers with their own transport. It receives the
    /// original feed URI and a linked timeout token and must return the raw UTF-8 feed bytes; it is subject to the
    /// same byte cap and signature/schema checks as the built-in HTTP transport.
    /// </summary>
    public Func<Uri, CancellationToken, Task<byte[]>>? FeedFetch { get; init; }

    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Maximum number of manual redirects to follow for the feed; zero rejects all redirects.</summary>
    public int MaxRedirects { get; init; } = 5;

    /// <summary>Maximum accepted feed bytes; may be lowered but not raised above UpdateLimits.MaxFeedBytes.</summary>
    public int MaxFeedBytes { get; init; } = UpdateLimits.MaxFeedBytes;

    /// <summary>Explicit test-only opt-in to plain HTTP loopback feed URLs. Never enables non-loopback HTTP or HTTPS downgrades.</summary>
    public bool AllowInsecureLoopbackForTests { get; init; }
}
