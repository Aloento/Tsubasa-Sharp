using System.Text.Json.Nodes;

namespace TsubasaSharp.Rollout.Tests;

public sealed class RolloutUpgradeTests
{
    private static string ReleaseId(RolloutTestBench bench, TestPackage package) => ReleaseIdentity.Create(package.Manifest.Version, package.Manifest.Sha256);

    [Fact]
    public async Task UpgradeAsync_HappyPath_BacksUpDrainsSwitchesStartsAndCommits()
    {
        using var bench = new RolloutTestBench();
        var initial = bench.SeedActive("1.0.0");
        var orchestrator = bench.CreateOrchestrator();
        var package = bench.BuildPackage("2.0.0", releaseNotes: "upgrade notes");
        var newReleaseId = ReleaseId(bench, package);
        var baselinePayload = RolloutTestBench.Tree(bench.Layout.GetReleaseDirectory(initial.ActiveReleaseId!));

        var result = await orchestrator.UpgradeAsync(bench.Request(package));

        Assert.True(result.IsSuccess);
        Assert.Equal(RolloutOperationKind.Upgrade, result.Operation);
        Assert.Equal(RolloutStatus.Succeeded, result.Status);
        Assert.Null(result.FailedStage);
        Assert.Null(result.FailureCode);
        Assert.Null(result.Recovery);
        Assert.Empty(result.Warnings);
        Assert.Equal(newReleaseId, result.TargetReleaseId);
        Assert.Equal("2.0.0", result.TargetVersion);

        var state = bench.ReadState();
        Assert.Equal(state, result.State);
        Assert.Equal(newReleaseId, state.ActiveReleaseId);
        Assert.Equal("2.0.0", state.ActiveVersion);
        Assert.Equal(package.Manifest.Sha256, state.ActiveSha256);
        Assert.Equal(initial.ActiveReleaseId, state.PreviousReleaseId);
        Assert.Equal("1.0.0", state.PreviousVersion);
        Assert.Equal(initial.ActiveSha256, state.PreviousSha256);
        Assert.NotNull(state.PreviousBackupId);
        Assert.Null(state.PendingTransactionId);
        Assert.Equal(initial.Generation + 1, state.Generation);
        Assert.True(state.UpdatedAt > initial.UpdatedAt);

        Assert.Equal(newReleaseId, bench.Platform.RunningReleaseId);
        Assert.Equal(
            ["preflight:Upgrade:" + newReleaseId, "drain:Upgrade", "start:" + newReleaseId + ":normal", "health:" + newReleaseId + ":normal"],
            bench.Platform.Calls);
        Assert.False(bench.Platform.Starts[0].IsRecovery);
        Assert.False(bench.Platform.HealthChecks[0].IsRecovery);
        Assert.Equal(package.Manifest.Version, bench.Platform.Starts[0].Target.Version);
        Assert.NotNull(bench.Platform.Starts[0].Target.VerifiedManifest);
        Assert.Equal(package.ArtifactPath, bench.Platform.Starts[0].Target.ArtifactPath);

        var newPayload = RolloutTestBench.PayloadFiles("2.0.0");
        Assert.Equal(RolloutTestBench.TreeFromFiles(newPayload), RolloutTestBench.Tree(bench.Layout.GetReleaseDirectory(newReleaseId)));
        Assert.Equal(newPayload["share/release.txt"], File.ReadAllText(Path.Combine(bench.Layout.GetReleaseDirectory(newReleaseId), "share", "release.txt")));
        Assert.Equal(baselinePayload, RolloutTestBench.Tree(bench.Layout.GetReleaseDirectory(initial.ActiveReleaseId!)));
        Assert.Equal([initial.ActiveReleaseId!, newReleaseId], RolloutTestBench.ReleaseDirectories(bench.Layout));

        var backupDirectory = bench.Layout.GetBackupDirectory(state.PreviousBackupId!);
        Assert.Equal(baselinePayload, RolloutTestBench.Tree(Path.Combine(backupDirectory, "payload")));
        Assert.True(File.Exists(Path.Combine(backupDirectory, "backup.json")));
        Assert.True(File.Exists(Path.Combine(backupDirectory, "state.json")));
        var metadata = new RolloutStore(bench.Layout).ReadBackupMetadata(state.PreviousBackupId!);
        Assert.Equal(initial.ActiveReleaseId, metadata.ReleaseId);
        Assert.Equal("1.0.0", metadata.Version);
        Assert.Equal(initial.ActiveSha256, metadata.Sha256);

        Assert.False(File.Exists(bench.Layout.TransactionFilePath));
        Assert.Empty(RolloutTestBench.StagingEntries(bench.Layout));
    }

    [Fact]
    public async Task UpgradeAsync_TarGzArtifact_IsExtractedAndActivated()
    {
        using var bench = new RolloutTestBench();
        var initial = bench.SeedActive("1.0.0");
        var orchestrator = bench.CreateOrchestrator();
        var package = bench.BuildPackage("2.0.0", tarGz: true);

        var result = await orchestrator.UpgradeAsync(bench.Request(package));

        Assert.Equal(RolloutStatus.Succeeded, result.Status);
        var newReleaseId = ReleaseId(bench, package);
        Assert.Equal("2.0.0", bench.ReadState().ActiveVersion);
        Assert.Equal(RolloutTestBench.TreeFromFiles(RolloutTestBench.PayloadFiles("2.0.0")), RolloutTestBench.Tree(bench.Layout.GetReleaseDirectory(newReleaseId)));
        Assert.Equal(newReleaseId, bench.Platform.RunningReleaseId);
    }

    [Fact]
    public async Task UpgradeAsync_SameVersionAndArtifact_IsIdempotentNoOp()
    {
        using var bench = new RolloutTestBench();
        bench.SeedActive("1.0.0");
        var orchestrator = bench.CreateOrchestrator();
        var package = bench.BuildPackage("2.0.0");
        var first = await orchestrator.UpgradeAsync(bench.Request(package));
        Assert.True(first.IsSuccess);
        var stateBefore = bench.ReadState();
        var backupsBefore = RolloutTestBench.BackupDirectories(bench.Layout);
        var releasesBefore = RolloutTestBench.ReleaseDirectories(bench.Layout);
        bench.Platform.ResetCalls();

        var second = await orchestrator.UpgradeAsync(bench.Request(package));

        Assert.True(second.IsSuccess);
        Assert.Equal(RolloutStatus.AlreadyActive, second.Status);
        Assert.Equal(RolloutOperationKind.Upgrade, second.Operation);
        Assert.Null(second.FailedStage);
        Assert.Null(second.FailureCode);
        Assert.Equal(stateBefore, second.State);
        Assert.Equal(stateBefore, bench.ReadState());
        Assert.Empty(bench.Platform.Calls);
        Assert.Equal(backupsBefore, RolloutTestBench.BackupDirectories(bench.Layout));
        Assert.Equal(releasesBefore, RolloutTestBench.ReleaseDirectories(bench.Layout));
    }

    [Fact]
    public async Task UpgradeAsync_TamperedManifest_IsRejectedBeforeAnyServiceCallOrStateChange()
    {
        using var bench = new RolloutTestBench();
        bench.SeedActive("1.0.0");
        var orchestrator = bench.CreateOrchestrator();
        var package = bench.BuildPackage("2.0.0");
        var node = JsonNode.Parse(package.ManifestJson)!.AsObject();
        node["releaseNotes"] = "tampered after signing";
        File.WriteAllText(package.ManifestPath, node.ToJsonString());
        var stateBytesBefore = File.ReadAllBytes(bench.Layout.StateFilePath);

        var result = await orchestrator.UpgradeAsync(bench.Request(package));

        Assert.False(result.IsSuccess);
        Assert.Equal(RolloutStatus.Failed, result.Status);
        Assert.Equal(RolloutStage.Verify, result.FailedStage);
        Assert.Equal(RolloutFailureCode.ManifestRejected, result.FailureCode);
        Assert.Equal(ReleaseManifestError.InvalidSignature, result.ManifestError);
        Assert.Empty(bench.Platform.Calls);
        Assert.Equal(stateBytesBefore, File.ReadAllBytes(bench.Layout.StateFilePath));
        Assert.Single(RolloutTestBench.ReleaseDirectories(bench.Layout));
        Assert.Empty(RolloutTestBench.BackupDirectories(bench.Layout));
        Assert.False(File.Exists(bench.Layout.TransactionFilePath));
        Assert.Empty(RolloutTestBench.StagingEntries(bench.Layout));
    }

    [Fact]
    public async Task UpgradeAsync_TamperedArtifact_IsRejectedByDigestBeforeBackupOrDrain()
    {
        using var bench = new RolloutTestBench();
        var initial = bench.SeedActive("1.0.0");
        var orchestrator = bench.CreateOrchestrator();
        var package = bench.BuildPackage("2.0.0");
        var bytes = File.ReadAllBytes(package.ArtifactPath);
        bytes[^1] ^= 0x5A;
        File.WriteAllBytes(package.ArtifactPath, bytes);

        var result = await orchestrator.UpgradeAsync(bench.Request(package));

        Assert.False(result.IsSuccess);
        Assert.Equal(RolloutStatus.Failed, result.Status);
        Assert.Equal(RolloutStage.Extract, result.FailedStage);
        Assert.Equal(RolloutFailureCode.ArtifactHashMismatch, result.FailureCode);
        Assert.Equal(["preflight:Upgrade:" + ReleaseId(bench, package)], bench.Platform.Calls);
        Assert.Equal(initial, bench.ReadState());
        Assert.Equal([initial.ActiveReleaseId!], RolloutTestBench.ReleaseDirectories(bench.Layout));
        Assert.Empty(RolloutTestBench.BackupDirectories(bench.Layout));
        Assert.False(File.Exists(bench.Layout.TransactionFilePath));
        Assert.Empty(RolloutTestBench.StagingEntries(bench.Layout));
        Assert.Equal(initial.ActiveReleaseId, bench.Platform.RunningReleaseId);
    }

    [Fact]
    public async Task UpgradeAsync_WrongSignerOrUnknownKey_IsRejected()
    {
        using var bench = new RolloutTestBench();
        bench.SeedActive("1.0.0");
        var orchestrator = bench.CreateOrchestrator();
        using var rogueKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        var sameKeyId = bench.BuildPackage("2.0.0", signer: new ReleaseManifestSigner(rogueKey, "release-test"));
        var first = await orchestrator.UpgradeAsync(bench.Request(sameKeyId));
        Assert.Equal(RolloutFailureCode.ManifestRejected, first.FailureCode);
        Assert.Equal(ReleaseManifestError.InvalidSignature, first.ManifestError);

        var otherKeyId = bench.BuildPackage("2.0.0", signer: new ReleaseManifestSigner(rogueKey, "another-key"));
        var second = await orchestrator.UpgradeAsync(bench.Request(otherKeyId));
        Assert.Equal(RolloutFailureCode.ManifestRejected, second.FailureCode);
        Assert.Equal(ReleaseManifestError.UnknownKey, second.ManifestError);

        Assert.Empty(bench.Platform.Calls);
        Assert.Equal("1.0.0", bench.ReadState().ActiveVersion);
        Assert.Single(RolloutTestBench.ReleaseDirectories(bench.Layout));
    }

    [Fact]
    public async Task UpgradeAsync_DrainFailure_LeavesActiveUntouchedAndRestartsOldRelease()
    {
        using var bench = new RolloutTestBench();
        var initial = bench.SeedActive("1.0.0");
        var orchestrator = bench.CreateOrchestrator();
        var package = bench.BuildPackage("2.0.0");
        var newReleaseId = ReleaseId(bench, package);
        var stateBytesBefore = File.ReadAllBytes(bench.Layout.StateFilePath);
        var baselinePayload = RolloutTestBench.Tree(bench.Layout.GetReleaseDirectory(initial.ActiveReleaseId!));
        bench.Platform.DrainHandler = (_, _) => throw new InvalidOperationException("sessions refused to drain");

        var result = await orchestrator.UpgradeAsync(bench.Request(package));

        Assert.False(result.IsSuccess);
        Assert.Equal(RolloutStatus.Failed, result.Status);
        Assert.Equal(RolloutStage.Drain, result.FailedStage);
        Assert.Equal(RolloutFailureCode.DrainFailed, result.FailureCode);
        Assert.NotNull(result.Recovery);
        Assert.Equal(RecoveryOutcome.Restored, result.Recovery!.Outcome);
        Assert.Equal(initial.ActiveReleaseId, result.Recovery.ReleaseId);
        Assert.Equal(
            ["preflight:Upgrade:" + newReleaseId, "drain:Upgrade", "start:" + initial.ActiveReleaseId + ":recovery", "health:" + initial.ActiveReleaseId + ":recovery"],
            bench.Platform.Calls);
        Assert.Equal(initial, bench.ReadState());
        Assert.Equal(stateBytesBefore, File.ReadAllBytes(bench.Layout.StateFilePath));
        Assert.Equal(initial.ActiveReleaseId, bench.Platform.RunningReleaseId);
        Assert.Equal(baselinePayload, RolloutTestBench.Tree(bench.Layout.GetReleaseDirectory(initial.ActiveReleaseId!)));
        Assert.Equal([initial.ActiveReleaseId!], RolloutTestBench.ReleaseDirectories(bench.Layout));
        Assert.Empty(RolloutTestBench.BackupDirectories(bench.Layout));
        Assert.False(File.Exists(bench.Layout.TransactionFilePath));
        Assert.Empty(RolloutTestBench.StagingEntries(bench.Layout));
    }

    [Fact]
    public async Task UpgradeAsync_HealthCheckFailure_AutoRollsBackRestartsOldAndReportsIt()
    {
        using var bench = new RolloutTestBench();
        var initial = bench.SeedActive("1.0.0");
        var orchestrator = bench.CreateOrchestrator();
        var package = bench.BuildPackage("2.0.0");
        var newReleaseId = ReleaseId(bench, package);
        var baselinePayload = RolloutTestBench.Tree(bench.Layout.GetReleaseDirectory(initial.ActiveReleaseId!));
        bench.Platform.UnhealthyReleases.Add(newReleaseId);

        var result = await orchestrator.UpgradeAsync(bench.Request(package));

        Assert.False(result.IsSuccess);
        Assert.Equal(RolloutOperationKind.Upgrade, result.Operation);
        Assert.Equal(RolloutStatus.RolledBack, result.Status);
        Assert.Equal(RolloutStage.HealthCheck, result.FailedStage);
        Assert.Equal(RolloutFailureCode.HealthCheckFailed, result.FailureCode);
        Assert.NotNull(result.Recovery);
        Assert.Equal(RecoveryOutcome.Restored, result.Recovery!.Outcome);
        Assert.Equal(initial.ActiveReleaseId, result.Recovery.ReleaseId);
        Assert.Equal("1.0.0", result.Recovery.Version);
        Assert.Contains("simulated unhealthy release", result.Detail, StringComparison.Ordinal);

        Assert.Equal(
            [
                "preflight:Upgrade:" + newReleaseId,
                "drain:Upgrade",
                "start:" + newReleaseId + ":normal",
                "health:" + newReleaseId + ":normal",
                "start:" + initial.ActiveReleaseId + ":recovery",
                "health:" + initial.ActiveReleaseId + ":recovery",
            ],
            bench.Platform.Calls);
        Assert.True(bench.Platform.Starts[1].IsRecovery);
        Assert.True(bench.Platform.HealthChecks[1].IsRecovery);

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
        Assert.True(state.Generation > initial.Generation);
        Assert.Equal(initial.ActiveReleaseId, bench.Platform.RunningReleaseId);
        Assert.Equal(baselinePayload, RolloutTestBench.Tree(bench.Layout.GetReleaseDirectory(initial.ActiveReleaseId!)));
        Assert.Equal([initial.ActiveReleaseId!], RolloutTestBench.ReleaseDirectories(bench.Layout));
        Assert.Empty(RolloutTestBench.BackupDirectories(bench.Layout));
        Assert.False(File.Exists(bench.Layout.TransactionFilePath));
        Assert.Empty(RolloutTestBench.StagingEntries(bench.Layout));
    }

    [Fact]
    public async Task UpgradeAsync_StartFailure_AutoRollsBackToOldRelease()
    {
        using var bench = new RolloutTestBench();
        var initial = bench.SeedActive("1.0.0");
        var orchestrator = bench.CreateOrchestrator();
        var package = bench.BuildPackage("2.0.0");
        var newReleaseId = ReleaseId(bench, package);
        bench.Platform.StartHandler = (context, _) =>
        {
            if (!context.IsRecovery && context.Target.ReleaseId == newReleaseId)
            {
                throw new InvalidOperationException("new release failed to start");
            }

            bench.Platform.RunningReleaseId = context.Target.ReleaseId;
            return Task.CompletedTask;
        };

        var result = await orchestrator.UpgradeAsync(bench.Request(package));

        Assert.Equal(RolloutStatus.RolledBack, result.Status);
        Assert.Equal(RolloutStage.Start, result.FailedStage);
        Assert.Equal(RolloutFailureCode.StartFailed, result.FailureCode);
        Assert.Equal(RecoveryOutcome.Restored, result.Recovery?.Outcome);
        Assert.Equal(initial.ActiveReleaseId, bench.ReadState().ActiveReleaseId);
        Assert.Equal("1.0.0", bench.ReadState().ActiveVersion);
        Assert.Equal(initial.ActiveReleaseId, bench.Platform.RunningReleaseId);
        Assert.Equal([initial.ActiveReleaseId!], RolloutTestBench.ReleaseDirectories(bench.Layout));
        Assert.Empty(RolloutTestBench.BackupDirectories(bench.Layout));
        Assert.False(File.Exists(bench.Layout.TransactionFilePath));
    }

    [Fact]
    public async Task UpgradeAsync_WhenRecoveryAlsoFails_ReportsRollbackFailedAndCanRecoverLater()
    {
        using var bench = new RolloutTestBench();
        var initial = bench.SeedActive("1.0.0");
        var orchestrator = bench.CreateOrchestrator();
        var package = bench.BuildPackage("2.0.0");
        var newReleaseId = ReleaseId(bench, package);
        bench.Platform.UnhealthyReleases.Add(newReleaseId);
        bench.Platform.UnhealthyReleases.Add(initial.ActiveReleaseId!);

        var result = await orchestrator.UpgradeAsync(bench.Request(package));

        Assert.False(result.IsSuccess);
        Assert.Equal(RolloutStatus.RollbackFailed, result.Status);
        Assert.Equal(RolloutOperationKind.Upgrade, result.Operation);
        Assert.Equal(RolloutStage.HealthCheck, result.FailedStage);
        Assert.Equal(RolloutFailureCode.HealthCheckFailed, result.FailureCode);
        Assert.NotNull(result.Recovery);
        Assert.Equal(RecoveryOutcome.Failed, result.Recovery!.Outcome);
        Assert.Equal(initial.ActiveReleaseId, result.Recovery.ReleaseId);

        var state = bench.ReadState();
        Assert.Equal(state, result.State);
        Assert.Equal(initial.ActiveReleaseId, state.ActiveReleaseId);
        Assert.Null(state.PendingTransactionId);
        Assert.Null(state.PreviousReleaseId);
        Assert.True(File.Exists(bench.Layout.TransactionFilePath));
        Assert.Contains(newReleaseId, RolloutTestBench.ReleaseDirectories(bench.Layout));
        Assert.NotEmpty(RolloutTestBench.BackupDirectories(bench.Layout));

        // The broken release is fixed; the retained journal lets recovery retry the restart/health check and clean up.
        bench.Platform.UnhealthyReleases.Remove(initial.ActiveReleaseId!);
        bench.Platform.ResetCalls();
        var recovered = await orchestrator.RecoverAsync();

        Assert.True(recovered.IsSuccess);
        Assert.Equal(RolloutOperationKind.Recover, recovered.Operation);
        Assert.Equal(RolloutStatus.Succeeded, recovered.Status);
        Assert.Equal(RecoveryOutcome.Restored, recovered.Recovery?.Outcome);
        Assert.Equal(initial.ActiveReleaseId, recovered.State.ActiveReleaseId);
        Assert.Null(recovered.State.PendingTransactionId);
        Assert.False(File.Exists(bench.Layout.TransactionFilePath));
        Assert.Equal([initial.ActiveReleaseId!], RolloutTestBench.ReleaseDirectories(bench.Layout));
        Assert.Empty(RolloutTestBench.BackupDirectories(bench.Layout));
        Assert.Equal(initial.ActiveReleaseId, bench.Platform.RunningReleaseId);
        Assert.Equal(
            ["start:" + initial.ActiveReleaseId + ":recovery", "health:" + initial.ActiveReleaseId + ":recovery"],
            bench.Platform.Calls);
    }

    [Fact]
    public async Task UpgradeAsync_SwitchWriteFailure_RestoresOldReleaseAndCleansUpTransaction()
    {
        using var bench = new RolloutTestBench();
        var initial = bench.SeedActive("1.0.0");
        var orchestrator = bench.CreateOrchestrator(hooks: new RolloutHooks { BeforeStateReplace = () => throw new IOException("simulated switch failure") });
        var package = bench.BuildPackage("2.0.0");
        var newReleaseId = ReleaseId(bench, package);
        var baselinePayload = RolloutTestBench.Tree(bench.Layout.GetReleaseDirectory(initial.ActiveReleaseId!));

        var result = await orchestrator.UpgradeAsync(bench.Request(package));

        Assert.False(result.IsSuccess);
        Assert.Equal(RolloutStatus.RolledBack, result.Status);
        Assert.Equal(RolloutStage.Switch, result.FailedStage);
        Assert.Equal(RolloutFailureCode.SwitchFailed, result.FailureCode);
        Assert.NotNull(result.Recovery);
        Assert.Equal(RecoveryOutcome.Restored, result.Recovery!.Outcome);
        Assert.Equal(initial.ActiveReleaseId, result.Recovery.ReleaseId);
        Assert.Contains("simulated switch failure", result.Detail, StringComparison.Ordinal);
        Assert.Equal(
            ["preflight:Upgrade:" + newReleaseId, "drain:Upgrade", "start:" + initial.ActiveReleaseId + ":recovery", "health:" + initial.ActiveReleaseId + ":recovery"],
            bench.Platform.Calls);

        var state = bench.ReadState();
        Assert.Equal(initial.ActiveReleaseId, state.ActiveReleaseId);
        Assert.Equal("1.0.0", state.ActiveVersion);
        Assert.Null(state.PendingTransactionId);
        Assert.Null(state.PreviousReleaseId);
        Assert.Null(state.PreviousBackupId);
        Assert.Equal(initial.ActiveReleaseId, bench.Platform.RunningReleaseId);
        Assert.Equal(baselinePayload, RolloutTestBench.Tree(bench.Layout.GetReleaseDirectory(initial.ActiveReleaseId!)));
        Assert.Equal([initial.ActiveReleaseId!], RolloutTestBench.ReleaseDirectories(bench.Layout));
        Assert.Empty(RolloutTestBench.BackupDirectories(bench.Layout));
        Assert.False(File.Exists(bench.Layout.TransactionFilePath));
        Assert.Empty(RolloutTestBench.StagingEntries(bench.Layout));
    }

    [Fact]
    public async Task UpgradeAsync_CrashAfterSwitch_LeavesJournalAndRecoverAsyncRollsBack()
    {
        using var bench = new RolloutTestBench();
        var initial = bench.SeedActive("1.0.0");
        var package = bench.BuildPackage("2.0.0");
        var newReleaseId = ReleaseId(bench, package);
        var baselinePayload = RolloutTestBench.Tree(bench.Layout.GetReleaseDirectory(initial.ActiveReleaseId!));
        var crashing = bench.CreateOrchestrator(hooks: new RolloutHooks { AfterStateReplace = () => throw new RolloutSimulatedCrashException() });

        await Assert.ThrowsAsync<RolloutSimulatedCrashException>(() => crashing.UpgradeAsync(bench.Request(package)));

        var crashedState = bench.ReadState();
        Assert.Equal(newReleaseId, crashedState.ActiveReleaseId);
        Assert.Equal(initial.ActiveReleaseId, crashedState.PreviousReleaseId);
        Assert.NotNull(crashedState.PendingTransactionId);
        Assert.True(File.Exists(bench.Layout.TransactionFilePath));
        Assert.Null(bench.Platform.RunningReleaseId);
        Assert.Empty(RolloutTestBench.StagingEntries(bench.Layout));

        var recoveryOrchestrator = bench.CreateOrchestrator();
        var recovered = await recoveryOrchestrator.RecoverAsync();

        Assert.True(recovered.IsSuccess);
        Assert.Equal(RolloutOperationKind.Recover, recovered.Operation);
        Assert.Equal(RolloutStatus.Succeeded, recovered.Status);
        Assert.NotNull(recovered.Recovery);
        Assert.Equal(RecoveryOutcome.Restored, recovered.Recovery!.Outcome);
        Assert.Equal(initial.ActiveReleaseId, recovered.Recovery.ReleaseId);
        Assert.Equal(
            ["preflight:Upgrade:" + newReleaseId, "drain:Upgrade", "start:" + initial.ActiveReleaseId + ":recovery", "health:" + initial.ActiveReleaseId + ":recovery"],
            bench.Platform.Calls);

        var state = bench.ReadState();
        Assert.Equal(initial.ActiveReleaseId, state.ActiveReleaseId);
        Assert.Equal("1.0.0", state.ActiveVersion);
        Assert.Equal(initial.ActiveSha256, state.ActiveSha256);
        Assert.Null(state.PreviousReleaseId);
        Assert.Null(state.PreviousBackupId);
        Assert.Null(state.PendingTransactionId);
        Assert.Equal(initial.ActiveReleaseId, bench.Platform.RunningReleaseId);
        Assert.Equal(baselinePayload, RolloutTestBench.Tree(bench.Layout.GetReleaseDirectory(initial.ActiveReleaseId!)));
        Assert.Equal([initial.ActiveReleaseId!], RolloutTestBench.ReleaseDirectories(bench.Layout));
        Assert.Empty(RolloutTestBench.BackupDirectories(bench.Layout));
        Assert.False(File.Exists(bench.Layout.TransactionFilePath));

        bench.Platform.ResetCalls();
        var again = await recoveryOrchestrator.RecoverAsync();
        Assert.True(again.IsSuccess);
        Assert.Contains("No interrupted transaction", again.Detail, StringComparison.Ordinal);
        Assert.Empty(bench.Platform.Calls);
    }

    [Fact]
    public async Task UpgradeAsync_AfterCrash_AutomaticallyRecoversBeforeApplyingTheUpgrade()
    {
        using var bench = new RolloutTestBench();
        var initial = bench.SeedActive("1.0.0");
        var package = bench.BuildPackage("2.0.0");
        var newReleaseId = ReleaseId(bench, package);

        await Assert.ThrowsAsync<RolloutSimulatedCrashException>(() =>
            bench.CreateOrchestrator(hooks: new RolloutHooks { AfterStateReplace = () => throw new RolloutSimulatedCrashException() }).UpgradeAsync(bench.Request(package)));
        Assert.Null(bench.Platform.RunningReleaseId);

        var result = await bench.CreateOrchestrator().UpgradeAsync(bench.Request(package));

        Assert.True(result.IsSuccess);
        Assert.Equal(RolloutStatus.Succeeded, result.Status);
        Assert.Contains(result.Warnings, warning => warning.Contains("interrupted", StringComparison.OrdinalIgnoreCase));
        var state = bench.ReadState();
        Assert.Equal(newReleaseId, state.ActiveReleaseId);
        Assert.Equal("2.0.0", state.ActiveVersion);
        Assert.Equal(initial.ActiveReleaseId, state.PreviousReleaseId);
        Assert.Null(state.PendingTransactionId);
        Assert.Equal(newReleaseId, bench.Platform.RunningReleaseId);
        Assert.Equal([initial.ActiveReleaseId!, newReleaseId], RolloutTestBench.ReleaseDirectories(bench.Layout));
        Assert.False(File.Exists(bench.Layout.TransactionFilePath));
        Assert.Empty(RolloutTestBench.StagingEntries(bench.Layout));
    }

    [Fact]
    public async Task UpgradeAsync_CancelledBeforeDrain_ThrowsAndCleansUpWithoutServiceChanges()
    {
        using var bench = new RolloutTestBench();
        var initial = bench.SeedActive("1.0.0");
        using var cancellation = new CancellationTokenSource();
        var orchestrator = bench.CreateOrchestrator(hooks: new RolloutHooks { BeforeDrain = () => cancellation.Cancel() });
        var package = bench.BuildPackage("2.0.0");
        var newReleaseId = ReleaseId(bench, package);
        var stateBytesBefore = File.ReadAllBytes(bench.Layout.StateFilePath);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => orchestrator.UpgradeAsync(bench.Request(package), cancellation.Token));

        Assert.Equal(["preflight:Upgrade:" + newReleaseId], bench.Platform.Calls);
        Assert.Equal(stateBytesBefore, File.ReadAllBytes(bench.Layout.StateFilePath));
        Assert.Equal(initial.ActiveReleaseId, bench.Platform.RunningReleaseId);
        Assert.Equal("1.0.0", bench.ReadState().ActiveVersion);
        Assert.Equal([initial.ActiveReleaseId!], RolloutTestBench.ReleaseDirectories(bench.Layout));
        Assert.Empty(RolloutTestBench.BackupDirectories(bench.Layout));
        Assert.False(File.Exists(bench.Layout.TransactionFilePath));
        Assert.Empty(RolloutTestBench.StagingEntries(bench.Layout));
    }

    [Fact]
    public async Task UpgradeAsync_PreCancelled_ThrowsWithoutTouchingStateOrCallingPlatform()
    {
        using var bench = new RolloutTestBench();
        bench.SeedActive("1.0.0");
        var orchestrator = bench.CreateOrchestrator();
        var package = bench.BuildPackage("2.0.0");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => orchestrator.UpgradeAsync(bench.Request(package), cancellation.Token));

        Assert.Empty(bench.Platform.Calls);
        Assert.Equal("1.0.0", bench.ReadState().ActiveVersion);
        Assert.Single(RolloutTestBench.ReleaseDirectories(bench.Layout));
        Assert.False(File.Exists(bench.Layout.TransactionFilePath));
        Assert.Empty(RolloutTestBench.BackupDirectories(bench.Layout));
    }

    [Fact]
    public async Task UpgradeAsync_CancelledDuringDrain_RestartsOldReleaseAndReturnsCancelled()
    {
        using var bench = new RolloutTestBench();
        var initial = bench.SeedActive("1.0.0");
        using var cancellation = new CancellationTokenSource();
        var orchestrator = bench.CreateOrchestrator();
        var package = bench.BuildPackage("2.0.0");
        var newReleaseId = ReleaseId(bench, package);
        bench.Platform.DrainHandler = async (_, token) =>
        {
            cancellation.Cancel();
            await Task.Yield();
            token.ThrowIfCancellationRequested();
        };

        var result = await orchestrator.UpgradeAsync(bench.Request(package), cancellation.Token);

        Assert.False(result.IsSuccess);
        Assert.Equal(RolloutOperationKind.Upgrade, result.Operation);
        Assert.Equal(RolloutStatus.Cancelled, result.Status);
        Assert.Equal(RolloutStage.Drain, result.FailedStage);
        Assert.Equal(RolloutFailureCode.Cancelled, result.FailureCode);
        Assert.NotNull(result.Recovery);
        Assert.Equal(RecoveryOutcome.Restored, result.Recovery!.Outcome);
        Assert.Equal(
            ["preflight:Upgrade:" + newReleaseId, "drain:Upgrade", "start:" + initial.ActiveReleaseId + ":recovery", "health:" + initial.ActiveReleaseId + ":recovery"],
            bench.Platform.Calls);
        Assert.Equal(initial.ActiveReleaseId, bench.ReadState().ActiveReleaseId);
        Assert.Equal(initial.ActiveReleaseId, bench.Platform.RunningReleaseId);
        Assert.Equal([initial.ActiveReleaseId!], RolloutTestBench.ReleaseDirectories(bench.Layout));
        Assert.Empty(RolloutTestBench.BackupDirectories(bench.Layout));
        Assert.False(File.Exists(bench.Layout.TransactionFilePath));
        Assert.Empty(RolloutTestBench.StagingEntries(bench.Layout));
    }

    [Fact]
    public async Task UpgradeAsync_CancelledAfterDrainCompletes_StillCommits()
    {
        using var bench = new RolloutTestBench();
        bench.SeedActive("1.0.0");
        using var cancellation = new CancellationTokenSource();
        var orchestrator = bench.CreateOrchestrator();
        var package = bench.BuildPackage("2.0.0");
        var newReleaseId = ReleaseId(bench, package);
        bench.Platform.DrainHandler = (_, _) =>
        {
            bench.Platform.RunningReleaseId = null;
            cancellation.Cancel();
            return Task.CompletedTask;
        };

        var result = await orchestrator.UpgradeAsync(bench.Request(package), cancellation.Token);

        Assert.True(result.IsSuccess);
        Assert.Equal(RolloutStatus.Succeeded, result.Status);
        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal(newReleaseId, bench.ReadState().ActiveReleaseId);
        Assert.Equal(newReleaseId, bench.Platform.RunningReleaseId);
        Assert.Null(bench.ReadState().PendingTransactionId);
        Assert.False(File.Exists(bench.Layout.TransactionFilePath));
    }

    [Fact]
    public async Task UpgradeAsync_MissingRequiredPayloadFile_IsRejectedBeforeBackupOrDrain()
    {
        using var bench = new RolloutTestBench();
        var initial = bench.SeedActive("1.0.0");
        var orchestrator = bench.CreateOrchestrator();
        var package = bench.BuildPackage("2.0.0", files: new Dictionary<string, string> { ["share/readme.txt"] = "no launcher here" });

        var result = await orchestrator.UpgradeAsync(bench.Request(package));

        Assert.False(result.IsSuccess);
        Assert.Equal(RolloutStatus.Failed, result.Status);
        Assert.Equal(RolloutStage.Extract, result.FailedStage);
        Assert.Equal(RolloutFailureCode.RequiredPayloadMissing, result.FailureCode);
        Assert.Contains("tsubasa-sharp", result.Detail, StringComparison.Ordinal);
        Assert.Equal(["preflight:Upgrade:" + ReleaseId(bench, package)], bench.Platform.Calls);
        Assert.Equal(initial, bench.ReadState());
        Assert.Equal([initial.ActiveReleaseId!], RolloutTestBench.ReleaseDirectories(bench.Layout));
        Assert.Empty(RolloutTestBench.BackupDirectories(bench.Layout));
        Assert.False(File.Exists(bench.Layout.TransactionFilePath));
        Assert.Empty(RolloutTestBench.StagingEntries(bench.Layout));
    }

    [Fact]
    public async Task UpgradeAsync_PolicyRejections_FailBeforePlatformOrFileChanges()
    {
        // Downgrade
        using (var bench = new RolloutTestBench())
        {
            var initial = bench.SeedActive("2.0.0");
            var orchestrator = bench.CreateOrchestrator();
            var result = await orchestrator.UpgradeAsync(bench.Request(bench.BuildPackage("1.9.0")));
            await AssertPolicyFailureAsync(bench, result, RolloutFailureCode.DowngradeRefused, initial, initial.ActiveReleaseId!);
        }

        // minVersion not satisfied
        using (var bench = new RolloutTestBench())
        {
            var initial = bench.SeedActive("1.0.0");
            var orchestrator = bench.CreateOrchestrator();
            var result = await orchestrator.UpgradeAsync(bench.Request(bench.BuildPackage("2.0.0", minVersion: "1.5.0")));
            await AssertPolicyFailureAsync(bench, result, RolloutFailureCode.MinimumVersionNotSatisfied, initial, initial.ActiveReleaseId!);
        }

        // Runtime mismatch
        using (var bench = new RolloutTestBench())
        {
            var initial = bench.SeedActive("1.0.0");
            var orchestrator = bench.CreateOrchestrator(options: new RolloutOptions { RuntimeIdentifier = "win-x64", RequiredPayloadFiles = RolloutTestBench.RequiredFiles });
            var result = await orchestrator.UpgradeAsync(bench.Request(bench.BuildPackage("2.0.0")));
            await AssertPolicyFailureAsync(bench, result, RolloutFailureCode.RuntimeMismatch, initial, initial.ActiveReleaseId!);
        }

        // Same version, different artifact
        using (var bench = new RolloutTestBench())
        {
            var initial = bench.SeedActive("1.0.0");
            var orchestrator = bench.CreateOrchestrator();
            var result = await orchestrator.UpgradeAsync(bench.Request(bench.BuildPackage("1.0.0", marker: "different")));
            await AssertPolicyFailureAsync(bench, result, RolloutFailureCode.VersionConflict, initial, initial.ActiveReleaseId!);
        }

        // No active release
        using (var bench = new RolloutTestBench())
        {
            var orchestrator = bench.CreateOrchestrator();
            var result = await orchestrator.UpgradeAsync(bench.Request(bench.BuildPackage("1.0.0")));
            Assert.Equal(RolloutStatus.Failed, result.Status);
            Assert.Equal(RolloutStage.Preflight, result.FailedStage);
            Assert.Equal(RolloutFailureCode.NoActiveRelease, result.FailureCode);
            Assert.Empty(bench.Platform.Calls);
            Assert.Empty(RolloutTestBench.ReleaseDirectories(bench.Layout));
            Assert.Empty(RolloutTestBench.BackupDirectories(bench.Layout));
        }
    }

    private static async Task AssertPolicyFailureAsync(RolloutTestBench bench, RolloutResult result, RolloutFailureCode expected, RolloutState initial, string newReleaseId)
    {
        Assert.False(result.IsSuccess);
        Assert.Equal(RolloutStatus.Failed, result.Status);
        Assert.Equal(RolloutStage.Preflight, result.FailedStage);
        Assert.Equal(expected, result.FailureCode);
        Assert.Empty(bench.Platform.Calls);
        Assert.Equal(initial, bench.ReadState());
        Assert.Equal([newReleaseId], RolloutTestBench.ReleaseDirectories(bench.Layout));
        Assert.Empty(RolloutTestBench.BackupDirectories(bench.Layout));
        Assert.False(File.Exists(bench.Layout.TransactionFilePath));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task UpgradeAsync_PlatformPreflightRejection_AbortsBeforeExtraction()
    {
        using var bench = new RolloutTestBench();
        var initial = bench.SeedActive("1.0.0");
        var orchestrator = bench.CreateOrchestrator();
        var package = bench.BuildPackage("2.0.0");
        bench.Platform.PreflightHandler = (_, _) => Task.FromResult(RolloutPreflightDecision.Reject("insufficient disk space"));

        var result = await orchestrator.UpgradeAsync(bench.Request(package));

        Assert.False(result.IsSuccess);
        Assert.Equal(RolloutStatus.Failed, result.Status);
        Assert.Equal(RolloutStage.Preflight, result.FailedStage);
        Assert.Equal(RolloutFailureCode.PreflightRejected, result.FailureCode);
        Assert.Contains("insufficient disk space", result.Detail, StringComparison.Ordinal);
        Assert.Equal(["preflight:Upgrade:" + ReleaseId(bench, package)], bench.Platform.Calls);
        Assert.Equal(initial, bench.ReadState());
        Assert.Equal([initial.ActiveReleaseId!], RolloutTestBench.ReleaseDirectories(bench.Layout));
        Assert.Empty(RolloutTestBench.BackupDirectories(bench.Layout));
        Assert.Empty(RolloutTestBench.StagingEntries(bench.Layout));
    }

    [Fact]
    public async Task UpgradeAsync_MissingManifestFile_IsReportedAsManifestUnreadable()
    {
        using var bench = new RolloutTestBench();
        var initial = bench.SeedActive("1.0.0");
        var orchestrator = bench.CreateOrchestrator();
        var request = new UpgradeRequest
        {
            ManifestFilePath = Path.Combine(bench.ArtifactsDirectory, "does-not-exist.json"),
            ArtifactDirectory = bench.ArtifactsDirectory,
        };

        var result = await orchestrator.UpgradeAsync(request);

        Assert.False(result.IsSuccess);
        Assert.Equal(RolloutStatus.Failed, result.Status);
        Assert.Equal(RolloutStage.Verify, result.FailedStage);
        Assert.Equal(RolloutFailureCode.ManifestUnreadable, result.FailureCode);
        Assert.Empty(bench.Platform.Calls);
        Assert.Equal(initial, bench.ReadState());
    }
}
