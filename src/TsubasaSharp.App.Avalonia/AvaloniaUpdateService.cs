#if !ANDROID && !IOS
using System.Diagnostics;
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
    private readonly Func<string, bool> _openFolder;
    private readonly UpdateServiceError _configurationError;
    private string? _stagedAssetPath;
    private int _disposed;

    internal AvaloniaUpdateService(
        UpdateWorkflow workflow,
        Func<string, bool>? openFolder = null,
        UpdateServiceError configurationError = UpdateServiceError.None)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        _workflow = workflow;
        _openFolder = openFolder ?? OpenFolderWithShell;
        _configurationError = configurationError == UpdateServiceError.None || Enum.IsDefined(configurationError)
            ? configurationError
            : UpdateServiceError.Unexpected;
    }

    /// <summary>Uses the official signed desktop feed unless the existing update environment variables override it.</summary>
    internal static AvaloniaUpdateService CreateDefault(string currentVersion)
    {
        UpdateWorkflowOptions environment = UpdateWorkflow.OptionsFromEnvironment();
        UpdateFeedConfiguration configuration = UpdateFeedConfiguration.Resolve(
            environment.FeedUrl,
            environment.Channel,
            DefaultFeedUrl);
        var options = environment with
        {
            // A non-default channel without an explicit feed must fail before any request, never use the stable URL.
            FeedUrl = configuration.IsValid ? configuration.FeedUrl : null,
            Channel = configuration.Channel,
            CurrentVersion = currentVersion,
            AssetKind = UpdateAssetKind.Desktop,
            // Keep an explicit staging root from the shared options; otherwise stage under AppPaths so an
            // elevated child uses the invoking user's data directory instead of the administrator profile.
            UpdatesRoot = string.IsNullOrWhiteSpace(environment.UpdatesRoot)
                ? Path.Combine(AppPaths.DataDirectory, "updates")
                : environment.UpdatesRoot,
        };
        return new AvaloniaUpdateService(
            new UpdateWorkflow(options),
            configurationError: configuration.Error);
    }

    public async Task<UpdateCheckInfo> CheckAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ClearStagedPath();
        if (_configurationError != UpdateServiceError.None)
            return new UpdateCheckInfo { Status = UpdateUiCheckStatus.Error, Error = _configurationError };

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
        ClearStagedPath();
        if (_configurationError != UpdateServiceError.None)
            return new UpdateStageInfo { Status = UpdateUiStageStatus.Error, Error = _configurationError };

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

        string stagedPath = string.Empty;
        if (status.Value == UpdateUiStageStatus.Staged)
        {
            stagedPath = result.StagedUpdate?.AssetPath ?? string.Empty;
            // Never claim a staged archive, or enable its folder button, without the verified file path.
            if (!IsUsableStagedPath(stagedPath))
            {
                return new UpdateStageInfo
                {
                    Status = UpdateUiStageStatus.Error,
                    CurrentVersion = result.Check.CurrentVersion,
                    Error = UpdateServiceError.Unexpected,
                };
            }
            Volatile.Write(ref _stagedAssetPath, stagedPath);
        }

        return new UpdateStageInfo
        {
            Status = status.Value,
            CurrentVersion = result.Check.CurrentVersion,
            LatestVersion = result.StagedUpdate?.Version.ToString()
                ?? result.Check.Feed?.Version.ToString()
                ?? result.Check.LatestVersion?.ToString(),
            Error = UpdateServiceError.None,
            StagedPath = status.Value == UpdateUiStageStatus.Staged ? stagedPath : null,
        };
    }

    public bool OpenStagedUpdateFolder(string stagedAssetPath)
    {
        ThrowIfDisposed();
        string? verifiedPath = Volatile.Read(ref _stagedAssetPath);
        if (verifiedPath is null
            || !string.Equals(verifiedPath, stagedAssetPath, StringComparison.Ordinal)
            || !IsUsableStagedPath(verifiedPath))
        {
            return false;
        }

        string? directory;
        try
        {
            directory = Path.GetDirectoryName(verifiedPath);
        }
        catch (Exception)
        {
            return false;
        }
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            return false;

        try
        {
            return _openFolder(directory);
        }
        catch (Exception)
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        ClearStagedPath();
        _workflow.Dispose();
    }

    private void ClearStagedPath() => Volatile.Write(ref _stagedAssetPath, null);

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(AvaloniaUpdateService));
    }

    private static bool IsUsableStagedPath(string? assetPath)
    {
        if (string.IsNullOrWhiteSpace(assetPath) || assetPath.Contains('\0') || !Path.IsPathFullyQualified(assetPath))
            return false;
        try
        {
            string? directory = Path.GetDirectoryName(assetPath);
            return !string.IsNullOrEmpty(directory) && Directory.Exists(directory) && File.Exists(assetPath);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool OpenFolderWithShell(string directory)
    {
        try
        {
            using Process? process = Process.Start(new ProcessStartInfo
            {
                FileName = directory,
                UseShellExecute = true,
            });
            return true;
        }
        catch (Exception)
        {
            return false;
        }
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
