using System.Reflection;

namespace TsubasaSharp.Update;

/// <summary>
/// Fetches and verifies the update feed, selects a compatible asset for this platform and compares the feed's
/// version with the installed version. Never downloads or executes an asset.
/// </summary>
public sealed class UpdateChecker : IDisposable
{
    private static readonly UpdateAssetKind[] DesktopPreference = [UpdateAssetKind.Installer, UpdateAssetKind.Desktop, UpdateAssetKind.Cli, UpdateAssetKind.Apk];
    private static readonly UpdateAssetKind[] AndroidPreference = [UpdateAssetKind.Apk, UpdateAssetKind.Installer, UpdateAssetKind.Desktop, UpdateAssetKind.Cli];

    private readonly UpdateCheckerOptions _options;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;

    public UpdateChecker(UpdateCheckerOptions options, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.FeedUri is null) throw new ArgumentException("FeedUri is required.", nameof(options));
        if (options.TrustStore is null) throw new ArgumentException("TrustStore is required.", nameof(options));
        if (options.RequestTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options), "RequestTimeout must be positive.");
        if (options.MaxRedirects is < 0 or > 20) throw new ArgumentOutOfRangeException(nameof(options), "MaxRedirects must be between 0 and 20.");
        if (options.MaxFeedBytes <= 0 || options.MaxFeedBytes > UpdateLimits.MaxFeedBytes)
            throw new ArgumentOutOfRangeException(nameof(options), $"MaxFeedBytes must be between 1 and {UpdateLimits.MaxFeedBytes}.");
        _options = options;
        _httpClient = httpClient ?? UpdateHttpFetcher.CreateOwnedClient();
        _ownsHttpClient = httpClient is null;
    }

    /// <summary>
    /// Checks the feed. Cancellation requested by the caller is propagated as OperationCanceledException; a
    /// RequestTimeout or transport failure becomes an Error result with a sanitized message.
    /// </summary>
    public async Task<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        UpdateCheckerOptions options = _options;

        string currentVersionText;
        UpdateSemanticVersion currentVersion;
        if (options.CurrentVersion is not null)
        {
            currentVersionText = options.CurrentVersion;
            if (!UpdateSemanticVersion.TryParse(currentVersionText, out currentVersion))
                return Failure(UpdateCheckError.InvalidCurrentVersion, currentVersionText, null, "The current version is not a valid semantic version.");
        }
        else
        {
            Assembly assembly = options.ProductAssembly ?? Assembly.GetEntryAssembly() ?? typeof(UpdateChecker).Assembly;
            if (!UpdateVersionProvider.TryGetCurrentVersion(out currentVersion, assembly))
                return Failure(UpdateCheckError.InvalidCurrentVersion, string.Empty, null, "The current application version could not be determined as a semantic version.");
            currentVersionText = currentVersion.ToString();
        }

        UpdatePlatform? platform = options.Platform ?? UpdatePlatforms.DetectCurrentPlatform();
        if (platform is null)
        {
            return new UpdateCheckResult
            {
                Status = UpdateCheckStatus.NoReleaseForPlatform,
                CurrentVersion = currentVersionText,
                Error = UpdateCheckError.None,
                Message = "This operating system is not supported by the update feed.",
            };
        }

        if (!UpdateUriPolicy.IsAllowedFetchUri(options.FeedUri, options.AllowInsecureLoopbackForTests, previousUri: null))
            return Failure(UpdateCheckError.InsecureUri, currentVersionText, platform, "The update feed URI must use HTTPS. Plain HTTP is allowed only for loopback tests when explicitly enabled.");

        byte[] feedBytes;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(options.RequestTimeout);
        try
        {
            if (options.FeedFetch is not null)
            {
                feedBytes = await options.FeedFetch(options.FeedUri, timeoutCts.Token).ConfigureAwait(false)
                    ?? throw new UpdateFetchException(UpdateFetchError.NetworkError, "The update feed fetch returned no data.");
            }
            else
            {
                (HttpResponseMessage response, _) = await UpdateHttpFetcher.SendAsync(
                    _httpClient,
                    options.FeedUri,
                    options.AllowInsecureLoopbackForTests,
                    options.MaxRedirects,
                    UpdateHttpFetcher.FeedAccept,
                    timeoutCts.Token).ConfigureAwait(false);
                using (response)
                {
                    feedBytes = await UpdateHttpFetcher.ReadBoundedBytesAsync(response, options.MaxFeedBytes, timeoutCts.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failure(UpdateCheckError.Timeout, currentVersionText, platform, "The update feed request timed out.");
        }
        catch (UpdateFetchException ex)
        {
            return Failure(MapFetchError(ex.Error), currentVersionText, platform, ex.Message);
        }
        catch (HttpRequestException)
        {
            return Failure(UpdateCheckError.NetworkError, currentVersionText, platform, "The update feed could not be reached.");
        }
        catch (IOException)
        {
            return Failure(UpdateCheckError.NetworkError, currentVersionText, platform, "The update feed could not be reached.");
        }

        if (feedBytes.Length > options.MaxFeedBytes)
            return Failure(UpdateCheckError.FeedTooLarge, currentVersionText, platform, "The update feed exceeds the allowed size limit.");

        VerifiedUpdateFeed feed;
        try
        {
            // A feed redirect can land on a short-lived signed CDN object URL. Relative asset files
            // are part of the signed feed directory contract, so resolve them against the logical
            // configured feed URI instead of that final transport URL. Asset downloads then follow
            // (and validate) their own redirects from the stable logical location.
            feed = UpdateFeedVerifier.Verify(feedBytes, options.TrustStore, options.FeedUri, options.AllowInsecureLoopbackForTests);
        }
        catch (UpdateFeedException ex)
        {
            return Failure(MapFeedError(ex.Error), currentVersionText, platform, ex.Message);
        }

        string? runtimeIdentifier = platform == UpdatePlatform.Android
            ? null
            : options.RuntimeIdentifier ?? UpdatePlatforms.DetectRuntimeIdentifier(platform);
        IReadOnlyList<string>? androidAbis = platform == UpdatePlatform.Android
            ? options.AndroidAbis ?? UpdatePlatforms.DetectAndroidAbis()
            : null;
        VerifiedUpdateAsset? asset = SelectAsset(feed, platform.Value, runtimeIdentifier, androidAbis, options.AssetKind);
        if (asset is null)
        {
            return new UpdateCheckResult
            {
                Status = UpdateCheckStatus.NoReleaseForPlatform,
                CurrentVersion = currentVersionText,
                Platform = platform,
                LatestVersion = feed.Version,
                Feed = feed,
                Error = UpdateCheckError.None,
                Message = "No release asset in the update feed matches this platform and architecture.",
            };
        }

        if (feed.Version > currentVersion)
        {
            if (feed.MinVersion is { } minimum && currentVersion < minimum)
            {
                return new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.Error,
                    CurrentVersion = currentVersionText,
                    Platform = platform,
                    LatestVersion = feed.Version,
                    Feed = feed,
                    Asset = asset,
                    Error = UpdateCheckError.MinimumVersionNotMet,
                    Message = "The installed version is older than the minimum version allowed by this update feed; a manual reinstall is required.",
                };
            }
            return new UpdateCheckResult
            {
                Status = UpdateCheckStatus.Available,
                CurrentVersion = currentVersionText,
                Platform = platform,
                LatestVersion = feed.Version,
                Feed = feed,
                Asset = asset,
                Error = UpdateCheckError.None,
            };
        }

        return new UpdateCheckResult
        {
            Status = UpdateCheckStatus.UpToDate,
            CurrentVersion = currentVersionText,
            Platform = platform,
            LatestVersion = feed.Version,
            Feed = feed,
            Asset = asset,
            Error = UpdateCheckError.None,
        };
    }

    /// <summary>
    /// Selects one verified asset. Platform, runtime identifier (or Android ABI overlap) and an explicit kind must
    /// match. With no explicit kind the preference is Installer, Desktop, Cli, Apk on desktop platforms and Apk,
    /// Installer, Desktop, Cli on Android; the first matching asset in feed order wins.
    /// </summary>
    internal static VerifiedUpdateAsset? SelectAsset(
        VerifiedUpdateFeed feed,
        UpdatePlatform platform,
        string? runtimeIdentifier,
        IReadOnlyList<string>? androidAbis,
        UpdateAssetKind? kind)
    {
        IEnumerable<VerifiedUpdateAsset> candidates = feed.Assets.Where(asset => asset.Platform == platform);
        if (platform == UpdatePlatform.Android)
        {
            if (androidAbis is null || androidAbis.Count == 0) return null;
            candidates = candidates.Where(asset =>
                asset.Abis is not null && asset.Abis.Any(abi => androidAbis.Contains(abi, StringComparer.Ordinal)));
        }
        else
        {
            if (string.IsNullOrEmpty(runtimeIdentifier)) return null;
            candidates = candidates.Where(asset => string.Equals(asset.Rid, runtimeIdentifier, StringComparison.OrdinalIgnoreCase));
        }
        if (kind is { } explicitKind) candidates = candidates.Where(asset => asset.Kind == explicitKind);

        List<VerifiedUpdateAsset> list = candidates.ToList();
        if (list.Count == 0) return null;
        if (kind is null)
        {
            UpdateAssetKind[] preference = platform == UpdatePlatform.Android ? AndroidPreference : DesktopPreference;
            foreach (UpdateAssetKind preferred in preference)
            {
                foreach (VerifiedUpdateAsset asset in list)
                {
                    if (asset.Kind == preferred) return asset;
                }
            }
        }
        return list[0];
    }

    public void Dispose()
    {
        if (_ownsHttpClient) _httpClient.Dispose();
    }

    private UpdateCheckResult Failure(UpdateCheckError error, string currentVersion, UpdatePlatform? platform, string message) => new()
    {
        Status = UpdateCheckStatus.Error,
        CurrentVersion = currentVersion,
        Platform = platform,
        Error = error,
        Message = message,
    };

    private static UpdateCheckError MapFeedError(UpdateFeedError error) => error switch
    {
        UpdateFeedError.TooLarge => UpdateCheckError.FeedTooLarge,
        UpdateFeedError.UnsupportedAlgorithm => UpdateCheckError.UnsupportedSignatureAlgorithm,
        UpdateFeedError.UnknownKey => UpdateCheckError.UnknownSigningKey,
        UpdateFeedError.InvalidSignature => UpdateCheckError.InvalidSignature,
        UpdateFeedError.InsecureUri => UpdateCheckError.InsecureUri,
        _ => UpdateCheckError.InvalidFeed,
    };

    private static UpdateCheckError MapFetchError(UpdateFetchError error) => error switch
    {
        UpdateFetchError.InsecureUri => UpdateCheckError.InsecureUri,
        UpdateFetchError.RedirectRejected => UpdateCheckError.RedirectRejected,
        UpdateFetchError.HttpError => UpdateCheckError.HttpError,
        UpdateFetchError.TooLarge => UpdateCheckError.FeedTooLarge,
        _ => UpdateCheckError.NetworkError,
    };
}
