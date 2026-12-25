namespace TsubasaSharp.Rollout;

public sealed partial class RolloutOrchestrator
{
    private async Task<RolloutResult> RecoverCoreAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_store.JournalExists)
        {
            RolloutState state;
            try
            {
                state = _store.ReadState();
            }
            catch (Exception ex) when (ex is RolloutStateException or IOException or UnauthorizedAccessException)
            {
                return Failure(RolloutOperationKind.Recover, RolloutStatus.Failed, RolloutStage.Recovery, RolloutFailureCode.StateCorrupt,
                    "The rollout state could not be read: " + ex.Message, RolloutState.Empty);
            }

            if (state.PendingTransactionId is not null)
            {
                return Failure(RolloutOperationKind.Recover, RolloutStatus.Failed, RolloutStage.Recovery, RolloutFailureCode.StateCorrupt,
                    "The rollout state records a pending transaction but its journal is missing; manual inspection is required.", state);
            }

            return new RolloutResult
            {
                Operation = RolloutOperationKind.Recover,
                Status = RolloutStatus.Succeeded,
                Detail = "No interrupted transaction was found.",
                State = state,
            };
        }

        return await RecoverJournalAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Recovers the transaction recorded in the journal. Once called, this method intentionally uses <see cref="CancellationToken.None"/> for service actions.</summary>
    private async Task<RolloutResult> RecoverJournalAsync(CancellationToken cancellationToken)
    {
        const RolloutOperationKind operation = RolloutOperationKind.Recover;
        var warnings = new List<string>();
        RolloutState state;
        RolloutJournal journal;
        try
        {
            state = _store.ReadState();
            journal = _store.ReadJournal();
        }
        catch (Exception ex) when (ex is RolloutStateException or IOException or UnauthorizedAccessException)
        {
            return Failure(operation, RolloutStatus.Failed, RolloutStage.Recovery, RolloutFailureCode.StateCorrupt,
                "The interrupted transaction could not be read: " + ex.Message, SafeReadState() ?? RolloutState.Empty);
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (string.Equals(state.PendingTransactionId, journal.TransactionId, StringComparison.Ordinal))
        {
            var (report, finalState) = await RestoreAndActivateAsync(journal.StateBefore, journal.BackupId, state.Generation, operation).ConfigureAwait(false);
            if (report.Outcome == RecoveryOutcome.Restored)
            {
                if (!_store.TryDeleteJournal())
                {
                    warnings.Add("The transaction journal could not be removed after recovery.");
                }

                CleanupBackup(journal.BackupId, finalState, warnings);
                CleanupRelease(journal.TargetReleaseId, finalState, warnings);
                PruneStorage(finalState, warnings);
                return new RolloutResult
                {
                    Operation = operation,
                    Status = RolloutStatus.Succeeded,
                    Detail = $"Recovered an interrupted {OperationName(journal.Operation)}: release {finalState.ActiveVersion} was restored from backup and passed its health check.",
                    TargetReleaseId = journal.TargetReleaseId,
                    State = finalState,
                    Recovery = report,
                    Warnings = warnings.ToArray(),
                };
            }

            return new RolloutResult
            {
                Operation = operation,
                Status = RolloutStatus.RollbackFailed,
                FailedStage = RolloutStage.Recovery,
                FailureCode = RolloutFailureCode.RecoveryFailed,
                Detail = "Recovering the interrupted transaction failed: " + report.Detail,
                TargetReleaseId = journal.TargetReleaseId,
                State = finalState,
                Recovery = report,
                Warnings = warnings.ToArray(),
            };
        }

        if (state.PendingTransactionId is null && string.Equals(state.ActiveReleaseId, journal.TargetReleaseId, StringComparison.Ordinal))
        {
            if (!_store.TryDeleteJournal())
            {
                warnings.Add("The transaction journal could not be removed after completing cleanup.");
            }

            CleanupBackup(journal.BackupId, state, warnings);
            PruneStorage(state, warnings);
            return new RolloutResult
            {
                Operation = operation,
                Status = RolloutStatus.Succeeded,
                Detail = $"Completed cleanup of a committed {OperationName(journal.Operation)} transaction; no rollback was needed.",
                TargetReleaseId = journal.TargetReleaseId,
                State = state,
                Warnings = warnings.ToArray(),
            };
        }

        if (state.PendingTransactionId is null && string.Equals(state.ActiveReleaseId, journal.FromReleaseId, StringComparison.Ordinal))
        {
            if (state.ActiveVersion is null || state.ActiveSha256 is null || !SemanticVersion.TryParse(state.ActiveVersion, out var fromVersion))
            {
                return Failure(operation, RolloutStatus.Failed, RolloutStage.Recovery, RolloutFailureCode.StateCorrupt,
                    "The recorded active release cannot be reconstructed during recovery.", state, warnings: warnings);
            }

            var fromTarget = new ReleaseTarget
            {
                ReleaseId = state.ActiveReleaseId!,
                Version = fromVersion,
                Sha256 = state.ActiveSha256,
                PayloadDirectory = _layout.GetReleaseDirectory(state.ActiveReleaseId!),
            };
            var report = await EnsureReleaseRunningAsync(fromTarget, operation).ConfigureAwait(false);
            if (report.Outcome == RecoveryOutcome.Restored)
            {
                if (!_store.TryDeleteJournal())
                {
                    warnings.Add("The transaction journal could not be removed after recovery.");
                }

                CleanupBackup(journal.BackupId, state, warnings);
                CleanupRelease(journal.TargetReleaseId, state, warnings);
                PruneStorage(state, warnings);
                return new RolloutResult
                {
                    Operation = operation,
                    Status = RolloutStatus.Succeeded,
                    Detail = $"Cleaned up an interrupted {OperationName(journal.Operation)} that had not switched releases; the recorded active release {state.ActiveVersion} is healthy.",
                    TargetReleaseId = journal.TargetReleaseId,
                    State = state,
                    Recovery = report,
                    Warnings = warnings.ToArray(),
                };
            }

            return new RolloutResult
            {
                Operation = operation,
                Status = RolloutStatus.RollbackFailed,
                FailedStage = RolloutStage.Recovery,
                FailureCode = RolloutFailureCode.RecoveryFailed,
                Detail = "The interrupted transaction was not switched, but the recorded active release could not be started or failed its health check: " + report.Detail,
                TargetReleaseId = journal.TargetReleaseId,
                State = state,
                Recovery = report,
                Warnings = warnings.ToArray(),
            };
        }

        return Failure(operation, RolloutStatus.Failed, RolloutStage.Recovery, RolloutFailureCode.StateCorrupt,
            "The rollout state does not match the transaction journal; manual inspection is required.", state, warnings: warnings);
    }

    /// <summary>
    /// Restores a payload from its backup, writes the state snapshot back (without a pending transaction), and restarts and
    /// health-checks the release. Even when the state pointer cannot be written the service restore is still attempted.
    /// </summary>
    private async Task<(RecoveryReport Report, RolloutState FinalState)> RestoreAndActivateAsync(
        RolloutState stateToRestore, string backupId, long generationFloor, RolloutOperationKind operation)
    {
        var activeId = stateToRestore.ActiveReleaseId;
        var activeVersionText = stateToRestore.ActiveVersion;
        var activeSha256 = stateToRestore.ActiveSha256;
        if (activeId is null || activeVersionText is null || activeSha256 is null)
        {
            return (new RecoveryReport { Outcome = RecoveryOutcome.Failed, Detail = "The state to restore has no active release." }, SafeReadState() ?? stateToRestore);
        }

        RolloutBackupMetadata metadata;
        try
        {
            metadata = _backups.ValidateBackupIdentity(backupId, activeId, activeVersionText, activeSha256);
        }
        catch (Exception ex)
        {
            return (new RecoveryReport { Outcome = RecoveryOutcome.Failed, ReleaseId = activeId, Version = activeVersionText, Detail = "The backup for the previous release is unusable: " + ex.Message }, SafeReadState() ?? stateToRestore);
        }

        var payloadDirectory = _layout.GetReleaseDirectory(activeId);
        try
        {
            _backups.RestoreBackupPayload(metadata, payloadDirectory, CancellationToken.None);
        }
        catch (Exception ex)
        {
            return (new RecoveryReport { Outcome = RecoveryOutcome.Failed, ReleaseId = activeId, Version = activeVersionText, Detail = "The previous release payload could not be restored from backup: " + ex.Message }, SafeReadState() ?? stateToRestore);
        }

        var currentGeneration = TryReadGeneration();
        var restoredState = stateToRestore with
        {
            PendingTransactionId = null,
            Generation = Math.Max(Math.Max(currentGeneration, generationFloor), stateToRestore.Generation) + 1,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        string? stateError = null;
        try
        {
            _store.WriteState(restoredState);
        }
        catch (Exception ex)
        {
            stateError = ex.Message;
            var actual = SafeReadState();
            if (actual is not null && StatePointersEqual(actual, restoredState))
            {
                restoredState = actual;
                stateError = null;
            }
        }

        var target = new ReleaseTarget
        {
            ReleaseId = activeId,
            Version = SemanticVersion.Parse(activeVersionText),
            Sha256 = activeSha256,
            PayloadDirectory = payloadDirectory,
        };
        var serviceReport = await StartAndCheckAsync(target, operation, isRecovery: true).ConfigureAwait(false);
        var finalState = SafeReadState() ?? restoredState;
        if (stateError is null && serviceReport.Outcome == RecoveryOutcome.Restored)
        {
            return (serviceReport, finalState);
        }

        string detail;
        if (stateError is null)
        {
            detail = serviceReport.Detail ?? "The release did not pass its health check.";
        }
        else if (serviceReport.Outcome == RecoveryOutcome.Restored)
        {
            detail = "The state pointer could not be restored: " + stateError + " The previous release was started and passed its health check, but the ledger may still name the failed release.";
        }
        else
        {
            detail = "The state pointer could not be restored: " + stateError + " " + serviceReport.Detail;
        }

        return (new RecoveryReport { Outcome = RecoveryOutcome.Failed, ReleaseId = activeId, Version = activeVersionText, Detail = detail }, finalState);
    }

    private async Task<RecoveryReport> StartAndCheckAsync(ReleaseTarget target, RolloutOperationKind operation, bool isRecovery)
    {
        try
        {
            await _platform.StartAsync(new RolloutStartContext { Operation = operation, Layout = _layout, Target = target, IsRecovery = isRecovery }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return RecoveryFailure(target, "The release could not be started: " + ex.Message);
        }

        try
        {
            var health = await _platform.HealthCheckAsync(new RolloutHealthContext { Operation = operation, Layout = _layout, Target = target, IsRecovery = isRecovery }, CancellationToken.None).ConfigureAwait(false);
            if (!health.IsHealthy)
            {
                return RecoveryFailure(target, "The release failed its health check" + (string.IsNullOrEmpty(health.Detail) ? "." : ": " + health.Detail));
            }
        }
        catch (Exception ex)
        {
            return RecoveryFailure(target, "The health check callback failed: " + ex.Message);
        }

        return new RecoveryReport { Outcome = RecoveryOutcome.Restored, ReleaseId = target.ReleaseId, Version = target.Version.ToString() };
    }

    private static RecoveryReport RecoveryFailure(ReleaseTarget target, string detail) => new()
    {
        Outcome = RecoveryOutcome.Failed,
        ReleaseId = target.ReleaseId,
        Version = target.Version.ToString(),
        Detail = detail,
    };

    private Task<RecoveryReport> EnsureReleaseRunningAsync(ReleaseTarget target, RolloutOperationKind operation) =>
        StartAndCheckAsync(target, operation, isRecovery: true);

    /// <summary>Handles a failed drain: if the recorded release can be restarted and passes health, the journal and transaction files are cleaned up; otherwise the journal is kept for a later recovery attempt.</summary>
    private RolloutResult AbortAfterDrain(
        RolloutOperationKind operation, RolloutStatus status, RolloutStage stage, RolloutFailureCode code, string message,
        RolloutState stateBefore, ReleaseTarget target, RolloutJournal journal, RecoveryReport recovery, List<string> warnings)
    {
        if (recovery.Outcome == RecoveryOutcome.Restored)
        {
            if (!_store.TryDeleteJournal())
            {
                warnings.Add("The transaction journal could not be removed after the previous release was restored.");
            }

            CleanupBackup(journal.BackupId, stateBefore, warnings);
            CleanupRelease(journal.TargetReleaseId, stateBefore, warnings);
            PruneStorage(stateBefore, warnings);
        }

        var actualState = SafeReadState() ?? stateBefore;
        var detail = recovery.Outcome == RecoveryOutcome.Restored
            ? message
            : message + " Restarting the recorded active release also failed: " + recovery.Detail;
        return new RolloutResult
        {
            Operation = operation,
            Status = status,
            FailedStage = stage,
            FailureCode = code,
            Detail = detail,
            TargetReleaseId = target.ReleaseId,
            TargetVersion = target.Version.ToString(),
            State = actualState,
            Recovery = recovery,
            Warnings = warnings.ToArray(),
        };
    }
}
