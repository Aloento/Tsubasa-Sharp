using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using TsubasaSharp.Cli;
using TsubasaSharp.Rollout;

namespace TsubasaSharp.Protocol.Tests;

public sealed partial class CliServerProductTests
{
    private const string RolloutTestKeyId = "cli-test-key";
    private const string RolloutTestRuntime = "linux-x64";

    private sealed class FakeCliRolloutPlatform : IRolloutPlatform
    {
        public List<string> Started { get; } = [];
        public int PreflightCount { get; private set; }
        public int DrainCount { get; private set; }
        public int HealthCount { get; private set; }
        public bool FailNextStart { get; set; }
        public Exception? NextStartException { get; set; }
        public bool UnhealthyNextHealth { get; set; }

        public Task<RolloutPreflightDecision> PreflightAsync(RolloutPreflightContext context, CancellationToken cancellationToken)
        {
            PreflightCount++;
            return Task.FromResult(RolloutPreflightDecision.Allow);
        }

        public Task DrainAsync(RolloutDrainContext context, CancellationToken cancellationToken)
        {
            DrainCount++;
            return Task.CompletedTask;
        }

        public Task StartAsync(RolloutStartContext context, CancellationToken cancellationToken)
        {
            if (NextStartException is { } startError)
            {
                NextStartException = null;
                throw startError;
            }
            if (FailNextStart)
            {
                FailNextStart = false;
                throw new InvalidOperationException("injected start failure");
            }
            Started.Add(context.Target.PayloadDirectory);
            return Task.CompletedTask;
        }

        public Task<RolloutHealthDecision> HealthCheckAsync(RolloutHealthContext context, CancellationToken cancellationToken)
        {
            HealthCount++;
            if (UnhealthyNextHealth)
            {
                UnhealthyNextHealth = false;
                return Task.FromResult(RolloutHealthDecision.Unhealthy("injected unhealthy release"));
            }
            return Task.FromResult(RolloutHealthDecision.Ok);
        }
    }

    private sealed class RolloutFixture : IDisposable
    {
        private readonly TempDir _dir = new();
        private readonly ECDsa _signingKey;

        public RolloutFixture()
        {
            Root = Path.Combine(_dir.Path, "rollout");
            Directory.CreateDirectory(Root);
            InstalledV1 = Path.Combine(_dir.Path, "installed-v1");
            Directory.CreateDirectory(InstalledV1);
            File.WriteAllText(Path.Combine(InstalledV1, "tsubasa-sharp"), "v1 payload");
            PublicKeyFile = Path.Combine(_dir.Path, "release-public.pem");
            _signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            Signer = new ReleaseManifestSigner(_signingKey, RolloutTestKeyId);
            File.WriteAllText(PublicKeyFile, Signer.CreateVerificationKey().ExportPem());
        }

        public string Root { get; }
        public string InstalledV1 { get; }
        public string PublicKeyFile { get; }
        public ReleaseManifestSigner Signer { get; }

        public string[] Options(string command)
        {
            List<string> args = [command, "--root", Root, "--public-key", PublicKeyFile, "--key-id", RolloutTestKeyId,
                "--runtime-id", RolloutTestRuntime, "--unit", "fake-tsubasa.service", "--current-link", "none", "--json"];
            return args.ToArray();
        }

        public string BuildArtifact(string version, string payload)
        {
            string versionSlug = version.Replace('.', '-');
            string artifactName = $"tsubasa-sharp-{versionSlug}-{RolloutTestRuntime}.zip";
            string artifactPath = Path.Combine(ArtifactDir, artifactName);
            using (FileStream stream = File.Create(artifactPath))
            using (ZipArchive archive = new(stream, ZipArchiveMode.Create))
            {
                ZipArchiveEntry entry = archive.CreateEntry("tsubasa-sharp");
                using StreamWriter writer = new(entry.Open());
                writer.Write(payload);
            }
            string sha = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(artifactPath)));
            ReleaseManifest manifest = new()
            {
                Version = SemanticVersion.Parse(version),
                RuntimeIdentifier = RolloutTestRuntime,
                ArtifactPath = artifactName,
                Sha256 = sha,
                ReleaseNotes = "CLI rollout test release",
                PublishedAt = DateTimeOffset.UtcNow,
            };
            string manifestPath = Path.Combine(_dir.Path, $"release-{versionSlug}.json");
            File.WriteAllText(manifestPath, Signer.Sign(manifest));
            return manifestPath;
        }

        public string ArtifactDir
        {
            get
            {
                string path = Path.Combine(_dir.Path, "artifacts");
                Directory.CreateDirectory(path);
                return path;
            }
        }

        public void Dispose()
        {
            _signingKey.Dispose();
            _dir.Dispose();
        }
    }

    private static async Task<CliResult> RunRolloutAsync(string[] args, IRolloutPlatform? platform = null)
    {
        using StringWriter stdout = new(CultureInfo.InvariantCulture);
        using StringWriter stderr = new(CultureInfo.InvariantCulture);
        int exit = await RolloutCommand.RunAsync(args, stdout, stderr, platform is null ? null : _ => platform);
        return new CliResult(exit, stdout.ToString(), stderr.ToString());
    }

    [Fact]
    public async Task Rollout_HelpAndUsageErrors_AreStructuredAndDoNotTouchState()
    {
        using RolloutFixture fixture = new();
        CliResult help = await RunRolloutAsync(new[] { "upgrade", "--help" });
        Assert.Equal(0, help.ExitCode);
        Assert.Contains("tsubasa-sharp rollback", help.Stdout);
        Assert.Contains("--current-link", help.Stdout);
        Assert.Contains("rolledBack", help.Stdout);

        CliResult general = await RunCliAsync(new[] { "--help" });
        Assert.Equal(0, general.ExitCode);
        Assert.Contains("tsubasa-sharp upgrade --manifest", general.Stdout);

        CliResult missing = await RunRolloutAsync(new[] { "upgrade", "--root", fixture.Root, "--json" });
        Assert.Equal(2, missing.ExitCode);
        Assert.Contains("--manifest", missing.Stderr);
        Assert.Equal(string.Empty, missing.Stdout);
        Assert.False(File.Exists(Path.Combine(fixture.Root, "state.json")));

        CliResult wrongCommand = await RunRolloutAsync(new[] { "status", "--release-dir", fixture.Root });
        Assert.Equal(2, wrongCommand.ExitCode);
        Assert.Contains("--release-dir is only valid", wrongCommand.Stderr);

        CliResult empty = await RunRolloutAsync(Array.Empty<string>());
        Assert.Equal(2, empty.ExitCode);
        Assert.Contains("rollout requires a command", empty.Stderr);
    }

    [Fact]
    public async Task Rollout_BootstrapUpgradeStatusRollback_IsWiredEndToEndWithInjectedPlatform()
    {
        using RolloutFixture fixture = new();
        FakeCliRolloutPlatform platform = new();

        CliResult emptyStatus = await RunRolloutAsync(new[] { "status", "--root", fixture.Root, "--json" });
        Assert.Equal(0, emptyStatus.ExitCode);
        JsonElement empty = ParseJson(emptyStatus.Stdout);
        Assert.Equal("tsubasa-sharp.rollout.status", empty.GetProperty("schema").GetString());
        Assert.False(empty.GetProperty("initialized").GetBoolean());
        Assert.Equal(JsonValueKind.Null, empty.GetProperty("activeVersion").ValueKind);

        string[] bootstrap = [.. fixture.Options("bootstrap"), "--version", "1.0.0", "--release-dir", fixture.InstalledV1];
        CliResult bootstrapped = await RunRolloutAsync(bootstrap, platform);
        Assert.True(bootstrapped.ExitCode == 0, bootstrapped.Stdout + bootstrapped.Stderr);
        JsonElement boot = ParseJson(bootstrapped.Stdout);
        Assert.Equal("tsubasa-sharp.rollout", boot.GetProperty("schema").GetString());
        Assert.True(boot.GetProperty("ok").GetBoolean());
        Assert.Equal("bootstrap", boot.GetProperty("operation").GetString());
        Assert.Equal("succeeded", boot.GetProperty("status").GetString());
        Assert.Equal(0, boot.GetProperty("exitCode").GetInt32());
        Assert.Equal("1.0.0", boot.GetProperty("state").GetProperty("activeVersion").GetString());
        Assert.Equal(0, platform.DrainCount);
        Assert.Single(platform.Started);
        Assert.Equal(1, platform.HealthCount);
        Assert.Equal("v1 payload", File.ReadAllText(Path.Combine(platform.Started[0], "tsubasa-sharp")));
        string originalState = File.ReadAllText(Path.Combine(fixture.Root, "state.json"));

        CliResult again = await RunRolloutAsync(bootstrap, platform);
        Assert.Equal(0, again.ExitCode);
        Assert.Equal("alreadyActive", ParseJson(again.Stdout).GetProperty("status").GetString());
        Assert.Equal(originalState, File.ReadAllText(Path.Combine(fixture.Root, "state.json")));
        Assert.Equal(2, platform.Started.Count);
        Assert.Equal(2, platform.HealthCount);

        string manifest2 = fixture.BuildArtifact("2.0.0", "v2 payload");
        string[] upgrade2 = [.. fixture.Options("upgrade"), "--manifest", manifest2, "--artifact-dir", fixture.ArtifactDir, "--version", "2.0.0"];
        CliResult upgraded = await RunRolloutAsync(upgrade2, platform);
        Assert.True(upgraded.ExitCode == 0, upgraded.Stdout + upgraded.Stderr);
        JsonElement up = ParseJson(upgraded.Stdout);
        Assert.Equal("succeeded", up.GetProperty("status").GetString());
        Assert.Equal("upgrade", up.GetProperty("operation").GetString());
        Assert.Equal("2.0.0", up.GetProperty("targetVersion").GetString());
        Assert.Equal("2.0.0", up.GetProperty("state").GetProperty("activeVersion").GetString());
        Assert.Equal("1.0.0", up.GetProperty("state").GetProperty("previousVersion").GetString());
        Assert.Equal("injected", up.GetProperty("healthProbe").GetString());
        Assert.Equal(0, up.GetProperty("exitCode").GetInt32());
        Assert.Equal(1, platform.DrainCount);
        Assert.Equal(3, platform.HealthCount);
        Assert.Equal(3, platform.Started.Count);
        Assert.Contains("2.0.0", Path.GetFileName(platform.Started[^1]), StringComparison.Ordinal);
        Assert.Equal("v2 payload", File.ReadAllText(Path.Combine(platform.Started[^1], "tsubasa-sharp")));
        Assert.DoesNotContain("BEGIN PUBLIC KEY", upgraded.Stdout, StringComparison.Ordinal);

        CliResult status = await RunRolloutAsync(new[] { "status", "--root", fixture.Root, "--json" });
        Assert.Equal(0, status.ExitCode);
        JsonElement st = ParseJson(status.Stdout);
        Assert.True(st.GetProperty("initialized").GetBoolean());
        Assert.Equal("2.0.0", st.GetProperty("activeVersion").GetString());
        Assert.Equal("1.0.0", st.GetProperty("previousVersion").GetString());

        CliResult rolledBack = await RunRolloutAsync(fixture.Options("rollback"), platform);
        Assert.True(rolledBack.ExitCode == 0, rolledBack.Stdout + rolledBack.Stderr);
        JsonElement rb = ParseJson(rolledBack.Stdout);
        Assert.Equal("rollback", rb.GetProperty("operation").GetString());
        Assert.Equal("succeeded", rb.GetProperty("status").GetString());
        Assert.Equal("1.0.0", rb.GetProperty("state").GetProperty("activeVersion").GetString());
        Assert.Equal(JsonValueKind.Null, rb.GetProperty("state").GetProperty("previousVersion").ValueKind);
        Assert.Equal(2, platform.DrainCount);
        Assert.Equal(4, platform.Started.Count);
        Assert.Equal("v1 payload", File.ReadAllText(Path.Combine(platform.Started[^1], "tsubasa-sharp")));

        CliResult secondRollback = await RunRolloutAsync(fixture.Options("rollback"), platform);
        Assert.Equal(1, secondRollback.ExitCode);
        JsonElement failedRb = ParseJson(secondRollback.Stdout);
        Assert.False(failedRb.GetProperty("ok").GetBoolean());
        Assert.Equal("failed", failedRb.GetProperty("status").GetString());
        Assert.Equal("noPreviousRelease", failedRb.GetProperty("failureCode").GetString());
        Assert.Equal("1.0.0", failedRb.GetProperty("state").GetProperty("activeVersion").GetString());

        string manifest3 = fixture.BuildArtifact("3.0.0", "v3 payload");
        string[] upgrade3 = [.. fixture.Options("upgrade"), "--manifest", manifest3, "--artifact-dir", fixture.ArtifactDir];
        platform.UnhealthyNextHealth = true;
        CliResult unhealthy = await RunRolloutAsync(upgrade3, platform);
        Assert.Equal(1, unhealthy.ExitCode);
        JsonElement un = ParseJson(unhealthy.Stdout);
        Assert.Equal("rolledBack", un.GetProperty("status").GetString());
        Assert.Equal("healthCheckFailed", un.GetProperty("failureCode").GetString());
        Assert.Equal("1.0.0", un.GetProperty("state").GetProperty("activeVersion").GetString());
        Assert.Equal("restored", un.GetProperty("recovery").GetProperty("outcome").GetString());
        Assert.Equal("1.0.0", un.GetProperty("recovery").GetProperty("version").GetString());
        Assert.Equal("v1 payload", File.ReadAllText(Path.Combine(platform.Started[^1], "tsubasa-sharp")));

        CliResult textRollback = await RunRolloutAsync(new[] { "rollback", "--root", fixture.Root, "--public-key", fixture.PublicKeyFile, "--key-id", RolloutTestKeyId, "--runtime-id", RolloutTestRuntime, "--unit", "fake-tsubasa.service", "--current-link", "none" }, platform);
        Assert.Equal(1, textRollback.ExitCode);
        Assert.Contains("rollout: rollback status=failed", textRollback.Stdout);
        Assert.Contains("noPreviousRelease", textRollback.Stdout);
        Assert.Equal(string.Empty, textRollback.Stderr);
    }

    [Fact]
    public async Task Rollout_Bootstrap_DoesNotRequireAReleasePublicKeyYet()
    {
        using RolloutFixture fixture = new();
        FakeCliRolloutPlatform platform = new();
        string missingKey = Path.Combine(fixture.Root, "not-installed-yet.pem");
        string[] args =
        [
            "bootstrap", "--version", "1.0.0", "--release-dir", fixture.InstalledV1,
            "--root", fixture.Root, "--public-key", missingKey, "--key-id", RolloutTestKeyId,
            "--runtime-id", RolloutTestRuntime, "--unit", "fake-tsubasa.service", "--current-link", "none", "--json",
        ];
        CliResult result = await RunRolloutAsync(args, platform);
        Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        Assert.Equal("succeeded", ParseJson(result.Stdout).GetProperty("status").GetString());
        Assert.Single(platform.Started);
        Assert.Equal(1, platform.HealthCount);
    }

    [Fact]
    public async Task Rollout_BootstrapHealthFailure_KeepsActiveLedgerAndReportsTheIncompleteActivation()
    {
        using RolloutFixture fixture = new();
        FakeCliRolloutPlatform platform = new() { UnhealthyNextHealth = true };
        string[] args = [.. fixture.Options("bootstrap"), "--version", "1.0.0", "--release-dir", fixture.InstalledV1];
        CliResult result = await RunRolloutAsync(args, platform);
        Assert.Equal(1, result.ExitCode);
        JsonElement error = ParseJson(result.Stdout);
        Assert.Equal("tsubasa-sharp.rollout.error", error.GetProperty("schema").GetString());
        Assert.Equal("E_ROLLOUT_BOOTSTRAP_UNHEALTHY", error.GetProperty("code").GetString());
        Assert.Single(platform.Started);
        Assert.Equal(1, platform.HealthCount);
        CliResult status = await RunRolloutAsync(new[] { "status", "--root", fixture.Root, "--json" });
        Assert.Equal(0, status.ExitCode);
        Assert.True(ParseJson(status.Stdout).GetProperty("initialized").GetBoolean());
        Assert.Equal("1.0.0", ParseJson(status.Stdout).GetProperty("activeVersion").GetString());
    }

    [Fact]
    public async Task Rollout_BootstrapStartExceptions_AreStructuredAndKeepActiveLedger()
    {
        Exception[] failures =
        [
            new System.ComponentModel.Win32Exception(2, "injected missing systemctl"),
            new UnauthorizedAccessException("injected access denied"),
        ];
        foreach (Exception thrown in failures)
        {
            using RolloutFixture fixture = new();
            FakeCliRolloutPlatform platform = new() { NextStartException = thrown };
            string[] args = [.. fixture.Options("bootstrap"), "--version", "1.0.0", "--release-dir", fixture.InstalledV1];
            CliResult result = await RunRolloutAsync(args, platform);
            Assert.Equal(1, result.ExitCode);
            JsonElement error = ParseJson(result.Stdout);
            Assert.Equal("tsubasa-sharp.rollout.error", error.GetProperty("schema").GetString());
            Assert.Equal("E_ROLLOUT_BOOTSTRAP_START_FAILED", error.GetProperty("code").GetString());
            Assert.Contains("recorded as active", error.GetProperty("message").GetString());
            Assert.Contains("rollout bootstrap", error.GetProperty("message").GetString());
            Assert.DoesNotContain("rollout recover", error.GetProperty("message").GetString());
            Assert.Equal(string.Empty, result.Stderr);
            Assert.Empty(platform.Started);
            CliResult status = await RunRolloutAsync(new[] { "status", "--root", fixture.Root, "--json" });
            Assert.Equal(0, status.ExitCode);
            Assert.Equal("1.0.0", ParseJson(status.Stdout).GetProperty("activeVersion").GetString());
        }
    }

    [Fact]
    public async Task Rollout_ExpectedVersionMismatchAndBadInputs_FailClosedWithStructuredErrors()
    {
        using RolloutFixture fixture = new();
        FakeCliRolloutPlatform platform = new();
        string[] bootstrap = [.. fixture.Options("bootstrap"), "--version", "1.0.0", "--release-dir", fixture.InstalledV1];
        Assert.Equal(0, (await RunRolloutAsync(bootstrap, platform)).ExitCode);
        string before = File.ReadAllText(Path.Combine(fixture.Root, "state.json"));

        string manifest2 = fixture.BuildArtifact("2.0.0", "v2 payload");
        string[] mismatch = [.. fixture.Options("upgrade"), "--manifest", manifest2, "--artifact-dir", fixture.ArtifactDir, "--version", "3.0.0"];
        CliResult wrongVersion = await RunRolloutAsync(mismatch, platform);
        Assert.Equal(1, wrongVersion.ExitCode);
        JsonElement wrong = ParseJson(wrongVersion.Stdout);
        Assert.Equal("tsubasa-sharp.rollout.error", wrong.GetProperty("schema").GetString());
        Assert.Equal("E_ROLLOUT_VERSION_MISMATCH", wrong.GetProperty("code").GetString());
        Assert.Equal(before, File.ReadAllText(Path.Combine(fixture.Root, "state.json")));
        Assert.Single(platform.Started);
        Assert.Equal(0, platform.DrainCount);

        string invalidExpected = Path.Combine(fixture.Root, "expected.json");
        string[] invalidArgs = [.. fixture.Options("upgrade"), "--manifest", manifest2, "--artifact-dir", fixture.ArtifactDir, "--version", "not-a-version"];
        CliResult invalidVersion = await RunRolloutAsync(invalidArgs, platform);
        Assert.Equal(1, invalidVersion.ExitCode);
        Assert.Equal("E_ROLLOUT_VERSION_INVALID", ParseJson(invalidVersion.Stdout).GetProperty("code").GetString());
        Assert.False(File.Exists(invalidExpected));

        string wrongKey = Path.Combine(fixture.Root, "wrong-key.pem");
        File.WriteAllText(wrongKey, "not a public key");
        string[] badKeyArgs = ["status", "--root", fixture.Root, "--json"];
        string[] withBadKey = ["rollback", "--root", fixture.Root, "--public-key", wrongKey, "--key-id", RolloutTestKeyId, "--runtime-id", RolloutTestRuntime, "--unit", "fake-tsubasa.service", "--current-link", "none", "--json"];
        CliResult badKey = await RunRolloutAsync(withBadKey, platform);
        Assert.Equal(1, badKey.ExitCode);
        Assert.Equal("E_ROLLOUT_KEY_INVALID", ParseJson(badKey.Stdout).GetProperty("code").GetString());
        Assert.DoesNotContain("not a public key", badKey.Stdout, StringComparison.Ordinal);
        Assert.Equal(0, (await RunRolloutAsync(badKeyArgs)).ExitCode);

        string corruptPath = Path.Combine(fixture.Root, "state.json");
        File.WriteAllText(corruptPath, "{broken");
        CliResult corrupt = await RunRolloutAsync(new[] { "status", "--root", fixture.Root, "--json" });
        Assert.Equal(1, corrupt.ExitCode);
        Assert.Equal("E_ROLLOUT_STATE_CORRUPT", ParseJson(corrupt.Stdout).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Rollout_StateFileHealthProbe_RequiresARecentRunningMatchingProcess()
    {
        using TempDir dir = new();
        string path = Path.Combine(dir.Path, "status.json");
        RolloutHealthDecision missing = await RolloutCommand.ProbeHealthAsync(path, TimeSpan.FromMilliseconds(80), CancellationToken.None);
        Assert.False(missing.IsHealthy);
        Assert.Contains("did not confirm", missing.Detail);

        ServiceStateFile.WriteRunning(path, "127.0.0.1:0");
        RolloutHealthDecision running = await RolloutCommand.ProbeHealthAsync(path, TimeSpan.FromSeconds(2), CancellationToken.None);
        Assert.True(running.IsHealthy, running.Detail);

        ServiceStateFile.WriteStopped(path, "127.0.0.1:0");
        RolloutHealthDecision stopped = await RolloutCommand.ProbeHealthAsync(path, TimeSpan.FromMilliseconds(80), CancellationToken.None);
        Assert.False(stopped.IsHealthy);
        Assert.Contains("state=stopped", stopped.Detail);
    }
}
