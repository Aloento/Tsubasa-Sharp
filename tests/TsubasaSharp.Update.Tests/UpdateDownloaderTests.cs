using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace TsubasaSharp.Update.Tests;

public sealed class UpdateDownloaderTests
{
    private const string Version = "1.7.0";

    private static (VerifiedUpdateFeed Feed, VerifiedUpdateAsset Asset) CreateVerifiedFeed(
        TestSupport.KeyMaterial key, byte[] content, string version = Version, string? file = null,
        long? size = null, string? sha = null, Uri? feedUri = null, bool allowInsecure = false)
    {
        string assetFile = file ?? $"TsubasaSharp-{version}-win-x64.zip";
        TestSupport.AssetSpec spec = TestSupport.Asset("windows", "installer", assetFile, content, "win-x64");
        if (size is not null || sha is not null) spec = spec with { SizeBytes = size ?? spec.SizeBytes, Sha256 = sha ?? spec.Sha256 };
        string json = TestSupport.SignFeed(TestSupport.BuildUnsignedFeed(version, [spec]), key.Key, key.KeyId);
        VerifiedUpdateFeed feed = TestSupport.VerifyFeed(json, key, feedUri ?? TestSupport.DefaultFeedUri, allowInsecure);
        return (feed, feed.Assets[0]);
    }

    private static string EntryDirectory(string root, VerifiedUpdateFeed feed, VerifiedUpdateAsset asset) =>
        UpdateStagingPaths.GetEntryDirectory(root, asset.Platform, feed.Version, asset.Kind, asset.Rid, asset.Abis);

    private static void AssertUniqueStagedFileName(StagedUpdate staged, VerifiedUpdateAsset asset)
    {
        string canonical = UpdateStagingPaths.GetSafeAssetFileName(asset.DownloadUri);
        string actual = Path.GetFileName(staged.AssetPath);
        Assert.NotEqual(canonical, actual);
        Assert.True(UpdateStagingPaths.IsValidStagedAssetFileName(canonical, actual));
        Assert.True(UpdateStagingPaths.IsSafePlainFileName(actual));
        Assert.True(actual.Length <= 128);
    }

    [Fact]
    public async Task DownloadStagesVerifiedAssetAndWritesAtomicState()
    {
        using var workspace = new TestSupport.TestWorkspace();
        using var key = TestSupport.NewKey();
        byte[] content = Encoding.UTF8.GetBytes("verified updater payload 0123456789");
        var (feed, asset) = CreateVerifiedFeed(key, content);
        var handler = new TestSupport.StubHttpHandler((_, _) => Task.FromResult(TestSupport.OkBytesWithLength(content)));
        using var http = new HttpClient(handler);
        var now = new DateTimeOffset(2026, 6, 2, 3, 4, 5, TimeSpan.Zero);
        using var downloader = new UpdateDownloader(workspace.Root, new UpdateDownloaderOptions { UtcNow = () => now }, http);
        var progress = new List<UpdateDownloadProgress>();

        StagedUpdate staged = await downloader.DownloadAsync(feed, asset, new TestSupport.InlineProgress<UpdateDownloadProgress>(progress.Add));

        Assert.Equal(UpdateStageState.Staged, staged.State);
        Assert.Equal(now, staged.StagedAt);
        Assert.Equal(asset.Sha256, staged.Sha256);
        Assert.Equal((long)content.Length, staged.SizeBytes);
        AssertUniqueStagedFileName(staged, asset);
        string stagedFileName = Path.GetFileName(staged.AssetPath);
        Assert.Equal(content, await File.ReadAllBytesAsync(staged.AssetPath));
        Assert.True(File.Exists(staged.StatePath));
        string stateText = await File.ReadAllTextAsync(staged.StatePath);
        using (JsonDocument state = JsonDocument.Parse(stateText))
        {
            JsonElement root = state.RootElement;
            Assert.Equal("tsubasa.update-state", root.GetProperty("schema").GetString());
            Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("windows", root.GetProperty("platform").GetString());
            Assert.Equal("installer", root.GetProperty("kind").GetString());
            Assert.Equal(Version, root.GetProperty("version").GetString());
            Assert.Equal("win-x64", root.GetProperty("rid").GetString());
            Assert.False(root.TryGetProperty("abis", out _));
            Assert.Equal(asset.DownloadUri.AbsoluteUri, root.GetProperty("url").GetString());
            Assert.Equal(asset.Sha256, root.GetProperty("sha256").GetString());
            Assert.Equal(content.LongLength, root.GetProperty("sizeBytes").GetInt64());
            Assert.Equal("staged", root.GetProperty("state").GetString());
            Assert.Equal(stagedFileName, root.GetProperty("assetFile").GetString());
            Assert.True(DateTimeOffset.TryParse(root.GetProperty("stagedAt").GetString(), out _));
        }
        Assert.DoesNotContain("PRIVATE KEY", stateText, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(workspace.Root, "*.partial", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(workspace.Root, "*.tmp", SearchOption.AllDirectories));
        Assert.NotEmpty(progress);
        Assert.Equal(content.LongLength, progress[^1].BytesReceived);
        Assert.Equal(content.LongLength, progress[^1].TotalBytes);
        StagedUpdate? found = downloader.Store.FindStagedUpdate(feed, asset, verifyHash: true);
        Assert.NotNull(found);
        Assert.Equal(staged.AssetPath, found.AssetPath);
        Assert.Single(downloader.Store.GetStagedUpdates(verifyHash: true));
        Assert.Single(handler.Requests);
        Assert.Equal(asset.DownloadUri, handler.Requests[0].Uri);
        Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);
    }

    [Fact]
    public async Task ReservedTempSuffixInUrlStagesUnderSafeUniqueName()
    {
        using var workspace = new TestSupport.TestWorkspace();
        using var key = TestSupport.NewKey();
        byte[] content = Encoding.UTF8.GetBytes("partial suffix payload");
        var (feed, asset) = CreateVerifiedFeed(key, content, file: "release.partial");
        using var http = new HttpClient(new TestSupport.StubHttpHandler((_, _) => Task.FromResult(TestSupport.OkBytesWithLength(content))));
        using var downloader = new UpdateDownloader(workspace.Root, null, http);

        StagedUpdate staged = await downloader.DownloadAsync(feed, asset);

        string canonical = UpdateStagingPaths.GetSafeAssetFileName(asset.DownloadUri);
        string actual = Path.GetFileName(staged.AssetPath);
        Assert.Equal("asset-release.partial", canonical);
        Assert.NotEqual(canonical, actual);
        Assert.True(UpdateStagingPaths.IsSafePlainFileName(actual));
        Assert.False(actual.EndsWith(".partial", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(content, await File.ReadAllBytesAsync(staged.AssetPath));
        Assert.NotNull(downloader.Store.FindStagedUpdate(feed, asset, verifyHash: true));
    }

    [Fact]
    public async Task HashMismatchRejectsAndLeavesNoStagedOrTempFiles()
    {
        using var workspace = new TestSupport.TestWorkspace();
        using var key = TestSupport.NewKey();
        byte[] expected = Encoding.UTF8.GetBytes("expected payload bytes");
        byte[] corrupted = Encoding.UTF8.GetBytes("corruptd payload bytes");
        Assert.Equal(expected.Length, corrupted.Length);
        var (feed, asset) = CreateVerifiedFeed(key, expected, sha: TestSupport.Sha256Hex("some other content"));
        using var http = new HttpClient(new TestSupport.StubHttpHandler((_, _) => Task.FromResult(TestSupport.OkBytesWithLength(corrupted))));
        using var downloader = new UpdateDownloader(workspace.Root, null, http);

        UpdateDownloadException ex = await Assert.ThrowsAsync<UpdateDownloadException>(() => downloader.DownloadAsync(feed, asset));

        Assert.Equal(UpdateDownloadError.HashMismatch, ex.Error);
        Assert.Empty(downloader.Store.GetStagedUpdates(verifyHash: true));
        string directory = EntryDirectory(workspace.Root, feed, asset);
        Assert.False(File.Exists(Path.Combine(directory, "state.json")));
        Assert.False(File.Exists(Path.Combine(directory, "TsubasaSharp-1.7.0-win-x64.zip")));
        Assert.Empty(Directory.GetFiles(workspace.Root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task SizeMismatchAndStreamingOversizeAreRejectedWithCleanup()
    {
        using var workspace = new TestSupport.TestWorkspace();
        using var key = TestSupport.NewKey();
        byte[] four = [1, 2, 3, 4];
        byte[] eight = [1, 2, 3, 4, 5, 6, 7, 8];
        var shortManifest = CreateVerifiedFeed(key, four, size: 8);
        var exactManifest = CreateVerifiedFeed(key, four);
        var cases = new (string Name, (VerifiedUpdateFeed Feed, VerifiedUpdateAsset Asset) Pair, Func<HttpResponseMessage> Response, UpdateDownloadError Expected)[]
        {
            ("short-declared", shortManifest, () => TestSupport.OkBytesWithLength(four), UpdateDownloadError.SizeMismatch),
            ("long-declared", exactManifest, () => TestSupport.OkBytesWithLength(eight), UpdateDownloadError.SizeExceeded),
            ("long-chunked", exactManifest, () => TestSupport.OkChunkedBytes(eight), UpdateDownloadError.SizeExceeded),
            ("short-chunked", shortManifest, () => TestSupport.OkChunkedBytes(four), UpdateDownloadError.SizeMismatch),
        };

        foreach (var item in cases)
        {
            string root = Path.Combine(workspace.Root, item.Name);
            using var http = new HttpClient(new TestSupport.StubHttpHandler((_, _) => Task.FromResult(item.Response())));
            using var downloader = new UpdateDownloader(root, null, http);
            UpdateDownloadException ex = await Assert.ThrowsAsync<UpdateDownloadException>(() => downloader.DownloadAsync(item.Pair.Feed, item.Pair.Asset));
            Assert.Equal(item.Expected, ex.Error);
            Assert.Empty(downloader.Store.GetStagedUpdates(verifyHash: true));
            Assert.Empty(Directory.GetFiles(root, "*", SearchOption.AllDirectories));
        }
    }

    [Fact]
    public async Task AbsoluteMaximumBytesRejectsBeforeNetworkRequest()
    {
        using var workspace = new TestSupport.TestWorkspace();
        using var key = TestSupport.NewKey();
        byte[] content = new byte[100];
        var (feed, asset) = CreateVerifiedFeed(key, content);
        var handler = new TestSupport.StubHttpHandler((_, _) => Task.FromResult(TestSupport.OkBytesWithLength(content)));
        using var http = new HttpClient(handler);
        using var downloader = new UpdateDownloader(workspace.Root, new UpdateDownloaderOptions { AbsoluteMaximumBytes = 50 }, http);

        UpdateDownloadException ex = await Assert.ThrowsAsync<UpdateDownloadException>(() => downloader.DownloadAsync(feed, asset));

        Assert.Equal(UpdateDownloadError.SizeExceedsLimit, ex.Error);
        Assert.Equal(0, handler.RequestCount);
        Assert.Empty(downloader.Store.GetStagedUpdates());
    }

    [Fact]
    public async Task AssetFromAnotherFeedIsRejectedBeforeNetworkRequest()
    {
        using var workspace = new TestSupport.TestWorkspace();
        using var key = TestSupport.NewKey();
        byte[] content = Encoding.UTF8.GetBytes("payload");
        var (feed, _) = CreateVerifiedFeed(key, content);
        var (_, otherAsset) = CreateVerifiedFeed(key, content, version: "1.8.0");
        var handler = new TestSupport.StubHttpHandler((_, _) => Task.FromResult(TestSupport.OkBytesWithLength(content)));
        using var http = new HttpClient(handler);
        using var downloader = new UpdateDownloader(workspace.Root, null, http);

        UpdateDownloadException ex = await Assert.ThrowsAsync<UpdateDownloadException>(() => downloader.DownloadAsync(feed, otherAsset));

        Assert.Equal(UpdateDownloadError.InvalidDescriptor, ex.Error);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task CallerCancellationRemovesPartialTempFilesAndPropagates()
    {
        using var workspace = new TestSupport.TestWorkspace();
        using var key = TestSupport.NewKey();
        byte[] content = new byte[4096];
        Array.Fill(content, (byte)0x5A);
        var (feed, asset) = CreateVerifiedFeed(key, content);
        using var cts = new CancellationTokenSource();
        var handler = new TestSupport.StubHttpHandler((_, _) => Task.FromResult(TestSupport.OkStream(new TestSupport.BlockingAfterPrefixStream(content[..1024]))));
        using var http = new HttpClient(handler);
        using var downloader = new UpdateDownloader(workspace.Root, new UpdateDownloaderOptions { DownloadTimeout = TimeSpan.FromSeconds(30) }, http);
        var progress = new TestSupport.InlineProgress<UpdateDownloadProgress>(_ => cts.Cancel());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => downloader.DownloadAsync(feed, asset, progress, cts.Token));

        Assert.Empty(downloader.Store.GetStagedUpdates(verifyHash: true));
        Assert.Empty(Directory.GetFiles(workspace.Root, "*", SearchOption.AllDirectories));
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task DownloadTimeoutBecomesSanitizedErrorAndCleansTemps()
    {
        using var workspace = new TestSupport.TestWorkspace();
        using var key = TestSupport.NewKey();
        byte[] content = Encoding.UTF8.GetBytes("timed out payload");
        var (feed, asset) = CreateVerifiedFeed(key, content);
        var handler = new TestSupport.StubHttpHandler((_, _) => Task.FromResult(TestSupport.OkStream(new TestSupport.BlockingAfterPrefixStream(content[..1]))));
        using var http = new HttpClient(handler);
        using var downloader = new UpdateDownloader(workspace.Root, new UpdateDownloaderOptions { DownloadTimeout = TimeSpan.FromMilliseconds(100) }, http);

        UpdateDownloadException ex = await Assert.ThrowsAsync<UpdateDownloadException>(() => downloader.DownloadAsync(feed, asset));

        Assert.Equal(UpdateDownloadError.Timeout, ex.Error);
        Assert.DoesNotContain("timed out payload", ex.Message, StringComparison.Ordinal);
        Assert.Empty(downloader.Store.GetStagedUpdates());
        Assert.Empty(Directory.GetFiles(workspace.Root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task RetryCleansStaleTempsAndReplacesStagedState()
    {
        using var workspace = new TestSupport.TestWorkspace();
        using var key = TestSupport.NewKey();
        byte[] first = Encoding.UTF8.GetBytes("first payload!!");
        byte[] second = Encoding.UTF8.GetBytes("second payload!");
        Assert.Equal(first.Length, second.Length);
        var (firstFeed, firstAsset) = CreateVerifiedFeed(key, first);
        var (secondFeed, secondAsset) = CreateVerifiedFeed(key, second);
        byte[] served = first;
        var handler = new TestSupport.StubHttpHandler((_, _) => Task.FromResult(TestSupport.OkBytesWithLength(served)));
        using var http = new HttpClient(handler);
        using var downloader = new UpdateDownloader(workspace.Root, null, http);
        StagedUpdate firstStaged = await downloader.DownloadAsync(firstFeed, firstAsset);
        string directory = EntryDirectory(workspace.Root, firstFeed, firstAsset);
        string canonicalPath = Path.Combine(directory, "TsubasaSharp-1.7.0-win-x64.zip");
        Assert.False(File.Exists(canonicalPath));
        await File.WriteAllTextAsync(Path.Combine(directory, "state.json.tmp"), "stale state");
        served = second;

        StagedUpdate secondStaged = await downloader.DownloadAsync(secondFeed, secondAsset);

        Assert.Equal(second, await File.ReadAllBytesAsync(secondStaged.AssetPath));
        Assert.Equal(secondAsset.Sha256, secondStaged.Sha256);
        Assert.Equal(second.LongLength, secondStaged.SizeBytes);
        Assert.NotEqual(firstStaged.AssetPath, secondStaged.AssetPath);
        Assert.False(File.Exists(firstStaged.AssetPath));
        Assert.False(File.Exists(Path.Combine(directory, "state.json.tmp")));
        Assert.False(File.Exists(canonicalPath));
        Assert.DoesNotContain(downloader.Store.GetStagedUpdates(verifyHash: true), u => u.Sha256 == firstAsset.Sha256);
        StagedUpdate? current = downloader.Store.FindStagedUpdate(secondFeed, secondAsset, verifyHash: true);
        Assert.NotNull(current);
        Assert.Equal(secondAsset.Sha256, current.Sha256);
        Assert.Equal(secondStaged.AssetPath, current.AssetPath);
        Assert.Null(downloader.Store.FindStagedUpdate(firstFeed, firstAsset));
        Assert.Equal(
            new[] { secondStaged.AssetPath, secondStaged.StatePath }.OrderBy(path => path, StringComparer.Ordinal),
            Directory.GetFiles(directory).OrderBy(path => path, StringComparer.Ordinal));
        Assert.True(downloader.Store.Remove(secondStaged));
        Assert.False(File.Exists(secondStaged.AssetPath));
        Assert.False(File.Exists(secondStaged.StatePath));
        Assert.Empty(downloader.Store.GetStagedUpdates(verifyHash: true));
    }

    [Fact]
    public async Task RedirectDowngradeIsRejectedAndHttpsRedirectIsFollowed()
    {
        using var workspace = new TestSupport.TestWorkspace();
        using var key = TestSupport.NewKey();
        byte[] content = Encoding.UTF8.GetBytes("redirected payload");
        var (feed, asset) = CreateVerifiedFeed(key, content);

        var downgrade = new TestSupport.StubHttpHandler((_, _) => Task.FromResult(TestSupport.Redirect(HttpStatusCode.Found, "http://127.0.0.1:5300/update.zip")));
        using var downgradeHttp = new HttpClient(downgrade);
        using (var downloader = new UpdateDownloader(Path.Combine(workspace.Root, "downgrade"), new UpdateDownloaderOptions { AllowInsecureLoopbackForTests = true }, downgradeHttp))
        {
            UpdateDownloadException ex = await Assert.ThrowsAsync<UpdateDownloadException>(() => downloader.DownloadAsync(feed, asset));
            Assert.Equal(UpdateDownloadError.RedirectRejected, ex.Error);
            Assert.Equal(1, downgrade.RequestCount);
            Assert.Empty(downloader.Store.GetStagedUpdates());
        }

        var finalUri = new Uri("https://updates.example.test/moved/release.zip");
        var redirect = new TestSupport.StubHttpHandler((request, _) =>
        {
            if (request.RequestUri == asset.DownloadUri)
                return Task.FromResult(TestSupport.Redirect(HttpStatusCode.PermanentRedirect, "/moved/release.zip"));
            if (request.RequestUri == finalUri)
                return Task.FromResult(TestSupport.OkBytesWithLength(content));
            return Task.FromResult(TestSupport.Status(HttpStatusCode.BadGateway));
        });
        using var redirectHttp = new HttpClient(redirect);
        using (var downloader = new UpdateDownloader(Path.Combine(workspace.Root, "redirect"), null, redirectHttp))
        {
            StagedUpdate staged = await downloader.DownloadAsync(feed, asset);
            Assert.Equal(content, await File.ReadAllBytesAsync(staged.AssetPath));
            Assert.Equal(2, redirect.RequestCount);
            Assert.Equal(finalUri, redirect.Requests[1].Uri);
            AssertUniqueStagedFileName(staged, asset);
        }
    }

    [Fact]
    public async Task InsecureAssetUriNeedsExplicitLoopbackOptIn()
    {
        using var workspace = new TestSupport.TestWorkspace();
        using var key = TestSupport.NewKey();
        byte[] content = Encoding.UTF8.GetBytes("loopback payload");
        var loopbackFeed = new Uri("http://127.0.0.1:5300/latest.json");
        var (feed, asset) = CreateVerifiedFeed(key, content, feedUri: loopbackFeed, allowInsecure: true);
        Assert.Equal("http://127.0.0.1:5300/TsubasaSharp-1.7.0-win-x64.zip", asset.DownloadUri.AbsoluteUri);
        var handler = new TestSupport.StubHttpHandler((_, _) => Task.FromResult(TestSupport.OkBytesWithLength(content)));
        using var http = new HttpClient(handler);
        using (var downloader = new UpdateDownloader(Path.Combine(workspace.Root, "blocked"), null, http))
        {
            UpdateDownloadException ex = await Assert.ThrowsAsync<UpdateDownloadException>(() => downloader.DownloadAsync(feed, asset));
            Assert.Equal(UpdateDownloadError.InsecureUri, ex.Error);
            Assert.Equal(0, handler.RequestCount);
        }

        using (var downloader = new UpdateDownloader(Path.Combine(workspace.Root, "allowed"), new UpdateDownloaderOptions { AllowInsecureLoopbackForTests = true }, http))
        {
            StagedUpdate staged = await downloader.DownloadAsync(feed, asset);
            Assert.Equal(content, await File.ReadAllBytesAsync(staged.AssetPath));
            Assert.Equal(1, handler.RequestCount);
        }
    }

    [Fact]
    public async Task HttpsAssetRedirectMayUseDifferentOrigin()
    {
        using var workspace = new TestSupport.TestWorkspace();
        using var key = TestSupport.NewKey();
        byte[] content = Encoding.UTF8.GetBytes("cross-origin redirected payload");
        var (feed, asset) = CreateVerifiedFeed(key, content);
        var finalUri = new Uri("https://cdn.example.test/objects/release.zip");
        var handler = new TestSupport.StubHttpHandler((request, _) =>
        {
            if (request.RequestUri == asset.DownloadUri)
                return Task.FromResult(TestSupport.Redirect(HttpStatusCode.Found, finalUri.AbsoluteUri));
            if (request.RequestUri == finalUri)
                return Task.FromResult(TestSupport.OkBytesWithLength(content));
            return Task.FromResult(TestSupport.Status(HttpStatusCode.BadGateway));
        });
        using var http = new HttpClient(handler);
        using var downloader = new UpdateDownloader(Path.Combine(workspace.Root, "cross-origin"), null, http);

        StagedUpdate staged = await downloader.DownloadAsync(feed, asset);

        Assert.Equal(content, await File.ReadAllBytesAsync(staged.AssetPath));
        Assert.Equal(2, handler.RequestCount);
        Assert.Equal(finalUri, handler.Requests[1].Uri);
        Assert.StartsWith(workspace.Root, staged.AssetPath, StringComparison.Ordinal);
    }
}
