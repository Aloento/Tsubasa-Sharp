using TsubasaSharp.Client.Core;

namespace TsubasaSharp.Update;

/// <summary>Result categories of a request to download and stage a verified update. Only Staged means a file is ready.</summary>
public enum UpdateStageOutcome
{
    Staged,
    UpToDate,
    NoReleaseForPlatform,
    Error,
}

/// <summary>Result of <see cref="UpdateWorkflow.StageAsync"/>. A failed download is always reported as Error with a fixed message.</summary>
public sealed record UpdateStageResult
{
    public required UpdateStageOutcome Outcome { get; init; }
    public required UpdateCheckResult Check { get; init; }
    /// <summary>The verified file in the private staging store. Never executed or installed by this library.</summary>
    public StagedUpdate? StagedUpdate { get; init; }
    /// <summary>Set only for a download/staging failure; feed errors remain in <see cref="Check"/>.</summary>
    public UpdateDownloadError? DownloadError { get; init; }
    public string? Message { get; init; }
}

/// <summary>Product configuration for the end-to-end check and stage workflow.</summary>
public sealed record UpdateWorkflowOptions
{
    /// <summary>Absolute feed URL. Use <see cref="SetFromEnvironment"/> for the CLI/desktop convention.</summary>
    public string? FeedUrl { get; init; }

    /// <summary>Requested channel. The signed feed must use exactly this channel. Defaults to stable.</summary>
    public string Channel { get; init; } = "stable";

    /// <summary>Asset kind to select. CLI callers should use Cli and desktop callers Desktop.</summary>
    public UpdateAssetKind? AssetKind { get; init; }

    public string? CurrentVersion { get; init; }
    public UpdatePlatform? Platform { get; init; }
    public string? RuntimeIdentifier { get; init; }
    public IReadOnlyList<string>? AndroidAbis { get; init; }

    public UpdateTrustStore TrustStore { get; init; } = UpdateTrustStore.Default;
    public Func<Uri, CancellationToken, Task<byte[]>>? FeedFetch { get; init; }
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public int MaxRedirects { get; init; } = 5;
    public int MaxFeedBytes { get; init; } = UpdateLimits.MaxFeedBytes;

    /// <summary>Explicit test-only opt-in for plain HTTP loopback feeds/assets. Never allows HTTPS downgrade.</summary>
    public bool AllowInsecureLoopbackForTests { get; init; }

    /// <summary>Staging root. Null uses <see cref="UpdateWorkflow.GetDefaultUpdatesRoot"/>.</summary>
    public string? UpdatesRoot { get; init; }

    public long AbsoluteMaximumBytes { get; init; } = UpdateLimits.MaxAssetBytes;
    public TimeSpan DownloadTimeout { get; init; } = TimeSpan.FromMinutes(10);
    public Func<DateTimeOffset>? UtcNow { get; init; }
}

/// <summary>
/// High-level update workflow shared by the CLI and desktop UI. It validates local configuration before any
/// network access, delegates fetching and verification to <see cref="UpdateChecker"/>, rejects a signed feed whose
/// channel differs from the requested channel, and stages assets through <see cref="UpdateDownloader"/>.
/// It never executes, extracts or installs downloaded content.
/// </summary>
public sealed class UpdateWorkflow : IDisposable
{
    public const string DefaultChannel = "stable";
    public const string FeedEnvironmentVariable = "TSUBASA_UPDATE_FEED";
    public const string ChannelEnvironmentVariable = "TSUBASA_UPDATE_CHANNEL";
    private readonly UpdateWorkflowOptions _options;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;

    public UpdateWorkflow(UpdateWorkflowOptions options, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.TrustStore is null) throw new ArgumentException("TrustStore is required.", nameof(options));
        if (options.RequestTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options), "RequestTimeout must be positive.");
        if (options.DownloadTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options), "DownloadTimeout must be positive.");
        if (options.MaxRedirects is < 0 or > 20) throw new ArgumentOutOfRangeException(nameof(options), "MaxRedirects must be between 0 and 20.");
        if (options.MaxFeedBytes <= 0 || options.MaxFeedBytes > UpdateLimits.MaxFeedBytes)
            throw new ArgumentOutOfRangeException(nameof(options), $"MaxFeedBytes must be between 1 and {UpdateLimits.MaxFeedBytes}.");
        if (options.AbsoluteMaximumBytes <= 0 || options.AbsoluteMaximumBytes > UpdateLimits.MaxAssetBytes)
            throw new ArgumentOutOfRangeException(nameof(options), $"AbsoluteMaximumBytes must be between 1 and {UpdateLimits.MaxAssetBytes}.");
        _options = options;
        _httpClient = httpClient ?? UpdateHttpFetcher.CreateOwnedClient();
        _ownsHttpClient = httpClient is null;
    }

    /// <summary>Creates workflow options from the CLI/desktop environment convention, defaulting the channel to stable.</summary>
    public static UpdateWorkflowOptions OptionsFromEnvironment() => new()
    {
        FeedUrl = Decorate(Environment.GetEnvironmentVariable(FeedEnvironmentVariable)),
        Channel = Decorate(Environment.GetEnvironmentVariable(ChannelEnvironmentVariable)) is { Length: > 0 } channel ? channel : DefaultChannel,
    };

    /// <summary>
    /// Default per-user updates directory: LocalApplicationData/TsubasaSharp/updates (temp fallback when the OS has no
    /// local application-data location). The staging store restricts permissions and verifies files independently.
    /// A valid <c>TSUBASA_ELEVATION_DATA_DIR</c> published by an elevated launch takes precedence.
    /// </summary>
    public static string GetDefaultUpdatesRoot()
    {
        if (ElevationDataDirectory.TryResolveProcessOverride(out string elevatedDataDirectory))
            return Path.Combine(elevatedDataDirectory, "updates");

        string baseDirectory = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDirectory)) baseDirectory = Path.GetTempPath();
        return Path.Combine(baseDirectory, "TsubasaSharp", "updates");
    }

    /// <summary>Checks the signed feed without downloading an asset. Caller cancellation is propagated.</summary>
    public async Task<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        UpdateWorkflowOptions options = _options;
        string currentVersion = options.CurrentVersion ?? UpdateVersionProvider.TryGetCurrentVersionText() ?? string.Empty;
        UpdatePlatform? platform = options.Platform ?? UpdatePlatforms.DetectCurrentPlatform();

        if (!UpdateFeedValidation.IsValidChannel(options.Channel))
            return Failure(UpdateCheckError.InvalidChannel, currentVersion, platform, "The requested update channel is not valid.");
        if (string.IsNullOrWhiteSpace(options.FeedUrl))
            return Failure(UpdateCheckError.FeedNotConfigured, currentVersion, platform, "No update feed URL is configured.");
        if (!TryParseFeedUri(options.FeedUrl, out Uri? feedUri))
            return Failure(UpdateCheckError.InvalidFeedUrl, currentVersion, platform, "The update feed URL is invalid or contains unsupported credentials.");

        try
        {
            using var checker = new UpdateChecker(new UpdateCheckerOptions
            {
                FeedUri = feedUri!,
                CurrentVersion = options.CurrentVersion,
                Platform = options.Platform,
                AssetKind = options.AssetKind,
                RuntimeIdentifier = options.RuntimeIdentifier,
                AndroidAbis = options.AndroidAbis,
                TrustStore = options.TrustStore,
                FeedFetch = options.FeedFetch,
                RequestTimeout = options.RequestTimeout,
                MaxRedirects = options.MaxRedirects,
                MaxFeedBytes = options.MaxFeedBytes,
                AllowInsecureLoopbackForTests = options.AllowInsecureLoopbackForTests,
            }, _httpClient);
            UpdateCheckResult result = await checker.CheckAsync(cancellationToken).ConfigureAwait(false);
            if (result.Feed is not null && !string.Equals(result.Feed.Channel, options.Channel, StringComparison.Ordinal))
            {
                // The feed was signed for another channel; do not surface its version or assets as an update.
                return result with
                {
                    Status = UpdateCheckStatus.Error,
                    Error = UpdateCheckError.ChannelMismatch,
                    Asset = null,
                    Feed = null,
                    LatestVersion = null,
                    Message = "The update feed channel does not match the requested channel.",
                };
            }
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return Failure(UpdateCheckError.InternalError, currentVersion, platform, "An unexpected error occurred while checking for updates.");
        }
    }

    /// <summary>
    /// Checks the feed and, only for a verified Available result on the requested channel, downloads and stages the
    /// selected asset. The returned file is never executed or installed. Caller cancellation is propagated.
    /// </summary>
    public async Task<UpdateStageResult> StageAsync(
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        UpdateCheckResult check = await CheckAsync(cancellationToken).ConfigureAwait(false);
        switch (check.Status)
        {
            case UpdateCheckStatus.UpToDate:
                return new UpdateStageResult { Outcome = UpdateStageOutcome.UpToDate, Check = check };
            case UpdateCheckStatus.NoReleaseForPlatform:
                return new UpdateStageResult { Outcome = UpdateStageOutcome.NoReleaseForPlatform, Check = check };
            case UpdateCheckStatus.Error:
                return new UpdateStageResult { Outcome = UpdateStageOutcome.Error, Check = check, Message = check.Message };
            case UpdateCheckStatus.Available:
                break;
            default:
                return StageFailure(check, UpdateCheckError.InternalError, null, "The update check returned an unknown status.");
        }

        if (check.Feed is null || check.Asset is null)
            return StageFailure(check, UpdateCheckError.InternalError, null, "The update check did not produce a verified asset to download.");

        try
        {
            var downloaderOptions = new UpdateDownloaderOptions
            {
                AbsoluteMaximumBytes = _options.AbsoluteMaximumBytes,
                DownloadTimeout = _options.DownloadTimeout,
                MaxRedirects = _options.MaxRedirects,
                AllowInsecureLoopbackForTests = _options.AllowInsecureLoopbackForTests,
                UtcNow = _options.UtcNow,
            };
            using var downloader = new UpdateDownloader(_options.UpdatesRoot ?? GetDefaultUpdatesRoot(), downloaderOptions, _httpClient);
            StagedUpdate staged = await downloader.DownloadAsync(check.Feed, check.Asset, progress, cancellationToken).ConfigureAwait(false);
            return new UpdateStageResult { Outcome = UpdateStageOutcome.Staged, Check = check, StagedUpdate = staged };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (UpdateDownloadException ex)
        {
            return StageFailure(check, UpdateCheckError.None, ex.Error, DownloadFailureMessage(ex.Error));
        }
        catch (Exception)
        {
            return StageFailure(check, UpdateCheckError.InternalError, UpdateDownloadError.IoError, "An unexpected error occurred while staging the update.");
        }
    }

    internal static bool TryParseFeedUri(string? value, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out Uri? parsed)) return false;
        if (string.IsNullOrEmpty(parsed.Host) || !string.IsNullOrEmpty(parsed.UserInfo)) return false;
        if (parsed.Scheme is not ("https" or "http")) return false;
        uri = parsed;
        return true;
    }

    private static UpdateCheckResult Failure(UpdateCheckError error, string currentVersion, UpdatePlatform? platform, string message) => new()
    {
        Status = UpdateCheckStatus.Error,
        CurrentVersion = currentVersion,
        Platform = platform,
        Error = error,
        Message = message,
    };

    private static UpdateStageResult StageFailure(UpdateCheckResult check, UpdateCheckError checkError, UpdateDownloadError? downloadError, string message)
    {
        // A feed error changes the check result. A download failure happens after a successful check, so the
        // check result stays Available for context and the failure is carried by Outcome/DownloadError.
        UpdateCheckResult checkResult = checkError == UpdateCheckError.None
            ? check
            : check with { Status = UpdateCheckStatus.Error, Error = checkError, Asset = null, Message = message };
        return new UpdateStageResult
        {
            Outcome = UpdateStageOutcome.Error,
            Check = checkResult,
            DownloadError = downloadError,
            Message = message,
        };
    }

    private static string DownloadFailureMessage(UpdateDownloadError error) => error switch
    {
        UpdateDownloadError.InvalidDescriptor => "The update asset does not belong to the verified update feed.",
        UpdateDownloadError.InsecureUri => "The update download URL must use HTTPS.",
        UpdateDownloadError.SizeExceedsLimit => "The update asset exceeds the allowed download size.",
        UpdateDownloadError.SizeMismatch => "The update asset size does not match the update feed.",
        UpdateDownloadError.SizeExceeded => "The update asset is larger than the size declared in the update feed.",
        UpdateDownloadError.HashMismatch => "The update asset SHA-256 digest does not match the update feed.",
        UpdateDownloadError.HttpError => "The update server returned an error response while downloading the asset.",
        UpdateDownloadError.RedirectRejected => "The update server redirect was rejected.",
        UpdateDownloadError.Timeout => "The update download timed out.",
        UpdateDownloadError.NetworkError => "The update asset could not be downloaded.",
        UpdateDownloadError.IoError => "The update asset could not be written to the staging directory.",
        _ => "The update asset could not be staged.",
    };

    private static string? Decorate(string? value) => value is null ? null : value.Trim();

    public void Dispose()
    {
        if (_ownsHttpClient) _httpClient.Dispose();
    }
}
