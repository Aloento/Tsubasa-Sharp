using System.Diagnostics;

namespace TsubasaSharp.Rollout.Tests;

public sealed class RolloutBootstrapTests
{
    private static string CreatePayload(RolloutTestBench bench, string name, IReadOnlyDictionary<string, string> files)
    {
        var directory = Path.Combine(bench.Temp.DirectoryPath, name);
        Directory.CreateDirectory(directory);
        foreach (var (relativePath, content) in files)
        {
            var fullPath = PathRules.CombineUnderRoot(directory, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            File.WriteAllText(fullPath, content);
        }

        return directory;
    }

    private static BootstrapRequest Request(string version, string payloadDirectory) => new()
    {
        Version = version,
        PayloadDirectory = payloadDirectory,
    };

    private static (bool Created, string Error) TryCreateDirectoryLink(string linkPath, string targetPath)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/d /c mklink /J \"{linkPath}\" \"{targetPath}\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                };
                using var process = Process.Start(startInfo);
                if (process is null)
                {
                    return (false, "cmd.exe did not start");
                }

                var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
                if (!process.WaitForExit(10_000))
                {
                    try
                    {
                        process.Kill(entireProcessTree: true);
                    }
                    catch (InvalidOperationException)
                    {
                    }

                    return (false, "mklink timed out");
                }

                return process.ExitCode == 0 ? (true, string.Empty) : (false, output);
            }

            Directory.CreateSymbolicLink(linkPath, targetPath);
            return (true, string.Empty);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException or System.ComponentModel.Win32Exception)
        {
            return (false, ex.Message);
        }
    }

    [Fact]
    public async Task Bootstrap_InitializesLedger_ThenUpgradeAndExplicitRollbackWork()
    {
        using var bench = new RolloutTestBench();
        var installedFiles = RolloutTestBench.PayloadFiles("1.0.0", "installed");
        var payloadDirectory = CreatePayload(bench, "installed-payload", installedFiles);
        var expectedDigest = FileSystemOps.ComputePayloadDigest(payloadDirectory, CancellationToken.None);
        var expectedReleaseId = ReleaseIdentity.Create(SemanticVersion.Parse("1.0.0"), expectedDigest);
        var orchestrator = bench.CreateOrchestrator();

        var result = await orchestrator.BootstrapAsync(Request("1.0.0", payloadDirectory));

        Assert.Equal(RolloutOperationKind.Bootstrap, result.Operation);
        Assert.Equal(RolloutStatus.Succeeded, result.Status);
        Assert.True(result.IsSuccess);
        Assert.Null(result.FailedStage);
        Assert.Null(result.FailureCode);
        Assert.Equal("1.0.0", result.TargetVersion);
        Assert.Equal(expectedReleaseId, result.TargetReleaseId);
        var persisted = bench.ReadState();
        Assert.Equal(expectedReleaseId, persisted.ActiveReleaseId);
        Assert.Equal("1.0.0", persisted.ActiveVersion);
        Assert.Equal(expectedDigest, persisted.ActiveSha256);
        Assert.Equal(expectedReleaseId, result.State.ActiveReleaseId);
        Assert.Equal(expectedDigest, result.State.ActiveSha256);
        Assert.Equal(1, persisted.Generation);
        Assert.Null(persisted.PreviousReleaseId);
        Assert.Null(persisted.PreviousBackupId);
        Assert.Null(persisted.PendingTransactionId);
        Assert.Equal(TimeSpan.Zero, persisted.UpdatedAt.Offset);
        Assert.Equal(RolloutTestBench.TreeFromFiles(installedFiles), RolloutTestBench.Tree(bench.Layout.GetReleaseDirectory(expectedReleaseId)));
        Assert.Empty(RolloutTestBench.StagingEntries(bench.Layout));
        Assert.Empty(bench.Platform.Calls);

        // A manifest version equal to the bootstrapped version is not a new upgrade: the artifact digest differs from the payload digest.
        var sameVersion = bench.BuildPackage("1.0.0");
        var conflict = await orchestrator.UpgradeAsync(bench.Request(sameVersion));
        Assert.Equal(RolloutStatus.Failed, conflict.Status);
        Assert.Equal(RolloutFailureCode.VersionConflict, conflict.FailureCode);
        Assert.Equal(RolloutStage.Preflight, conflict.FailedStage);
        Assert.Equal(expectedReleaseId, bench.ReadState().ActiveReleaseId);
        Assert.Empty(bench.Platform.Calls);

        var package = bench.BuildPackage("2.0.0");
        var upgraded = await orchestrator.UpgradeAsync(bench.Request(package));
        Assert.Equal(RolloutStatus.Succeeded, upgraded.Status);
        Assert.Equal("2.0.0", bench.ReadState().ActiveVersion);
        var afterUpgrade = bench.ReadState();
        Assert.Equal(expectedReleaseId, afterUpgrade.PreviousReleaseId);
        Assert.Equal("1.0.0", afterUpgrade.PreviousVersion);
        Assert.Equal(expectedDigest, afterUpgrade.PreviousSha256);
        Assert.NotNull(afterUpgrade.PreviousBackupId);
        Assert.Single(RolloutTestBench.BackupDirectories(bench.Layout));

        var rolledBack = await orchestrator.RollbackAsync();

        Assert.Equal(RolloutStatus.Succeeded, rolledBack.Status);
        Assert.Equal(RolloutOperationKind.Rollback, rolledBack.Operation);
        var afterRollback = bench.ReadState();
        Assert.Equal(expectedReleaseId, afterRollback.ActiveReleaseId);
        Assert.Equal("1.0.0", afterRollback.ActiveVersion);
        Assert.Equal(expectedDigest, afterRollback.ActiveSha256);
        Assert.Equal(RolloutTestBench.TreeFromFiles(installedFiles), RolloutTestBench.Tree(bench.Layout.GetReleaseDirectory(expectedReleaseId)));
        Assert.Equal(expectedReleaseId, bench.Platform.RunningReleaseId);
    }

    [Fact]
    public async Task Bootstrap_SecondCall_ReportsAlreadyActive_WithoutOverwritingInitializedLayout()
    {
        using var bench = new RolloutTestBench();
        var firstFiles = RolloutTestBench.PayloadFiles("1.0.0", "first");
        var firstPayload = CreatePayload(bench, "first-payload", firstFiles);
        var orchestrator = bench.CreateOrchestrator();
        var first = await orchestrator.BootstrapAsync(Request("1.0.0", firstPayload));
        Assert.Equal(RolloutStatus.Succeeded, first.Status);
        var firstState = bench.ReadState();
        var firstDirectory = bench.Layout.GetReleaseDirectory(firstState.ActiveReleaseId!);
        var firstTree = RolloutTestBench.Tree(firstDirectory);
        var secondPayload = CreatePayload(bench, "second-payload", RolloutTestBench.PayloadFiles("2.0.0", "second"));

        var second = await orchestrator.BootstrapAsync(Request("2.0.0", secondPayload));

        Assert.Equal(RolloutOperationKind.Bootstrap, second.Operation);
        Assert.Equal(RolloutStatus.AlreadyActive, second.Status);
        Assert.True(second.IsSuccess);
        Assert.Equal(firstState.ActiveReleaseId, second.TargetReleaseId);
        Assert.Equal("1.0.0", second.TargetVersion);
        Assert.Equal(firstState.ActiveReleaseId, second.State.ActiveReleaseId);
        Assert.Equal(firstState.Generation, second.State.Generation);
        Assert.Equal(firstState.UpdatedAt, second.State.UpdatedAt);
        Assert.Equal(firstState.ActiveReleaseId, bench.ReadState().ActiveReleaseId);
        Assert.Equal("1.0.0", bench.ReadState().ActiveVersion);
        Assert.Equal(firstTree, RolloutTestBench.Tree(firstDirectory));
        Assert.Equal([firstState.ActiveReleaseId!], RolloutTestBench.ReleaseDirectories(bench.Layout));
        Assert.Empty(RolloutTestBench.StagingEntries(bench.Layout));
        Assert.Empty(bench.Platform.Calls);
    }

    [Fact]
    public async Task Bootstrap_InitializedLayoutWithMissingActivePayload_FailsClosed()
    {
        using var bench = new RolloutTestBench();
        var payloadDirectory = CreatePayload(bench, "installed-payload", RolloutTestBench.PayloadFiles("1.0.0"));
        var orchestrator = bench.CreateOrchestrator();
        var first = await orchestrator.BootstrapAsync(Request("1.0.0", payloadDirectory));
        Assert.Equal(RolloutStatus.Succeeded, first.Status);
        var state = bench.ReadState();
        var activeDirectory = bench.Layout.GetReleaseDirectory(state.ActiveReleaseId!);

        // Remove one required file: the initialized layout must not be repaired or overwritten by a second bootstrap.
        File.Delete(Path.Combine(activeDirectory, "tsubasa-sharp"));
        var missingFile = await orchestrator.BootstrapAsync(Request("2.0.0", payloadDirectory));
        Assert.Equal(RolloutStatus.Failed, missingFile.Status);
        Assert.Equal(RolloutStage.Preflight, missingFile.FailedStage);
        Assert.Equal(RolloutFailureCode.RequiredPayloadMissing, missingFile.FailureCode);
        Assert.Equal(state.ActiveReleaseId, bench.ReadState().ActiveReleaseId);

        Directory.Delete(activeDirectory, recursive: true);
        var missingDirectory = await orchestrator.BootstrapAsync(Request("2.0.0", payloadDirectory));
        Assert.Equal(RolloutStatus.Failed, missingDirectory.Status);
        Assert.Equal(RolloutStage.Preflight, missingDirectory.FailedStage);
        Assert.Equal(RolloutFailureCode.ActivePayloadMissing, missingDirectory.FailureCode);
        Assert.Equal(state.ActiveReleaseId, bench.ReadState().ActiveReleaseId);
        Assert.Equal(state.Generation, bench.ReadState().Generation);
        Assert.Empty(RolloutTestBench.ReleaseDirectories(bench.Layout));
        Assert.Empty(bench.Platform.Calls);
    }

    [Fact]
    public async Task Bootstrap_CorruptState_FailsClosedAndLeavesFileUntouched()
    {
        using var bench = new RolloutTestBench();
        Directory.CreateDirectory(bench.Layout.RootDirectory);
        const string garbage = "{ this is not a rollout ledger";
        File.WriteAllText(bench.Layout.StateFilePath, garbage);
        var payloadDirectory = CreatePayload(bench, "installed-payload", RolloutTestBench.PayloadFiles("1.0.0"));

        var result = await bench.CreateOrchestrator().BootstrapAsync(Request("1.0.0", payloadDirectory));

        Assert.Equal(RolloutStatus.Failed, result.Status);
        Assert.Equal(RolloutStage.Preflight, result.FailedStage);
        Assert.Equal(RolloutFailureCode.StateCorrupt, result.FailureCode);
        Assert.Equal(garbage, File.ReadAllText(bench.Layout.StateFilePath));
        Assert.Empty(RolloutTestBench.ReleaseDirectories(bench.Layout));
        Assert.Empty(RolloutTestBench.StagingEntries(bench.Layout));
        Assert.Empty(bench.Platform.Calls);
    }

    [Fact]
    public async Task Bootstrap_CorruptJournal_FailsClosed()
    {
        using var bench = new RolloutTestBench();
        Directory.CreateDirectory(bench.Layout.RootDirectory);
        File.WriteAllText(bench.Layout.TransactionFilePath, "not a journal");
        var payloadDirectory = CreatePayload(bench, "installed-payload", RolloutTestBench.PayloadFiles("1.0.0"));

        var result = await bench.CreateOrchestrator().BootstrapAsync(Request("1.0.0", payloadDirectory));

        Assert.Equal(RolloutStatus.Failed, result.Status);
        Assert.Equal(RolloutStage.Preflight, result.FailedStage);
        Assert.Equal(RolloutFailureCode.StateCorrupt, result.FailureCode);
        Assert.True(File.Exists(bench.Layout.TransactionFilePath));
        Assert.False(File.Exists(bench.Layout.StateFilePath));
        Assert.Empty(RolloutTestBench.ReleaseDirectories(bench.Layout));
    }

    [Fact]
    public async Task Bootstrap_ValidInterruptedJournal_RequiresRecoveryBeforeBootstrapping()
    {
        using var bench = new RolloutTestBench();
        Directory.CreateDirectory(bench.Layout.RootDirectory);
        var stateBefore = new RolloutState
        {
            ActiveReleaseId = "1.0.0-aaaaaaaaaaaa",
            ActiveVersion = "1.0.0",
            ActiveSha256 = new string('a', 64),
            Generation = 1,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        new RolloutStore(bench.Layout).WriteJournal(new RolloutJournal
        {
            TransactionId = "tx-1",
            Operation = RolloutJournalOperation.Upgrade,
            FromReleaseId = stateBefore.ActiveReleaseId,
            TargetReleaseId = "2.0.0-bbbbbbbbbbbb",
            BackupId = "backup-1",
            StateBefore = stateBefore,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        var payloadDirectory = CreatePayload(bench, "installed-payload", RolloutTestBench.PayloadFiles("1.0.0"));

        var result = await bench.CreateOrchestrator().BootstrapAsync(Request("1.0.0", payloadDirectory));

        Assert.Equal(RolloutStatus.Failed, result.Status);
        Assert.Equal(RolloutStage.Preflight, result.FailedStage);
        Assert.Equal(RolloutFailureCode.RecoveryRequired, result.FailureCode);
        Assert.True(File.Exists(bench.Layout.TransactionFilePath));
        Assert.False(File.Exists(bench.Layout.StateFilePath));
        Assert.Empty(RolloutTestBench.ReleaseDirectories(bench.Layout));
        Assert.Empty(bench.Platform.Calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1.0")]
    [InlineData("v1.0.0")]
    [InlineData("1.0.0.0")]
    [InlineData("01.0.0")]
    [InlineData("1.0.0-01")]
    [InlineData("1.0.0-")]
    [InlineData("1.0.0+")]
    [InlineData(" 1.0.0")]
    public async Task Bootstrap_RejectsNonStrictSemVer(string version)
    {
        using var bench = new RolloutTestBench();
        var payloadDirectory = CreatePayload(bench, "installed-payload", RolloutTestBench.PayloadFiles("1.0.0"));

        var result = await bench.CreateOrchestrator().BootstrapAsync(Request(version, payloadDirectory));

        Assert.Equal(RolloutStatus.Failed, result.Status);
        Assert.Equal(RolloutStage.Preflight, result.FailedStage);
        Assert.Equal(RolloutFailureCode.InvalidVersion, result.FailureCode);
        Assert.False(File.Exists(bench.Layout.StateFilePath));
        Assert.Empty(RolloutTestBench.ReleaseDirectories(bench.Layout));
        Assert.Empty(RolloutTestBench.StagingEntries(bench.Layout));
    }

    [Fact]
    public async Task Bootstrap_RejectsMissingOrOverlappingPayloadDirectory()
    {
        using var bench = new RolloutTestBench();
        Directory.CreateDirectory(bench.Layout.RootDirectory);
        var insideRoot = Path.Combine(bench.Layout.RootDirectory, "installed");
        Directory.CreateDirectory(insideRoot);
        File.WriteAllText(Path.Combine(insideRoot, "tsubasa-sharp"), "binary");
        var orchestrator = bench.CreateOrchestrator();
        var cases = new[]
        {
            "",
            "   ",
            Path.Combine(bench.Temp.DirectoryPath, "does-not-exist"),
            bench.Layout.RootDirectory,
            insideRoot,
            bench.Temp.DirectoryPath,
        };

        foreach (var payloadDirectory in cases)
        {
            var result = await orchestrator.BootstrapAsync(Request("1.0.0", payloadDirectory));
            Assert.Equal(RolloutStatus.Failed, result.Status);
            Assert.Equal(RolloutStage.Preflight, result.FailedStage);
            Assert.Equal(RolloutFailureCode.PayloadInvalid, result.FailureCode);
        }

        Assert.False(File.Exists(bench.Layout.StateFilePath));
        Assert.Empty(RolloutTestBench.ReleaseDirectories(bench.Layout));
        Assert.Empty(RolloutTestBench.StagingEntries(bench.Layout));
        Assert.Empty(bench.Platform.Calls);
    }

    [Fact]
    public async Task Bootstrap_RejectsPayloadMissingRequiredRegularFile()
    {
        using var bench = new RolloutTestBench();
        var payloadDirectory = CreatePayload(bench, "installed-payload", new Dictionary<string, string> { ["share/release.txt"] = "notes" });

        var result = await bench.CreateOrchestrator().BootstrapAsync(Request("1.0.0", payloadDirectory));

        Assert.Equal(RolloutStatus.Failed, result.Status);
        Assert.Equal(RolloutStage.Preflight, result.FailedStage);
        Assert.Equal(RolloutFailureCode.RequiredPayloadMissing, result.FailureCode);
        Assert.Contains("tsubasa-sharp", result.Detail, StringComparison.Ordinal);
        Assert.False(File.Exists(bench.Layout.StateFilePath));
        Assert.Empty(RolloutTestBench.ReleaseDirectories(bench.Layout));
    }

    [Fact]
    public async Task Bootstrap_RejectsLinkInsidePayload_WithoutChangingLayout()
    {
        using var bench = new RolloutTestBench();
        var payloadDirectory = CreatePayload(bench, "installed-payload", RolloutTestBench.PayloadFiles("1.0.0"));
        var externalDirectory = Path.Combine(bench.Temp.DirectoryPath, "external-directory");
        Directory.CreateDirectory(externalDirectory);
        File.WriteAllText(Path.Combine(externalDirectory, "outside.txt"), "not part of the payload");
        var linkPath = Path.Combine(payloadDirectory, "linked");
        var (created, error) = TryCreateDirectoryLink(linkPath, externalDirectory);
        Assert.True(created, "Could not create the test directory link: " + error);

        var result = await bench.CreateOrchestrator().BootstrapAsync(Request("1.0.0", payloadDirectory));

        Assert.Equal(RolloutStatus.Failed, result.Status);
        Assert.Equal(RolloutStage.Preflight, result.FailedStage);
        Assert.Equal(RolloutFailureCode.PayloadUnsafe, result.FailureCode);
        Assert.False(File.Exists(bench.Layout.StateFilePath));
        Assert.Empty(RolloutTestBench.ReleaseDirectories(bench.Layout));
        Assert.Empty(RolloutTestBench.StagingEntries(bench.Layout));
        Assert.True(Directory.Exists(externalDirectory));
    }

    [Fact]
    public async Task Bootstrap_RejectsLinkedPayloadRoot()
    {
        using var bench = new RolloutTestBench();
        var realPayload = CreatePayload(bench, "real-payload", RolloutTestBench.PayloadFiles("1.0.0"));
        var linkedPayload = Path.Combine(bench.Temp.DirectoryPath, "linked-payload");
        var (created, error) = TryCreateDirectoryLink(linkedPayload, realPayload);
        Assert.True(created, "Could not create the test directory link: " + error);

        var result = await bench.CreateOrchestrator().BootstrapAsync(Request("1.0.0", linkedPayload));

        Assert.Equal(RolloutStatus.Failed, result.Status);
        Assert.Equal(RolloutStage.Preflight, result.FailedStage);
        Assert.Equal(RolloutFailureCode.PayloadUnsafe, result.FailureCode);
        Assert.False(File.Exists(bench.Layout.StateFilePath));
        Assert.Empty(RolloutTestBench.ReleaseDirectories(bench.Layout));
    }

    [Fact]
    public async Task Bootstrap_RejectsLinkedRequiredFile_OnPlatformsWithFileLinks()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var bench = new RolloutTestBench();
        var payloadDirectory = CreatePayload(bench, "installed-payload", RolloutTestBench.PayloadFiles("1.0.0"));
        var externalFile = Path.Combine(bench.Temp.DirectoryPath, "external-binary");
        File.WriteAllText(externalFile, "outside binary");
        File.Delete(Path.Combine(payloadDirectory, "tsubasa-sharp"));
        File.CreateSymbolicLink(Path.Combine(payloadDirectory, "tsubasa-sharp"), externalFile);

        var result = await bench.CreateOrchestrator().BootstrapAsync(Request("1.0.0", payloadDirectory));

        Assert.Equal(RolloutStatus.Failed, result.Status);
        Assert.Equal(RolloutStage.Preflight, result.FailedStage);
        Assert.Equal(RolloutFailureCode.PayloadUnsafe, result.FailureCode);
        Assert.False(File.Exists(bench.Layout.StateFilePath));
        Assert.Empty(RolloutTestBench.ReleaseDirectories(bench.Layout));
        Assert.Equal("outside binary", File.ReadAllText(externalFile));
    }

    [Fact]
    public async Task Bootstrap_RejectsBackslashFilename_OnUnix()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var bench = new RolloutTestBench();
        var payloadDirectory = CreatePayload(bench, "installed-payload", RolloutTestBench.PayloadFiles("1.0.0"));
        File.WriteAllText(Path.Combine(payloadDirectory, "not\\portable"), "content");

        var result = await bench.CreateOrchestrator().BootstrapAsync(Request("1.0.0", payloadDirectory));

        Assert.Equal(RolloutStatus.Failed, result.Status);
        Assert.Equal(RolloutStage.Preflight, result.FailedStage);
        Assert.Equal(RolloutFailureCode.PayloadUnsafe, result.FailureCode);
        Assert.False(File.Exists(bench.Layout.StateFilePath));
        Assert.Empty(RolloutTestBench.ReleaseDirectories(bench.Layout));
    }

    [Theory]
    [InlineData("")]
    [InlineData("../escape")]
    [InlineData("a/../../b")]
    [InlineData("/absolute")]
    [InlineData("a\\b")]
    [InlineData("C:/evil")]
    [InlineData("a/./b")]
    [InlineData("a//b")]
    [InlineData("a/")]
    [InlineData("NUL")]
    [InlineData("a/stream:name")]
    [InlineData("trailing.")]
    [InlineData("a/../b")]
    public void PortablePathValidation_RejectsUnsafeNames(string relativePath)
    {
        var exception = Assert.Throws<ReleasePayloadException>(() => InstalledPayloadScanner.ValidatePortableRelativePath(relativePath));
        Assert.Equal(RolloutFailureCode.PayloadUnsafe, exception.Code);
    }

    [Fact]
    public async Task Bootstrap_ReplacesUnreferencedLeftoverRelease_AndCleansStaging()
    {
        using var bench = new RolloutTestBench();
        var installedFiles = RolloutTestBench.PayloadFiles("1.0.0");
        var payloadDirectory = CreatePayload(bench, "installed-payload", installedFiles);
        var digest = FileSystemOps.ComputePayloadDigest(payloadDirectory, CancellationToken.None);
        var releaseId = ReleaseIdentity.Create(SemanticVersion.Parse("1.0.0"), digest);
        var leftoverRelease = bench.Layout.GetReleaseDirectory(releaseId);
        Directory.CreateDirectory(leftoverRelease);
        File.WriteAllText(Path.Combine(leftoverRelease, "stale.txt"), "stale leftover");
        Directory.CreateDirectory(Path.Combine(bench.Layout.StagingDirectory, "bootstrap-interrupted"));
        File.WriteAllText(Path.Combine(bench.Layout.StagingDirectory, "bootstrap-interrupted", "partial"), "partial");

        var result = await bench.CreateOrchestrator().BootstrapAsync(Request("1.0.0", payloadDirectory));

        Assert.Equal(RolloutStatus.Succeeded, result.Status);
        Assert.Equal(releaseId, result.State.ActiveReleaseId);
        Assert.False(File.Exists(Path.Combine(leftoverRelease, "stale.txt")));
        Assert.Equal(RolloutTestBench.TreeFromFiles(installedFiles), RolloutTestBench.Tree(leftoverRelease));
        Assert.Empty(RolloutTestBench.StagingEntries(bench.Layout));
    }

    [Fact]
    public async Task Bootstrap_PreCancelled_LeavesLayoutEmpty_AndReleasesLock()
    {
        using var bench = new RolloutTestBench();
        var payloadDirectory = CreatePayload(bench, "installed-payload", RolloutTestBench.PayloadFiles("1.0.0"));
        var orchestrator = bench.CreateOrchestrator();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => orchestrator.BootstrapAsync(Request("1.0.0", payloadDirectory), cancellation.Token));

        Assert.False(File.Exists(bench.Layout.StateFilePath));
        Assert.Empty(RolloutTestBench.ReleaseDirectories(bench.Layout));
        Assert.Empty(RolloutTestBench.StagingEntries(bench.Layout));
        Assert.Empty(bench.Platform.Calls);

        var retried = await orchestrator.BootstrapAsync(Request("1.0.0", payloadDirectory));
        Assert.Equal(RolloutStatus.Succeeded, retried.Status);
    }
}
