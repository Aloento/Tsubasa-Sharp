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

/// <summary>Verified staging result. The UI shows status and versions only; staging paths stay out of localized errors.</summary>
public sealed record UpdateStageInfo
{
    public required UpdateUiStageStatus Status { get; init; }
    public string? CurrentVersion { get; init; }
    public string? LatestVersion { get; init; }
    public UpdateServiceError Error { get; init; } = UpdateServiceError.None;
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
}
