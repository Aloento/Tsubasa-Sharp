namespace TsubasaSharp.Rollout;

public sealed partial class RolloutOrchestrator
{
    private async Task<RolloutResult> RollbackCoreAsync(CancellationToken cancellationToken)
    {
        const RolloutOperationKind operation = RolloutOperationKind.Rollback;
        var warnings = new List<string>();
        RolloutState state;
        try
        {
            state = _store.ReadState();
        }
        catch (Exception ex) when (ex is RolloutStateException or IOException or UnauthorizedAccessException)
        {
            return Failure(operation, RolloutStatus.Failed, RolloutStage.Preflight, RolloutFailureCode.StateCorrupt,
                "The rollout state could not be read: " + ex.Message, RolloutState.Empty);
        }

        if (_store.JournalExists)
        {
            var recovered = await RecoverJournalAsync(cancellationToken).ConfigureAwait(false);
            if (!recovered.IsSuccess)
            {
                return recovered with { Operation = operation };
            }

            warnings.Add("An interrupted transaction was recovered before the rollback started.");
            try
            {
                state = _store.ReadState();
            }
            catch (Exception ex) when (ex is RolloutStateException or IOException or UnauthorizedAccessException)
            {
                return Failure(operation, RolloutStatus.Failed, RolloutStage.Preflight, RolloutFailureCode.StateCorrupt,
                    "The rollout state could not be read: " + ex.Message, RolloutState.Empty, warnings: warnings);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (state.ActiveReleaseId is null || state.ActiveVersion is null || state.ActiveSha256 is null)
        {
            return Failure(operation, RolloutStatus.Failed, RolloutStage.Preflight, RolloutFailureCode.NoActiveRelease,
                "No active release is recorded.", state, warnings: warnings);
        }

        if (state.PreviousReleaseId is null || state.PreviousVersion is null || state.PreviousSha256 is null || state.PreviousBackupId is null)
        {
            return Failure(operation, RolloutStatus.Failed, RolloutStage.Preflight, RolloutFailureCode.NoPreviousRelease,
                "No previous release is retained for rollback.", state, warnings: warnings);
        }

        if (!SemanticVersion.TryParse(state.ActiveVersion, out var activeVersion) || !SemanticVersion.TryParse(state.PreviousVersion, out var previousVersion))
        {
            return Failure(operation, RolloutStatus.Failed, RolloutStage.Preflight, RolloutFailureCode.StateCorrupt,
                "The recorded release versions are not valid SemVer.", state, warnings: warnings);
        }

        if (string.Equals(state.ActiveReleaseId, state.PreviousReleaseId, StringComparison.Ordinal))
        {
            return Failure(operation, RolloutStatus.Failed, RolloutStage.Preflight, RolloutFailureCode.StateCorrupt,
                "The active release is also recorded as the previous release.", state, warnings: warnings);
        }

        RolloutBackupMetadata previousBackup;
        try
        {
            previousBackup = _backups.ValidateBackupForRestore(state.PreviousBackupId, state.PreviousReleaseId, state.PreviousVersion, state.PreviousSha256, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (RolloutBackupException ex)
        {
            return Failure(operation, RolloutStatus.Failed, RolloutStage.Preflight, ex.Code,
                "The backup for the previous release is not usable: " + ex.Message, state, warnings: warnings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Failure(operation, RolloutStatus.Failed, RolloutStage.Preflight, RolloutFailureCode.BackupCorrupt,
                "The backup for the previous release could not be read: " + ex.Message, state, warnings: warnings);
        }

        var currentPayloadDirectory = _layout.GetReleaseDirectory(state.ActiveReleaseId);
        if (!Directory.Exists(currentPayloadDirectory))
        {
            return Failure(operation, RolloutStatus.Failed, RolloutStage.Preflight, RolloutFailureCode.ActivePayloadMissing,
                "The active release directory is missing; refusing to roll back without a backup of the current release.", state, warnings: warnings);
        }

        var target = new ReleaseTarget
        {
            ReleaseId = state.PreviousReleaseId,
            Version = previousVersion,
            Sha256 = state.PreviousSha256,
            PayloadDirectory = _layout.GetReleaseDirectory(state.PreviousReleaseId),
        };
        var current = new ReleaseTarget
        {
            ReleaseId = state.ActiveReleaseId,
            Version = activeVersion,
            Sha256 = state.ActiveSha256,
            PayloadDirectory = currentPayloadDirectory,
        };

        cancellationToken.ThrowIfCancellationRequested();
        RolloutPreflightDecision decision;
        try
        {
            decision = await _platform.PreflightAsync(new RolloutPreflightContext { Operation = operation, Layout = _layout, State = state, Target = target }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Failure(operation, RolloutStatus.Failed, RolloutStage.Preflight, RolloutFailureCode.PreflightFailed,
                "The platform preflight callback failed: " + ex.Message, state, target, warnings: warnings);
        }

        if (!decision.Allowed)
        {
            return Failure(operation, RolloutStatus.Failed, RolloutStage.Preflight, RolloutFailureCode.PreflightRejected,
                decision.Reason ?? "The platform rejected the rollback during preflight.", state, target, warnings: warnings);
        }

        cancellationToken.ThrowIfCancellationRequested();

        string backupFromId;
        try
        {
            backupFromId = _backups.CreateBackup(state, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Failure(operation, RolloutStatus.Failed, RolloutStage.Backup, RolloutFailureCode.BackupFailed,
                "The active release could not be backed up before rolling back: " + ex.Message, state, target, warnings: warnings);
        }

        var stateBefore = state;
        var transactionId = Guid.NewGuid().ToString("N");
        var journal = new RolloutJournal
        {
            TransactionId = transactionId,
            Operation = RolloutJournalOperation.Rollback,
            FromReleaseId = state.ActiveReleaseId,
            TargetReleaseId = target.ReleaseId,
            BackupId = backupFromId,
            StateBefore = stateBefore,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        try
        {
            _store.WriteJournal(journal);
        }
        catch (Exception ex)
        {
            CleanupBackup(backupFromId, stateBefore, warnings);
            return Failure(operation, RolloutStatus.Failed, RolloutStage.Journal, RolloutFailureCode.JournalWriteFailed,
                "The transaction journal could not be written: " + ex.Message, state, target, warnings: warnings);
        }

        _hooks.BeforeDrain?.Invoke();
        if (cancellationToken.IsCancellationRequested)
        {
            _store.TryDeleteJournal();
            CleanupBackup(backupFromId, stateBefore, warnings);
            cancellationToken.ThrowIfCancellationRequested();
        }

        try
        {
            await _platform.DrainAsync(new RolloutDrainContext { Operation = operation, Layout = _layout, State = stateBefore, Target = target }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            var report = await EnsureReleaseRunningAsync(current, operation).ConfigureAwait(false);
            return AbortAfterDrain(operation, RolloutStatus.Cancelled, RolloutStage.Drain, RolloutFailureCode.Cancelled,
                "The rollback was cancelled while draining the service.", stateBefore, target, journal, report, warnings);
        }
        catch (Exception ex)
        {
            var report = await EnsureReleaseRunningAsync(current, operation).ConfigureAwait(false);
            return AbortAfterDrain(operation, RolloutStatus.Failed, RolloutStage.Drain, RolloutFailureCode.DrainFailed,
                "The service drain failed: " + ex.Message, stateBefore, target, journal, report, warnings);
        }

        try
        {
            _backups.RestoreBackupPayload(previousBackup, target.PayloadDirectory, CancellationToken.None);
        }
        catch (Exception ex)
        {
            var report = await EnsureReleaseRunningAsync(current, operation).ConfigureAwait(false);
            var failureCode = ex is RolloutBackupException backupException ? backupException.Code : RolloutFailureCode.SwitchFailed;
            return AbortAfterDrain(operation, RolloutStatus.Failed, RolloutStage.Switch, failureCode,
                "The previous release payload could not be restored from backup: " + ex.Message, stateBefore, target, journal, report, warnings);
        }

        var pendingState = new RolloutState
        {
            ActiveReleaseId = target.ReleaseId,
            ActiveVersion = previousVersion.ToString(),
            ActiveSha256 = target.Sha256,
            PendingTransactionId = transactionId,
            Generation = stateBefore.Generation + 1,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        try
        {
            _hooks.BeforeStateReplace?.Invoke();
            _store.WriteState(pendingState);
            _hooks.AfterStateReplace?.Invoke();
        }
        catch (Exception ex) when (ex is not RolloutSimulatedCrashException)
        {
            return await FailRollbackAfterSwitchAsync(stateBefore, journal, target, RolloutStage.Switch, RolloutFailureCode.SwitchFailed,
                "The rollback switch failed: " + ex.Message, warnings).ConfigureAwait(false);
        }

        try
        {
            await _platform.StartAsync(new RolloutStartContext { Operation = operation, Layout = _layout, Target = target, IsRecovery = false }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return await FailRollbackAfterSwitchAsync(stateBefore, journal, target, RolloutStage.Start, RolloutFailureCode.StartFailed,
                "The previous release could not be started: " + ex.Message, warnings).ConfigureAwait(false);
        }

        try
        {
            var health = await _platform.HealthCheckAsync(new RolloutHealthContext { Operation = operation, Layout = _layout, Target = target, IsRecovery = false }, CancellationToken.None).ConfigureAwait(false);
            if (!health.IsHealthy)
            {
                return await FailRollbackAfterSwitchAsync(stateBefore, journal, target, RolloutStage.HealthCheck, RolloutFailureCode.HealthCheckFailed,
                    "The previous release failed its health check" + (string.IsNullOrEmpty(health.Detail) ? "." : ": " + health.Detail), warnings).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            return await FailRollbackAfterSwitchAsync(stateBefore, journal, target, RolloutStage.HealthCheck, RolloutFailureCode.HealthCheckFailed,
                "The health check callback failed: " + ex.Message, warnings).ConfigureAwait(false);
        }

        var finalState = pendingState with { PendingTransactionId = null, UpdatedAt = DateTimeOffset.UtcNow };
        try
        {
            _store.WriteState(finalState);
        }
        catch (Exception ex)
        {
            return await FailRollbackAfterSwitchAsync(stateBefore, journal, target, RolloutStage.Commit, RolloutFailureCode.CommitFailed,
                "The rollback state could not be committed: " + ex.Message, warnings).ConfigureAwait(false);
        }

        if (!_store.TryDeleteJournal())
        {
            warnings.Add("The transaction journal could not be removed; the next recovery will complete the cleanup.");
        }

        CleanupBackup(backupFromId, finalState, warnings);
        CleanupRelease(stateBefore.ActiveReleaseId, finalState, warnings);
        PruneStorage(finalState, warnings);
        return new RolloutResult
        {
            Operation = operation,
            Status = RolloutStatus.Succeeded,
            TargetReleaseId = target.ReleaseId,
            TargetVersion = previousVersion.ToString(),
            State = finalState,
            Warnings = warnings.ToArray(),
        };
    }

    private async Task<RolloutResult> FailRollbackAfterSwitchAsync(
        RolloutState stateBefore, RolloutJournal journal, ReleaseTarget rollbackTarget, RolloutStage stage, RolloutFailureCode code, string message, List<string> warnings)
    {
        var (report, finalState) = await RestoreAndActivateAsync(stateBefore, journal.BackupId, stateBefore.Generation + 1, RolloutOperationKind.Rollback).ConfigureAwait(false);
        if (report.Outcome == RecoveryOutcome.Restored)
        {
            if (!_store.TryDeleteJournal())
            {
                warnings.Add("The transaction journal could not be removed after reverting the failed rollback.");
            }

            CleanupBackup(journal.BackupId, finalState, warnings);
            PruneStorage(finalState, warnings);
            return new RolloutResult
            {
                Operation = RolloutOperationKind.Rollback,
                Status = RolloutStatus.RollbackFailed,
                FailedStage = stage,
                FailureCode = code,
                Detail = message + $" The failed rollback was reverted; release {stateBefore.ActiveVersion} is active and healthy again.",
                TargetReleaseId = rollbackTarget.ReleaseId,
                TargetVersion = rollbackTarget.Version.ToString(),
                State = finalState,
                Recovery = report,
                Warnings = warnings.ToArray(),
            };
        }

        return new RolloutResult
        {
            Operation = RolloutOperationKind.Rollback,
            Status = RolloutStatus.RollbackFailed,
            FailedStage = stage,
            FailureCode = code,
            Detail = message + " Reverting to the previously active release also failed: " + report.Detail,
            TargetReleaseId = rollbackTarget.ReleaseId,
            TargetVersion = rollbackTarget.Version.ToString(),
            State = finalState,
            Recovery = report,
            Warnings = warnings.ToArray(),
        };
    }
}
