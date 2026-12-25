using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace TsubasaSharp.Update.Tests;

public sealed class UpdateCheckerTests
{
    private static async Task<byte[]> WaitForeverAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        return [];
    }

    [Fact]
    public async Task AvailableFeedSelectsCompatibleAssetAndReportsUpdate()
    {
        using var key = TestSupport.NewKey();
        string feedJson = TestSupport.CreateSignedFeed(key, version: "1.4.0");
        var handler = new TestSupport.StubHttpHandler((_, _) => Task.FromResult(TestSupport.OkJson(feedJson)));
        using var http = new HttpClient(handler);
        using var checker = new UpdateChecker(new UpdateCheckerOptions
        {
            FeedUri = TestSupport.DefaultFeedUri,
            CurrentVersion = "1.3.0",
            Platform = UpdatePlatform.Windows,
            RuntimeIdentifier = "win-x64",
            AssetKind = UpdateAssetKind.Installer,
            TrustStore = key.Trust,
        }, http);

        UpdateCheckResult result = await checker.CheckAsync();

        Assert.Equal(UpdateCheckStatus.Available, result.Status);
        Assert.Equal(UpdateCheckError.None, result.Error);
        Assert.Null(result.Message);
        Assert.Equal("1.3.0", result.CurrentVersion);
        Assert.Equal("1.4.0", result.LatestVersion?.ToString());
        Assert.Equal(UpdatePlatform.Windows, result.Platform);
        Assert.Equal(TestSupport.WindowsFile, result.Asset?.File);
        Assert.NotNull(result.Feed);
        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(TestSupport.DefaultFeedUri, handler.Requests[0].Uri);
        Assert.Equal("application/json", handler.Requests[0].Accept);
        Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);
    }

    [Theory]
    [InlineData("1.4.0")]
    [InlineData("2.0.0")]
    public async Task CurrentVersionAtOrAboveFeedVersionIsUpToDate(string current)
    {
        using var key = TestSupport.NewKey();
        string feedJson = TestSupport.CreateSignedFeed(key, version: "1.4.0");
        var handler = new TestSupport.StubHttpHandler((_, _) => Task.FromResult(TestSupport.OkJson(feedJson)));
        using var http = new HttpClient(handler);
        using var checker = new UpdateChecker(new UpdateCheckerOptions
        {
            FeedUri = TestSupport.DefaultFeedUri,
            CurrentVersion = current,
            Platform = UpdatePlatform.Windows,
            RuntimeIdentifier = "win-x64",
            TrustStore = key.Trust,
        }, http);

        UpdateCheckResult result = await checker.CheckAsync();

        Assert.Equal(UpdateCheckStatus.UpToDate, result.Status);
        Assert.Equal(UpdateCheckError.None, result.Error);
        Assert.Null(result.Message);
        Assert.Equal("1.4.0", result.LatestVersion?.ToString());
        Assert.Equal(TestSupport.WindowsFile, result.Asset?.File);
        Assert.NotNull(result.Feed);
    }

    [Fact]
    public async Task NoReleaseForPlatformIsHonestAndRetainsVerifiedFeed()
    {
        using var key = TestSupport.NewKey();
        string feedJson = TestSupport.CreateSignedFeed(key, version: "1.4.0");
        using var http = new HttpClient(new TestSupport.StubHttpHandler((_, _) => Task.FromResult(TestSupport.OkJson(feedJson))));
        using var checker = new UpdateChecker(new UpdateCheckerOptions
        {
            FeedUri = TestSupport.DefaultFeedUri,
            CurrentVersion = "1.3.0",
            Platform = UpdatePlatform.Linux,
            RuntimeIdentifier = "linux-arm64",
            TrustStore = key.Trust,
        }, http);

        UpdateCheckResult result = await checker.CheckAsync();

        Assert.Equal(UpdateCheckStatus.NoReleaseForPlatform, result.Status);
        Assert.Equal(UpdateCheckError.None, result.Error);
        Assert.Null(result.Asset);
        Assert.NotNull(result.Feed);
        Assert.Equal("1.4.0", result.LatestVersion?.ToString());
    }

    [Fact]
    public async Task SemanticVersionComparisonUsesNumericNotTextOrder()
    {
        using var key = TestSupport.NewKey();
        string feedJson = TestSupport.CreateSignedFeed(key, version: "1.10.0");
        using var http = new HttpClient(new TestSupport.StubHttpHandler((_, _) => Task.FromResult(TestSupport.OkJson(feedJson))));
        using var checker = new UpdateChecker(new UpdateCheckerOptions
        {
            FeedUri = TestSupport.DefaultFeedUri,
            CurrentVersion = "1.9.0",
            Platform = UpdatePlatform.Windows,
            RuntimeIdentifier = "win-x64",
            TrustStore = key.Trust,
        }, http);

        UpdateCheckResult result = await checker.CheckAsync();

        Assert.Equal(UpdateCheckStatus.Available, result.Status);
        Assert.Equal("1.10.0", result.LatestVersion?.ToString());
        Assert.Equal("TsubasaSharp-1.10.0-win-x64.zip", result.Asset?.File);
    }

    [Fact]
    public async Task AndroidSelectionMatchesAbiAndPrefersApk()
    {
        using var key = TestSupport.NewKey();
        string feedJson = TestSupport.CreateSignedFeed(key, version: "1.4.0");
        using var http = new HttpClient(new TestSupport.StubHttpHandler((_, _) => Task.FromResult(TestSupport.OkJson(feedJson))));
        using var checker = new UpdateChecker(new UpdateCheckerOptions
        {
            FeedUri = TestSupport.DefaultFeedUri,
            CurrentVersion = "1.3.0",
            Platform = UpdatePlatform.Android,
            AndroidAbis = ["arm64-v8a"],
            TrustStore = key.Trust,
        }, http);

        UpdateCheckResult result = await checker.CheckAsync();

        Assert.Equal(UpdateCheckStatus.Available, result.Status);
        Assert.Equal(UpdateAssetKind.Apk, result.Asset?.Kind);
        Assert.Equal("arm64-v8a", Assert.Single(result.Asset!.Abis!));
    }

    [Fact]
    public async Task MinimumVersionNotMetProducesActionableError()
    {
        using var key = TestSupport.NewKey();
        string feedJson = TestSupport.CreateSignedFeed(key, version: "1.4.0", minVersion: "1.2.0");
        using var http = new HttpClient(new TestSupport.StubHttpHandler((_, _) => Task.FromResult(TestSupport.OkJson(feedJson))));
        using var checker = new UpdateChecker(new UpdateCheckerOptions
        {
            FeedUri = TestSupport.DefaultFeedUri,
            CurrentVersion = "1.1.0",
            Platform = UpdatePlatform.Windows,
            RuntimeIdentifier = "win-x64",
            TrustStore = key.Trust,
        }, http);

        UpdateCheckResult result = await checker.CheckAsync();

        Assert.Equal(UpdateCheckStatus.Error, result.Status);
        Assert.Equal(UpdateCheckError.MinimumVersionNotMet, result.Error);
        Assert.NotNull(result.Feed);
        Assert.NotNull(result.Asset);
        Assert.Equal("1.4.0", result.LatestVersion?.ToString());
    }

    [Fact]
    public async Task InvalidCurrentVersionFailsWithoutNetwork()
    {
        using var key = TestSupport.NewKey();
        string feedJson = TestSupport.CreateSignedFeed(key);
        var handler = new TestSupport.StubHttpHandler((_, _) => Task.FromResult(TestSupport.OkJson(feedJson)));
        using var http = new HttpClient(handler);
        using var checker = new UpdateChecker(new UpdateCheckerOptions
        {
            FeedUri = TestSupport.DefaultFeedUri,
            CurrentVersion = "not-a-version",
            Platform = UpdatePlatform.Windows,
            RuntimeIdentifier = "win-x64",
            TrustStore = key.Trust,
        }, http);

        UpdateCheckResult result = await checker.CheckAsync();

        Assert.Equal(UpdateCheckStatus.Error, result.Status);
        Assert.Equal(UpdateCheckError.InvalidCurrentVersion, result.Error);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task TamperedFeedAndHttpErrorsAreSanitized()
    {
        using var key = TestSupport.NewKey();
        JsonObject tampered = JsonNode.Parse(TestSupport.CreateSignedFeed(key))!.AsObject();
        tampered["version"] = "9.9.9";
        using var tamperedHttp = new HttpClient(new TestSupport.StubHttpHandler((_, _) => Task.FromResult(TestSupport.OkJson(tampered.ToJsonString()))));
        using (var checker = new UpdateChecker(new UpdateCheckerOptions
        {
            FeedUri = TestSupport.DefaultFeedUri,
            CurrentVersion = "1.3.0",
            Platform = UpdatePlatform.Windows,
            RuntimeIdentifier = "win-x64",
            TrustStore = key.Trust,
        }, tamperedHttp))
        {
            UpdateCheckResult result = await checker.CheckAsync();
            Assert.Equal(UpdateCheckStatus.Error, result.Status);
            Assert.Equal(UpdateCheckError.InvalidSignature, result.Error);
            Assert.Null(result.Feed);
            Assert.Null(result.Asset);
            Assert.Null(result.LatestVersion);
        }

        const string secretBody = "<html>super-secret-body token=abc123</html>";
        using var errorHttp = new HttpClient(new TestSupport.StubHttpHandler((_, _) => Task.FromResult(TestSupport.Status(HttpStatusCode.InternalServerError, secretBody))));
        using (var checker = new UpdateChecker(new UpdateCheckerOptions
        {
            FeedUri = TestSupport.DefaultFeedUri,
            CurrentVersion = "1.3.0",
            Platform = UpdatePlatform.Windows,
            RuntimeIdentifier = "win-x64",
            TrustStore = key.Trust,
        }, errorHttp))
        {
            UpdateCheckResult result = await checker.CheckAsync();
            Assert.Equal(UpdateCheckStatus.Error, result.Status);
            Assert.Equal(UpdateCheckError.HttpError, result.Error);
            Assert.NotNull(result.Message);
            Assert.DoesNotContain("super-secret-body", result.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("abc123", result.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("<html", result.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Null(result.Feed);
        }
    }

    [Fact]
    public async Task FeedTooLargeIsRejectedByDeclaredLengthAndStreamingCount()
    {
        using var key = TestSupport.NewKey();
        string feedJson = TestSupport.CreateSignedFeed(key, version: "1.4.0");
        var handler = new TestSupport.StubHttpHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("chunked", StringComparison.Ordinal))
                return Task.FromResult(TestSupport.OkStream(new TestSupport.NonSeekableStream(new MemoryStream(Encoding.UTF8.GetBytes(feedJson)))));
            return Task.FromResult(TestSupport.OkJson(feedJson));
        });
        using var http = new HttpClient(handler);
        foreach (var (uri, options) in new[]
        {
            (TestSupport.DefaultFeedUri, new UpdateCheckerOptions { FeedUri = TestSupport.DefaultFeedUri, MaxFeedBytes = 100 }),
            (new Uri("https://updates.example.test/chunked/latest.json"), new UpdateCheckerOptions { FeedUri = new Uri("https://updates.example.test/chunked/latest.json"), MaxFeedBytes = 100 }),
        })
        {
            using var checker = new UpdateChecker(options with
            {
                FeedUri = uri,
                CurrentVersion = "1.3.0",
                Platform = UpdatePlatform.Windows,
                RuntimeIdentifier = "win-x64",
                TrustStore = key.Trust,
            }, http);
            UpdateCheckResult result = await checker.CheckAsync();
            Assert.Equal(UpdateCheckStatus.Error, result.Status);
            Assert.Equal(UpdateCheckError.FeedTooLarge, result.Error);
            Assert.Null(result.Feed);
        }
    }

    [Fact]
    public async Task RedirectDowngradeIsRejectedEvenWithLoopbackOptIn()
    {
        using var key = TestSupport.NewKey();
        string feedJson = TestSupport.CreateSignedFeed(key);
        int calls = 0;
        var handler = new TestSupport.StubHttpHandler((_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(TestSupport.Redirect(HttpStatusCode.Found, "http://127.0.0.1:5200/latest.json"));
        });
        using var http = new HttpClient(handler);
        using var checker = new UpdateChecker(new UpdateCheckerOptions
        {
            FeedUri = TestSupport.DefaultFeedUri,
            CurrentVersion = "1.3.0",
            Platform = UpdatePlatform.Windows,
            RuntimeIdentifier = "win-x64",
            TrustStore = key.Trust,
            AllowInsecureLoopbackForTests = true,
        }, http);

        UpdateCheckResult result = await checker.CheckAsync();

        Assert.Equal(UpdateCheckStatus.Error, result.Status);
        Assert.Equal(UpdateCheckError.RedirectRejected, result.Error);
        Assert.Equal(1, calls);
        Assert.NotNull(feedJson);
    }

    [Fact]
    public async Task HttpsRedirectIsFollowedButKeepsLogicalAssetBaseAndRespectsRedirectLimit()
    {
        using var key = TestSupport.NewKey();
        string feedJson = TestSupport.CreateSignedFeed(key);
        var finalUri = new Uri("https://updates.example.test/channels/next/latest.json");
        var handler = new TestSupport.StubHttpHandler((request, _) =>
        {
            if (request.RequestUri == TestSupport.DefaultFeedUri)
                return Task.FromResult(TestSupport.Redirect(HttpStatusCode.TemporaryRedirect, "/channels/next/latest.json"));
            if (request.RequestUri == finalUri)
                return Task.FromResult(TestSupport.OkJson(feedJson));
            return Task.FromResult(TestSupport.Status(HttpStatusCode.BadGateway));
        });
        using var http = new HttpClient(handler);
        using (var checker = new UpdateChecker(new UpdateCheckerOptions
        {
            FeedUri = TestSupport.DefaultFeedUri,
            CurrentVersion = "1.3.0",
            Platform = UpdatePlatform.Windows,
            RuntimeIdentifier = "win-x64",
            TrustStore = key.Trust,
        }, http))
        {
            UpdateCheckResult result = await checker.CheckAsync();
            Assert.Equal(UpdateCheckStatus.Available, result.Status);
            Assert.Equal("https://updates.example.test/channels/stable/TsubasaSharp-1.4.0-win-x64.zip", result.Asset?.DownloadUri.AbsoluteUri);
            Assert.Equal(TestSupport.DefaultFeedUri, result.Feed?.FeedUri);
            Assert.Equal(2, handler.RequestCount);
            Assert.Equal(finalUri, handler.Requests[1].Uri);
        }

        var loopHandler = new TestSupport.StubHttpHandler((_, _) => Task.FromResult(TestSupport.Redirect(HttpStatusCode.Found, "/same/latest.json")));
        using var loopHttp = new HttpClient(loopHandler);
        using (var checker = new UpdateChecker(new UpdateCheckerOptions
        {
            FeedUri = TestSupport.DefaultFeedUri,
            CurrentVersion = "1.3.0",
            Platform = UpdatePlatform.Windows,
            RuntimeIdentifier = "win-x64",
            TrustStore = key.Trust,
            MaxRedirects = 1,
        }, loopHttp))
        {
            UpdateCheckResult result = await checker.CheckAsync();
            Assert.Equal(UpdateCheckStatus.Error, result.Status);
            Assert.Equal(UpdateCheckError.RedirectRejected, result.Error);
            Assert.Equal(2, loopHandler.RequestCount);
        }
    }

    [Fact]
    public async Task InsecureInitialUriIsRejectedUnlessExplicitLoopbackTestOptIn()
    {
        using var key = TestSupport.NewKey();
        string feedJson = TestSupport.CreateSignedFeed(key);
        var loopback = new Uri("http://127.0.0.1:5200/latest.json");
        var handler = new TestSupport.StubHttpHandler((_, _) => Task.FromResult(TestSupport.OkJson(feedJson)));
        using var http = new HttpClient(handler);

        foreach (var (uri, allow, expectedStatus) in new[]
        {
            (new Uri("http://updates.example.test/latest.json"), true, UpdateCheckStatus.Error),
            (loopback, false, UpdateCheckStatus.Error),
            (loopback, true, UpdateCheckStatus.Available),
        })
        {
            int before = handler.RequestCount;
            using var checker = new UpdateChecker(new UpdateCheckerOptions
            {
                FeedUri = uri,
                CurrentVersion = "1.3.0",
                Platform = UpdatePlatform.Windows,
                RuntimeIdentifier = "win-x64",
                TrustStore = key.Trust,
                AllowInsecureLoopbackForTests = allow,
            }, http);
            UpdateCheckResult result = await checker.CheckAsync();
            Assert.Equal(expectedStatus, result.Status);
            if (expectedStatus == UpdateCheckStatus.Error)
            {
                Assert.Equal(UpdateCheckError.InsecureUri, result.Error);
                Assert.Equal(before, handler.RequestCount);
            }
        }
    }

    [Fact]
    public async Task HttpsFeedRedirectMayUseDifferentOriginButKeepsLogicalAssetBase()
    {
        using var key = TestSupport.NewKey();
        string feedJson = TestSupport.CreateSignedFeed(key);
        var finalUri = new Uri("https://cdn.example.test/releases/latest.json");
        var handler = new TestSupport.StubHttpHandler((request, _) =>
        {
            if (request.RequestUri == TestSupport.DefaultFeedUri)
                return Task.FromResult(TestSupport.Redirect(HttpStatusCode.Found, finalUri.AbsoluteUri));
            if (request.RequestUri == finalUri)
                return Task.FromResult(TestSupport.OkJson(feedJson));
            return Task.FromResult(TestSupport.Status(HttpStatusCode.BadGateway));
        });
        using var http = new HttpClient(handler);
        using var checker = new UpdateChecker(new UpdateCheckerOptions
        {
            FeedUri = TestSupport.DefaultFeedUri,
            CurrentVersion = "1.3.0",
            Platform = UpdatePlatform.Windows,
            RuntimeIdentifier = "win-x64",
            TrustStore = key.Trust,
        }, http);

        UpdateCheckResult result = await checker.CheckAsync();

        Assert.Equal(UpdateCheckStatus.Available, result.Status);
        Assert.Equal(2, handler.RequestCount);
        Assert.Equal(finalUri, handler.Requests[1].Uri);
        Assert.Equal("https://updates.example.test/channels/stable/TsubasaSharp-1.4.0-win-x64.zip", result.Asset?.DownloadUri.AbsoluteUri);
        Assert.Equal(TestSupport.DefaultFeedUri, result.Feed?.FeedUri);
    }

    [Fact]
    public async Task FeedFetchDelegateReceivesOriginalUriAndIsStillVerified()
    {
        using var key = TestSupport.NewKey();
        string feedJson = TestSupport.CreateSignedFeed(key);
        Uri? seen = null;
        using var checker = new UpdateChecker(new UpdateCheckerOptions
        {
            FeedUri = TestSupport.DefaultFeedUri,
            CurrentVersion = "1.3.0",
            Platform = UpdatePlatform.Windows,
            RuntimeIdentifier = "win-x64",
            TrustStore = key.Trust,
            FeedFetch = (uri, _) => { seen = uri; return Task.FromResult(Encoding.UTF8.GetBytes(feedJson)); },
        });

        UpdateCheckResult result = await checker.CheckAsync();

        Assert.Equal(UpdateCheckStatus.Available, result.Status);
        Assert.Equal(TestSupport.DefaultFeedUri, seen);
    }

    [Fact]
    public async Task TimeoutBecomesErrorWhileCallerCancellationPropagates()
    {
        using var key = TestSupport.NewKey();
        using (var checker = new UpdateChecker(new UpdateCheckerOptions
        {
            FeedUri = TestSupport.DefaultFeedUri,
            CurrentVersion = "1.3.0",
            Platform = UpdatePlatform.Windows,
            RuntimeIdentifier = "win-x64",
            TrustStore = key.Trust,
            RequestTimeout = TimeSpan.FromMilliseconds(80),
            FeedFetch = (_, ct) => WaitForeverAsync(ct),
        }))
        {
            UpdateCheckResult result = await checker.CheckAsync();
            Assert.Equal(UpdateCheckStatus.Error, result.Status);
            Assert.Equal(UpdateCheckError.Timeout, result.Error);
            Assert.Null(result.Feed);
        }

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        using (var checker = new UpdateChecker(new UpdateCheckerOptions
        {
            FeedUri = TestSupport.DefaultFeedUri,
            CurrentVersion = "1.3.0",
            Platform = UpdatePlatform.Windows,
            RuntimeIdentifier = "win-x64",
            TrustStore = key.Trust,
            RequestTimeout = TimeSpan.FromSeconds(30),
            FeedFetch = (_, ct) => WaitForeverAsync(ct),
        }))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => checker.CheckAsync(cancelled.Token));
        }
    }
}
