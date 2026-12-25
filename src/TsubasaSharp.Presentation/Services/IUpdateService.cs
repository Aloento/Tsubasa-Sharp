namespace TsubasaSharp.Presentation;

/// <summary>Outcome of a signed update-feed check, reduced to what the settings UI may show.</summary>
public enum UpdateUiCheckStatus
{
    UpToDate,
    Available,
    NoReleaseForPlatform,
    Error,
}

/// <summary>Outcome of a verified download/staging attempt. Only Staged means a file is ready.</summary>
public enum UpdateUiStageStatus
{
    Staged,
    UpToDate,
    NoReleaseForPlatform,
    Error,
}

/// <summary>Fixed, privacy-safe failure categories. Services never return exception text or feed bodies.</summary>
public enum UpdateServiceError
{
    None,
    NotConfigured,
    InvalidConfiguration,
    ChannelMismatch,
    ChannelRequiresFeed,
    InvalidFeed,
    SignatureRejected,
    InsecureTransport,
    HttpError,
    Timeout,
    NetworkError,
    MinimumVersionNotMet,
    DownloadRejected,
    DownloadFailed,
    Cancelled,
    Unexpected,
}

/// <summary>Verified check result. Versions are safe display text (validated SemVer), never feed markup or descriptions.</summary>
public sealed record UpdateCheckInfo
{
    public required UpdateUiCheckStatus Status { get; init; }
    public string? CurrentVersion { get; init; }
    public string? LatestVersion { get; init; }
    public UpdateServiceError Error { get; init; } = UpdateServiceError.None;
}

/// <summary>Verified staging result. The UI shows status and versions, and a local path only for a staged archive.</summary>
public sealed record UpdateStageInfo
{
    public required UpdateUiStageStatus Status { get; init; }
    public string? CurrentVersion { get; init; }
    public string? LatestVersion { get; init; }
    public UpdateServiceError Error { get; init; } = UpdateServiceError.None;

    /// <summary>
    /// Absolute path to the verified staged archive when Status is Staged. This is a user-local display value:
    /// never log it or put it into localized error text. Null when no staged asset is available.
    /// </summary>
    public string? StagedPath { get; init; }
}

/// <summary>Bounded progress from the downloader. Percent is clamped to 0..100.</summary>
public sealed record UpdateDownloadProgressInfo(long BytesReceived, long TotalBytes)
{
    public double Percent
    {
        get
        {
            if (TotalBytes <= 0 || BytesReceived <= 0)
                return 0;
            if (BytesReceived >= TotalBytes)
                return 100;
            return Math.Clamp(BytesReceived * 100.0 / TotalBytes, 0, 100);
        }
    }
}

/// <summary>
/// Effective desktop feed configuration. Non-default channels have no built-in feed URL: they require an explicit
/// configured URL so a beta/nightly channel can never silently point at the stable release feed.
/// </summary>
public sealed record UpdateFeedConfiguration
{
    public const string DefaultChannel = "stable";

    public required string FeedUrl { get; init; }
    public required string Channel { get; init; }
    public UpdateServiceError Error { get; init; } = UpdateServiceError.None;

    public bool IsValid => Error == UpdateServiceError.None;

    /// <summary>Resolves a feed URL and channel before any service or network request is created.</summary>
    public static UpdateFeedConfiguration Resolve(
        string? configuredFeedUrl,
        string? configuredChannel,
        string defaultFeedUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultFeedUrl);
        string feedUrl = string.IsNullOrWhiteSpace(configuredFeedUrl) ? string.Empty : configuredFeedUrl.Trim();
        string channel = string.IsNullOrWhiteSpace(configuredChannel)
            ? DefaultChannel
            : configuredChannel.Trim();
        if (feedUrl.Length == 0 && !string.Equals(channel, DefaultChannel, StringComparison.Ordinal))
        {
            return new UpdateFeedConfiguration
            {
                FeedUrl = string.Empty,
                Channel = channel,
                Error = UpdateServiceError.ChannelRequiresFeed,
            };
        }

        return new UpdateFeedConfiguration
        {
            FeedUrl = feedUrl.Length == 0 ? defaultFeedUrl : feedUrl,
            Channel = channel,
            Error = UpdateServiceError.None,
        };
    }
}

/// <summary>
/// UI-facing update boundary. Desktop composes an implementation backed by TsubasaSharp.Update; mobile heads
/// compile the shared presentation sources without that project and supply no service. The settings view model
/// owns and disposes the service instance and cancels in-flight work before disposing it.
/// </summary>
public interface IUpdateService : IDisposable
{
    /// <summary>Checks the signed feed. Caller cancellation must surface as an OperationCanceledException.</summary>
    Task<UpdateCheckInfo> CheckAsync(CancellationToken cancellationToken);

    /// <summary>Checks again, downloads only after a verified Available result, and stages with hash verification.</summary>
    Task<UpdateStageInfo> StageAsync(IProgress<UpdateDownloadProgressInfo>? progress, CancellationToken cancellationToken);

    /// <summary>
    /// Opens only the folder containing the exact verified staged asset path returned by StageAsync; never executes
    /// the asset. Returns false (or throws) if the path is not the currently verified staged path or cannot be opened.
    /// </summary>
    bool OpenStagedUpdateFolder(string stagedAssetPath);
}
