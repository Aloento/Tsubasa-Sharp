namespace TsubasaSharp.Rollout;

public sealed partial class RolloutOrchestrator
{
    /// <summary>
    /// Initializes an empty layout from an existing installed payload directory. Runs under the same cross-process lock as
    /// upgrades and rollbacks. A valid initialized layout is left untouched and reported as <see cref="RolloutStatus.AlreadyActive"/>;
    /// a corrupt ledger or an interrupted journal fails closed. Bootstrap is a local trust-root operation: it does not verify
    /// a signed manifest. The payload is scanned for unsafe names and links, copied into staging, re-scanned, hashed with
    /// <see cref="FileSystemOps.ComputePayloadDigest"/>, moved atomically to <c>releases/&lt;releaseId&gt;</c> and recorded in
    /// <c>state.json</c> with that payload digest as <see cref="RolloutState.ActiveSha256"/>. That digest is the release identity
    /// for later upgrades and backups. Cancellation before the ledger write throws <see cref="OperationCanceledException"/> and
    /// leaves the layout empty; once the ledger has been written the operation is complete. The platform is not called.
    /// </summary>
    public Task<RolloutResult> BootstrapAsync(BootstrapRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return RunExclusiveAsync(RolloutOperationKind.Bootstrap, token => Task.FromResult(BootstrapCore(request, token)), cancellationToken);
    }

    private RolloutResult BootstrapCore(BootstrapRequest request, CancellationToken cancellationToken)
    {
        const RolloutOperationKind operation = RolloutOperationKind.Bootstrap;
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
            try
            {
                _ = _store.ReadJournal();
            }
            catch (Exception ex) when (ex is RolloutStateException or IOException or UnauthorizedAccessException)
            {
                return Failure(operation, RolloutStatus.Failed, RolloutStage.Preflight, RolloutFailureCode.StateCorrupt,
                    "The transaction journal could not be read: " + ex.Message, state, warnings: warnings);
            }

            return Failure(operation, RolloutStatus.Failed, RolloutStage.Preflight, RolloutFailureCode.RecoveryRequired,
                "An interrupted transaction journal exists; bootstrap requires a clean layout. Run RecoverAsync before bootstrapping.", state, warnings: warnings);
        }

        if (state.ActiveReleaseId is not null)
        {
            var activeDirectory = _layout.GetReleaseDirectory(state.ActiveReleaseId);
            if (!Directory.Exists(activeDirectory))
            {
                return Failure(operation, RolloutStatus.Failed, RolloutStage.Preflight, RolloutFailureCode.ActivePayloadMissing,
                    "The layout already has an active release, but its payload directory is missing; bootstrap never overwrites an initialized layout.", state, warnings: warnings);
            }

            var missingActive = FileSystemOps.FindMissingRequiredFiles(activeDirectory, _options.RequiredPayloadFiles);
            if (missingActive.Count > 0)
            {
                return Failure(operation, RolloutStatus.Failed, RolloutStage.Preflight, RolloutFailureCode.RequiredPayloadMissing,
                    "The layout already has an active release, but its payload is missing required files: " + string.Join(", ", missingActive) + "; bootstrap never overwrites an initialized layout.", state, warnings: warnings);
            }

            return new RolloutResult
            {
                Operation = operation,
                Status = RolloutStatus.AlreadyActive,
                TargetReleaseId = state.ActiveReleaseId,
                TargetVersion = state.ActiveVersion,
                Detail = $"The layout already has active release {state.ActiveVersion}; bootstrap leaves it unchanged.",
                State = state,
                Warnings = warnings.ToArray(),
            };
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!SemanticVersion.TryParse(request.Version, out var version))
        {
            return Failure(operation, RolloutStatus.Failed, RolloutStage.Preflight, RolloutFailureCode.InvalidVersion,
                "The bootstrap version must be a strict SemVer 2.0.0 string.", state, warnings: warnings);
        }

        var versionText = version.ToString();
        string sourceDirectory;
        try
        {
            if (string.IsNullOrWhiteSpace(request.PayloadDirectory))
            {
                return Failure(operation, RolloutStatus.Failed, RolloutStage.Preflight, RolloutFailureCode.PayloadInvalid,
                    "The installed payload directory is empty.", state, warnings: warnings);
            }

            sourceDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.PayloadDirectory));
            if (!Directory.Exists(sourceDirectory))
            {
                return Failure(operation, RolloutStatus.Failed, RolloutStage.Preflight, RolloutFailureCode.PayloadInvalid,
                    "The installed payload directory does not exist.", state, warnings: warnings);
            }

            EnsurePayloadOutsideRolloutRoot(sourceDirectory, _layout.RootDirectory);
            if ((File.GetAttributes(sourceDirectory) & FileAttributes.ReparsePoint) != 0)
            {
                return Failure(operation, RolloutStatus.Failed, RolloutStage.Preflight, RolloutFailureCode.PayloadUnsafe,
                    "The installed payload directory itself must not be a symbolic link, junction or other reparse point.", state, warnings: warnings);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Failure(operation, RolloutStatus.Failed, RolloutStage.Preflight, RolloutFailureCode.PayloadInvalid,
                "The installed payload directory cannot be used: " + ex.Message, state, warnings: warnings);
        }

        List<PayloadDirectoryEntry> entries;
        try
        {
            entries = InstalledPayloadScanner.Scan(sourceDirectory, _options.RequiredPayloadFiles);
        }
        catch (ReleasePayloadException ex)
        {
            return Failure(operation, RolloutStatus.Failed, RolloutStage.Preflight, ex.Code, ex.Message, state, warnings: warnings);
        }

        cancellationToken.ThrowIfCancellationRequested();

        var stagingDirectory = Path.Combine(_layout.StagingDirectory, "bootstrap-" + Guid.NewGuid().ToString("N"));
        string? releaseId = null;
        var publishing = false;
        var published = false;
        var committed = false;
        try
        {
            Directory.CreateDirectory(stagingDirectory);
            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var destination = PathRules.CombineUnderRoot(stagingDirectory, entry.RelativePath);
                if (entry.IsDirectory)
                {
                    Directory.CreateDirectory(destination);
                }
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    FileSystemOps.CopyFile(entry.SourcePath, destination, cancellationToken);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            // Scan the copy again so the payload we publish is the payload whose names, links and required files were checked.
            _ = InstalledPayloadScanner.Scan(stagingDirectory, _options.RequiredPayloadFiles);
            cancellationToken.ThrowIfCancellationRequested();
            var digest = FileSystemOps.ComputePayloadDigest(stagingDirectory, cancellationToken);
            releaseId = ReleaseIdentity.Create(version, digest);
            var targetDirectory = _layout.GetReleaseDirectory(releaseId);
            cancellationToken.ThrowIfCancellationRequested();
            publishing = true;
            Directory.CreateDirectory(_layout.ReleasesDirectory);
            if (Directory.Exists(targetDirectory))
            {
                // Unreferenced leftovers can exist after a crash between the payload move and the ledger write; always replace them.
                Directory.Delete(targetDirectory, recursive: true);
            }

            Directory.Move(stagingDirectory, targetDirectory);
            published = true;
            cancellationToken.ThrowIfCancellationRequested();
            var newState = new RolloutState
            {
                ActiveReleaseId = releaseId,
                ActiveVersion = versionText,
                ActiveSha256 = digest,
                PreviousReleaseId = null,
                PreviousVersion = null,
                PreviousSha256 = null,
                PreviousBackupId = null,
                PendingTransactionId = null,
                Generation = state.Generation + 1,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            try
            {
                _store.WriteState(newState);
                committed = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RolloutStateException)
            {
                return Failure(operation, RolloutStatus.Failed, RolloutStage.Commit, RolloutFailureCode.CommitFailed,
                    "The bootstrap ledger could not be written: " + ex.Message, state, warnings: warnings);
            }

            PruneStorage(newState, warnings);
            return new RolloutResult
            {
                Operation = operation,
                Status = RolloutStatus.Succeeded,
                TargetReleaseId = releaseId,
                TargetVersion = versionText,
                State = newState,
                Detail = $"Bootstrapped release {versionText} from the installed payload.",
                Warnings = warnings.ToArray(),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ReleasePayloadException ex)
        {
            return Failure(operation, RolloutStatus.Failed, RolloutStage.Extract, ex.Code, ex.Message, state, warnings: warnings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return publishing
                ? Failure(operation, RolloutStatus.Failed, RolloutStage.Switch, RolloutFailureCode.SwitchFailed,
                    "The bootstrap payload could not be published: " + ex.Message, state, warnings: warnings)
                : Failure(operation, RolloutStatus.Failed, RolloutStage.Extract, RolloutFailureCode.ExtractFailed,
                    "The bootstrap payload could not be staged: " + ex.Message, state, warnings: warnings);
        }
        finally
        {
            FileSystemOps.TryDeleteDirectory(stagingDirectory);
            if (published && !committed && releaseId is not null)
            {
                try
                {
                    var persisted = _store.ReadState();
                    if (!string.Equals(persisted.ActiveReleaseId, releaseId, StringComparison.Ordinal))
                    {
                        FileSystemOps.TryDeleteDirectory(_layout.GetReleaseDirectory(releaseId));
                    }
                }
                catch (Exception ex) when (ex is RolloutStateException or IOException or UnauthorizedAccessException)
                {
                    // Best-effort cleanup only; the ledger remains the source of truth for what is active.
                }
            }
        }
    }

    private static void EnsurePayloadOutsideRolloutRoot(string payloadDirectory, string rootDirectory)
    {
        var payload = Path.TrimEndingDirectorySeparator(Path.GetFullPath(payloadDirectory));
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (IsSameOrInside(payload, root, comparison) || IsSameOrInside(root, payload, comparison))
        {
            throw new ArgumentException("The installed payload directory must not be equal to, inside or a parent of the rollout root directory.");
        }
    }

    private static bool IsSameOrInside(string candidate, string directory, StringComparison comparison)
    {
        if (string.Equals(candidate, directory, comparison))
        {
            return true;
        }

        var prefix = directory.EndsWith(Path.DirectorySeparatorChar) ? directory : directory + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, comparison);
    }
}
