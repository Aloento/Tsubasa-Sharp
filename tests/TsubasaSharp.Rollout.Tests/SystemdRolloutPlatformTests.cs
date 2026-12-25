namespace TsubasaSharp.Rollout.Tests;

public sealed class SystemdRolloutPlatformTests
{
    private const string Unit = "tsubasa-sharp.service";

    private sealed class FakeCommandRunner : IRolloutCommandRunner
    {
        public List<(string FileName, string[] Arguments)> Calls { get; } = [];

        public Func<string, IReadOnlyList<string>, CancellationToken, Task<RolloutCommandResult>> Handler { get; set; } =
            (_, _, _) => Task.FromResult(new RolloutCommandResult(0, string.Empty, string.Empty));

        public Task<RolloutCommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            Calls.Add((fileName, arguments.ToArray()));
            return Handler(fileName, arguments, cancellationToken);
        }
    }

    private static SystemdRolloutOptions Options(TimeSpan? timeout = null) => new()
    {
        UnitName = Unit,
        ExecutableRelativePath = "tsubasa-sharp",
        CommandTimeout = timeout ?? TimeSpan.FromSeconds(10),
    };

    private static ReleaseTarget Target(string root, string? artifactPath = null) => new()
    {
        ReleaseId = "1.0.0-aaaaaaaaaaaa",
        Version = SemanticVersion.Parse("1.0.0"),
        Sha256 = new string('a', 64),
        PayloadDirectory = Path.Combine(root, "releases", "1.0.0-aaaaaaaaaaaa"),
        ArtifactPath = artifactPath,
    };

    private static RolloutDrainContext DrainContext(string root) => new()
    {
        Operation = RolloutOperationKind.Upgrade,
        Layout = new RolloutLayout(root),
        State = RolloutState.Empty,
        Target = Target(root),
    };

    private static RolloutStartContext StartContext(string root) => new()
    {
        Operation = RolloutOperationKind.Upgrade,
        Layout = new RolloutLayout(root),
        Target = Target(root),
        IsRecovery = false,
    };

    private static RolloutHealthContext HealthContext(string root) => new()
    {
        Operation = RolloutOperationKind.Upgrade,
        Layout = new RolloutLayout(root),
        Target = Target(root),
        IsRecovery = false,
    };

    [Fact]
    public async Task Preflight_AllowsWhenArtifactExistsAndUnitIsLoaded()
    {
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.DirectoryPath, "root");
        Directory.CreateDirectory(root);
        var artifact = Path.Combine(temp.DirectoryPath, "release.zip");
        File.WriteAllText(artifact, "artifact");
        var runner = new FakeCommandRunner();
        var platform = new SystemdRolloutPlatform(Options(), runner);
        var context = new RolloutPreflightContext
        {
            Operation = RolloutOperationKind.Upgrade,
            Layout = new RolloutLayout(root),
            State = RolloutState.Empty,
            Target = Target(root, artifact),
        };

        var decision = await platform.PreflightAsync(context, CancellationToken.None);

        Assert.True(decision.Allowed);
        Assert.Null(decision.Reason);
        Assert.Equal(["cat", Unit], runner.Calls[0].Arguments);
        Assert.Equal("systemctl", runner.Calls[0].FileName);
    }

    [Fact]
    public async Task Preflight_RejectsMissingArtifactWithoutRunningCommands()
    {
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.DirectoryPath, "root");
        Directory.CreateDirectory(root);
        var runner = new FakeCommandRunner();
        var platform = new SystemdRolloutPlatform(Options(), runner);
        var context = new RolloutPreflightContext
        {
            Operation = RolloutOperationKind.Upgrade,
            Layout = new RolloutLayout(root),
            State = RolloutState.Empty,
            Target = Target(root, Path.Combine(temp.DirectoryPath, "missing.zip")),
        };

        var decision = await platform.PreflightAsync(context, CancellationToken.None);

        Assert.False(decision.Allowed);
        Assert.Contains("artifact", decision.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task Preflight_RejectsMissingUnitAndMissingRoot()
    {
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.DirectoryPath, "root");
        Directory.CreateDirectory(root);
        var runner = new FakeCommandRunner
        {
            Handler = (_, _, _) => Task.FromResult(new RolloutCommandResult(1, string.Empty, "Unit tsubasa-sharp.service could not be found.")),
        };
        var platform = new SystemdRolloutPlatform(Options(), runner);
        var context = new RolloutPreflightContext
        {
            Operation = RolloutOperationKind.Rollback,
            Layout = new RolloutLayout(root),
            State = RolloutState.Empty,
            Target = Target(root),
        };

        var decision = await platform.PreflightAsync(context, CancellationToken.None);

        Assert.False(decision.Allowed);
        Assert.Contains("could not be found", decision.Reason, StringComparison.Ordinal);
        Assert.Equal(["cat", Unit], runner.Calls[0].Arguments);
    }

    [Fact]
    public async Task Drain_StopsUnitAndReportsFailure()
    {
        using var temp = new TempDirectory();
        var runner = new FakeCommandRunner();
        var platform = new SystemdRolloutPlatform(Options(), runner);

        await platform.DrainAsync(DrainContext(temp.DirectoryPath), CancellationToken.None);

        Assert.Equal(["stop", Unit], runner.Calls[0].Arguments);
        runner.Handler = (_, _, _) => Task.FromResult(new RolloutCommandResult(5, string.Empty, "Access denied"));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => platform.DrainAsync(DrainContext(temp.DirectoryPath), CancellationToken.None));
        Assert.Contains("systemctl stop", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Access denied", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Start_StartsUnitAndReportsFailure()
    {
        using var temp = new TempDirectory();
        var runner = new FakeCommandRunner();
        var platform = new SystemdRolloutPlatform(Options(), runner);

        await platform.StartAsync(StartContext(temp.DirectoryPath), CancellationToken.None);
        Assert.Equal(["start", Unit], runner.Calls[0].Arguments);

        runner.Handler = (_, _, _) => Task.FromResult(new RolloutCommandResult(1, string.Empty, "Job failed"));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => platform.StartAsync(StartContext(temp.DirectoryPath), CancellationToken.None));
        Assert.Contains("Job failed", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HealthCheck_UsesIsActiveAndOptionalProbe()
    {
        using var temp = new TempDirectory();
        var runner = new FakeCommandRunner();
        var platform = new SystemdRolloutPlatform(Options(), runner);

        var active = await platform.HealthCheckAsync(HealthContext(temp.DirectoryPath), CancellationToken.None);
        Assert.True(active.IsHealthy);
        Assert.Equal(["is-active", "--quiet", Unit], runner.Calls[0].Arguments);

        var probeCalls = 0;
        var probeHealthy = true;
        var withProbe = new SystemdRolloutPlatform(
            Options(),
            runner,
            (_, _) =>
            {
                probeCalls++;
                return Task.FromResult(probeHealthy ? RolloutHealthDecision.Ok : RolloutHealthDecision.Unhealthy("handshake failed"));
            });
        Assert.True((await withProbe.HealthCheckAsync(HealthContext(temp.DirectoryPath), CancellationToken.None)).IsHealthy);
        probeHealthy = false;
        var unhealthy = await withProbe.HealthCheckAsync(HealthContext(temp.DirectoryPath), CancellationToken.None);
        Assert.False(unhealthy.IsHealthy);
        Assert.Contains("handshake failed", unhealthy.Detail, StringComparison.Ordinal);
        Assert.Equal(2, probeCalls);

        runner.Handler = (_, _, _) => Task.FromResult(new RolloutCommandResult(3, "inactive", string.Empty));
        var inactivePlatform = new SystemdRolloutPlatform(Options(), runner, (_, _) => throw new InvalidOperationException("must not be called"));
        var inactive = await inactivePlatform.HealthCheckAsync(HealthContext(temp.DirectoryPath), CancellationToken.None);
        Assert.False(inactive.IsHealthy);
        Assert.Contains("not active", inactive.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HealthCheck_ProbeException_IsReportedAsUnhealthy()
    {
        using var temp = new TempDirectory();
        var runner = new FakeCommandRunner();
        var platform = new SystemdRolloutPlatform(
            Options(),
            runner,
            (_, _) => throw new InvalidOperationException("probe exploded"));

        var decision = await platform.HealthCheckAsync(HealthContext(temp.DirectoryPath), CancellationToken.None);

        Assert.False(decision.IsHealthy);
        Assert.Contains("probe exploded", decision.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Commands_TimeoutAndCallerCancellation_AreDistinguished()
    {
        using var temp = new TempDirectory();
        var runner = new FakeCommandRunner
        {
            Handler = async (_, _, token) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return new RolloutCommandResult(0, string.Empty, string.Empty);
            },
        };
        var platform = new SystemdRolloutPlatform(Options(TimeSpan.FromMilliseconds(50)), runner);

        await Assert.ThrowsAsync<TimeoutException>(() => platform.DrainAsync(DrainContext(temp.DirectoryPath), CancellationToken.None));

        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));
        var slowPlatform = new SystemdRolloutPlatform(Options(TimeSpan.FromSeconds(10)), runner);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slowPlatform.DrainAsync(DrainContext(temp.DirectoryPath), cancellation.Token));
    }

    [Fact]
    public void Constructor_RejectsUnsafeOrMalformedOptions()
    {
        Assert.Throws<ArgumentException>(() => new SystemdRolloutPlatform(Options() with { UnitName = "--all" }));
        Assert.Throws<ArgumentException>(() => new SystemdRolloutPlatform(Options() with { UnitName = "name with space" }));
        Assert.Throws<ArgumentException>(() => new SystemdRolloutPlatform(Options() with { UnitName = "a/b" }));
        Assert.Throws<ArgumentException>(() => new SystemdRolloutPlatform(Options() with { UnitName = string.Empty }));
        Assert.Throws<ArgumentException>(() => new SystemdRolloutPlatform(Options() with { ExecutableRelativePath = "../launcher" }));
        Assert.Throws<ArgumentException>(() => new SystemdRolloutPlatform(Options() with { ExecutableRelativePath = "/abs/launcher" }));
        Assert.Throws<ArgumentException>(() => new SystemdRolloutPlatform(Options() with { ExecutableRelativePath = "a\\b" }));
        Assert.Throws<ArgumentException>(() => new SystemdRolloutPlatform(Options() with { SystemctlPath = " " }));
        Assert.Throws<ArgumentException>(() => new SystemdRolloutPlatform(Options(TimeSpan.Zero)));
        Assert.Throws<ArgumentException>(() => new SystemdRolloutPlatform(Options(TimeSpan.FromMinutes(11))));
        Assert.Throws<ArgumentNullException>(() => new SystemdRolloutPlatform(null!));
    }

    [Fact]
    public async Task Orchestrator_WithSystemdPlatform_UpgradesEndToEndThroughInjectedRunner()
    {
        using var bench = new RolloutTestBench();
        bench.SeedActive("1.0.0");
        var package = bench.BuildPackage("2.0.0");
        var runner = new FakeCommandRunner();
        var platform = new SystemdRolloutPlatform(
            Options(),
            runner,
            (context, _) => Task.FromResult(context.Target.Version == package.Manifest.Version
                ? RolloutHealthDecision.Ok
                : RolloutHealthDecision.Unhealthy("probe expects 2.0.0")));
        var options = new RolloutOptions { RuntimeIdentifier = RolloutTestBench.RuntimeIdentifier, RequiredPayloadFiles = RolloutTestBench.RequiredFiles };
        var orchestrator = new RolloutOrchestrator(bench.Layout, platform, bench.Trust, options);

        var result = await orchestrator.UpgradeAsync(bench.Request(package));

        Assert.True(result.IsSuccess);
        Assert.Equal(RolloutStatus.Succeeded, result.Status);
        Assert.Equal("2.0.0", bench.ReadState().ActiveVersion);
        Assert.Equal(
            [
                new[] { "cat", Unit },
                new[] { "stop", Unit },
                new[] { "start", Unit },
                new[] { "is-active", "--quiet", Unit },
            ],
            runner.Calls.Select(call => call.Arguments).ToArray());
    }
}
