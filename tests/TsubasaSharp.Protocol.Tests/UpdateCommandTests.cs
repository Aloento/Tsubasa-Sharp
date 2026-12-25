using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TsubasaSharp.Cli;
using TsubasaSharp.Update;
using Xunit;

namespace TsubasaSharp.Protocol.Tests;

public sealed class UpdateCommandTests
{
    private const string KeyId = "cli-test-key-2026";
    private static readonly Uri FeedUri = new("https://updates.example.test/channels/stable/latest.json");
    private static readonly DateTimeOffset FixedNow = DateTimeOffset.Parse("2026-12-01T10:00:00Z", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    [Fact]
    public async Task Check_Json_Available_PrintsStableSchemaWithoutUrlsOrSecrets()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] content = Encoding.UTF8.GetBytes("cli update payload");
        string feedJson = CreateSignedFeed(key, content, releaseNotes: "Release notes 1.4.0");
        var handler = ServingFeed(feedJson, content);
        UpdateTrustStore trust = CreateTrust(key);

        CliResult run = await RunAsync(["check", "--feed", FeedUri.AbsoluteUri, "--json"], Factory(trust, handler));

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(string.Empty, run.Stderr);
        string compact = run.Stdout.TrimEnd('\r', '\n');
        Assert.False(compact.Contains('\n'));
        Assert.False(compact.Contains('\r'));
        JsonElement root = ParseJson(run.Stdout);
        AssertJsonPropertyNames(root,
            "schema", "v", "ok", "status", "currentVersion", "latestVersion", "channel", "platform", "assetKind",
            "asset", "releaseNotes", "error");
        Assert.Equal("tsubasa-sharp.update.check", root.GetProperty("schema").GetString());
        Assert.Equal(1, root.GetProperty("v").GetInt32());
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal("available", root.GetProperty("status").GetString());
        Assert.Equal("1.0.0", root.GetProperty("currentVersion").GetString());
        Assert.Equal("1.4.0", root.GetProperty("latestVersion").GetString());
        Assert.Equal("stable", root.GetProperty("channel").GetString());
        Assert.Equal("windows", root.GetProperty("platform").GetString());
        Assert.Equal("cli", root.GetProperty("assetKind").GetString());
        Assert.Equal("Release notes 1.4.0", root.GetProperty("releaseNotes").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("error").ValueKind);
        JsonElement asset = root.GetProperty("asset");
        AssertJsonPropertyNames(asset, "platform", "kind", "file", "sha256", "sizeBytes", "rid", "abis");
        Assert.Equal("windows", asset.GetProperty("platform").GetString());
        Assert.Equal("cli", asset.GetProperty("kind").GetString());
        Assert.Equal("TsubasaSharp-1.4.0-win-x64.zip", asset.GetProperty("file").GetString());
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(content)), asset.GetProperty("sha256").GetString());
        Assert.Equal(content.LongLength, asset.GetProperty("sizeBytes").GetInt64());
        Assert.Equal("win-x64", asset.GetProperty("rid").GetString());
        Assert.Equal(JsonValueKind.Null, asset.GetProperty("abis").ValueKind);
        Assert.DoesNotContain(FeedUri.Host, run.Stdout, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("http", run.Stdout, StringComparison.OrdinalIgnoreCase);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Check_Json_UpToDate_AndNoRelease_AreHonestSuccessStatuses()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] content = Encoding.UTF8.GetBytes("cli update payload");
        string feedJson = CreateSignedFeed(key, content);
        UpdateTrustStore trust = CreateTrust(key);

        var upToDateHandler = ServingFeed(feedJson, content);
        CliResult upToDate = await RunAsync(["check", "--feed", FeedUri.AbsoluteUri, "--json"],
            Factory(trust, upToDateHandler, currentVersion: "2.0.0"));
        Assert.Equal(0, upToDate.ExitCode);
        Assert.Equal(string.Empty, upToDate.Stderr);
        JsonElement upRoot = ParseJson(upToDate.Stdout);
        Assert.True(upRoot.GetProperty("ok").GetBoolean());
        Assert.Equal("upToDate", upRoot.GetProperty("status").GetString());
        Assert.Equal("2.0.0", upRoot.GetProperty("currentVersion").GetString());
        Assert.Equal("1.4.0", upRoot.GetProperty("latestVersion").GetString());
        Assert.Equal(JsonValueKind.Null, upRoot.GetProperty("error").ValueKind);
        Assert.Single(upToDateHandler.Requests);

        var noReleaseHandler = ServingFeed(feedJson, content);
        CliResult noRelease = await RunAsync(["check", "--feed", FeedUri.AbsoluteUri, "--asset-kind", "installer", "--json"],
            Factory(trust, noReleaseHandler));
        Assert.Equal(0, noRelease.ExitCode);
        Assert.Equal(string.Empty, noRelease.Stderr);
        JsonElement noneRoot = ParseJson(noRelease.Stdout);
        Assert.True(noneRoot.GetProperty("ok").GetBoolean());
        Assert.Equal("noReleaseForPlatform", noneRoot.GetProperty("status").GetString());
        Assert.Equal("installer", noneRoot.GetProperty("assetKind").GetString());
        Assert.Equal(JsonValueKind.Null, noneRoot.GetProperty("asset").ValueKind);
        Assert.Equal("Release notes", noneRoot.GetProperty("releaseNotes").GetString());
        Assert.Equal(JsonValueKind.Null, noneRoot.GetProperty("error").ValueKind);
        Assert.Single(noReleaseHandler.Requests);
    }

    [Fact]
    public async Task Check_InvalidSignature_FailsJsonAndHumanWithoutBodyOrNotes()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] content = Encoding.UTF8.GetBytes("cli update payload");
        string tampered = CreateSignedFeed(key, content, releaseNotes: "Signed notes", tamper: true);
        UpdateTrustStore trust = CreateTrust(key);

        var jsonHandler = ServingFeed(tampered, content);
        CliResult jsonRun = await RunAsync(["check", "--feed", FeedUri.AbsoluteUri, "--json"], Factory(trust, jsonHandler));
        Assert.Equal(1, jsonRun.ExitCode);
        Assert.Equal(string.Empty, jsonRun.Stderr);
        JsonElement root = ParseJson(jsonRun.Stdout);
        AssertJsonPropertyNames(root,
            "schema", "v", "ok", "status", "currentVersion", "latestVersion", "channel", "platform", "assetKind",
            "asset", "releaseNotes", "error");
        Assert.False(root.GetProperty("ok").GetBoolean());
        Assert.Equal("error", root.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("asset").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("releaseNotes").ValueKind);
        JsonElement error = root.GetProperty("error");
        AssertJsonPropertyNames(error, "code", "message");
        Assert.Equal("invalidSignature", error.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("message").GetString()));
        Assert.DoesNotContain("Signed notes", jsonRun.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(FeedUri.Host, jsonRun.Stdout, StringComparison.OrdinalIgnoreCase);
        Assert.Single(jsonHandler.Requests);

        var humanHandler = ServingFeed(tampered, content);
        CliResult humanRun = await RunAsync(["check", "--feed", FeedUri.AbsoluteUri], Factory(trust, humanHandler));
        Assert.Equal(1, humanRun.ExitCode);
        Assert.Equal(string.Empty, humanRun.Stdout);
        Assert.Contains("tsubasa-sharp: update: invalidSignature:", humanRun.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("Signed notes", humanRun.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(FeedUri.Host, humanRun.Stderr, StringComparison.OrdinalIgnoreCase);
        Assert.Single(humanHandler.Requests);
    }

    [Fact]
    public async Task Check_EnvironmentDefaults_ChannelMismatch_AndLocalConfigErrorsAreSanitized()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] content = Encoding.UTF8.GetBytes("cli update payload");
        string stableFeed = CreateSignedFeed(key, content);
        string betaFeed = CreateSignedFeed(key, content, channel: "beta");
        UpdateTrustStore trust = CreateTrust(key);

        var envHandler = ServingFeed(stableFeed, content);
        var environment = new Dictionary<string, string?>
        {
            [UpdateWorkflow.FeedEnvironmentVariable] = FeedUri.AbsoluteUri,
            [UpdateWorkflow.ChannelEnvironmentVariable] = "stable",
        };
        CliResult fromEnvironment = await RunAsync(["check", "--json"], Factory(trust, envHandler), environment: name => environment.GetValueOrDefault(name));
        Assert.Equal(0, fromEnvironment.ExitCode);
        Assert.Equal("available", ParseJson(fromEnvironment.Stdout).GetProperty("status").GetString());
        Assert.Single(envHandler.Requests);

        var mismatchHandler = ServingFeed(betaFeed, content);
        CliResult mismatch = await RunAsync(["check", "--feed", FeedUri.AbsoluteUri, "--json"], Factory(trust, mismatchHandler));
        Assert.Equal(1, mismatch.ExitCode);
        Assert.Equal(string.Empty, mismatch.Stderr);
        JsonElement mismatchRoot = ParseJson(mismatch.Stdout);
        Assert.Equal("error", mismatchRoot.GetProperty("status").GetString());
        Assert.Equal("channelMismatch", mismatchRoot.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(JsonValueKind.Null, mismatchRoot.GetProperty("latestVersion").ValueKind);
        Assert.Equal(JsonValueKind.Null, mismatchRoot.GetProperty("asset").ValueKind);
        Assert.Equal(JsonValueKind.Null, mismatchRoot.GetProperty("releaseNotes").ValueKind);
        Assert.Single(mismatchHandler.Requests);

        var neverHandler = new StubHandler(_ => throw new InvalidOperationException("must not fetch"));
        CliResult missing = await RunAsync(["check", "--json"], Factory(trust, neverHandler), environment: _ => null);
        Assert.Equal(1, missing.ExitCode);
        Assert.Equal(string.Empty, missing.Stderr);
        JsonElement missingRoot = ParseJson(missing.Stdout);
        Assert.Equal("feedNotConfigured", missingRoot.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal("stable", missingRoot.GetProperty("channel").GetString());
        Assert.Equal("windows", missingRoot.GetProperty("platform").GetString());
        Assert.Empty(neverHandler.Requests);

        const string SampleDetail = "LEAKME-URL-CREDENTIAL";
        var credentialHandler = new StubHandler(_ => throw new InvalidOperationException("must not fetch"));
        CliResult credentials = await RunAsync(
            ["check", "--feed", "https://user:" + SampleDetail + "@updates.example.test/latest.json", "--json"],
            Factory(trust, credentialHandler));
        Assert.Equal(1, credentials.ExitCode);
        Assert.Equal(string.Empty, credentials.Stderr);
        Assert.Equal("invalidFeedUrl", ParseJson(credentials.Stdout).GetProperty("error").GetProperty("code").GetString());
        Assert.DoesNotContain(SampleDetail, credentials.Stdout, StringComparison.Ordinal);
        Assert.Empty(credentialHandler.Requests);

        var badChannelEnvironment = new Dictionary<string, string?>
        {
            [UpdateWorkflow.FeedEnvironmentVariable] = FeedUri.AbsoluteUri,
            [UpdateWorkflow.ChannelEnvironmentVariable] = "BETA!",
        };
        var badChannelHandler = new StubHandler(_ => throw new InvalidOperationException("must not fetch"));
        CliResult badChannel = await RunAsync(["check", "--json"], Factory(trust, badChannelHandler),
            environment: name => badChannelEnvironment.GetValueOrDefault(name));
        Assert.Equal(1, badChannel.ExitCode);
        Assert.Equal(string.Empty, badChannel.Stderr);
        JsonElement badChannelRoot = ParseJson(badChannel.Stdout);
        Assert.Equal("invalidChannel", badChannelRoot.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(JsonValueKind.Null, badChannelRoot.GetProperty("channel").ValueKind);
        Assert.DoesNotContain("BETA!", badChannel.Stdout, StringComparison.Ordinal);
        Assert.Empty(badChannelHandler.Requests);
    }

    [Fact]
    public async Task Help_AndUsage_AreHandledWithoutRunningWorkflowOrLeakingArguments()
    {
        int invoked = 0;
        Func<UpdateCliOptions, UpdateWorkflow> factory = _ =>
        {
            invoked++;
            throw new InvalidOperationException("workflow factory must not run for help or usage errors");
        };

        foreach (string[] helpArgs in new[] { new[] { "--help" }, new[] { "check", "--help" }, new[] { "download", "-h" } })
        {
            CliResult help = await RunAsync(helpArgs, factory);
            Assert.Equal(0, help.ExitCode);
            Assert.Equal(string.Empty, help.Stderr);
            Assert.Contains("Usage:", help.Stdout, StringComparison.Ordinal);
            Assert.Contains("tsubasa-sharp.update.check", help.Stdout, StringComparison.Ordinal);
            Assert.Contains("tsubasa-sharp.update.stage", help.Stdout, StringComparison.Ordinal);
            Assert.Contains("Exit codes:", help.Stdout, StringComparison.Ordinal);
        }

        const string SampleDetail = "TOPSECRET-UNKNOWN-OPTION";
        string[][] badArgs =
        [
            [],
            ["bogus"],
            ["check", "--unknown=" + SampleDetail],
            ["check", "--asset-kind", "weird"],
            ["check", "--feed"],
            ["check", "--updates-dir", "somewhere"],
            ["download", "--channel", "BAD!"],
            ["check", "--json=1"],
        ];
        foreach (string[] args in badArgs)
        {
            CliResult usage = await RunAsync(args, factory);
            Assert.Equal(2, usage.ExitCode);
            Assert.Equal(string.Empty, usage.Stdout);
            Assert.Contains("tsubasa-sharp:", usage.Stderr, StringComparison.Ordinal);
            Assert.Contains("tsubasa-sharp update --help", usage.Stderr, StringComparison.Ordinal);
            Assert.DoesNotContain(SampleDetail, usage.Stderr, StringComparison.Ordinal);
            Assert.DoesNotContain("BAD!", usage.Stderr, StringComparison.Ordinal);
        }
        Assert.Equal(0, invoked);
    }

    [Fact]
    public async Task Download_Json_StagesVerifiedFileWithStableSchemaAndNoInstall()
    {
        using var workspace = new TempWorkspace();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] content = Encoding.UTF8.GetBytes("verified cli download payload");
        string feedJson = CreateSignedFeed(key, content, releaseNotes: "Release notes");
        var handler = ServingFeed(feedJson, content);
        string updatesRoot = Path.Combine(workspace.Root, "updates");

        CliResult run = await RunAsync(["download", "--feed", FeedUri.AbsoluteUri, "--updates-dir", updatesRoot, "--json"],
            Factory(CreateTrust(key), handler, defaultRoot: updatesRoot));

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(string.Empty, run.Stderr);
        string compact = run.Stdout.TrimEnd('\r', '\n');
        Assert.False(compact.Contains('\n'));
        JsonElement root = ParseJson(run.Stdout);
        AssertJsonPropertyNames(root,
            "schema", "v", "ok", "status", "staged", "currentVersion", "version", "channel", "platform",
            "assetKind", "sha256", "sizeBytes", "stagedAt", "stagedPath", "statePath", "executed", "installed", "error");
        Assert.Equal("tsubasa-sharp.update.stage", root.GetProperty("schema").GetString());
        Assert.Equal(1, root.GetProperty("v").GetInt32());
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal("staged", root.GetProperty("status").GetString());
        Assert.True(root.GetProperty("staged").GetBoolean());
        Assert.Equal("1.0.0", root.GetProperty("currentVersion").GetString());
        Assert.Equal("1.4.0", root.GetProperty("version").GetString());
        Assert.Equal("stable", root.GetProperty("channel").GetString());
        Assert.Equal("windows", root.GetProperty("platform").GetString());
        Assert.Equal("cli", root.GetProperty("assetKind").GetString());
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(content)), root.GetProperty("sha256").GetString());
        Assert.Equal(content.LongLength, root.GetProperty("sizeBytes").GetInt64());
        Assert.Equal(FixedNow, DateTimeOffset.Parse(root.GetProperty("stagedAt").GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
        Assert.False(root.GetProperty("executed").GetBoolean());
        Assert.False(root.GetProperty("installed").GetBoolean());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("error").ValueKind);
        string stagedPath = root.GetProperty("stagedPath").GetString()!;
        string statePath = root.GetProperty("statePath").GetString()!;
        Assert.True(File.Exists(stagedPath));
        Assert.True(File.Exists(statePath));
        Assert.StartsWith(Path.GetFullPath(updatesRoot), Path.GetFullPath(stagedPath), StringComparison.Ordinal);
        Assert.Equal("state.json", Path.GetFileName(statePath));
        Assert.Equal(content, await File.ReadAllBytesAsync(stagedPath));
        string[] stagedFiles = Directory.GetFiles(updatesRoot, "*", SearchOption.AllDirectories);
        Assert.Equal(2, stagedFiles.Length);
        Assert.DoesNotContain(FeedUri.Host, run.Stdout, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, handler.Requests.Count);
        StagedUpdate listed = Assert.Single(new UpdateStagingStore(updatesRoot).GetStagedUpdates(verifyHash: true));
        Assert.Equal(stagedPath, listed.AssetPath);
    }

    [Fact]
    public async Task Download_UpToDate_AndNoRelease_ExitZeroWithNothingStaged()
    {
        using var workspace = new TempWorkspace();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] content = Encoding.UTF8.GetBytes("verified cli download payload");
        string feedJson = CreateSignedFeed(key, content);
        UpdateTrustStore trust = CreateTrust(key);
        string updatesRoot = Path.Combine(workspace.Root, "updates");

        var upHandler = ServingFeed(feedJson, content);
        CliResult upToDate = await RunAsync(["download", "--feed", FeedUri.AbsoluteUri, "--updates-dir", updatesRoot, "--json"],
            Factory(trust, upHandler, defaultRoot: updatesRoot, currentVersion: "2.0.0"));
        Assert.Equal(0, upToDate.ExitCode);
        Assert.Equal(string.Empty, upToDate.Stderr);
        JsonElement upRoot = ParseJson(upToDate.Stdout);
        Assert.True(upRoot.GetProperty("ok").GetBoolean());
        Assert.Equal("upToDate", upRoot.GetProperty("status").GetString());
        Assert.False(upRoot.GetProperty("staged").GetBoolean());
        Assert.Equal(JsonValueKind.Null, upRoot.GetProperty("stagedPath").ValueKind);
        Assert.Equal(JsonValueKind.Null, upRoot.GetProperty("statePath").ValueKind);
        Assert.Equal(JsonValueKind.Null, upRoot.GetProperty("error").ValueKind);
        Assert.False(upRoot.GetProperty("executed").GetBoolean());
        Assert.False(upRoot.GetProperty("installed").GetBoolean());
        Assert.Single(upHandler.Requests);
        Assert.False(Directory.Exists(updatesRoot));

        var noReleaseHandler = ServingFeed(feedJson, content);
        CliResult noRelease = await RunAsync(
            ["download", "--feed", FeedUri.AbsoluteUri, "--asset-kind", "installer", "--updates-dir", updatesRoot, "--json"],
            Factory(trust, noReleaseHandler, defaultRoot: updatesRoot));
        Assert.Equal(0, noRelease.ExitCode);
        Assert.Equal(string.Empty, noRelease.Stderr);
        JsonElement noneRoot = ParseJson(noRelease.Stdout);
        Assert.True(noneRoot.GetProperty("ok").GetBoolean());
        Assert.Equal("noReleaseForPlatform", noneRoot.GetProperty("status").GetString());
        Assert.False(noneRoot.GetProperty("staged").GetBoolean());
        Assert.Equal(JsonValueKind.Null, noneRoot.GetProperty("error").ValueKind);
        Assert.Equal(JsonValueKind.Null, noneRoot.GetProperty("sha256").ValueKind);
        Assert.Equal(JsonValueKind.Null, noneRoot.GetProperty("sizeBytes").ValueKind);
        Assert.False(noneRoot.GetProperty("executed").GetBoolean());
        Assert.False(noneRoot.GetProperty("installed").GetBoolean());
        Assert.Single(noReleaseHandler.Requests);
        Assert.False(Directory.Exists(updatesRoot));
    }

    [Fact]
    public async Task Download_HashMismatch_ReportsSanitizedErrorAndLeavesNoFile()
    {
        using var workspace = new TempWorkspace();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] expected = new byte[64];
        Array.Fill(expected, (byte)0x11);
        byte[] served = new byte[64];
        Array.Fill(served, (byte)0x22);
        string feedJson = CreateSignedFeed(key, expected);
        var handler = ServingFeed(feedJson, served);
        string updatesRoot = Path.Combine(workspace.Root, "updates");

        CliResult run = await RunAsync(["download", "--feed", FeedUri.AbsoluteUri, "--updates-dir", updatesRoot, "--json"],
            Factory(CreateTrust(key), handler, defaultRoot: updatesRoot));

        Assert.Equal(1, run.ExitCode);
        Assert.Equal(string.Empty, run.Stderr);
        JsonElement root = ParseJson(run.Stdout);
        Assert.False(root.GetProperty("ok").GetBoolean());
        Assert.Equal("error", root.GetProperty("status").GetString());
        Assert.False(root.GetProperty("staged").GetBoolean());
        Assert.Equal("1.4.0", root.GetProperty("version").GetString());
        Assert.Equal("hashMismatch", root.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("sha256").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("sizeBytes").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("stagedPath").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("statePath").ValueKind);
        Assert.False(root.GetProperty("executed").GetBoolean());
        Assert.False(root.GetProperty("installed").GetBoolean());
        Assert.DoesNotContain(FeedUri.Host, run.Stdout, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SECRET-HTTP-BODY", run.Stdout, StringComparison.Ordinal);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Empty(Directory.GetFiles(updatesRoot, "*", SearchOption.AllDirectories));
        Assert.Empty(new UpdateStagingStore(updatesRoot).GetStagedUpdates());
    }

    [Fact]
    public async Task Download_WrongChannel_AndTraversalFileName_AreRejectedWithoutStaging()
    {
        using var workspace = new TempWorkspace();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] content = Encoding.UTF8.GetBytes("verified cli download payload");
        UpdateTrustStore trust = CreateTrust(key);
        string updatesRoot = Path.Combine(workspace.Root, "updates");

        string betaFeed = CreateSignedFeed(key, content, channel: "beta");
        var channelHandler = ServingFeed(betaFeed, content);
        CliResult channelRun = await RunAsync(
            ["download", "--feed", FeedUri.AbsoluteUri, "--updates-dir", updatesRoot, "--json"],
            Factory(trust, channelHandler, defaultRoot: updatesRoot));
        Assert.Equal(1, channelRun.ExitCode);
        Assert.Equal(string.Empty, channelRun.Stderr);
        JsonElement channelRoot = ParseJson(channelRun.Stdout);
        Assert.False(channelRoot.GetProperty("ok").GetBoolean());
        Assert.False(channelRoot.GetProperty("staged").GetBoolean());
        Assert.Equal("channelMismatch", channelRoot.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(JsonValueKind.Null, channelRoot.GetProperty("stagedPath").ValueKind);
        Assert.Single(channelHandler.Requests);
        Assert.False(Directory.Exists(updatesRoot));

        string traversalFeed = CreateSignedFeed(key, content, fileName: "../outside.zip");
        var traversalHandler = ServingFeed(traversalFeed, content, fileName: "../outside.zip");
        CliResult traversalRun = await RunAsync(
            ["download", "--feed", FeedUri.AbsoluteUri, "--updates-dir", updatesRoot, "--json"],
            Factory(trust, traversalHandler, defaultRoot: updatesRoot));
        Assert.Equal(1, traversalRun.ExitCode);
        Assert.Equal(string.Empty, traversalRun.Stderr);
        JsonElement traversalRoot = ParseJson(traversalRun.Stdout);
        Assert.False(traversalRoot.GetProperty("ok").GetBoolean());
        Assert.False(traversalRoot.GetProperty("staged").GetBoolean());
        Assert.Equal("invalidFeed", traversalRoot.GetProperty("error").GetProperty("code").GetString());
        Assert.Single(traversalHandler.Requests);
        Assert.False(File.Exists(Path.Combine(workspace.Root, "outside.zip")));
        Assert.False(File.Exists(Path.Combine(workspace.Root, "updates", "outside.zip")));
        Assert.False(Directory.Exists(updatesRoot));
    }

    [Fact]
    public async Task Download_CallerCancellation_EmitsCancelledErrorAndLeavesNoFiles()
    {
        using var workspace = new TempWorkspace();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] content = Encoding.UTF8.GetBytes("verified cli download payload");
        string feedJson = CreateSignedFeed(key, content);
        using var cts = new CancellationTokenSource();
        var handler = new StubHandler(uri =>
        {
            if (uri == FeedUri) return Task.FromResult(JsonResponse(feedJson));
            cts.Cancel();
            return Task.FromResult(BytesResponse(content));
        });
        string updatesRoot = Path.Combine(workspace.Root, "updates");

        CliResult run = await RunAsync(
            ["download", "--feed", FeedUri.AbsoluteUri, "--updates-dir", updatesRoot, "--json"],
            Factory(CreateTrust(key), handler, defaultRoot: updatesRoot), cts.Token);

        Assert.Equal(1, run.ExitCode);
        Assert.Equal(string.Empty, run.Stderr);
        JsonElement root = ParseJson(run.Stdout);
        Assert.Equal("tsubasa-sharp.update.stage", root.GetProperty("schema").GetString());
        Assert.False(root.GetProperty("ok").GetBoolean());
        Assert.Equal("error", root.GetProperty("status").GetString());
        Assert.False(root.GetProperty("staged").GetBoolean());
        Assert.Equal("cancelled", root.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("stagedPath").ValueKind);
        Assert.False(root.GetProperty("executed").GetBoolean());
        Assert.False(root.GetProperty("installed").GetBoolean());
        Assert.Equal(2, handler.Requests.Count);
        if (Directory.Exists(updatesRoot)) Assert.Empty(Directory.GetFiles(updatesRoot, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task CliHost_UpdateHelp_AndMissingFeed_AreDispatched()
    {
        string cliPath = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "TsubasaSharp.Cli.exe" : "TsubasaSharp.Cli");
        Assert.True(File.Exists(cliPath), "CLI host should be copied next to the test assembly: " + cliPath);

        CliResult help = await RunCliProcessAsync(cliPath, ["update", "--help"]);
        Assert.Equal(0, help.ExitCode);
        Assert.Equal(string.Empty, help.Stderr);
        Assert.Contains("tsubasa-sharp update", help.Stdout, StringComparison.Ordinal);
        Assert.Contains("tsubasa-sharp.update.check", help.Stdout, StringComparison.Ordinal);

        CliResult missing = await RunCliProcessAsync(cliPath, ["update", "check", "--json"]);
        Assert.Equal(1, missing.ExitCode);
        Assert.Equal(string.Empty, missing.Stderr);
        JsonElement root = ParseJson(missing.Stdout);
        Assert.Equal("tsubasa-sharp.update.check", root.GetProperty("schema").GetString());
        Assert.False(root.GetProperty("ok").GetBoolean());
        Assert.Equal("feedNotConfigured", root.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal("stable", root.GetProperty("channel").GetString());
        Assert.DoesNotContain("http", missing.Stdout, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Check_WithPublicKeyFileAndKeyId_UsesOperatorTrustAnchor_AndCliBeatsEnvironment()
    {
        using var workspace = new TempWorkspace();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] content = Encoding.UTF8.GetBytes("operator trust cli payload");
        string feedJson = CreateSignedFeed(key, content);
        string pemPath = Path.Combine(workspace.Root, "release-public.pem");
        File.WriteAllText(pemPath, key.ExportSubjectPublicKeyInfoPem());

        var cliHandler = ServingFeed(feedJson, content);
        var misleadingEnvironment = new Dictionary<string, string?>
        {
            [UpdateCommand.PublicKeyEnvironmentVariable] = Path.Combine(workspace.Root, "missing.pem"),
            [UpdateCommand.KeyIdEnvironmentVariable] = "wrong-key-id",
        };
        CliResult viaFlags = await RunAsync(
            ["check", "--feed", FeedUri.AbsoluteUri, "--public-key", pemPath, "--key-id", KeyId, "--json"],
            FactoryUsingCliTrust(cliHandler), environment: name => misleadingEnvironment.GetValueOrDefault(name));
        Assert.Equal(0, viaFlags.ExitCode);
        Assert.Equal(string.Empty, viaFlags.Stderr);
        Assert.Equal("available", ParseJson(viaFlags.Stdout).GetProperty("status").GetString());
        Assert.Single(cliHandler.Requests);
        Assert.DoesNotContain(KeyId, viaFlags.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(pemPath, viaFlags.Stdout, StringComparison.Ordinal);

        var environmentHandler = ServingFeed(feedJson, content);
        var environment = new Dictionary<string, string?>
        {
            [UpdateCommand.PublicKeyEnvironmentVariable] = pemPath,
            [UpdateCommand.KeyIdEnvironmentVariable] = KeyId,
        };
        CliResult viaEnvironment = await RunAsync(
            ["check", "--feed", FeedUri.AbsoluteUri, "--json"],
            FactoryUsingCliTrust(environmentHandler), environment: name => environment.GetValueOrDefault(name));
        Assert.Equal(0, viaEnvironment.ExitCode);
        Assert.Equal(string.Empty, viaEnvironment.Stderr);
        Assert.Equal("available", ParseJson(viaEnvironment.Stdout).GetProperty("status").GetString());
        Assert.Single(environmentHandler.Requests);
    }

    [Fact]
    public async Task Download_WithPublicKeyFileAndKeyId_StagesVerifiedAsset()
    {
        using var workspace = new TempWorkspace();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] content = Encoding.UTF8.GetBytes("operator trust staged payload");
        string feedJson = CreateSignedFeed(key, content);
        string pemPath = Path.Combine(workspace.Root, "release-public.pem");
        File.WriteAllText(pemPath, key.ExportSubjectPublicKeyInfoPem());
        string updatesRoot = Path.Combine(workspace.Root, "updates");
        var handler = ServingFeed(feedJson, content);

        CliResult run = await RunAsync(
            ["download", "--feed", FeedUri.AbsoluteUri, "--public-key", pemPath, "--key-id", KeyId, "--updates-dir", updatesRoot, "--json"],
            FactoryUsingCliTrust(handler, defaultRoot: updatesRoot));

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(string.Empty, run.Stderr);
        JsonElement root = ParseJson(run.Stdout);
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal("staged", root.GetProperty("status").GetString());
        Assert.True(root.GetProperty("staged").GetBoolean());
        Assert.False(root.GetProperty("executed").GetBoolean());
        Assert.False(root.GetProperty("installed").GetBoolean());
        Assert.Equal(content, await File.ReadAllBytesAsync(root.GetProperty("stagedPath").GetString()!));
        Assert.Equal(2, handler.Requests.Count);
        Assert.DoesNotContain(KeyId, run.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Check_PublicKeyTrust_RejectsWrongKeyAndWrongKeyId()
    {
        using var workspace = new TempWorkspace();
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] content = Encoding.UTF8.GetBytes("operator trust mismatch payload");
        string feedJson = CreateSignedFeed(signer, content);
        string otherPem = Path.Combine(workspace.Root, "other-public.pem");
        File.WriteAllText(otherPem, otherKey.ExportSubjectPublicKeyInfoPem());
        string signerPem = Path.Combine(workspace.Root, "signer-public.pem");
        File.WriteAllText(signerPem, signer.ExportSubjectPublicKeyInfoPem());

        CliResult wrongKey = await RunAsync(
            ["check", "--feed", FeedUri.AbsoluteUri, "--public-key", otherPem, "--key-id", KeyId, "--json"],
            FactoryUsingCliTrust(ServingFeed(feedJson, content)));
        Assert.Equal(1, wrongKey.ExitCode);
        Assert.Equal(string.Empty, wrongKey.Stderr);
        JsonElement wrongKeyRoot = ParseJson(wrongKey.Stdout);
        Assert.Equal("error", wrongKeyRoot.GetProperty("status").GetString());
        Assert.Equal("invalidSignature", wrongKeyRoot.GetProperty("error").GetProperty("code").GetString());

        CliResult wrongId = await RunAsync(
            ["check", "--feed", FeedUri.AbsoluteUri, "--public-key", signerPem, "--key-id", "different-test-key", "--json"],
            FactoryUsingCliTrust(ServingFeed(feedJson, content)));
        Assert.Equal(1, wrongId.ExitCode);
        Assert.Equal(string.Empty, wrongId.Stderr);
        JsonElement wrongIdRoot = ParseJson(wrongId.Stdout);
        Assert.Equal("error", wrongIdRoot.GetProperty("status").GetString());
        Assert.Equal("unknownSigningKey", wrongIdRoot.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task TrustAnchorOptions_RequirePairs_AndSanitizeInvalidFiles()
    {
        using var workspace = new TempWorkspace();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string validPem = Path.Combine(workspace.Root, "release-public.pem");
        File.WriteAllText(validPem, key.ExportSubjectPublicKeyInfoPem());
        int factoryCalls = 0;
        Func<UpdateCliOptions, UpdateWorkflow> neverCalled = _ =>
        {
            factoryCalls++;
            throw new InvalidOperationException("factory must not be called for invalid trust options");
        };

        async Task AssertUsageAsync(string[] args, Dictionary<string, string?>? env, string expectedStderr)
        {
            CliResult result = await RunAsync(args, neverCalled, environment: name => env?.GetValueOrDefault(name));
            Assert.Equal(2, result.ExitCode);
            Assert.Equal(string.Empty, result.Stdout);
            Assert.Contains(expectedStderr, result.Stderr, StringComparison.Ordinal);
        }

        await AssertUsageAsync(["check", "--public-key", validPem], null, "--public-key and --key-id must be supplied together");
        await AssertUsageAsync(["download", "--key-id", KeyId], null, "--public-key and --key-id must be supplied together");
        await AssertUsageAsync(["check"], new() { [UpdateCommand.PublicKeyEnvironmentVariable] = validPem },
            "TSUBASA_UPDATE_PUBLIC_KEY and TSUBASA_UPDATE_KEY_ID must be set together");
        await AssertUsageAsync(["check"], new() { [UpdateCommand.KeyIdEnvironmentVariable] = KeyId },
            "TSUBASA_UPDATE_PUBLIC_KEY and TSUBASA_UPDATE_KEY_ID must be set together");

        string missing = Path.Combine(workspace.Root, "missing-public.pem");
        CliResult unreadable = await RunAsync(["check", "--public-key", missing, "--key-id", KeyId], neverCalled);
        Assert.Equal(2, unreadable.ExitCode);
        Assert.Equal(string.Empty, unreadable.Stdout);
        Assert.Contains("trust anchor could not be loaded", unreadable.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(missing, unreadable.Stderr, StringComparison.Ordinal);

        string privateFile = Path.Combine(workspace.Root, "not-a-public-key.pem");
        File.WriteAllText(privateFile, key.ExportPkcs8PrivateKeyPem());
        CliResult privateKey = await RunAsync(["check", "--public-key", privateFile, "--key-id", KeyId], neverCalled);
        Assert.Equal(2, privateKey.ExitCode);
        Assert.Contains("trust anchor could not be loaded", privateKey.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE KEY", privateKey.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE KEY", privateKey.Stdout, StringComparison.Ordinal);

        const string SampleFileBody = "fixture-arbitrary-key-material-9f2a";
        string malformed = Path.Combine(workspace.Root, "malformed-key.txt");
        File.WriteAllText(malformed, SampleFileBody);
        CliResult malformedRun = await RunAsync(["check", "--public-key", malformed, "--key-id", KeyId], neverCalled);
        Assert.Equal(2, malformedRun.ExitCode);
        Assert.DoesNotContain(SampleFileBody, malformedRun.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(malformed, malformedRun.Stderr, StringComparison.Ordinal);

        CliResult invalidId = await RunAsync(["check", "--public-key", validPem, "--key-id", "not a valid key id!"], neverCalled);
        Assert.Equal(2, invalidId.ExitCode);
        Assert.Contains("trust anchor could not be loaded", invalidId.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("not a valid key id", invalidId.Stderr, StringComparison.Ordinal);

        string oversized = Path.Combine(workspace.Root, "oversized.pem");
        File.WriteAllText(oversized, new string('A', UpdateTrustAnchorFile.MaximumBytes + 1));
        CliResult oversizedRun = await RunAsync(["check", "--public-key", oversized, "--key-id", KeyId], neverCalled);
        Assert.Equal(2, oversizedRun.ExitCode);
        Assert.Contains("trust anchor could not be loaded", oversizedRun.Stderr, StringComparison.Ordinal);
        Assert.Equal(0, factoryCalls);
    }

    private static UpdateTrustStore CreateTrust(ECDsa key) => new([UpdateVerificationKey.FromKey(KeyId, key)]);

    private static string CreateSignedFeed(
        ECDsa key,
        byte[] content,
        string version = "1.4.0",
        string channel = "stable",
        string assetKind = "cli",
        string? rid = "win-x64",
        string? fileName = null,
        string? releaseNotes = "Release notes",
        bool tamper = false)
    {
        fileName ??= "TsubasaSharp-" + version + "-win-x64.zip";
        var asset = new JsonObject();
        // Keys are inserted in canonical (code-point sorted) order: the signature below signs the same compact,
        // sorted JSON that the Update library produces for verification.
        asset["file"] = fileName;
        asset["kind"] = assetKind;
        asset["platform"] = "windows";
        if (rid is not null) asset["rid"] = rid;
        asset["sha256"] = Convert.ToHexStringLower(SHA256.HashData(content));
        asset["size"] = content.LongLength;
        var assets = new JsonArray();
        assets.Add(asset);
        var root = new JsonObject();
        root["assets"] = assets;
        root["channel"] = channel;
        root["commit"] = "0123456789abcdef0123456789abcdef01234567";
        root["generatedAt"] = "2026-06-01T12:05:00Z";
        root["publishedAt"] = "2026-06-01T12:00:00Z";
        if (releaseNotes is not null) root["releaseNotes"] = releaseNotes;
        root["schema"] = "tsubasa.update-feed";
        root["schemaVersion"] = 1;
        root["version"] = version;
        byte[] payload = Encoding.UTF8.GetBytes(root.ToJsonString());
        byte[] signature = key.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var envelope = new JsonObject();
        envelope["algorithm"] = "ecdsa-p256-sha256";
        envelope["keyId"] = KeyId;
        envelope["value"] = Convert.ToBase64String(signature);
        root["signature"] = envelope;
        if (tamper) root["version"] = "9.9.9";
        return root.ToJsonString();
    }

    private static Func<UpdateCliOptions, UpdateWorkflow> Factory(
        UpdateTrustStore trust,
        HttpMessageHandler handler,
        string? defaultRoot = null,
        string currentVersion = "1.0.0",
        Func<Uri, CancellationToken, Task<byte[]>>? feedFetch = null) => options => new UpdateWorkflow(
            new UpdateWorkflowOptions
            {
                FeedUrl = options.FeedUrl,
                Channel = options.Channel,
                AssetKind = options.AssetKind,
                CurrentVersion = currentVersion,
                Platform = UpdatePlatform.Windows,
                RuntimeIdentifier = "win-x64",
                TrustStore = trust,
                UpdatesRoot = options.UpdatesRoot ?? defaultRoot,
                FeedFetch = feedFetch,
                RequestTimeout = TimeSpan.FromSeconds(5),
                DownloadTimeout = TimeSpan.FromSeconds(5),
                UtcNow = () => FixedNow,
            },
            new HttpClient(handler));

    private static Func<UpdateCliOptions, UpdateWorkflow> FactoryUsingCliTrust(
        HttpMessageHandler handler,
        string? defaultRoot = null,
        string currentVersion = "1.0.0") => options => new UpdateWorkflow(
            new UpdateWorkflowOptions
            {
                FeedUrl = options.FeedUrl,
                Channel = options.Channel,
                AssetKind = options.AssetKind,
                CurrentVersion = currentVersion,
                Platform = UpdatePlatform.Windows,
                RuntimeIdentifier = "win-x64",
                TrustStore = options.TrustStore,
                UpdatesRoot = options.UpdatesRoot ?? defaultRoot,
                RequestTimeout = TimeSpan.FromSeconds(5),
                DownloadTimeout = TimeSpan.FromSeconds(5),
                UtcNow = () => FixedNow,
            },
            new HttpClient(handler));

    private static StubHandler ServingFeed(string feedJson, byte[] content, string fileName = "TsubasaSharp-1.4.0-win-x64.zip")
    {
        Uri assetUri = new(FeedUri, fileName);
        return new StubHandler(uri =>
        {
            if (uri == FeedUri) return Task.FromResult(JsonResponse(feedJson));
            if (uri == assetUri) return Task.FromResult(BytesResponse(content));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("SECRET-HTTP-BODY", Encoding.UTF8, "text/plain"),
            });
        });
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage BytesResponse(byte[] content) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(content),
    };

    private static async Task<CliResult> RunAsync(
        string[] args,
        Func<UpdateCliOptions, UpdateWorkflow>? factory = null,
        CancellationToken cancellationToken = default,
        Func<string, string?>? environment = null)
    {
        using var stdout = new StringWriter(CultureInfo.InvariantCulture);
        using var stderr = new StringWriter(CultureInfo.InvariantCulture);
        int exitCode = await UpdateCommand.RunAsync(args, stdout, stderr, cancellationToken, factory, environment ?? (_ => null));
        return new CliResult(exitCode, stdout.ToString(), stderr.ToString());
    }

    private static JsonElement ParseJson(string text)
    {
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static void AssertJsonPropertyNames(JsonElement element, params string[] expected)
    {
        string[] actual = element.EnumerateObject().Select(property => property.Name).OrderBy(name => name, StringComparer.Ordinal).ToArray();
        string[] wanted = expected.OrderBy(name => name, StringComparer.Ordinal).ToArray();
        Assert.Equal(wanted, actual);
    }

    private static async Task<CliResult> RunCliProcessAsync(string cliPath, string[] args)
    {
        var info = new ProcessStartInfo(cliPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        info.Environment.Remove("TSUBASA_UPDATE_FEED");
        info.Environment.Remove("TSUBASA_UPDATE_CHANNEL");
        info.Environment.Remove("TSUBASA_UPDATE_PUBLIC_KEY");
        info.Environment.Remove("TSUBASA_UPDATE_KEY_ID");
        if (!info.Environment.TryGetValue("DOTNET_ROOT", out string? dotnetRoot) || string.IsNullOrEmpty(dotnetRoot))
        {
            string? discovered = FindDotnetRoot();
            if (discovered is not null) info.Environment["DOTNET_ROOT"] = discovered;
        }
        using Process process = Process.Start(info) ?? throw new InvalidOperationException("failed to spawn CLI host");
        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45));
        }
        catch (TimeoutException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }
        return new CliResult(process.ExitCode, await stdoutTask, await stderrTask);
    }

    private static string? FindDotnetRoot()
    {
        string hostName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        string? hostPath = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        string? hostDirectory = string.IsNullOrEmpty(hostPath) ? null : Path.GetDirectoryName(hostPath);
        if (hostDirectory is not null && File.Exists(Path.Combine(hostDirectory, hostName))) return hostDirectory;
        string? processDirectory = Path.GetDirectoryName(Environment.ProcessPath);
        if (processDirectory is not null && File.Exists(Path.Combine(processDirectory, hostName))) return processDirectory;
        string userDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet");
        return File.Exists(Path.Combine(userDirectory, hostName)) ? userDirectory : null;
    }

    private sealed record CliResult(int ExitCode, string Stdout, string Stderr);

    private sealed class StubHandler(Func<Uri, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        private readonly List<Uri> _requests = [];

        public IReadOnlyList<Uri> Requests
        {
            get { lock (_requests) return _requests.ToArray(); }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri uri = request.RequestUri ?? throw new InvalidOperationException("request URI missing");
            lock (_requests) _requests.Add(uri);
            HttpResponseMessage response = await respond(uri).ConfigureAwait(false);
            response.RequestMessage ??= request;
            return response;
        }
    }

    private sealed class TempWorkspace : IDisposable
    {
        public TempWorkspace()
        {
            Root = Path.Combine(Path.GetTempPath(), "TsubasaSharp.UpdateCli.Tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort cleanup of this test's own temp directory.
            }
        }
    }
}
