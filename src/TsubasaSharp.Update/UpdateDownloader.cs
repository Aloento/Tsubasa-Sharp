using System.Security.Cryptography;

namespace TsubasaSharp.Update;

/// <summary>Stable failure categories for staging a verified update asset.</summary>
public enum UpdateDownloadError
{
    InvalidDescriptor,
    InsecureUri,
    SizeExceedsLimit,
    SizeMismatch,
    SizeExceeded,
    HashMismatch,
    HttpError,
    RedirectRejected,
    Timeout,
    NetworkError,
    IoError,
}

/// <summary>Raised when an update asset cannot be downloaded or safely staged. Messages are fixed, sanitized templates.</summary>
public sealed class UpdateDownloadException : Exception
{
    public UpdateDownloadException(UpdateDownloadError error, string message)
        : base(message)
    {
        Error = error;
    }

    public UpdateDownloadException(UpdateDownloadError error, string message, Exception? innerException)
        : base(message, innerException)
    {
        Error = error;
    }

    public UpdateDownloadError Error { get; }
}

/// <summary>Progress snapshot reported after each received chunk.</summary>
public sealed record UpdateDownloadProgress(long BytesReceived, long TotalBytes);

/// <summary>Limits applied by <see cref="UpdateDownloader"/> in addition to the verified feed's own constraints.</summary>
public sealed record UpdateDownloaderOptions
{
    /// <summary>Client absolute per-asset byte ceiling. Must be positive and no more than UpdateLimits.MaxAssetBytes.</summary>
    public long AbsoluteMaximumBytes { get; init; } = UpdateLimits.MaxAssetBytes;

    public TimeSpan DownloadTimeout { get; init; } = TimeSpan.FromMinutes(10);

    public int MaxRedirects { get; init; } = 5;

    /// <summary>Explicit test-only opt-in for plain HTTP loopback asset URLs. Redirects from HTTPS to HTTP are always rejected.</summary>
    public bool AllowInsecureLoopbackForTests { get; init; }

    /// <summary>Optional clock injection for deterministic stagedAt timestamps in tests.</summary>
    public Func<DateTimeOffset>? UtcNow { get; init; }
}

/// <summary>
/// Streams one verified feed asset into the private staging store, hashing while writing. Nothing is executed.
/// The final state.json and asset file are published only after the exact size and SHA-256 match the signed feed.
/// </summary>
public sealed class UpdateDownloader : IDisposable
{
    private const int BufferSize = 81920;
    private readonly UpdateDownloaderOptions _options;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly Action<string, string, bool> _moveFile;

    public UpdateDownloader(string updatesRoot, UpdateDownloaderOptions? options = null, HttpClient? httpClient = null)
        : this(updatesRoot, options, httpClient, moveFile: null)
    {
    }

    // Test seam: lets tests fail either cutover rename deterministically on every OS. Production uses File.Move.
    internal UpdateDownloader(string updatesRoot, UpdateDownloaderOptions? options, HttpClient? httpClient, Action<string, string, bool>? moveFile)
    {
        Store = new UpdateStagingStore(updatesRoot);
        _options = options ?? new UpdateDownloaderOptions();
        if (_options.AbsoluteMaximumBytes <= 0 || _options.AbsoluteMaximumBytes > UpdateLimits.MaxAssetBytes)
            throw new ArgumentOutOfRangeException(nameof(options), $"AbsoluteMaximumBytes must be between 1 and {UpdateLimits.MaxAssetBytes}.");
        if (_options.DownloadTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "DownloadTimeout must be positive.");
        if (_options.MaxRedirects is < 0 or > 20)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxRedirects must be between 0 and 20.");
        _httpClient = httpClient ?? UpdateHttpFetcher.CreateOwnedClient();
        _ownsHttpClient = httpClient is null;
        _moveFile = moveFile ?? ((source, destination, overwrite) => File.Move(source, destination, overwrite));
    }

    public UpdateStagingStore Store { get; }

    /// <summary>
    /// Downloads and stages the asset. caller cancellation is propagated as OperationCanceledException after
    /// removing temporary files; all other failures throw UpdateDownloadException. On success the returned object
    /// is also readable through <see cref="UpdateStagingStore.GetStagedUpdates"/>.
    /// </summary>
    public async Task<StagedUpdate> DownloadAsync(
        VerifiedUpdateFeed feed,
        VerifiedUpdateAsset asset,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(feed);
        ArgumentNullException.ThrowIfNull(asset);
        if (!feed.Assets.Contains(asset))
            throw new UpdateDownloadException(UpdateDownloadError.InvalidDescriptor, "The update asset does not belong to the verified update feed.");
        if (!UpdateUriPolicy.IsAllowedFetchUri(asset.DownloadUri, _options.AllowInsecureLoopbackForTests, previousUri: null))
            throw new UpdateDownloadException(UpdateDownloadError.InsecureUri, "The update download URL must use HTTPS. Plain HTTP is allowed only for loopback tests when explicitly enabled.");
        if (asset.SizeBytes < 0 || asset.SizeBytes > UpdateLimits.MaxContractAssetSize ||
            asset.SizeBytes > UpdateLimits.MaxAssetBytes || asset.SizeBytes > _options.AbsoluteMaximumBytes)
            throw new UpdateDownloadException(UpdateDownloadError.SizeExceedsLimit, "The update asset exceeds the allowed download size.");

        string directory = UpdateStagingPaths.GetEntryDirectory(Store.UpdatesRoot, asset.Platform, feed.Version, asset.Kind, asset.Rid, asset.Abis);
        string canonicalAssetFileName = UpdateStagingPaths.GetSafeAssetFileName(asset.DownloadUri);
        string assetFileName = UpdateStagingPaths.GetAttemptAssetFileName(canonicalAssetFileName, CreateAttemptToken());
        string finalAssetPath = Path.Combine(directory, assetFileName);
        string assetTempPath = finalAssetPath + UpdateStagingPaths.PartialSuffix;
        string statePath = Path.Combine(directory, UpdateStagingPaths.StateFileName);
        string stateTempPath = Path.Combine(directory, UpdateStagingPaths.StateTempFileName);

        try
        {
            Directory.CreateDirectory(Store.UpdatesRoot);
            string current = Store.UpdatesRoot;
            current = Path.Combine(current, UpdateStagingPaths.StagedDirectoryName);
            UpdateFileSecurity.EnsurePrivateDirectory(current);
            foreach (string segment in UpdateStagingPaths.GetRelativeSegments(asset.Platform, feed.Version, asset.Kind, asset.Rid, asset.Abis))
            {
                current = Path.Combine(current, segment);
                UpdateFileSecurity.EnsurePrivateDirectory(current);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new UpdateDownloadException(UpdateDownloadError.IoError, "The update staging directory could not be created.", ex);
        }

        bool assetTempCreated = false;
        bool assetPublished = false;
        bool stateTempCreated = false;
        bool stateCommitted = false;

        void CleanupBeforeCommit()
        {
            if (stateCommitted) return;
            // Delete only paths this attempt actually created. The previous state.json and the asset it
            // references are never touched before the commit succeeds.
            if (assetTempCreated) TryDeleteFile(assetTempPath);
            if (assetPublished) TryDeleteFile(finalAssetPath);
            if (stateTempCreated) TryDeleteFile(stateTempPath);
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(_options.DownloadTimeout);
            CancellationToken token = timeoutCts.Token;

            HttpResponseMessage? response = null;
            try
            {
                (response, _) = await UpdateHttpFetcher.SendAsync(
                    _httpClient,
                    asset.DownloadUri,
                    _options.AllowInsecureLoopbackForTests,
                    _options.MaxRedirects,
                    accept: null,
                    token).ConfigureAwait(false);

                long? contentLength = response.Content.Headers.ContentLength;
                if (contentLength.HasValue)
                {
                    if (contentLength.Value > asset.SizeBytes)
                        throw new UpdateDownloadException(UpdateDownloadError.SizeExceeded, "The update asset is larger than the size declared in the update feed.");
                    if (contentLength.Value != asset.SizeBytes)
                        throw new UpdateDownloadException(UpdateDownloadError.SizeMismatch, "The update asset size does not match the update feed.");
                }

                Stream stream;
                try
                {
                    stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                }
                catch (IOException ex)
                {
                    throw new UpdateDownloadException(UpdateDownloadError.NetworkError, "The update asset could not be downloaded.", ex);
                }

                await using (stream)
                {
                    FileStream file = UpdateFileSecurity.CreateOwnerOnlyNewFile(assetTempPath);
                    assetTempCreated = true;
                    await using (file)
                    using (IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                    {
                        byte[] buffer = new byte[BufferSize];
                        long received = 0;
                        while (true)
                        {
                            int read;
                            try
                            {
                                read = await stream.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                            }
                            catch (IOException ex)
                            {
                                throw new UpdateDownloadException(UpdateDownloadError.NetworkError, "The update asset could not be downloaded.", ex);
                            }
                            if (read == 0) break;
                            received += read;
                            if (received > asset.SizeBytes)
                                throw new UpdateDownloadException(UpdateDownloadError.SizeExceeded, "The update asset is larger than the size declared in the update feed.");
                            await file.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                            hash.AppendData(buffer, 0, read);
                            progress?.Report(new UpdateDownloadProgress(received, asset.SizeBytes));
                        }

                        if (received != asset.SizeBytes)
                            throw new UpdateDownloadException(UpdateDownloadError.SizeMismatch, "The update asset size does not match the update feed.");
                        await file.FlushAsync(token).ConfigureAwait(false);
                        file.Flush(flushToDisk: true);

                        byte[] actualHash = hash.GetHashAndReset();
                        byte[] expectedHash = Convert.FromHexString(asset.Sha256);
                        if (!CryptographicOperations.FixedTimeEquals(actualHash, expectedHash))
                            throw new UpdateDownloadException(UpdateDownloadError.HashMismatch, "The update asset SHA-256 digest does not match the update feed.");
                    }
                }
            }
            finally
            {
                response?.Dispose();
            }

            DateTimeOffset stagedAt = (_options.UtcNow?.Invoke() ?? DateTimeOffset.UtcNow).ToUniversalTime();
            var record = new StagedUpdateRecord(
                asset.Platform,
                asset.Kind,
                feed.Version,
                asset.Rid,
                asset.Abis,
                asset.DownloadUri,
                asset.Sha256,
                asset.SizeBytes,
                stagedAt,
                UpdateStageState.Staged,
                assetFileName);
            byte[] stateBytes = StagedUpdateStateJson.Serialize(record);
            // state.json.tmp is deterministic; reclaim only a stale uncommitted temp at the moment this attempt
            // needs it, then create our own file and track ownership for failure cleanup.
            if (File.Exists(stateTempPath)) TryDeleteFile(stateTempPath);
            FileStream stateFile = UpdateFileSecurity.CreateOwnerOnlyNewFile(stateTempPath);
            stateTempCreated = true;
            await using (stateFile)
            {
                await stateFile.WriteAsync(stateBytes, token).ConfigureAwait(false);
                await stateFile.FlushAsync(token).ConfigureAwait(false);
                stateFile.Flush(flushToDisk: true);
            }

            string? previousAssetPath = Store.ReadReferencedAssetPathForCutover(directory);

            // Publish the new asset under its unique name, then atomically replace state.json. The old state and
            // its asset remain intact until this final rename succeeds.
            _moveFile(assetTempPath, finalAssetPath, false);
            assetPublished = true;
            _moveFile(stateTempPath, statePath, true);
            stateCommitted = true;

            // Deleting the superseded asset is best-effort and happens only after the new state is committed.
            TryDeleteObsoleteAsset(directory, previousAssetPath, finalAssetPath);
            return new StagedUpdate(record, finalAssetPath, statePath);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            CleanupBeforeCommit();
            throw new UpdateDownloadException(UpdateDownloadError.Timeout, "The update download timed out.");
        }
        catch (OperationCanceledException)
        {
            CleanupBeforeCommit();
            throw;
        }
        catch (UpdateDownloadException)
        {
            CleanupBeforeCommit();
            throw;
        }
        catch (UpdateFetchException ex)
        {
            CleanupBeforeCommit();
            throw new UpdateDownloadException(MapFetchError(ex.Error), ex.Message, ex);
        }
        catch (HttpRequestException ex)
        {
            CleanupBeforeCommit();
            throw new UpdateDownloadException(UpdateDownloadError.NetworkError, "The update asset could not be downloaded.", ex);
        }
        catch (IOException ex)
        {
            CleanupBeforeCommit();
            throw new UpdateDownloadException(UpdateDownloadError.IoError, "The update asset could not be written to the staging directory.", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            CleanupBeforeCommit();
            throw new UpdateDownloadException(UpdateDownloadError.IoError, "The update asset could not be written to the staging directory.", ex);
        }
    }

    public void Dispose()
    {
        if (_ownsHttpClient) _httpClient.Dispose();
    }

    private static UpdateDownloadError MapFetchError(UpdateFetchError error) => error switch
    {
        UpdateFetchError.InsecureUri => UpdateDownloadError.InsecureUri,
        UpdateFetchError.RedirectRejected => UpdateDownloadError.RedirectRejected,
        UpdateFetchError.HttpError => UpdateDownloadError.HttpError,
        UpdateFetchError.TooLarge => UpdateDownloadError.SizeExceeded,
        _ => UpdateDownloadError.NetworkError,
    };

    private static string CreateAttemptToken() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(UpdateStagingPaths.AttemptTokenLength / 2)).ToLowerInvariant();

    private static void TryDeleteObsoleteAsset(string directory, string? previousAssetPath, string newAssetPath)
    {
        if (previousAssetPath is null) return;
        try
        {
            if (!UpdateStagingPaths.IsDirectPlainFile(directory, previousAssetPath)) return;
            if (PathsEqual(previousAssetPath, newAssetPath)) return;
            if (!File.Exists(previousAssetPath) || UpdateStagingPaths.IsReparsePoint(previousAssetPath)) return;
            File.Delete(previousAssetPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            // A leftover obsolete asset is harmless; never fail a committed stage for best-effort cleanup.
        }
    }

    private static bool PathsEqual(string left, string right)
    {
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            comparison);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort temp cleanup; preserve the original download failure.
        }
    }
}
