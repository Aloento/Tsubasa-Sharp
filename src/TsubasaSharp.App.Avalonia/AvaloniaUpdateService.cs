#if !ANDROID && !IOS
using TsubasaSharp.Presentation;
using TsubasaSharp.Update;

namespace TsubasaSharp.App.Avalonia;

/// <summary>
/// Desktop settings adapter over <see cref="UpdateWorkflow"/>. Construction performs no network I/O; checks and
/// staging happen only when the settings view model calls this service from a user action. Downloads are verified
/// and staged only — this class never installs, extracts, or executes an update.
/// </summary>
internal sealed class AvaloniaUpdateService : IUpdateService
{
    public const string DefaultFeedUrl = "https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/update-feed.json";

    private readonly UpdateWorkflow _workflow;
    private int _disposed;

    internal AvaloniaUpdateService(UpdateWorkflow workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        _workflow = workflow;
    }

    /// <summary>Uses the official signed desktop feed unless the existing update environment variables override it.</summary>
    internal static AvaloniaUpdateService CreateDefault(string currentVersion)
    {
        UpdateWorkflowOptions environment = UpdateWorkflow.OptionsFromEnvironment();
        var options = environment with
        {
            FeedUrl = string.IsNullOrWhiteSpace(environment.FeedUrl) ? DefaultFeedUrl : environment.FeedUrl,
            Channel = string.IsNullOrWhiteSpace(environment.Channel) ? UpdateWorkflow.DefaultChannel : environment.Channel,
            CurrentVersion = currentVersion,
            AssetKind = UpdateAssetKind.Desktop,
        };
        return new AvaloniaUpdateService(new UpdateWorkflow(options));
    }

    public async Task<UpdateCheckInfo> CheckAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        UpdateCheckResult result = await _workflow.CheckAsync(cancellationToken).ConfigureAwait(false);
        if (result.Status == UpdateCheckStatus.Error)
        {
            return new UpdateCheckInfo
            {
                Status = UpdateUiCheckStatus.Error,
                CurrentVersion = result.CurrentVersion,
                Error = MapCheckError(result.Error),
            };
        }

        UpdateUiCheckStatus? status = result.Status switch
        {
            UpdateCheckStatus.UpToDate => UpdateUiCheckStatus.UpToDate,
            UpdateCheckStatus.Available => UpdateUiCheckStatus.Available,
            UpdateCheckStatus.NoReleaseForPlatform => UpdateUiCheckStatus.NoReleaseForPlatform,
            _ => null,
        };
        if (status is null)
        {
            return new UpdateCheckInfo
            {
                Status = UpdateUiCheckStatus.Error,
                CurrentVersion = result.CurrentVersion,
                Error = UpdateServiceError.Unexpected,
            };
        }

        return new UpdateCheckInfo
        {
            Status = status.Value,
            CurrentVersion = result.CurrentVersion,
            LatestVersion = result.LatestVersion?.ToString() ?? result.Feed?.Version.ToString(),
            Error = UpdateServiceError.None,
        };
    }

    public async Task<UpdateStageInfo> StageAsync(
        IProgress<UpdateDownloadProgressInfo>? progress,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        // Progress<T> captures the UI synchronization context here, before UpdateWorkflow runs on worker threads.
        IProgress<UpdateDownloadProgress>? downloadProgress = progress is null
            ? null
            : new Progress<UpdateDownloadProgress>(value =>
                progress.Report(new UpdateDownloadProgressInfo(value.BytesReceived, value.TotalBytes)));
        UpdateStageResult result = await _workflow.StageAsync(downloadProgress, cancellationToken).ConfigureAwait(false);

        if (result.Outcome == UpdateStageOutcome.Error)
        {
            UpdateServiceError error = result.DownloadError is { } downloadError
                ? MapDownloadError(downloadError)
                : MapCheckError(result.Check.Error);
            return new UpdateStageInfo
            {
                Status = UpdateUiStageStatus.Error,
                CurrentVersion = result.Check.CurrentVersion,
                Error = error,
            };
        }

        UpdateUiStageStatus? status = result.Outcome switch
        {
            UpdateStageOutcome.Staged => UpdateUiStageStatus.Staged,
            UpdateStageOutcome.UpToDate => UpdateUiStageStatus.UpToDate,
            UpdateStageOutcome.NoReleaseForPlatform => UpdateUiStageStatus.NoReleaseForPlatform,
            _ => null,
        };
        if (status is null)
        {
            return new UpdateStageInfo
            {
                Status = UpdateUiStageStatus.Error,
                CurrentVersion = result.Check.CurrentVersion,
                Error = UpdateServiceError.Unexpected,
            };
        }

        return new UpdateStageInfo
        {
            Status = status.Value,
            CurrentVersion = result.Check.CurrentVersion,
            LatestVersion = result.StagedUpdate?.Version.ToString()
                ?? result.Check.Feed?.Version.ToString()
                ?? result.Check.LatestVersion?.ToString(),
            Error = UpdateServiceError.None,
        };
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _workflow.Dispose();
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(AvaloniaUpdateService));
    }

    private static UpdateServiceError MapCheckError(UpdateCheckError error) => error switch
    {
        UpdateCheckError.None => UpdateServiceError.None,
        UpdateCheckError.InvalidCurrentVersion or UpdateCheckError.InvalidChannel or UpdateCheckError.InvalidFeedUrl => UpdateServiceError.InvalidConfiguration,
        UpdateCheckError.InvalidFeed or UpdateCheckError.FeedTooLarge => UpdateServiceError.InvalidFeed,
        UpdateCheckError.InvalidSignature or UpdateCheckError.UnknownSigningKey or UpdateCheckError.UnsupportedSignatureAlgorithm => UpdateServiceError.SignatureRejected,
        UpdateCheckError.InsecureUri or UpdateCheckError.RedirectRejected => UpdateServiceError.InsecureTransport,
        UpdateCheckError.HttpError => UpdateServiceError.HttpError,
        UpdateCheckError.Timeout => UpdateServiceError.Timeout,
        UpdateCheckError.NetworkError => UpdateServiceError.NetworkError,
        UpdateCheckError.MinimumVersionNotMet => UpdateServiceError.MinimumVersionNotMet,
        UpdateCheckError.FeedNotConfigured => UpdateServiceError.NotConfigured,
        UpdateCheckError.ChannelMismatch => UpdateServiceError.ChannelMismatch,
        _ => UpdateServiceError.Unexpected,
    };

    private static UpdateServiceError MapDownloadError(UpdateDownloadError error) => error switch
    {
        UpdateDownloadError.InvalidDescriptor or UpdateDownloadError.SizeExceedsLimit or UpdateDownloadError.SizeMismatch
            or UpdateDownloadError.SizeExceeded or UpdateDownloadError.HashMismatch => UpdateServiceError.DownloadRejected,
        UpdateDownloadError.InsecureUri or UpdateDownloadError.RedirectRejected => UpdateServiceError.InsecureTransport,
        UpdateDownloadError.HttpError => UpdateServiceError.HttpError,
        UpdateDownloadError.Timeout => UpdateServiceError.Timeout,
        UpdateDownloadError.NetworkError => UpdateServiceError.NetworkError,
        UpdateDownloadError.IoError => UpdateServiceError.DownloadFailed,
        _ => UpdateServiceError.Unexpected,
    };
}
#endif
