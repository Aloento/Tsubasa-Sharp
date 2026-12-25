namespace TsubasaSharp.Rollout.Tests;

public sealed class RolloutRecoveryAndRobustnessTests
{
    [Fact]
    public async Task RecoverAsync_AfterCrashBeforeSwitch_RestartsRecordedActiveReleaseAndCleansUp()
    {
        using var bench = new RolloutTestBench();
        var initial = bench.SeedActive("1.0.0");
        var package = bench.BuildPackage("2.0.0");
        var crashing = bench.CreateOrchestrator(hooks: new RolloutHooks { BeforeDrain = () => throw new RolloutSimulatedCrashException() });

        await Assert.ThrowsAsync<RolloutSimulatedCrashException>(() => crashing.UpgradeAsync(bench.Request(package)));

        var crashedState = bench.ReadState();
        Assert.Equal(initial, crashedState);
        Assert.Null(crashedState.PendingTransactionId);
        Assert.True(File.Exists(bench.Layout.TransactionFilePath));
        Assert.Equal(initial.ActiveReleaseId, bench.Platform.RunningReleaseId);
        Assert.Equal(2, RolloutTestBench.ReleaseDirectories(bench.Layout).Length);
        Assert.Single(RolloutTestBench.BackupDirectories(bench.Layout));

        bench.Platform.ResetCalls();
        var recovered = await bench.CreateOrchestrator().RecoverAsync();

        Assert.True(recovered.IsSuccess);
        Assert.Equal(RolloutOperationKind.Recover, recovered.Operation);
        Assert.Equal(RolloutStatus.Succeeded, recovered.Status);
        Assert.NotNull(recovered.Recovery);
        Assert.Equal(RecoveryOutcome.Restored, recovered.Recovery!.Outcome);
        Assert.Equal(initial.ActiveReleaseId, recovered.Recovery.ReleaseId);
        Assert.Equal(
            ["start:" + initial.ActiveReleaseId + ":recovery", "health:" + initial.ActiveReleaseId + ":recovery"],
            bench.Platform.Calls);
        Assert.Equal(initial, bench.ReadState());
        Assert.Equal([initial.ActiveReleaseId!], RolloutTestBench.ReleaseDirectories(bench.Layout));
        Assert.Empty(RolloutTestBench.BackupDirectories(bench.Layout));
        Assert.False(File.Exists(bench.Layout.TransactionFilePath));
        Assert.Equal(initial.ActiveReleaseId, bench.Platform.RunningReleaseId);
    }

    [Fact]
    public async Task RecoverAsync_WhenBackupIsMissing_ReportsFailureHonestlyAndKeepsJournal()
    {
        using var bench = new RolloutTestBench();
        var initial = bench.SeedActive("1.0.0");
        var package = bench.BuildPackage("2.0.0");
        var newReleaseId = ReleaseIdentity.Create(package.Manifest.Version, package.Manifest.Sha256);
        var crashing = bench.CreateOrchestrator(hooks: new RolloutHooks { AfterStateReplace = () => throw new RolloutSimulatedCrashException() });
        await Assert.ThrowsAsync<RolloutSimulatedCrashException>(() => crashing.UpgradeAsync(bench.Request(package)));
        var journal = new RolloutStore(bench.Layout).ReadJournal();
        Directory.Delete(bench.Layout.GetBackupDirectory(journal.BackupId), recursive: true);
        bench.Platform.ResetCalls();

        var recovered = await bench.CreateOrchestrator().RecoverAsync();

        Assert.False(recovered.IsSuccess);
        Assert.Equal(RolloutOperationKind.Recover, recovered.Operation);
        Assert.Equal(RolloutStatus.RollbackFailed, recovered.Status);
        Assert.Equal(RolloutStage.Recovery, recovered.FailedStage);
        Assert.Equal(RolloutFailureCode.RecoveryFailed, recovered.FailureCode);
        Assert.NotNull(recovered.Recovery);
        Assert.Equal(RecoveryOutcome.Failed, recovered.Recovery!.Outcome);
        Assert.Equal(initial.ActiveReleaseId, recovered.Recovery.ReleaseId);
        Assert.Contains("backup", recovered.Recovery.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(bench.Platform.Calls);

        var state = bench.ReadState();
        Assert.Equal(newReleaseId, state.ActiveReleaseId);
        Assert.NotNull(state.PendingTransactionId);
        Assert.Equal(state, recovered.State);
        Assert.True(File.Exists(bench.Layout.TransactionFilePath));
    }

    [Fact]
    public async Task RecoverAsync_NoJournal_ReturnsSuccessWithoutServiceCalls()
    {
        using var bench = new RolloutTestBench();
        var initial = bench.SeedActive("1.0.0");
        var orchestrator = bench.CreateOrchestrator();

        var result = await orchestrator.RecoverAsync();

        Assert.True(result.IsSuccess);
        Assert.Equal(RolloutOperationKind.Recover, result.Operation);
        Assert.Equal(RolloutStatus.Succeeded, result.Status);
        Assert.Equal(initial, result.State);
        Assert.Null(result.Recovery);
        Assert.Empty(bench.Platform.Calls);
    }

    [Fact]
    public async Task RecoverAsync_PendingStateWithoutJournal_FailsWithStateCorrupt()
    {
        using var bench = new RolloutTestBench();
        var initial = bench.SeedActive("1.0.0");
        var store = new RolloutStore(bench.Layout);
        store.WriteState(initial with { PendingTransactionId = "0123456789abcdef0123456789abcdef" });

        var result = await bench.CreateOrchestrator().RecoverAsync();

        Assert.False(result.IsSuccess);
        Assert.Equal(RolloutStatus.Failed, result.Status);
        Assert.Equal(RolloutStage.Recovery, result.FailedStage);
        Assert.Equal(RolloutFailureCode.StateCorrupt, result.FailureCode);
        Assert.Empty(bench.Platform.Calls);
    }

    [Fact]
    public async Task Orchestrator_ConcurrentOperationOnSameLayout_ReturnsOperationInProgress()
    {
        using var bench = new RolloutTestBench();
        bench.SeedActive("1.0.0");
        var package = bench.BuildPackage("2.0.0");
        var enteredDrain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowDrainToFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bench.Platform.DrainHandler = async (_, _) =>
        {
            enteredDrain.TrySetResult();
            await allowDrainToFinish.Task;
            bench.Platform.RunningReleaseId = null;
        };
        var firstOrchestrator = bench.CreateOrchestrator();
        var firstTask = firstOrchestrator.UpgradeAsync(bench.Request(package));
        await enteredDrain.Task.WaitAsync(TimeSpan.FromSeconds(15));

        RolloutResult second;
        try
        {
            second = await bench.CreateOrchestrator().UpgradeAsync(bench.Request(package)).WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            allowDrainToFinish.TrySetResult();
        }

        var first = await firstTask;
        Assert.True(first.IsSuccess);
        Assert.Equal(RolloutStatus.Succeeded, first.Status);
        Assert.False(second.IsSuccess);
        Assert.Equal(RolloutOperationKind.Upgrade, second.Operation);
        Assert.Equal(RolloutStatus.Failed, second.Status);
        Assert.Equal(RolloutStage.Preflight, second.FailedStage);
        Assert.Equal(RolloutFailureCode.OperationInProgress, second.FailureCode);
        Assert.Equal("2.0.0", bench.ReadState().ActiveVersion);
        Assert.False(File.Exists(bench.Layout.TransactionFilePath));
        Assert.Empty(RolloutTestBench.StagingEntries(bench.Layout));
    }

    [Fact]
    public async Task UpgradeAsync_Retention_KeepsBoundedReleasesBackupsAndTheRollbackTarget()
    {
        using var bench = new RolloutTestBench();
        bench.SeedActive("1.0.0");
        var options = new RolloutOptions
        {
            RuntimeIdentifier = RolloutTestBench.RuntimeIdentifier,
            RequiredPayloadFiles = RolloutTestBench.RequiredFiles,
            MaxRetainedReleases = 2,
            MaxRetainedBackups = 1,
        };
        var orchestrator = bench.CreateOrchestrator(options: options);

        var v2 = bench.BuildPackage("2.0.0");
        var first = await orchestrator.UpgradeAsync(bench.Request(v2));
        Assert.True(first.IsSuccess);
        Assert.Equal(2, RolloutTestBench.ReleaseDirectories(bench.Layout).Length);
        Assert.Single(RolloutTestBench.BackupDirectories(bench.Layout));

        var v3 = bench.BuildPackage("3.0.0");
        var second = await orchestrator.UpgradeAsync(bench.Request(v3));
        Assert.True(second.IsSuccess);
        var afterSecond = bench.ReadState();
        var v2ReleaseId = ReleaseIdentity.Create(v2.Manifest.Version, v2.Manifest.Sha256);
        var v3ReleaseId = ReleaseIdentity.Create(v3.Manifest.Version, v3.Manifest.Sha256);
        Assert.Equal(v3ReleaseId, afterSecond.ActiveReleaseId);
        Assert.Equal(v2ReleaseId, afterSecond.PreviousReleaseId);
        Assert.Equal([v2ReleaseId, v3ReleaseId], RolloutTestBench.ReleaseDirectories(bench.Layout));
        Assert.Equal([afterSecond.PreviousBackupId!], RolloutTestBench.BackupDirectories(bench.Layout));
        Assert.NotNull(afterSecond.PreviousBackupId);
        Assert.Equal(
            RolloutTestBench.TreeFromFiles(RolloutTestBench.PayloadFiles("2.0.0")),
            RolloutTestBench.Tree(Path.Combine(bench.Layout.GetBackupDirectory(afterSecond.PreviousBackupId!), "payload")));

        // The pruned backup still belongs to the rollback target, so explicit rollback remains possible.
        var rolledBack = await orchestrator.RollbackAsync();

        Assert.True(rolledBack.IsSuccess);
        Assert.Equal(v2ReleaseId, bench.ReadState().ActiveReleaseId);
        Assert.Equal("2.0.0", bench.ReadState().ActiveVersion);
        Assert.Null(bench.ReadState().PreviousReleaseId);
        Assert.Equal(
            RolloutTestBench.TreeFromFiles(RolloutTestBench.PayloadFiles("2.0.0")),
            RolloutTestBench.Tree(bench.Layout.GetReleaseDirectory(v2ReleaseId)));
        Assert.Equal([v2ReleaseId], RolloutTestBench.ReleaseDirectories(bench.Layout));
    }

    [Fact]
    public async Task UpgradeAsync_CorruptStateFile_IsReportedAsStateCorruptWithoutPlatformCalls()
    {
        using var bench = new RolloutTestBench();
        bench.SeedActive("1.0.0");
        File.WriteAllText(bench.Layout.StateFilePath, "{ this is not a valid rollout state");
        var orchestrator = bench.CreateOrchestrator();
        var package = bench.BuildPackage("2.0.0");

        var result = await orchestrator.UpgradeAsync(bench.Request(package));

        Assert.False(result.IsSuccess);
        Assert.Equal(RolloutStatus.Failed, result.Status);
        Assert.Equal(RolloutStage.Preflight, result.FailedStage);
        Assert.Equal(RolloutFailureCode.StateCorrupt, result.FailureCode);
        Assert.Empty(bench.Platform.Calls);
        await Assert.ThrowsAsync<RolloutStateException>(() => orchestrator.GetStateAsync());
    }

    [Fact]
    public void Options_RejectsInvalidPolicySettings()
    {
        using var bench = new RolloutTestBench();
        var valid = new RolloutOptions { RuntimeIdentifier = "linux-x64", RequiredPayloadFiles = ["tsubasa-sharp"] };

        Assert.Throws<ArgumentException>(() => bench.CreateOrchestrator(options: valid with { RuntimeIdentifier = "Linux X64" }));
        Assert.Throws<ArgumentException>(() => bench.CreateOrchestrator(options: valid with { RequiredPayloadFiles = [] }));
        Assert.Throws<ArgumentException>(() => bench.CreateOrchestrator(options: valid with { RequiredPayloadFiles = ["../escape"] }));
        Assert.Throws<ArgumentException>(() => bench.CreateOrchestrator(options: valid with { RequiredPayloadFiles = ["same", "same"] }));
        Assert.Throws<ArgumentException>(() => bench.CreateOrchestrator(options: valid with { MaxRetainedReleases = 1 }));
        Assert.Throws<ArgumentException>(() => bench.CreateOrchestrator(options: valid with { MaxRetainedBackups = 0 }));
        Assert.Throws<ArgumentException>(() => bench.CreateOrchestrator(options: valid with { MaxManifestBytes = 10 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => bench.CreateOrchestrator(options: valid with { ArchiveLimits = new ReleaseArchiveLimits { MaxEntries = 0 } }));
    }
}
