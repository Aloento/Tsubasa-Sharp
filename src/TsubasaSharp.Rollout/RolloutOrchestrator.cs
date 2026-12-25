namespace TsubasaSharp.Rollout;

/// <summary>
/// Offline, transactional release upgrades and rollbacks. The orchestrator verifies a signed manifest, validates and
/// safely extracts the local artifact, backs up the active payload, drains the service through <see cref="IRolloutPlatform"/>,
/// atomically switches the state pointer, starts the new payload and health-checks it. A failure after the drain is
/// followed by restoring the previous payload from backup, restarting it and checking its health. An interrupted
/// transaction is recorded in a journal and is rolled back by <see cref="RecoverAsync"/> or automatically before the next operation.
/// </summary>
public sealed partial class RolloutOrchestrator
{
    private readonly RolloutLayout _layout;
    private readonly IRolloutPlatform _platform;
    private readonly ReleaseTrustStore _trustStore;
    private readonly RolloutOptions _options;
    private readonly RolloutStore _store;
    private readonly RolloutBackupManager _backups;
    private readonly RolloutHooks _hooks;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public RolloutOrchestrator(RolloutLayout layout, IRolloutPlatform platform, ReleaseTrustStore trustStore, RolloutOptions options)
        : this(layout, platform, trustStore, options, new RolloutHooks())
    {
    }

    internal RolloutOrchestrator(RolloutLayout layout, IRolloutPlatform platform, ReleaseTrustStore trustStore, RolloutOptions options, RolloutHooks hooks)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(trustStore);
        RolloutOptionsValidator.Validate(options);
        _layout = layout;
        _platform = platform;
        _trustStore = trustStore;
        _options = options;
        _hooks = hooks ?? new RolloutHooks();
        _store = new RolloutStore(layout);
        _backups = new RolloutBackupManager(layout, _store, options);
    }

    public RolloutLayout Layout => _layout;

    public RolloutOptions Options => _options;

    /// <summary>Reads the persistent ledger. Throws <see cref="RolloutStateException"/> when the ledger is malformed.</summary>
    public Task<RolloutState> GetStateAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_store.ReadState());
    }

    /// <summary>
    /// Upgrades an existing active release from an offline manifest and artifact. Cancellation is honored until the drain
    /// callback starts; a cancellation observed before activation leaves the state untouched (and throws <see cref="OperationCanceledException"/>
    /// when no service callback is in flight). Once the drain has completed the operation runs to a committed or restored end state.
    /// </summary>
    public Task<RolloutResult> UpgradeAsync(UpgradeRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return RunExclusiveAsync(RolloutOperationKind.Upgrade, token => UpgradeCoreAsync(request, token), cancellationToken);
    }

    /// <summary>
    /// Explicitly rolls back to the retained previous release. On success the previous target is consumed (the new state has
    /// no previous release). A failed rollback attempts to revert to the release that was active before the command and reports
    /// <see cref="RolloutStatus.RollbackFailed"/> with the outcome of that revert in <see cref="RolloutResult.Recovery"/>.
    /// </summary>
    public Task<RolloutResult> RollbackAsync(CancellationToken cancellationToken = default) =>
        RunExclusiveAsync(RolloutOperationKind.Rollback, RollbackCoreAsync, cancellationToken);

    /// <summary>
    /// Finishes an interrupted transaction recorded in the journal. Recovery is not cancellable once it starts acting.
    /// Returns success when no interrupted transaction exists.
    /// </summary>
    public Task<RolloutResult> RecoverAsync(CancellationToken cancellationToken = default) =>
        RunExclusiveAsync(RolloutOperationKind.Recover, RecoverCoreAsync, cancellationToken);

    private async Task<RolloutResult> RunExclusiveAsync(RolloutOperationKind operation, Func<CancellationToken, Task<RolloutResult>> body, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        FileStream? lockStream = null;
        try
        {
            Directory.CreateDirectory(_layout.RootDirectory);
            lockStream = TryAcquireFileLock();
            if (lockStream is null)
            {
                return Failure(operation, RolloutStatus.Failed, RolloutStage.Preflight, RolloutFailureCode.OperationInProgress,
                    "Another rollout operation is in progress for this layout.", SafeReadState() ?? RolloutState.Empty);
            }

            _store.CleanupStaging();
            return await body(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (lockStream is not null)
            {
                _store.CleanupStaging();
                lockStream.Dispose();
            }

            _gate.Release();
        }
    }

    private FileStream? TryAcquireFileLock()
    {
        try
        {
            return new FileStream(_layout.LockFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
        }
        catch (IOException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ upgrade

    private async Task<RolloutResult> UpgradeCoreAsync(UpgradeRequest request, CancellationToken cancellationToken)
    {
        const RolloutOperationKind operation = RolloutOperationKind.Upgrade;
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

            warnings.Add("An interrupted transaction was recovered before the upgrade started.");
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

        byte[] manifestBytes;
        try
        {
            manifestBytes = ReadManifestFile(request.ManifestFilePath, _options.MaxManifestBytes);
        }
        catch (ReleaseManifestException ex) when (ex.Error == ReleaseManifestError.TooLarge)
        {
            return Failure(operation, RolloutStatus.Failed, RolloutStage.Verify, RolloutFailureCode.ManifestTooLarge, ex.Message, state,
                warnings: warnings, manifestError: ex.Error);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Failure(operation, RolloutStatus.Failed, RolloutStage.Verify, RolloutFailureCode.ManifestUnreadable,
                "The release manifest could not be read: " + ex.Message, state, warnings: warnings);
        }

        cancellationToken.ThrowIfCancellationRequested();
        VerifiedReleaseManifest verified;
        try
        {
            verified = ReleaseManifestVerifier.Verify(manifestBytes, _trustStore, _options.MaxManifestBytes);
        }
        catch (ReleaseManifestException ex)
        {
            return Failure(operation, RolloutStatus.Failed, RolloutStage.Verify, RolloutFailureCode.ManifestRejected, ex.Message, state,
                warnings: warnings, manifestError: ex.Error);
        }

        var manifest = verified.Manifest;
        if (!string.Equals(manifest.RuntimeIdentifier, _options.RuntimeIdentifier, StringComparison.Ordinal))
        {
            return Failure(operation, RolloutStatus.Failed, RolloutStage.Preflight, RolloutFailureCode.RuntimeMismatch,
                $"The release targets runtime '{manifest.RuntimeIdentifier}', but this installation expects '{_options.RuntimeIdentifier}'.", state, warnings: warnings);
        }

        if (state.ActiveReleaseId is null || state.ActiveVersion is null || state.ActiveSha256 is null)
        {
            return Failure(operation, RolloutStatus.Failed, RolloutStage.Preflight, RolloutFailureCode.NoActiveRelease,
                "No active release is recorded; installing the first release is outside the scope of this orchestrator.", state, warnings: warnings);
        }

        if (!SemanticVersion.TryParse(state.ActiveVersion, out var activeVersion))
        {
            return Failure(operation, RolloutStatus.Failed, RolloutStage.Preflight, RolloutFailureCode.StateCorrupt,
                "The recorded active version is not valid SemVer.", state, warnings: warnings);
        }

        if (manifest.Version.CompareTo(activeVersion) < 0)
        {
            return Failure(operation, RolloutStatus.Failed, RolloutStage.Preflight, RolloutFailureCode.DowngradeRefused,
                $"Release {manifest.Version} is older than the active release {activeVersion}; use rollback to return to a retained release.", state, warnings: warnings);
        }

        if (manifest.Version.CompareTo(activeVersion) == 0)
        {
            if (string.Equals(manifest.Sha256, state.ActiveSha256, StringComparison.Ordinal))
            {
                return new RolloutResult
                {
                    Operation = operation,
                    Status = RolloutStatus.AlreadyActive,
                    Detail = $"Release {manifest.Version} is already the active release.",
                    TargetReleaseId = state.ActiveReleaseId,
                    TargetVersion = manifest.Version.ToString(),
                    State = state,
                    Warnings = warnings.ToArray(),
                };
            }

            return Failure(operation, RolloutStatus.Failed, RolloutStage.Preflight, RolloutFailureCode.VersionConflict,
                $"Release {manifest.Version} is already active with different artifact content; versions must increase for a new artifact.", state, warnings: warnings);
        }

        if (manifest.MinVersion is { } minimumVersion && activeVersion.CompareTo(minimumVersion) < 0)
        {
            return Failure(operation, RolloutStatus.Failed, RolloutStage.Preflight, RolloutFailureCode.MinimumVersionNotSatisfied,
                $"Release {manifest.Version} requires at least version {minimumVersion} to upgrade from; the active version is {activeVersion}.", state, warnings: warnings);
        }

        var releaseId = ReleaseIdentity.Create(manifest.Version, manifest.Sha256);
        var targetPayloadDirectory = _layout.GetReleaseDirectory(releaseId);
        string artifactPath;
        try
        {
            if (string.IsNullOrWhiteSpace(request.ArtifactDirectory))
            {
                throw new ArgumentException("The artifact directory is empty.");
            }

            artifactPath = PathRules.CombineUnderRoot(request.ArtifactDirectory, manifest.ArtifactPath);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return Failure(operation, RolloutStatus.Failed, RolloutStage.Preflight, RolloutFailureCode.ArtifactUnavailable,
                "The artifact directory is invalid: " + ex.Message, state, warnings: warnings);
        }

        var activePayloadDirectory = _layout.GetReleaseDirectory(state.ActiveReleaseId);
        if (!Directory.Exists(activePayloadDirectory))
        {
            return Failure(operation, RolloutStatus.Failed, RolloutStage.Preflight, RolloutFailureCode.ActivePayloadMissing,
                "The active release directory is missing; refusing to upgrade without a rollback copy.", state, warnings: warnings);
        }

        var target = new ReleaseTarget
        {
            ReleaseId = releaseId,
            Version = manifest.Version,
            Sha256 = manifest.Sha256,
            PayloadDirectory = targetPayloadDirectory,
            ArtifactPath = artifactPath,
            VerifiedManifest = verified,
        };
        var current = new ReleaseTarget
        {
            ReleaseId = state.ActiveReleaseId,
            Version = activeVersion,
            Sha256 = state.ActiveSha256,
            PayloadDirectory = activePayloadDirectory,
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
                decision.Reason ?? "The platform rejected the upgrade during preflight.", state, target, warnings: warnings);
        }

        cancellationToken.ThrowIfCancellationRequested();

        var stagingDirectory = Path.Combine(_layout.StagingDirectory, "extract-" + Guid.NewGuid().ToString("N"));
        try
        {
            _ = ReleaseArchiveExtractor.Extract(artifactPath, manifest.Sha256, stagingDirectory, _options.ArchiveLimits, cancellationToken);
            var missing = FileSystemOps.FindMissingRequiredFiles(stagingDirectory, _options.RequiredPayloadFiles);
            if (missing.Count > 0)
            {
                throw new ReleasePayloadException(RolloutFailureCode.RequiredPayloadMissing,
                    "The release payload is missing required files: " + string.Join(", ", missing) + ".");
            }

            if (Directory.Exists(targetPayloadDirectory))
            {
                Directory.Delete(targetPayloadDirectory, recursive: true);
            }

            Directory.Move(stagingDirectory, targetPayloadDirectory);
        }
        catch (ReleaseArtifactException ex)
        {
            FileSystemOps.TryDeleteDirectory(stagingDirectory);
            return Failure(operation, RolloutStatus.Failed, RolloutStage.Extract, MapArtifactError(ex.Error), ex.Message, state, target, warnings: warnings);
        }
        catch (ReleasePayloadException ex)
        {
            FileSystemOps.TryDeleteDirectory(stagingDirectory);
            return Failure(operation, RolloutStatus.Failed, RolloutStage.Extract, ex.Code, ex.Message, state, target, warnings: warnings);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            FileSystemOps.TryDeleteDirectory(stagingDirectory);
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            FileSystemOps.TryDeleteDirectory(stagingDirectory);
            return Failure(operation, RolloutStatus.Failed, RolloutStage.Extract, RolloutFailureCode.ExtractFailed,
                "The release payload could not be prepared: " + ex.Message, state, target, warnings: warnings);
        }

        string backupId;
        try
        {
            backupId = _backups.CreateBackup(state, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            CleanupRelease(releaseId, state, warnings);
            throw;
        }
        catch (Exception ex)
        {
            CleanupRelease(releaseId, state, warnings);
            return Failure(operation, RolloutStatus.Failed, RolloutStage.Backup, RolloutFailureCode.BackupFailed,
                "The active release could not be backed up: " + ex.Message, state, target, warnings: warnings);
        }

        var stateBefore = state;
        var transactionId = Guid.NewGuid().ToString("N");
        var journal = new RolloutJournal
        {
            TransactionId = transactionId,
            Operation = RolloutJournalOperation.Upgrade,
            FromReleaseId = state.ActiveReleaseId,
            TargetReleaseId = releaseId,
            BackupId = backupId,
            StateBefore = stateBefore,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        try
        {
            _store.WriteJournal(journal);
        }
        catch (Exception ex)
        {
            CleanupBackup(backupId, stateBefore, warnings);
            CleanupRelease(releaseId, stateBefore, warnings);
            return Failure(operation, RolloutStatus.Failed, RolloutStage.Journal, RolloutFailureCode.JournalWriteFailed,
                "The transaction journal could not be written: " + ex.Message, state, target, warnings: warnings);
        }

        _hooks.BeforeDrain?.Invoke();
        if (cancellationToken.IsCancellationRequested)
        {
            _store.TryDeleteJournal();
            CleanupBackup(backupId, stateBefore, warnings);
            CleanupRelease(releaseId, stateBefore, warnings);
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
                "The upgrade was cancelled while draining the service.", stateBefore, target, journal, report, warnings);
        }
        catch (Exception ex)
        {
            var report = await EnsureReleaseRunningAsync(current, operation).ConfigureAwait(false);
            return AbortAfterDrain(operation, RolloutStatus.Failed, RolloutStage.Drain, RolloutFailureCode.DrainFailed,
                "The service drain failed: " + ex.Message, stateBefore, target, journal, report, warnings);
        }

        // The service has been drained. Cancellation is no longer observed: the transaction runs to commit or rollback.
        var pendingState = new RolloutState
        {
            ActiveReleaseId = releaseId,
            ActiveVersion = manifest.Version.ToString(),
            ActiveSha256 = manifest.Sha256,
            PreviousReleaseId = stateBefore.ActiveReleaseId,
            PreviousVersion = stateBefore.ActiveVersion,
            PreviousSha256 = stateBefore.ActiveSha256,
            PreviousBackupId = backupId,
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
            return await FailUpgradeAfterSwitchAsync(stateBefore, journal, target, RolloutStage.Switch, RolloutFailureCode.SwitchFailed,
                "The activation switch failed: " + ex.Message, warnings).ConfigureAwait(false);
        }

        try
        {
            await _platform.StartAsync(new RolloutStartContext { Operation = operation, Layout = _layout, Target = target, IsRecovery = false }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return await FailUpgradeAfterSwitchAsync(stateBefore, journal, target, RolloutStage.Start, RolloutFailureCode.StartFailed,
                "The new release could not be started: " + ex.Message, warnings).ConfigureAwait(false);
        }

        try
        {
            var health = await _platform.HealthCheckAsync(new RolloutHealthContext { Operation = operation, Layout = _layout, Target = target, IsRecovery = false }, CancellationToken.None).ConfigureAwait(false);
            if (!health.IsHealthy)
            {
                return await FailUpgradeAfterSwitchAsync(stateBefore, journal, target, RolloutStage.HealthCheck, RolloutFailureCode.HealthCheckFailed,
                    "The new release failed its health check" + (string.IsNullOrEmpty(health.Detail) ? "." : ": " + health.Detail), warnings).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            return await FailUpgradeAfterSwitchAsync(stateBefore, journal, target, RolloutStage.HealthCheck, RolloutFailureCode.HealthCheckFailed,
                "The health check callback failed: " + ex.Message, warnings).ConfigureAwait(false);
        }

        var committedState = pendingState with { PendingTransactionId = null, UpdatedAt = DateTimeOffset.UtcNow };
        try
        {
            _store.WriteState(committedState);
        }
        catch (Exception ex)
        {
            return await FailUpgradeAfterSwitchAsync(stateBefore, journal, target, RolloutStage.Commit, RolloutFailureCode.CommitFailed,
                "The rollout state could not be committed: " + ex.Message, warnings).ConfigureAwait(false);
        }

        if (!_store.TryDeleteJournal())
        {
            warnings.Add("The transaction journal could not be removed; the next recovery will complete the cleanup.");
        }

        PruneStorage(committedState, warnings);
        return new RolloutResult
        {
            Operation = operation,
            Status = RolloutStatus.Succeeded,
            TargetReleaseId = releaseId,
            TargetVersion = manifest.Version.ToString(),
            State = committedState,
            Warnings = warnings.ToArray(),
        };
    }

    private async Task<RolloutResult> FailUpgradeAfterSwitchAsync(
        RolloutState stateBefore, RolloutJournal journal, ReleaseTarget failedTarget, RolloutStage stage, RolloutFailureCode code, string message, List<string> warnings)
    {
        var (report, finalState) = await RestoreAndActivateAsync(stateBefore, journal.BackupId, stateBefore.Generation + 1, RolloutOperationKind.Upgrade).ConfigureAwait(false);
        if (report.Outcome == RecoveryOutcome.Restored)
        {
            if (!_store.TryDeleteJournal())
            {
                warnings.Add("The transaction journal could not be removed after restoring the previous release.");
            }

            CleanupBackup(journal.BackupId, finalState, warnings);
            CleanupRelease(failedTarget.ReleaseId, finalState, warnings);
            PruneStorage(finalState, warnings);
            return new RolloutResult
            {
                Operation = RolloutOperationKind.Upgrade,
                Status = RolloutStatus.RolledBack,
                FailedStage = stage,
                FailureCode = code,
                Detail = message + " The previous release was restored from backup and passed its health check.",
                TargetReleaseId = failedTarget.ReleaseId,
                TargetVersion = failedTarget.Version.ToString(),
                State = finalState,
                Recovery = report,
                Warnings = warnings.ToArray(),
            };
        }

        return new RolloutResult
        {
            Operation = RolloutOperationKind.Upgrade,
            Status = RolloutStatus.RollbackFailed,
            FailedStage = stage,
            FailureCode = code,
            Detail = message + " Restoring the previous release also failed: " + report.Detail,
            TargetReleaseId = failedTarget.ReleaseId,
            TargetVersion = failedTarget.Version.ToString(),
            State = finalState,
            Recovery = report,
            Warnings = warnings.ToArray(),
        };
    }

    // ------------------------------------------------------------------ shared helpers

    private void CleanupRelease(string releaseId, RolloutState protectedState, List<string> warnings)
    {
        if (string.Equals(releaseId, protectedState.ActiveReleaseId, StringComparison.Ordinal) ||
            string.Equals(releaseId, protectedState.PreviousReleaseId, StringComparison.Ordinal))
        {
            return;
        }

        var path = _layout.GetReleaseDirectory(releaseId);
        if (Directory.Exists(path) && !FileSystemOps.TryDeleteDirectory(path))
        {
            warnings.Add($"Could not remove the unreferenced release directory '{releaseId}'.");
        }
    }

    private void CleanupBackup(string backupId, RolloutState protectedState, List<string> warnings)
    {
        if (string.Equals(backupId, protectedState.PreviousBackupId, StringComparison.Ordinal))
        {
            return;
        }

        var path = _layout.GetBackupDirectory(backupId);
        if (Directory.Exists(path) && !FileSystemOps.TryDeleteDirectory(path))
        {
            warnings.Add($"Could not remove the unreferenced backup '{backupId}'.");
        }
    }

    /// <summary>Keeps bounded backups and payload directories. Never removes the active or previous release or the rollback backup.</summary>
    private void PruneStorage(RolloutState state, List<string> warnings)
    {
        try
        {
            if (Directory.Exists(_layout.BackupsDirectory))
            {
                var backups = new List<(string Id, DateTimeOffset Created, bool HasMetadata)>();
                foreach (var directory in Directory.GetDirectories(_layout.BackupsDirectory))
                {
                    var id = Path.GetFileName(directory);
                    var created = DateTimeOffset.MinValue;
                    var hasMetadata = false;
                    try
                    {
                        created = _store.ReadBackupMetadata(id).CreatedAt;
                        hasMetadata = true;
                    }
                    catch (Exception ex) when (ex is RolloutStateException or IOException or UnauthorizedAccessException)
                    {
                    }

                    backups.Add((id, created, hasMetadata));
                }

                backups.Sort(static (left, right) =>
                {
                    var byMetadata = right.HasMetadata.CompareTo(left.HasMetadata);
                    if (byMetadata != 0)
                    {
                        return byMetadata;
                    }

                    var byTime = right.Created.CompareTo(left.Created);
                    return byTime != 0 ? byTime : string.CompareOrdinal(right.Id, left.Id);
                });

                var hasProtected = state.PreviousBackupId is not null && backups.Any(item => string.Equals(item.Id, state.PreviousBackupId, StringComparison.Ordinal));
                var budget = _options.MaxRetainedBackups - (hasProtected ? 1 : 0);
                foreach (var item in backups)
                {
                    if (state.PreviousBackupId is not null && string.Equals(item.Id, state.PreviousBackupId, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (budget > 0)
                    {
                        budget--;
                        continue;
                    }

                    var path = _layout.GetBackupDirectory(item.Id);
                    if (Directory.Exists(path) && !FileSystemOps.TryDeleteDirectory(path))
                    {
                        warnings.Add($"Could not prune the backup '{item.Id}'.");
                    }
                }
            }

            if (Directory.Exists(_layout.ReleasesDirectory))
            {
                var releases = Directory.GetDirectories(_layout.ReleasesDirectory)
                    .Select(directory => (Id: Path.GetFileName(directory), Time: Directory.GetLastWriteTimeUtc(directory)))
                    .OrderByDescending(item => item.Time)
                    .ThenBy(item => item.Id, StringComparer.Ordinal)
                    .ToList();
                var protectedCount = releases.Count(item =>
                    string.Equals(item.Id, state.ActiveReleaseId, StringComparison.Ordinal) ||
                    string.Equals(item.Id, state.PreviousReleaseId, StringComparison.Ordinal));
                var budget = Math.Max(0, _options.MaxRetainedReleases - protectedCount);
                foreach (var item in releases)
                {
                    if (string.Equals(item.Id, state.ActiveReleaseId, StringComparison.Ordinal) ||
                        string.Equals(item.Id, state.PreviousReleaseId, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (budget > 0)
                    {
                        budget--;
                        continue;
                    }

                    var path = _layout.GetReleaseDirectory(item.Id);
                    if (!FileSystemOps.TryDeleteDirectory(path))
                    {
                        warnings.Add($"Could not prune the release directory '{item.Id}'.");
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warnings.Add("Storage pruning could not enumerate the rollout directories: " + ex.Message);
        }
    }

    private RolloutState? SafeReadState()
    {
        try
        {
            return _store.ReadState();
        }
        catch (Exception ex) when (ex is RolloutStateException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private long TryReadGeneration()
    {
        var state = SafeReadState();
        return state?.Generation ?? 0;
    }

    private static bool StatePointersEqual(RolloutState left, RolloutState right) =>
        string.Equals(left.ActiveReleaseId, right.ActiveReleaseId, StringComparison.Ordinal) &&
        string.Equals(left.ActiveVersion, right.ActiveVersion, StringComparison.Ordinal) &&
        string.Equals(left.ActiveSha256, right.ActiveSha256, StringComparison.Ordinal) &&
        string.Equals(left.PreviousReleaseId, right.PreviousReleaseId, StringComparison.Ordinal) &&
        string.Equals(left.PreviousVersion, right.PreviousVersion, StringComparison.Ordinal) &&
        string.Equals(left.PreviousSha256, right.PreviousSha256, StringComparison.Ordinal) &&
        string.Equals(left.PreviousBackupId, right.PreviousBackupId, StringComparison.Ordinal) &&
        string.Equals(left.PendingTransactionId, right.PendingTransactionId, StringComparison.Ordinal);

    private static string OperationName(RolloutJournalOperation operation) => operation == RolloutJournalOperation.Upgrade ? "upgrade" : "rollback";

    private static byte[] ReadManifestFile(string path, int maxBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
        if (stream.Length > maxBytes)
        {
            throw new ReleaseManifestException(ReleaseManifestError.TooLarge, $"The release manifest is {stream.Length} bytes, which exceeds the limit of {maxBytes} bytes.");
        }

        using var buffer = new MemoryStream((int)Math.Min(stream.Length, maxBytes) + 1);
        var chunk = new byte[8192];
        while (true)
        {
            var read = stream.Read(chunk, 0, chunk.Length);
            if (read == 0)
            {
                break;
            }

            if (buffer.Length + read > maxBytes)
            {
                throw new ReleaseManifestException(ReleaseManifestError.TooLarge, $"The release manifest exceeds the limit of {maxBytes} bytes.");
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static RolloutFailureCode MapArtifactError(ReleaseArtifactError error) => error switch
    {
        ReleaseArtifactError.HashMismatch => RolloutFailureCode.ArtifactHashMismatch,
        ReleaseArtifactError.ArtifactNotFound or ReleaseArtifactError.ArtifactUnreadable => RolloutFailureCode.ArtifactUnavailable,
        ReleaseArtifactError.UnsupportedFormat or ReleaseArtifactError.FormatMismatch => RolloutFailureCode.ArtifactFormatUnsupported,
        ReleaseArtifactError.InvalidEntryPath or ReleaseArtifactError.DisallowedEntryType or ReleaseArtifactError.DuplicateEntry => RolloutFailureCode.ArchiveUnsafeEntry,
        ReleaseArtifactError.TooManyEntries or ReleaseArtifactError.EntryTooLarge or ReleaseArtifactError.ArchiveTooLarge => RolloutFailureCode.ArchiveLimitExceeded,
        ReleaseArtifactError.CorruptArchive => RolloutFailureCode.ArchiveCorrupt,
        _ => RolloutFailureCode.ExtractFailed,
    };

    private static RolloutResult Failure(
        RolloutOperationKind operation, RolloutStatus status, RolloutStage stage, RolloutFailureCode code, string detail,
        RolloutState state, ReleaseTarget? target = null, RecoveryReport? recovery = null, List<string>? warnings = null,
        ReleaseManifestError? manifestError = null)
    {
        return new RolloutResult
        {
            Operation = operation,
            Status = status,
            FailedStage = stage,
            FailureCode = code,
            ManifestError = manifestError,
            Detail = detail,
            TargetReleaseId = target?.ReleaseId,
            TargetVersion = target?.Version.ToString(),
            State = state,
            Recovery = recovery,
            Warnings = warnings is null ? [] : warnings.ToArray(),
        };
    }
}
