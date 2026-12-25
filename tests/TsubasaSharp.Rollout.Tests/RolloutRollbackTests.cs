namespace TsubasaSharp.Rollout.Tests;

public sealed class RolloutRollbackTests
{
    private static async Task<(RolloutState AfterUpgrade, string V2ReleaseId, TestPackage Package)> UpgradeToV2Async(
        RolloutTestBench bench, RolloutOrchestrator orchestrator, string baseMarker = "")
    {
        bench.SeedActive("1.0.0", marker: baseMarker.Length == 0 ? null : baseMarker);
        var package = bench.BuildPackage("2.0.0", marker: baseMarker.Length == 0 ? null : baseMarker);
        var upgrade = await orchestrator.UpgradeAsync(bench.Request(package));
        Assert.True(upgrade.IsSuccess);
        return (bench.ReadState(), upgrade.TargetReleaseId!, package);
    }

    [Fact]
    public async Task RollbackAsync_AfterUpgrade_RestoresPreviousPayloadAndStartsIt()
    {
        using var bench = new RolloutTestBench();
        var initial = bench.SeedActive("1.0.0");
        var baselinePayload = RolloutTestBench.Tree(bench.Layout.GetReleaseDirectory(initial.ActiveReleaseId!));
        var orchestrator = bench.CreateOrchestrator();
        var package = bench.BuildPackage("2.0.0");
        var upgrade = await orchestrator.UpgradeAsync(bench.Request(package));
        Assert.True(upgrade.IsSuccess);
        var afterUpgrade = bench.ReadState();
        var v2ReleaseId = upgrade.TargetReleaseId!;
        var upgradesBackupId = afterUpgrade.PreviousBackupId!;
        bench.Platform.ResetCalls();

        var result = await orchestrator.RollbackAsync();

        Assert.True(result.IsSuccess);
        Assert.Equal(RolloutOperationKind.Rollback, result.Operation);
        Assert.Equal(RolloutStatus.Succeeded, result.Status);
        Assert.Null(result.FailedStage);
        Assert.Null(result.FailureCode);
        Assert.Null(result.Recovery);
        Assert.Equal(initial.ActiveReleaseId, result.TargetReleaseId);
        Assert.Equal("1.0.0", result.TargetVersion);

        var state = bench.ReadState();
        Assert.Equal(state, result.State);
        Assert.Equal(initial.ActiveReleaseId, state.ActiveReleaseId);
        Assert.Equal("1.0.0", state.ActiveVersion);
        Assert.Equal(initial.ActiveSha256, state.ActiveSha256);
        Assert.Null(state.PreviousReleaseId);
        Assert.Null(state.PreviousVersion);
        Assert.Null(state.PreviousSha256);
        Assert.Null(state.PreviousBackupId);
        Assert.Null(state.PendingTransactionId);
        Assert.True(state.Generation > afterUpgrade.Generation);

        Assert.Equal(initial.ActiveReleaseId, bench.Platform.RunningReleaseId);
        Assert.Equal(
            [
                "preflight:Rollback:" + initial.ActiveReleaseId,
                "drain:Rollback",
                "start:" + initial.ActiveReleaseId + ":normal",
                "health:" + initial.ActiveReleaseId + ":normal",
            ],
            bench.Platform.Calls);
        Assert.False(bench.Platform.Starts[0].IsRecovery);
        Assert.False(bench.Platform.HealthChecks[0].IsRecovery);

        Assert.Equal(baselinePayload, RolloutTestBench.Tree(bench.Layout.GetReleaseDirectory(initial.ActiveReleaseId!)));
        Assert.Equal([initial.ActiveReleaseId!], RolloutTestBench.ReleaseDirectories(bench.Layout));
        Assert.Equal([upgradesBackupId], RolloutTestBench.BackupDirectories(bench.Layout));
        Assert.False(File.Exists(bench.Layout.TransactionFilePath));
        Assert.Empty(RolloutTestBench.StagingEntries(bench.Layout));

        // Rollback consumes the retained target; a second rollback has nothing to switch to.
        bench.Platform.ResetCalls();
        var second = await orchestrator.RollbackAsync();

        Assert.False(second.IsSuccess);
        Assert.Equal(RolloutStatus.Failed, second.Status);
        Assert.Equal(RolloutStage.Preflight, second.FailedStage);
        Assert.Equal(RolloutFailureCode.NoPreviousRelease, second.FailureCode);
        Assert.Empty(bench.Platform.Calls);
        Assert.Equal(state, bench.ReadState());
        Assert.Equal(initial.ActiveReleaseId, bench.Platform.RunningReleaseId);
        Assert.False(File.Exists(bench.Layout.TransactionFilePath));
    }

    [Fact]
    public async Task RollbackAsync_WithNoRetainedPreviousRelease_FailsWithoutTouchingAnything()
    {
        using var bench = new RolloutTestBench();
        var initial = bench.SeedActive("1.0.0");
        var orchestrator = bench.CreateOrchestrator();
        var baselinePayload = RolloutTestBench.Tree(bench.Layout.GetReleaseDirectory(initial.ActiveReleaseId!));

        var result = await orchestrator.RollbackAsync();

        Assert.False(result.IsSuccess);
        Assert.Equal(RolloutOperationKind.Rollback, result.Operation);
        Assert.Equal(RolloutStatus.Failed, result.Status);
        Assert.Equal(RolloutStage.Preflight, result.FailedStage);
        Assert.Equal(RolloutFailureCode.NoPreviousRelease, result.FailureCode);
        Assert.Null(result.Recovery);
        Assert.Empty(bench.Platform.Calls);
        Assert.Equal(initial, bench.ReadState());
        Assert.Equal(initial.ActiveReleaseId, bench.Platform.RunningReleaseId);
        Assert.Equal(baselinePayload, RolloutTestBench.Tree(bench.Layout.GetReleaseDirectory(initial.ActiveReleaseId!)));
        Assert.Empty(RolloutTestBench.BackupDirectories(bench.Layout));
        Assert.False(File.Exists(bench.Layout.TransactionFilePath));
    }

    [Fact]
    public async Task RollbackAsync_MissingBackupDirectory_IsReportedAsBackupMissingWithoutServiceCalls()
    {
        using var bench = new RolloutTestBench();
        var orchestrator = bench.CreateOrchestrator();
        var (afterUpgrade, v2ReleaseId, _) = await UpgradeToV2Async(bench, orchestrator);
        var backupId = afterUpgrade.PreviousBackupId!;
        Directory.Delete(bench.Layout.GetBackupDirectory(backupId), recursive: true);
        var stateBytesBefore = File.ReadAllBytes(bench.Layout.StateFilePath);
        bench.Platform.ResetCalls();

        var result = await orchestrator.RollbackAsync();

        Assert.False(result.IsSuccess);
        Assert.Equal(RolloutStatus.Failed, result.Status);
        Assert.Equal(RolloutStage.Preflight, result.FailedStage);
        Assert.Equal(RolloutFailureCode.BackupMissing, result.FailureCode);
        Assert.Null(result.Recovery);
        Assert.Empty(bench.Platform.Calls);
        Assert.Equal(stateBytesBefore, File.ReadAllBytes(bench.Layout.StateFilePath));
        Assert.Equal(afterUpgrade, bench.ReadState());
        Assert.Equal(v2ReleaseId, bench.Platform.RunningReleaseId);
        Assert.False(File.Exists(bench.Layout.TransactionFilePath));
    }

    [Fact]
    public async Task RollbackAsync_CorruptBackupPayloadOrMetadata_IsReportedAsBackupCorruptBeforeDrain()
    {
        using (var bench = new RolloutTestBench())
        {
            var orchestrator = bench.CreateOrchestrator();
            var (afterUpgrade, v2ReleaseId, _) = await UpgradeToV2Async(bench, orchestrator);
            var backupId = afterUpgrade.PreviousBackupId!;
            var backupPayloadFile = Path.Combine(bench.Layout.GetBackupDirectory(backupId), "payload", "tsubasa-sharp");
            File.AppendAllText(backupPayloadFile, "tampered");
            bench.Platform.ResetCalls();

            var result = await orchestrator.RollbackAsync();

            Assert.False(result.IsSuccess);
            Assert.Equal(RolloutStatus.Failed, result.Status);
            Assert.Equal(RolloutStage.Preflight, result.FailedStage);
            Assert.Equal(RolloutFailureCode.BackupCorrupt, result.FailureCode);
            Assert.Empty(bench.Platform.Calls);
            Assert.Equal(afterUpgrade, bench.ReadState());
            Assert.Equal(v2ReleaseId, bench.Platform.RunningReleaseId);
            Assert.False(File.Exists(bench.Layout.TransactionFilePath));
        }

        using (var bench = new RolloutTestBench())
        {
            var orchestrator = bench.CreateOrchestrator();
            var (afterUpgrade, _, _) = await UpgradeToV2Async(bench, orchestrator);
            var metadataPath = Path.Combine(bench.Layout.GetBackupDirectory(afterUpgrade.PreviousBackupId!), "backup.json");
            File.WriteAllText(metadataPath, "not json");
            bench.Platform.ResetCalls();

            var result = await orchestrator.RollbackAsync();

            Assert.Equal(RolloutFailureCode.BackupCorrupt, result.FailureCode);
            Assert.Empty(bench.Platform.Calls);
            Assert.False(File.Exists(bench.Layout.TransactionFilePath));
        }
    }

    [Fact]
    public async Task RollbackAsync_HealthFailure_RevertsToCurrentReleaseAndReportsFailureHonestly()
    {
        using var bench = new RolloutTestBench();
        var orchestrator = bench.CreateOrchestrator();
        var (afterUpgrade, v2ReleaseId, _) = await UpgradeToV2Async(bench, orchestrator);
        var initial = afterUpgrade.PreviousReleaseId!;
        bench.Platform.UnhealthyReleases.Add(initial);
        bench.Platform.ResetCalls();

        var result = await orchestrator.RollbackAsync();

        Assert.False(result.IsSuccess);
        Assert.Equal(RolloutOperationKind.Rollback, result.Operation);
        Assert.Equal(RolloutStatus.RollbackFailed, result.Status);
        Assert.Equal(RolloutStage.HealthCheck, result.FailedStage);
        Assert.Equal(RolloutFailureCode.HealthCheckFailed, result.FailureCode);
        Assert.NotNull(result.Recovery);
        Assert.Equal(RecoveryOutcome.Restored, result.Recovery!.Outcome);
        Assert.Equal(v2ReleaseId, result.Recovery.ReleaseId);
        Assert.Equal("2.0.0", result.Recovery.Version);
        Assert.Contains("simulated unhealthy release", result.Detail, StringComparison.Ordinal);

        Assert.Equal(
            [
                "preflight:Rollback:" + initial,
                "drain:Rollback",
                "start:" + initial + ":normal",
                "health:" + initial + ":normal",
                "start:" + v2ReleaseId + ":recovery",
                "health:" + v2ReleaseId + ":recovery",
            ],
            bench.Platform.Calls);

        var state = bench.ReadState();
        Assert.Equal(state, result.State);
        Assert.Equal(v2ReleaseId, state.ActiveReleaseId);
        Assert.Equal("2.0.0", state.ActiveVersion);
        Assert.Equal(initial, state.PreviousReleaseId);
        Assert.Equal("1.0.0", state.PreviousVersion);
        Assert.Equal(afterUpgrade.PreviousBackupId, state.PreviousBackupId);
        Assert.Null(state.PendingTransactionId);
        Assert.True(state.Generation > afterUpgrade.Generation);
        Assert.Equal(v2ReleaseId, bench.Platform.RunningReleaseId);
        Assert.Equal([initial, v2ReleaseId], RolloutTestBench.ReleaseDirectories(bench.Layout));
        Assert.Equal([afterUpgrade.PreviousBackupId!], RolloutTestBench.BackupDirectories(bench.Layout));
        Assert.False(File.Exists(bench.Layout.TransactionFilePath));
        Assert.Empty(RolloutTestBench.StagingEntries(bench.Layout));

        // The previous payload was restored intact, so the rollback can be retried once it is healthy.
        bench.Platform.UnhealthyReleases.Remove(initial);
        bench.Platform.ResetCalls();
        var retry = await orchestrator.RollbackAsync();

        Assert.True(retry.IsSuccess);
        Assert.Equal(RolloutStatus.Succeeded, retry.Status);
        Assert.Equal(initial, bench.ReadState().ActiveReleaseId);
        Assert.Null(bench.ReadState().PreviousReleaseId);
        Assert.Equal(initial, bench.Platform.RunningReleaseId);
    }

    [Fact]
    public async Task RollbackAsync_WhenTargetAndRevertBothFail_ReportsFailureAndStaysRecoverable()
    {
        using var bench = new RolloutTestBench();
        var orchestrator = bench.CreateOrchestrator();
        var (afterUpgrade, v2ReleaseId, _) = await UpgradeToV2Async(bench, orchestrator);
        var v1ReleaseId = afterUpgrade.PreviousReleaseId!;
        bench.Platform.UnhealthyReleases.Add(v1ReleaseId);
        bench.Platform.UnhealthyReleases.Add(v2ReleaseId);
        bench.Platform.ResetCalls();

        var result = await orchestrator.RollbackAsync();

        Assert.False(result.IsSuccess);
        Assert.Equal(RolloutStatus.RollbackFailed, result.Status);
        Assert.Equal(RolloutOperationKind.Rollback, result.Operation);
        Assert.Equal(RolloutStage.HealthCheck, result.FailedStage);
        Assert.Equal(RolloutFailureCode.HealthCheckFailed, result.FailureCode);
        Assert.NotNull(result.Recovery);
        Assert.Equal(RecoveryOutcome.Failed, result.Recovery!.Outcome);
        Assert.Equal(v2ReleaseId, result.Recovery.ReleaseId);

        var state = bench.ReadState();
        Assert.Equal(v2ReleaseId, state.ActiveReleaseId);
        Assert.Equal(v1ReleaseId, state.PreviousReleaseId);
        Assert.Null(state.PendingTransactionId);
        Assert.Equal(v2ReleaseId, bench.Platform.RunningReleaseId);
        Assert.True(File.Exists(bench.Layout.TransactionFilePath));
        Assert.Equal([v1ReleaseId, v2ReleaseId], RolloutTestBench.ReleaseDirectories(bench.Layout));
        Assert.Contains(
            "health:" + v2ReleaseId + ":recovery",
            bench.Platform.Calls);

        // Fix both releases, then recovery cleans up the retained journal and a retry succeeds.
        bench.Platform.UnhealthyReleases.Clear();
        bench.Platform.ResetCalls();
        var recovered = await orchestrator.RecoverAsync();

        Assert.True(recovered.IsSuccess);
        Assert.Equal(RolloutOperationKind.Recover, recovered.Operation);
        Assert.Equal(RecoveryOutcome.Restored, recovered.Recovery?.Outcome);
        Assert.Equal(v2ReleaseId, recovered.State.ActiveReleaseId);
        Assert.Equal(v1ReleaseId, recovered.State.PreviousReleaseId);
        Assert.Null(recovered.State.PendingTransactionId);
        Assert.False(File.Exists(bench.Layout.TransactionFilePath));

        bench.Platform.ResetCalls();
        var retry = await orchestrator.RollbackAsync();

        Assert.True(retry.IsSuccess);
        Assert.Equal(RolloutStatus.Succeeded, retry.Status);
        Assert.Equal(v1ReleaseId, bench.ReadState().ActiveReleaseId);
        Assert.Null(bench.ReadState().PreviousReleaseId);
        Assert.Equal(v1ReleaseId, bench.Platform.RunningReleaseId);
    }

    [Fact]
    public async Task RollbackAsync_CrashAfterSwitch_RecoverRestoresTheReleaseThatWasActiveBeforeTheRollback()
    {
        using var bench = new RolloutTestBench();
        var orchestrator = bench.CreateOrchestrator();
        var (afterUpgrade, v2ReleaseId, _) = await UpgradeToV2Async(bench, orchestrator);
        var v1ReleaseId = afterUpgrade.PreviousReleaseId!;
        bench.Platform.ResetCalls();
        var crashing = bench.CreateOrchestrator(hooks: new RolloutHooks { AfterStateReplace = () => throw new RolloutSimulatedCrashException() });

        await Assert.ThrowsAsync<RolloutSimulatedCrashException>(() => crashing.RollbackAsync());

        var crashedState = bench.ReadState();
        Assert.Equal(v1ReleaseId, crashedState.ActiveReleaseId);
        Assert.NotNull(crashedState.PendingTransactionId);
        Assert.Null(crashedState.PreviousReleaseId);
        Assert.True(File.Exists(bench.Layout.TransactionFilePath));
        Assert.Null(bench.Platform.RunningReleaseId);

        var recovered = await bench.CreateOrchestrator().RecoverAsync();

        Assert.True(recovered.IsSuccess);
        Assert.Equal(RolloutStatus.Succeeded, recovered.Status);
        Assert.Equal(RecoveryOutcome.Restored, recovered.Recovery?.Outcome);
        Assert.Equal(v2ReleaseId, recovered.Recovery!.ReleaseId);
        var state = bench.ReadState();
        Assert.Equal(v2ReleaseId, state.ActiveReleaseId);
        Assert.Equal("2.0.0", state.ActiveVersion);
        Assert.Equal(v1ReleaseId, state.PreviousReleaseId);
        Assert.Equal(afterUpgrade.PreviousBackupId, state.PreviousBackupId);
        Assert.Null(state.PendingTransactionId);
        Assert.Equal(v2ReleaseId, bench.Platform.RunningReleaseId);
        Assert.False(File.Exists(bench.Layout.TransactionFilePath));
        Assert.Equal([v1ReleaseId, v2ReleaseId], RolloutTestBench.ReleaseDirectories(bench.Layout));
        Assert.Empty(RolloutTestBench.StagingEntries(bench.Layout));
    }

    [Fact]
    public async Task RollbackAsync_CancelledDuringDrain_RestartsCurrentReleaseAndLeavesStateUntouched()
    {
        using var bench = new RolloutTestBench();
        var orchestrator = bench.CreateOrchestrator();
        var (afterUpgrade, v2ReleaseId, _) = await UpgradeToV2Async(bench, orchestrator);
        var v1ReleaseId = afterUpgrade.PreviousReleaseId!;
        using var cancellation = new CancellationTokenSource();
        bench.Platform.DrainHandler = async (_, token) =>
        {
            cancellation.Cancel();
            await Task.Yield();
            token.ThrowIfCancellationRequested();
        };
        bench.Platform.ResetCalls();

        var result = await orchestrator.RollbackAsync(cancellation.Token);

        Assert.False(result.IsSuccess);
        Assert.Equal(RolloutOperationKind.Rollback, result.Operation);
        Assert.Equal(RolloutStatus.Cancelled, result.Status);
        Assert.Equal(RolloutStage.Drain, result.FailedStage);
        Assert.Equal(RolloutFailureCode.Cancelled, result.FailureCode);
        Assert.Equal(RecoveryOutcome.Restored, result.Recovery?.Outcome);
        Assert.Equal(v2ReleaseId, result.Recovery!.ReleaseId);
        Assert.Equal(afterUpgrade, bench.ReadState());
        Assert.Equal(v2ReleaseId, bench.Platform.RunningReleaseId);
        Assert.False(File.Exists(bench.Layout.TransactionFilePath));
        Assert.Empty(RolloutTestBench.StagingEntries(bench.Layout));
        Assert.Equal(
            ["preflight:Rollback:" + v1ReleaseId, "drain:Rollback", "start:" + v2ReleaseId + ":recovery", "health:" + v2ReleaseId + ":recovery"],
            bench.Platform.Calls);
    }

    [Fact]
    public async Task RollbackAsync_DrainFailure_LeavesCurrentReleaseHealthyAndStateUntouched()
    {
        using var bench = new RolloutTestBench();
        var orchestrator = bench.CreateOrchestrator();
        var (afterUpgrade, v2ReleaseId, _) = await UpgradeToV2Async(bench, orchestrator);
        bench.Platform.DrainHandler = (_, _) => throw new InvalidOperationException("drain failed");
        bench.Platform.ResetCalls();

        var result = await orchestrator.RollbackAsync();

        Assert.False(result.IsSuccess);
        Assert.Equal(RolloutStatus.Failed, result.Status);
        Assert.Equal(RolloutStage.Drain, result.FailedStage);
        Assert.Equal(RolloutFailureCode.DrainFailed, result.FailureCode);
        Assert.Equal(RecoveryOutcome.Restored, result.Recovery?.Outcome);
        Assert.Equal(v2ReleaseId, result.Recovery!.ReleaseId);
        Assert.Equal(afterUpgrade, bench.ReadState());
        Assert.Equal(v2ReleaseId, bench.Platform.RunningReleaseId);
        Assert.False(File.Exists(bench.Layout.TransactionFilePath));
        Assert.Equal([afterUpgrade.PreviousBackupId!], RolloutTestBench.BackupDirectories(bench.Layout));
    }
}
