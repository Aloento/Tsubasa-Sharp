using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace TsubasaSharp.Update.Tests;

public sealed class UpdateWorkflowTests
{
    private static readonly DateTimeOffset FixedNow = DateTimeOffset.Parse("2026-12-01T10:00:00Z", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    [Fact]
    public async Task Check_Available_WithDefaultStableChannel()
    {
        using var key = TestSupport.NewKey();
        byte[] content = Encoding.UTF8.GetBytes("verified cli bytes");
        TestSupport.AssetSpec spec = TestSupport.Asset("windows", "cli", "TsubasaSharp-1.4.0-win-x64.zip", content, "win-x64");
        string feedJson = TestSupport.CreateSignedFeed(key, version: "1.4.0", assets: [spec], releaseNotes: "Release notes");
        var handler = new TestSupport.StubHttpHandler((request, _) => request.RequestUri == TestSupport.DefaultFeedUri
            ? Task.FromResult(TestSupport.OkJson(feedJson))
            : Task.FromResult(TestSupport.Status(System.Net.HttpStatusCode.NotFound, "SECRET-BODY")));
        using var http = new HttpClient(handler);
        using var workflow = new UpdateWorkflow(Options(key, currentVersion: "1.0.0"), http);

        UpdateCheckResult result = await workflow.CheckAsync();

        Assert.Equal(UpdateCheckStatus.Available, result.Status);
        Assert.Equal(UpdateCheckError.None, result.Error);
        Assert.Equal("1.0.0", result.CurrentVersion);
        Assert.Equal("1.4.0", result.LatestVersion!.ToString());
        Assert.Equal("stable", result.Feed!.Channel);
        Assert.Equal("cli", UpdatePlatforms.ToFeedValue(result.Asset!.Kind));
        Assert.Equal("Release notes", result.Feed.ReleaseNotes);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task Check_ChannelMismatch_IsRejectedAfterVerificationAndHidesFeedContent()
    {
        using var key = TestSupport.NewKey();
        string feedJson = TestSupport.CreateSignedFeed(key, version: "1.4.0", assets: DefaultAssets(), channel: "beta", releaseNotes: "Beta notes");
        var handler = new TestSupport.StubHttpHandler((_, _) => Task.FromResult(TestSupport.OkJson(feedJson)));
        using var http = new HttpClient(handler);
        using var workflow = new UpdateWorkflow(Options(key, currentVersion: "1.0.0"), http);

        UpdateCheckResult result = await workflow.CheckAsync();

        Assert.Equal(UpdateCheckStatus.Error, result.Status);
        Assert.Equal(UpdateCheckError.ChannelMismatch, result.Error);
        Assert.Null(result.Feed);
        Assert.Null(result.Asset);
        Assert.Null(result.LatestVersion);
        Assert.DoesNotContain("Beta notes", result.Message!, StringComparison.Ordinal);
        Assert.DoesNotContain("1.4.0", result.Message!, StringComparison.Ordinal);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task Check_InvalidConfiguration_ReturnsStableErrorsWithoutNetworkOrSecretEcho()
    {
        using var key = TestSupport.NewKey();
        var handler = new TestSupport.StubHttpHandler((_, _) => throw new InvalidOperationException("network must not be used"));

        UpdateCheckResult missing = await CheckWithAsync(Options(key) with { FeedUrl = null }, handler);
        Assert.Equal(UpdateCheckStatus.Error, missing.Status);
        Assert.Equal(UpdateCheckError.FeedNotConfigured, missing.Error);

        UpdateCheckResult whitespace = await CheckWithAsync(Options(key) with { FeedUrl = "   " }, handler);
        Assert.Equal(UpdateCheckError.FeedNotConfigured, whitespace.Error);

        UpdateCheckResult relative = await CheckWithAsync(Options(key) with { FeedUrl = "not-a-feed-url" }, handler);
        Assert.Equal(UpdateCheckError.InvalidFeedUrl, relative.Error);

        const string SampleDetail = "TOPSECRET-UPDATE-TOKEN";
        UpdateCheckResult credentials = await CheckWithAsync(
            Options(key) with { FeedUrl = "https://user:" + SampleDetail + "@updates.example.test/latest.json" }, handler);
        Assert.Equal(UpdateCheckError.InvalidFeedUrl, credentials.Error);
        Assert.DoesNotContain(SampleDetail, credentials.Message!, StringComparison.Ordinal);
        Assert.DoesNotContain("updates.example.test", credentials.Message!, StringComparison.Ordinal);

        UpdateCheckResult channel = await CheckWithAsync(Options(key) with { Channel = "Invalid!Channel" }, handler);
        Assert.Equal(UpdateCheckError.InvalidChannel, channel.Error);
        Assert.DoesNotContain("Invalid!Channel", channel.Message!, StringComparison.Ordinal);

        UpdateCheckResult http = await CheckWithAsync(
            Options(key) with { FeedUrl = "http://updates.example.test/latest.json" }, handler);
        Assert.Equal(UpdateCheckError.InsecureUri, http.Error);

        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task Check_UnexpectedException_IsSanitizedInternalError()
    {
        using var key = TestSupport.NewKey();
        const string SampleDetail = "<html>SECRET-RESPONSE-BODY</html>";
        using var workflow = new UpdateWorkflow(Options(key) with
        {
            FeedFetch = (_, _) => throw new InvalidOperationException(SampleDetail),
        });

        UpdateCheckResult result = await workflow.CheckAsync();

        Assert.Equal(UpdateCheckStatus.Error, result.Status);
        Assert.Equal(UpdateCheckError.InternalError, result.Error);
        Assert.DoesNotContain(SampleDetail, result.Message!, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET", result.Message!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Stage_FeedAndAssetRedirectChains_ResolveAssetFromConfiguredLogicalFeedUri()
    {
        using var workspace = new TestSupport.TestWorkspace();
        using var key = TestSupport.NewKey();
        byte[] content = Encoding.UTF8.GetBytes("verified payload behind signed CDN redirects");
        TestSupport.AssetSpec spec = TestSupport.Asset("windows", "desktop", "tsubasa-sharp-client-1.4.0-win-x64.zip", content, "win-x64");
        string feedJson = TestSupport.CreateSignedFeed(key, version: "1.4.0", assets: [spec]);
        var logicalFeed = new Uri("https://github.com/Aloento/Tsubasa-Sharp/releases/latest/download/update-feed.json");
        var versionedFeed = new Uri("https://github.com/Aloento/Tsubasa-Sharp/releases/download/v1.4.0/update-feed.json");
        var cdnFeed = new Uri("https://release-assets.githubusercontent.com/signed/feed-object?sig=test-feed-query");
        var logicalAsset = new Uri(logicalFeed, spec.File);
        var cdnAsset = new Uri("https://release-assets.githubusercontent.com/signed/asset-object?sig=test-asset-query");
        var handler = new TestSupport.StubHttpHandler((request, _) =>
        {
            Uri uri = request.RequestUri!;
            if (uri == logicalFeed) return Task.FromResult(TestSupport.Redirect(HttpStatusCode.TemporaryRedirect, versionedFeed.AbsoluteUri));
            if (uri == versionedFeed) return Task.FromResult(TestSupport.Redirect(HttpStatusCode.Found, cdnFeed.AbsoluteUri));
            if (uri == cdnFeed) return Task.FromResult(TestSupport.OkJson(feedJson));
            if (uri == logicalAsset) return Task.FromResult(TestSupport.Redirect(HttpStatusCode.Found, cdnAsset.AbsoluteUri));
            if (uri == cdnAsset) return Task.FromResult(TestSupport.OkChunkedBytes(content));
            return Task.FromResult(TestSupport.Status(HttpStatusCode.NotFound, "SECRET-BODY"));
        });
        using var http = new HttpClient(handler);
        string updatesRoot = Path.Combine(workspace.Root, "updates");
        UpdateWorkflowOptions options = Options(key, currentVersion: "1.0.0", updatesRoot: updatesRoot, assetKind: UpdateAssetKind.Desktop) with
        {
            FeedUrl = logicalFeed.AbsoluteUri,
        };
        using var workflow = new UpdateWorkflow(options, http);

        UpdateStageResult result = await workflow.StageAsync();

        Assert.Equal(UpdateStageOutcome.Staged, result.Outcome);
        Assert.Equal(UpdateCheckStatus.Available, result.Check.Status);
        Assert.Equal(logicalFeed, result.Check.Feed?.FeedUri);
        Assert.Equal(logicalAsset, result.Check.Asset?.DownloadUri);
        StagedUpdate staged = Assert.IsType<StagedUpdate>(result.StagedUpdate);
        Assert.Equal(logicalAsset, staged.DownloadUri);
        Assert.Equal(spec.Sha256, staged.Sha256);
        Assert.Equal(content, await File.ReadAllBytesAsync(staged.AssetPath));
        Assert.Equal([logicalFeed, versionedFeed, cdnFeed, logicalAsset, cdnAsset], handler.Requests.Select(request => request.Uri));
    }
    [Fact]
    public async Task Stage_Available_DownloadsVerifiesAndStagesWithoutExecuting()
    {
        using var workspace = new TestSupport.TestWorkspace();
        using var key = TestSupport.NewKey();
        byte[] content = Encoding.UTF8.GetBytes("verified staged payload");
        TestSupport.AssetSpec spec = TestSupport.Asset("windows", "cli", "TsubasaSharp-1.4.0-win-x64.zip", content, "win-x64");
        string feedJson = TestSupport.CreateSignedFeed(key, version: "1.4.0", assets: [spec]);
        Uri assetUri = new(TestSupport.DefaultFeedUri, spec.File);
        var handler = new TestSupport.StubHttpHandler((request, _) =>
        {
            if (request.RequestUri == TestSupport.DefaultFeedUri) return Task.FromResult(TestSupport.OkJson(feedJson));
            if (request.RequestUri == assetUri) return Task.FromResult(TestSupport.OkChunkedBytes(content));
            return Task.FromResult(TestSupport.Status(System.Net.HttpStatusCode.NotFound, "SECRET-BODY"));
        });
        using var http = new HttpClient(handler);
        string updatesRoot = Path.Combine(workspace.Root, "updates");
        using var workflow = new UpdateWorkflow(Options(key, currentVersion: "1.0.0", updatesRoot: updatesRoot), http);

        UpdateStageResult result = await workflow.StageAsync();

        Assert.Equal(UpdateStageOutcome.Staged, result.Outcome);
        Assert.Null(result.DownloadError);
        StagedUpdate staged = Assert.IsType<StagedUpdate>(result.StagedUpdate);
        Assert.Equal(UpdateStageState.Staged, staged.State);
        Assert.Equal(UpdatePlatforms.ToFeedValue(UpdatePlatform.Windows), UpdatePlatforms.ToFeedValue(staged.Platform));
        Assert.Equal("1.4.0", staged.Version.ToString());
        Assert.Equal(spec.Sha256, staged.Sha256);
        Assert.Equal(content.LongLength, staged.SizeBytes);
        Assert.Equal(FixedNow, staged.StagedAt);
        Assert.True(File.Exists(staged.AssetPath));
        Assert.True(File.Exists(staged.StatePath));
        Assert.Equal(content, await File.ReadAllBytesAsync(staged.AssetPath));
        Assert.Equal(spec.Sha256, Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(staged.AssetPath))));
        Assert.StartsWith(Path.GetFullPath(updatesRoot), Path.GetFullPath(staged.AssetPath), StringComparison.Ordinal);
        Assert.Equal(staged.AssetPath, staged.CreateInstallDescriptor().AssetPath);
        Assert.Empty(Directory.GetFiles(workspace.Root, "*.part", SearchOption.AllDirectories));
        Assert.Equal(2, handler.RequestCount);
        StagedUpdate listed = Assert.Single(new UpdateStagingStore(updatesRoot).GetStagedUpdates(verifyHash: true));
        Assert.Equal(staged.AssetPath, listed.AssetPath);
    }

    [Fact]
    public async Task Stage_UpToDate_ReturnsUpToDateWithoutRequestingAsset()
    {
        using var workspace = new TestSupport.TestWorkspace();
        using var key = TestSupport.NewKey();
        string feedJson = TestSupport.CreateSignedFeed(key, version: "0.9.0", assets: DefaultAssets("0.9.0"));
        var handler = new TestSupport.StubHttpHandler((request, _) =>
        {
            if (request.RequestUri == TestSupport.DefaultFeedUri) return Task.FromResult(TestSupport.OkJson(feedJson));
            throw new InvalidOperationException("asset must not be requested for an up-to-date client");
        });
        using var http = new HttpClient(handler);
        string updatesRoot = Path.Combine(workspace.Root, "updates");
        using var workflow = new UpdateWorkflow(Options(key, currentVersion: "1.0.0", updatesRoot: updatesRoot, assetKind: UpdateAssetKind.Installer), http);

        UpdateStageResult result = await workflow.StageAsync();

        Assert.Equal(UpdateStageOutcome.UpToDate, result.Outcome);
        Assert.Null(result.StagedUpdate);
        Assert.Equal(UpdateCheckStatus.UpToDate, result.Check.Status);
        Assert.Equal(1, handler.RequestCount);
        Assert.False(Directory.Exists(updatesRoot));
    }

    [Fact]
    public async Task Stage_NoReleaseForPlatform_DoesNotRequestAsset()
    {
        using var workspace = new TestSupport.TestWorkspace();
        using var key = TestSupport.NewKey();
        string feedJson = TestSupport.CreateSignedFeed(key, version: "1.4.0", assets: DefaultAssets());
        var handler = new TestSupport.StubHttpHandler((request, _) => request.RequestUri == TestSupport.DefaultFeedUri
            ? Task.FromResult(TestSupport.OkJson(feedJson))
            : throw new InvalidOperationException("asset must not be requested without a compatible asset"));
        using var http = new HttpClient(handler);
        string updatesRoot = Path.Combine(workspace.Root, "updates");
        using var workflow = new UpdateWorkflow(Options(key, currentVersion: "1.0.0", updatesRoot: updatesRoot, assetKind: UpdateAssetKind.Cli), http);

        UpdateStageResult result = await workflow.StageAsync();

        Assert.Equal(UpdateStageOutcome.NoReleaseForPlatform, result.Outcome);
        Assert.Null(result.StagedUpdate);
        Assert.Equal(UpdateCheckStatus.NoReleaseForPlatform, result.Check.Status);
        Assert.Null(result.Check.Asset);
        Assert.Equal(1, handler.RequestCount);
        Assert.False(Directory.Exists(updatesRoot));
    }

    [Fact]
    public async Task Stage_ChannelMismatch_NeverRequestsAsset()
    {
        using var workspace = new TestSupport.TestWorkspace();
        using var key = TestSupport.NewKey();
        string feedJson = TestSupport.CreateSignedFeed(key, version: "1.4.0", assets: DefaultAssets(), channel: "beta");
        var handler = new TestSupport.StubHttpHandler((request, _) => request.RequestUri == TestSupport.DefaultFeedUri
            ? Task.FromResult(TestSupport.OkJson(feedJson))
            : throw new InvalidOperationException("asset must not be requested for another channel"));
        using var http = new HttpClient(handler);
        using var workflow = new UpdateWorkflow(Options(key, currentVersion: "1.0.0", updatesRoot: Path.Combine(workspace.Root, "updates")), http);

        UpdateStageResult result = await workflow.StageAsync();

        Assert.Equal(UpdateStageOutcome.Error, result.Outcome);
        Assert.Equal(UpdateCheckError.ChannelMismatch, result.Check.Error);
        Assert.Null(result.DownloadError);
        Assert.Null(result.StagedUpdate);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task Stage_HashMismatch_ReportsSanitizedErrorAndKeepsNoVerifiedFile()
    {
        using var workspace = new TestSupport.TestWorkspace();
        using var key = TestSupport.NewKey();
        byte[] content = Encoding.UTF8.GetBytes("expected-update-bytes");
        byte[] corrupted = Encoding.UTF8.GetBytes("corrupted-update-byte");
        Assert.Equal(content.LongLength, corrupted.LongLength);
        TestSupport.AssetSpec spec = TestSupport.Asset("windows", "cli", "TsubasaSharp-1.4.0-win-x64.zip", content, "win-x64");
        string feedJson = TestSupport.CreateSignedFeed(key, version: "1.4.0", assets: [spec]);
        Uri assetUri = new(TestSupport.DefaultFeedUri, spec.File);
        var handler = new TestSupport.StubHttpHandler((request, _) =>
        {
            if (request.RequestUri == TestSupport.DefaultFeedUri) return Task.FromResult(TestSupport.OkJson(feedJson));
            if (request.RequestUri == assetUri) return Task.FromResult(TestSupport.OkBytesWithLength(corrupted));
            return Task.FromResult(TestSupport.Status(System.Net.HttpStatusCode.NotFound, "SECRET-BODY"));
        });
        using var http = new HttpClient(handler);
        string updatesRoot = Path.Combine(workspace.Root, "updates");
        using var workflow = new UpdateWorkflow(Options(key, currentVersion: "1.0.0", updatesRoot: updatesRoot), http);

        UpdateStageResult result = await workflow.StageAsync();

        Assert.Equal(UpdateStageOutcome.Error, result.Outcome);
        Assert.Equal(UpdateDownloadError.HashMismatch, result.DownloadError);
        Assert.Equal(UpdateCheckStatus.Available, result.Check.Status);
        Assert.Equal(UpdateCheckError.None, result.Check.Error);
        Assert.Null(result.StagedUpdate);
        Assert.Contains("SHA-256", result.Message!, StringComparison.Ordinal);
        Assert.DoesNotContain("expected-update-bytes", result.Message!, StringComparison.Ordinal);
        Assert.DoesNotContain("corrupted-update-byte", result.Message!, StringComparison.Ordinal);
        Assert.Empty(new UpdateStagingStore(updatesRoot).GetStagedUpdates());
        Assert.Empty(Directory.GetFiles(updatesRoot, "*", SearchOption.AllDirectories));
        Assert.Equal(2, handler.RequestCount);
    }

    [Fact]
    public async Task Stage_CallerCancellation_PropagatesAndRemovesPartialFile()
    {
        using var workspace = new TestSupport.TestWorkspace();
        using var key = TestSupport.NewKey();
        byte[] content = new byte[4096];
        Array.Fill(content, (byte)0x5A);
        TestSupport.AssetSpec spec = TestSupport.Asset("windows", "cli", "TsubasaSharp-1.4.0-win-x64.zip", content, "win-x64");
        string feedJson = TestSupport.CreateSignedFeed(key, version: "1.4.0", assets: [spec]);
        Uri assetUri = new(TestSupport.DefaultFeedUri, spec.File);
        var handler = new TestSupport.StubHttpHandler((request, _) =>
        {
            if (request.RequestUri == TestSupport.DefaultFeedUri) return Task.FromResult(TestSupport.OkJson(feedJson));
            if (request.RequestUri == assetUri)
                return Task.FromResult(TestSupport.OkStream(new TestSupport.BlockingAfterPrefixStream(content[..1024])));
            return Task.FromResult(TestSupport.Status(System.Net.HttpStatusCode.NotFound));
        });
        using var http = new HttpClient(handler);
        string updatesRoot = Path.Combine(workspace.Root, "updates");
        using var workflow = new UpdateWorkflow(Options(key, currentVersion: "1.0.0", updatesRoot: updatesRoot), http);
        using var cts = new CancellationTokenSource();
        var progress = new TestSupport.InlineProgress<UpdateDownloadProgress>(_ => cts.Cancel());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => workflow.StageAsync(progress, cts.Token));

        Assert.Empty(new UpdateStagingStore(updatesRoot).GetStagedUpdates());
        Assert.Empty(Directory.GetFiles(updatesRoot, "*", SearchOption.AllDirectories));
        Assert.Equal(2, handler.RequestCount);
    }

    [Fact]
    public async Task Check_PreCancelledToken_PropagatesCancellation()
    {
        using var key = TestSupport.NewKey();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        using var workflow = new UpdateWorkflow(Options(key) with
        {
            FeedFetch = (_, token) =>
            {
                token.ThrowIfCancellationRequested();
                throw new InvalidOperationException("unreachable");
            },
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => workflow.CheckAsync(cts.Token));
    }

    private static IReadOnlyList<TestSupport.AssetSpec> DefaultAssets(string version = "1.4.0") => TestSupport.DefaultAssets(version);

    private static UpdateWorkflowOptions Options(
        TestSupport.KeyMaterial key, string currentVersion = "1.0.0", string? updatesRoot = null, UpdateAssetKind assetKind = UpdateAssetKind.Cli) => new()
    {
        FeedUrl = TestSupport.DefaultFeedUri.AbsoluteUri,
        Channel = "stable",
        AssetKind = assetKind,
        CurrentVersion = currentVersion,
        Platform = UpdatePlatform.Windows,
        RuntimeIdentifier = "win-x64",
        TrustStore = key.Trust,
        UpdatesRoot = updatesRoot,
        UtcNow = () => FixedNow,
    };

    private static async Task<UpdateCheckResult> CheckWithAsync(UpdateWorkflowOptions options, HttpMessageHandler handler)
    {
        using var http = new HttpClient(handler);
        using var workflow = new UpdateWorkflow(options, http);
        return await workflow.CheckAsync();
    }
}
