namespace TsubasaSharp.Rollout.Tests;

public sealed class SystemdRolloutPlatformLinkTests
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

    private sealed class FakeLinkSwitcher : IActiveReleaseLinkSwitcher
    {
        public List<(string LinkPath, string TargetDirectory)> Calls { get; } = [];

        public string? CurrentTarget { get; private set; }

        public Action<string, string>? OnPoint { get; set; }

        public void PointTo(string linkPath, string targetDirectory)
        {
            Calls.Add((linkPath, targetDirectory));
            OnPoint?.Invoke(linkPath, targetDirectory);
            CurrentTarget = targetDirectory;
        }
    }

    private static SystemdRolloutOptions Options(string? activeSymlinkPath = null) => new()
    {
        UnitName = Unit,
        ExecutableRelativePath = "tsubasa-sharp",
        CommandTimeout = TimeSpan.FromSeconds(10),
        ActiveSymlinkPath = activeSymlinkPath,
    };

    private static ReleaseTarget CreateRelease(RolloutLayout layout, string releaseId, string version, bool createPayload = true)
    {
        var payloadDirectory = layout.GetReleaseDirectory(releaseId);
        if (createPayload)
        {
            Directory.CreateDirectory(payloadDirectory);
            File.WriteAllText(Path.Combine(payloadDirectory, "tsubasa-sharp"), "binary:" + version);
        }

        return new ReleaseTarget
        {
            ReleaseId = releaseId,
            Version = SemanticVersion.Parse(version),
            Sha256 = new string('a', 64),
            PayloadDirectory = payloadDirectory,
        };
    }

    private static RolloutStartContext StartContext(RolloutLayout layout, ReleaseTarget target, RolloutOperationKind operation = RolloutOperationKind.Upgrade)
    {
        return new RolloutStartContext
        {
            Operation = operation,
            Layout = layout,
            Target = target,
            IsRecovery = false,
        };
    }

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    [Fact]
    public async Task StartAsync_WithActiveLink_PointsLinkBeforeSystemctlStart_AndRollbackRepointsToOldTarget()
    {
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.DirectoryPath, "root");
        var layout = new RolloutLayout(root);
        Directory.CreateDirectory(layout.RootDirectory);
        var oldTarget = CreateRelease(layout, "1.0.0-aaaaaaaaaaaa", "1.0.0");
        var newTarget = CreateRelease(layout, "2.0.0-bbbbbbbbbbbb", "2.0.0");
        var linkPath = Path.Combine(root, "current");
        var switcher = new FakeLinkSwitcher();
        var runner = new FakeCommandRunner();
        var events = new List<string>();
        var linkSeenAtStart = new List<string?>();
        switcher.OnPoint = (_, targetDirectory) => events.Add("link:" + Path.GetFileName(targetDirectory));
        runner.Handler = (_, arguments, _) =>
        {
            events.Add("systemctl:" + arguments[0]);
            if (arguments[0] == "start")
            {
                linkSeenAtStart.Add(switcher.CurrentTarget);
            }

            return Task.FromResult(new RolloutCommandResult(0, string.Empty, string.Empty));
        };
        var platform = new SystemdRolloutPlatform(Options(linkPath), runner, null, switcher);

        await platform.StartAsync(StartContext(layout, newTarget), CancellationToken.None);

        Assert.Equal([linkPath], switcher.Calls.Select(call => call.LinkPath).ToArray());
        Assert.Equal([newTarget.PayloadDirectory], switcher.Calls.Select(call => call.TargetDirectory).ToArray());
        Assert.Equal(["link:2.0.0-bbbbbbbbbbbb", "systemctl:start"], events);
        Assert.Equal([newTarget.PayloadDirectory], linkSeenAtStart);
        Assert.Equal([["start", Unit]], runner.Calls.Select(call => call.Arguments).ToArray());
        Assert.Equal(newTarget.PayloadDirectory, switcher.CurrentTarget);

        events.Clear();
        runner.Calls.Clear();
        linkSeenAtStart.Clear();
        await platform.StartAsync(StartContext(layout, oldTarget, RolloutOperationKind.Rollback), CancellationToken.None);

        Assert.Equal([newTarget.PayloadDirectory, oldTarget.PayloadDirectory], switcher.Calls.Select(call => call.TargetDirectory).ToArray());
        Assert.Equal(["link:1.0.0-aaaaaaaaaaaa", "systemctl:start"], events);
        Assert.Equal([oldTarget.PayloadDirectory], linkSeenAtStart);
        Assert.Equal(oldTarget.PayloadDirectory, switcher.CurrentTarget);
    }

    [Fact]
    public async Task StartAsync_WithActiveLink_WhenSwitcherFails_DoesNotRunSystemctl()
    {
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.DirectoryPath, "root");
        var layout = new RolloutLayout(root);
        Directory.CreateDirectory(layout.RootDirectory);
        var target = CreateRelease(layout, "1.0.0-aaaaaaaaaaaa", "1.0.0");
        var linkPath = Path.Combine(root, "current");
        var switcher = new FakeLinkSwitcher { OnPoint = (_, _) => throw new InvalidOperationException("simulated link failure") };
        var runner = new FakeCommandRunner();
        var platform = new SystemdRolloutPlatform(Options(linkPath), runner, null, switcher);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => platform.StartAsync(StartContext(layout, target), CancellationToken.None));

        Assert.Contains("simulated link failure", exception.Message, StringComparison.Ordinal);
        Assert.Empty(runner.Calls);
        Assert.Null(switcher.CurrentTarget);
    }

    [Fact]
    public async Task StartAsync_WithActiveLink_RejectsMissingOrOutsidePayload_AndUnsafeLinkPaths_BeforeTouchingAnything()
    {
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.DirectoryPath, "root");
        var layout = new RolloutLayout(root);
        Directory.CreateDirectory(layout.RootDirectory);
        var validTarget = CreateRelease(layout, "1.0.0-aaaaaaaaaaaa", "1.0.0");
        var missingPayload = CreateRelease(layout, "2.0.0-bbbbbbbbbbbb", "2.0.0", createPayload: false);
        var outsideDirectory = Path.Combine(temp.DirectoryPath, "outside-payload");
        Directory.CreateDirectory(outsideDirectory);
        File.WriteAllText(Path.Combine(outsideDirectory, "tsubasa-sharp"), "binary");
        var outsideTarget = validTarget with { PayloadDirectory = outsideDirectory };
        var rootAsPayload = validTarget with { PayloadDirectory = root };
        var validLinkPath = Path.Combine(root, "current");

        async Task AssertRejectedAsync(string linkPath, ReleaseTarget target)
        {
            var switcher = new FakeLinkSwitcher();
            var runner = new FakeCommandRunner();
            var platform = new SystemdRolloutPlatform(Options(linkPath), runner, null, switcher);
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => platform.StartAsync(StartContext(layout, target), CancellationToken.None));
            Assert.NotEmpty(exception.Message);
            Assert.Empty(switcher.Calls);
            Assert.Null(switcher.CurrentTarget);
            Assert.Empty(runner.Calls);
        }

        await AssertRejectedAsync(validLinkPath, missingPayload);
        await AssertRejectedAsync(validLinkPath, outsideTarget);
        await AssertRejectedAsync(validLinkPath, rootAsPayload);
        await AssertRejectedAsync(root, validTarget);
        await AssertRejectedAsync(layout.ReleasesDirectory, validTarget);
        await AssertRejectedAsync(Path.Combine(layout.ReleasesDirectory, "current"), validTarget);
        await AssertRejectedAsync(Path.Combine(layout.BackupsDirectory, "current"), validTarget);
        await AssertRejectedAsync(Path.Combine(root, "missing-parent", "current"), validTarget);
        Assert.True(Directory.Exists(validTarget.PayloadDirectory));
    }

    [Fact]
    public async Task StartAsync_WithActiveLink_NormalizesTrailingSeparator_AndPassesTargetDirectory()
    {
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.DirectoryPath, "root");
        var layout = new RolloutLayout(root);
        Directory.CreateDirectory(layout.RootDirectory);
        var target = CreateRelease(layout, "1.0.0-aaaaaaaaaaaa", "1.0.0");
        var linkPath = Path.Combine(root, "current");
        var switcher = new FakeLinkSwitcher();
        var runner = new FakeCommandRunner();
        var platform = new SystemdRolloutPlatform(Options(linkPath + Path.DirectorySeparatorChar), runner, null, switcher);

        await platform.StartAsync(StartContext(layout, target), CancellationToken.None);

        Assert.Equal(linkPath, switcher.Calls[0].LinkPath);
        Assert.Equal(target.PayloadDirectory, switcher.Calls[0].TargetDirectory);
        Assert.Equal(["start", Unit], runner.Calls[0].Arguments);
    }

    [Fact]
    public void Constructor_RejectsNonAbsoluteEmptyAndRootActiveLinkPaths()
    {
        Assert.Throws<ArgumentException>(() => new SystemdRolloutPlatform(Options("relative/current")));
        Assert.Throws<ArgumentException>(() => new SystemdRolloutPlatform(Options(string.Empty)));
        Assert.Throws<ArgumentException>(() => new SystemdRolloutPlatform(Options("   ")));
        var filesystemRoot = Path.GetPathRoot(Path.GetTempPath())!;
        Assert.Throws<ArgumentException>(() => new SystemdRolloutPlatform(Options(filesystemRoot)));
        Assert.Throws<ArgumentNullException>(() => new SystemdRolloutPlatform(null!));
        var accepted = new SystemdRolloutPlatform(Options(Path.Combine(Path.GetTempPath(), "tsubasa-rollout-link")) with { ActiveSymlinkPath = null });
        Assert.NotNull(accepted);
    }

    [Fact]
    public void DefaultSwitcher_RefusesToReplaceRealDirectoryOrFile_AndRejectsMissingDirectories()
    {
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.DirectoryPath, "root");
        Directory.CreateDirectory(root);
        var target = Path.Combine(root, "release");
        Directory.CreateDirectory(target);
        var switcher = new SymbolicLinkActiveReleaseLinkSwitcher();
        var linkPath = Path.Combine(root, "current");
        Directory.CreateDirectory(linkPath);
        var marker = Path.Combine(linkPath, "keep.txt");
        File.WriteAllText(marker, "must survive");

        var directoryException = Assert.Throws<InvalidOperationException>(() => switcher.PointTo(linkPath, target));
        Assert.Contains("not a symbolic link", directoryException.Message, StringComparison.Ordinal);
        Assert.Equal("must survive", File.ReadAllText(marker));

        Directory.Delete(linkPath, recursive: true);
        File.WriteAllText(linkPath, "must survive too");
        var fileException = Assert.Throws<InvalidOperationException>(() => switcher.PointTo(linkPath, target));
        Assert.Contains("not a symbolic link", fileException.Message, StringComparison.Ordinal);
        Assert.Equal("must survive too", File.ReadAllText(linkPath));

        Assert.Throws<DirectoryNotFoundException>(() => switcher.PointTo(Path.Combine(root, "new-link"), Path.Combine(root, "missing-release")));
        Assert.Throws<DirectoryNotFoundException>(() => switcher.PointTo(Path.Combine(root, "missing-parent", "new-link"), target));
    }

    [Fact]
    public void DefaultSwitcher_CreatesRepointsAndIsIdempotent_WhenSymbolicLinksAreSupported()
    {
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.DirectoryPath, "root");
        Directory.CreateDirectory(root);
        var oldTarget = Path.Combine(root, "release-old");
        var newTarget = Path.Combine(root, "release-new");
        Directory.CreateDirectory(oldTarget);
        Directory.CreateDirectory(newTarget);
        var linkPath = Path.Combine(root, "current");
        try
        {
            Directory.CreateSymbolicLink(linkPath, oldTarget);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PlatformNotSupportedException or IOException)
        {
            // Creating symbolic links can require Developer Mode on Windows; this test exercises the real link path only where the OS allows it.
            return;
        }

        var switcher = new SymbolicLinkActiveReleaseLinkSwitcher();
        switcher.PointTo(linkPath, newTarget);
        Assert.Equal(Normalize(newTarget), Normalize(new DirectoryInfo(linkPath).LinkTarget!));
        var firstTarget = new DirectoryInfo(linkPath).LinkTarget;

        switcher.PointTo(linkPath, newTarget);
        Assert.Equal(firstTarget, new DirectoryInfo(linkPath).LinkTarget);
        Assert.Equal(Normalize(newTarget), Normalize(new DirectoryInfo(linkPath).LinkTarget!));

        switcher.PointTo(linkPath, oldTarget);
        Assert.Equal(Normalize(oldTarget), Normalize(new DirectoryInfo(linkPath).LinkTarget!));
        Assert.Equal(["current", "release-new", "release-old"], Directory.GetFileSystemEntries(root).Select(path => Path.GetFileName(path)!).Order(StringComparer.Ordinal).ToArray());
        Assert.True(Directory.Exists(oldTarget));
        Assert.True(Directory.Exists(newTarget));
    }

    [Fact]
    public void DefaultSwitcher_ReplacesDanglingLink_WhenSymbolicLinksAreSupported()
    {
        using var temp = new TempDirectory();
        var root = Path.Combine(temp.DirectoryPath, "root");
        Directory.CreateDirectory(root);
        var target = Path.Combine(root, "release");
        Directory.CreateDirectory(target);
        var linkPath = Path.Combine(root, "current");
        try
        {
            Directory.CreateSymbolicLink(linkPath, Path.Combine(root, "dangling-target"));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PlatformNotSupportedException or IOException)
        {
            return;
        }

        new SymbolicLinkActiveReleaseLinkSwitcher().PointTo(linkPath, target);

        Assert.Equal(Normalize(target), Normalize(new DirectoryInfo(linkPath).LinkTarget!));
        Assert.Equal(["current", "release"], Directory.GetFileSystemEntries(root).Select(path => Path.GetFileName(path)!).Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task Orchestrator_WithSystemdActiveLink_WhenNewReleaseIsUnhealthy_AutoRollsBackAndRepointsLinkToOldRelease()
    {
        using var bench = new RolloutTestBench();
        var oldState = bench.SeedActive("1.0.0");
        var oldPayloadDirectory = bench.Layout.GetReleaseDirectory(oldState.ActiveReleaseId!);
        var package = bench.BuildPackage("2.0.0");
        var newReleaseId = ReleaseIdentity.Create(package.Manifest.Version, package.Manifest.Sha256);
        var newPayloadDirectory = bench.Layout.GetReleaseDirectory(newReleaseId);
        var linkPath = Path.Combine(bench.Layout.RootDirectory, "current");
        var switcher = new FakeLinkSwitcher();
        var runner = new FakeCommandRunner();
        var events = new List<string>();
        var linkSeenAtStart = new List<string?>();
        switcher.OnPoint = (_, targetDirectory) => events.Add("link:" + Path.GetFileName(targetDirectory));
        runner.Handler = (_, arguments, _) =>
        {
            events.Add("systemctl:" + arguments[0]);
            if (arguments[0] == "start")
            {
                linkSeenAtStart.Add(switcher.CurrentTarget);
            }

            return Task.FromResult(new RolloutCommandResult(0, string.Empty, string.Empty));
        };
        var platform = new SystemdRolloutPlatform(
            Options(linkPath),
            runner,
            (context, _) => Task.FromResult(context.Target.Version == package.Manifest.Version
                ? RolloutHealthDecision.Unhealthy("simulated failed health probe")
                : RolloutHealthDecision.Ok),
            switcher);
        var orchestrator = new RolloutOrchestrator(
            bench.Layout,
            platform,
            bench.Trust,
            new RolloutOptions { RuntimeIdentifier = RolloutTestBench.RuntimeIdentifier, RequiredPayloadFiles = RolloutTestBench.RequiredFiles },
            new RolloutHooks());

        var result = await orchestrator.UpgradeAsync(bench.Request(package));

        Assert.Equal(RolloutStatus.RolledBack, result.Status);
        Assert.NotNull(result.Recovery);
        Assert.Equal(RecoveryOutcome.Restored, result.Recovery!.Outcome);
        Assert.Equal(oldState.ActiveReleaseId, result.State.ActiveReleaseId);
        Assert.Equal("1.0.0", result.State.ActiveVersion);
        Assert.Equal(oldState.ActiveReleaseId, bench.ReadState().ActiveReleaseId);
        Assert.Equal([newPayloadDirectory, oldPayloadDirectory], switcher.Calls.Select(call => call.TargetDirectory).ToArray());
        Assert.Equal([newPayloadDirectory, oldPayloadDirectory], linkSeenAtStart);
        Assert.Equal(oldPayloadDirectory, switcher.CurrentTarget);
        Assert.Equal([linkPath, linkPath], switcher.Calls.Select(call => call.LinkPath).ToArray());
        Assert.Equal(
            [
                new[] { "cat", Unit },
                new[] { "stop", Unit },
                new[] { "start", Unit },
                new[] { "is-active", "--quiet", Unit },
                new[] { "start", Unit },
                new[] { "is-active", "--quiet", Unit },
            ],
            runner.Calls.Select(call => call.Arguments).ToArray());
        Assert.Equal(
            [
                "systemctl:cat",
                "systemctl:stop",
                "link:" + newReleaseId,
                "systemctl:start",
                "systemctl:is-active",
                "link:" + oldState.ActiveReleaseId,
                "systemctl:start",
                "systemctl:is-active",
            ],
            events);
        Assert.False(Directory.Exists(newPayloadDirectory));
        Assert.True(Directory.Exists(oldPayloadDirectory));
    }
}
