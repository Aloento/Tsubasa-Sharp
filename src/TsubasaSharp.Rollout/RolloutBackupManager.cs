namespace TsubasaSharp.Rollout;

/// <summary>Raised for a backup that is missing or no longer matches its recorded metadata.</summary>
internal sealed class RolloutBackupException(RolloutFailureCode code, string message) : Exception(message)
{
    public RolloutFailureCode Code { get; } = code;
}

/// <summary>Creates, validates and restores the backup of a previously active release payload.</summary>
internal sealed class RolloutBackupManager(RolloutLayout layout, RolloutStore store, RolloutOptions options)
{
    public string CreateBackup(RolloutState state, CancellationToken cancellationToken)
    {
        if (state.ActiveReleaseId is null || state.ActiveVersion is null || state.ActiveSha256 is null)
        {
            throw new InvalidOperationException("There is no active release to back up.");
        }

        var activeDirectory = layout.GetReleaseDirectory(state.ActiveReleaseId);
        if (!Directory.Exists(activeDirectory))
        {
            throw new DirectoryNotFoundException("The active release directory does not exist.");
        }

        Directory.CreateDirectory(layout.StagingDirectory);
        Directory.CreateDirectory(layout.BackupsDirectory);
        var backupId = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff", System.Globalization.CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8];
        var finalDirectory = layout.GetBackupDirectory(backupId);
        var tempDirectory = Path.Combine(layout.StagingDirectory, "backup-" + Guid.NewGuid().ToString("N"));
        try
        {
            var payloadDirectory = Path.Combine(tempDirectory, "payload");
            Directory.CreateDirectory(payloadDirectory);
            FileSystemOps.CopyDirectory(activeDirectory, payloadDirectory, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var metadata = new RolloutBackupMetadata
            {
                BackupId = backupId,
                ReleaseId = state.ActiveReleaseId,
                Version = state.ActiveVersion,
                Sha256 = state.ActiveSha256,
                PayloadDigest = FileSystemOps.ComputePayloadDigest(payloadDirectory, cancellationToken),
                CreatedAt = DateTimeOffset.UtcNow,
            };
            File.WriteAllBytes(Path.Combine(tempDirectory, "backup.json"), RolloutStore.SerializeBackupMetadata(metadata));
            if (File.Exists(layout.StateFilePath))
            {
                File.Copy(layout.StateFilePath, Path.Combine(tempDirectory, "state.json"), overwrite: false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            Directory.Move(tempDirectory, finalDirectory);
            return backupId;
        }
        catch
        {
            FileSystemOps.TryDeleteDirectory(tempDirectory);
            if (Directory.Exists(finalDirectory))
            {
                FileSystemOps.TryDeleteDirectory(finalDirectory);
            }

            throw;
        }
    }

    /// <summary>Validates a backup completely (metadata, payload digest, required files) before any mutation. Throws <see cref="RolloutBackupException"/>.</summary>
    public RolloutBackupMetadata ValidateBackupForRestore(string backupId, string expectedReleaseId, string expectedVersion, string expectedSha256, CancellationToken cancellationToken)
    {
        RolloutBackupMetadata metadata;
        try
        {
            metadata = store.ReadBackupMetadata(backupId);
        }
        catch (RolloutStateException ex)
        {
            var missing = !Directory.Exists(layout.GetBackupDirectory(backupId)) || !File.Exists(Path.Combine(layout.GetBackupDirectory(backupId), "backup.json"));
            throw new RolloutBackupException(missing ? RolloutFailureCode.BackupMissing : RolloutFailureCode.BackupCorrupt, ex.Message);
        }

        if (!string.Equals(metadata.ReleaseId, expectedReleaseId, StringComparison.Ordinal) ||
            !string.Equals(metadata.Version, expectedVersion, StringComparison.Ordinal) ||
            !string.Equals(metadata.Sha256, expectedSha256, StringComparison.Ordinal))
        {
            throw new RolloutBackupException(RolloutFailureCode.BackupCorrupt, "The backup metadata does not describe the release recorded in the rollout state.");
        }

        var payloadDirectory = Path.Combine(layout.GetBackupDirectory(backupId), "payload");
        if (!Directory.Exists(payloadDirectory))
        {
            throw new RolloutBackupException(RolloutFailureCode.BackupMissing, "The backup payload directory is missing.");
        }

        string digest;
        try
        {
            digest = FileSystemOps.ComputePayloadDigest(payloadDirectory, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new RolloutBackupException(RolloutFailureCode.BackupCorrupt, "The backup payload could not be read: " + ex.Message);
        }

        if (!string.Equals(digest, metadata.PayloadDigest, StringComparison.Ordinal))
        {
            throw new RolloutBackupException(RolloutFailureCode.BackupCorrupt, "The backup payload does not match its recorded digest.");
        }

        var missingRequired = FileSystemOps.FindMissingRequiredFiles(payloadDirectory, options.RequiredPayloadFiles);
        if (missingRequired.Count > 0)
        {
            throw new RolloutBackupException(RolloutFailureCode.BackupCorrupt, "The backup payload is missing required files: " + string.Join(", ", missingRequired) + ".");
        }

        return metadata;
    }

    /// <summary>Validates the backup metadata against an expected release and returns it (without hashing the payload).</summary>
    public RolloutBackupMetadata ValidateBackupIdentity(string backupId, string expectedReleaseId, string expectedVersion, string expectedSha256)
    {
        RolloutBackupMetadata metadata;
        try
        {
            metadata = store.ReadBackupMetadata(backupId);
        }
        catch (RolloutStateException ex)
        {
            var missing = !Directory.Exists(layout.GetBackupDirectory(backupId));
            throw new RolloutBackupException(missing ? RolloutFailureCode.BackupMissing : RolloutFailureCode.BackupCorrupt, ex.Message);
        }

        if (!string.Equals(metadata.ReleaseId, expectedReleaseId, StringComparison.Ordinal) ||
            !string.Equals(metadata.Version, expectedVersion, StringComparison.Ordinal) ||
            !string.Equals(metadata.Sha256, expectedSha256, StringComparison.Ordinal))
        {
            throw new RolloutBackupException(RolloutFailureCode.BackupCorrupt, "The backup metadata does not describe the release to restore.");
        }

        return metadata;
    }

    /// <summary>Copies a backup payload into a fresh staging directory, checks its digest and required files and replaces the destination release directory. On failure the destination may be missing or partial; the backup is unchanged and the operation can be retried.</summary>
    public void RestoreBackupPayload(RolloutBackupMetadata metadata, string destinationReleaseDirectory, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(layout.StagingDirectory);
        var tempDirectory = Path.Combine(layout.StagingDirectory, "restore-" + Guid.NewGuid().ToString("N"));
        try
        {
            var backupPayload = Path.Combine(layout.GetBackupDirectory(metadata.BackupId), "payload");
            if (!Directory.Exists(backupPayload))
            {
                throw new RolloutBackupException(RolloutFailureCode.BackupMissing, "The backup payload directory is missing.");
            }

            FileSystemOps.CopyDirectory(backupPayload, tempDirectory, cancellationToken);
            var digest = FileSystemOps.ComputePayloadDigest(tempDirectory, cancellationToken);
            if (!string.Equals(digest, metadata.PayloadDigest, StringComparison.Ordinal))
            {
                throw new RolloutBackupException(RolloutFailureCode.BackupCorrupt, "The backup payload does not match its recorded digest.");
            }

            var missingRequired = FileSystemOps.FindMissingRequiredFiles(tempDirectory, options.RequiredPayloadFiles);
            if (missingRequired.Count > 0)
            {
                throw new RolloutBackupException(RolloutFailureCode.BackupCorrupt, "The backup payload is missing required files: " + string.Join(", ", missingRequired) + ".");
            }

            if (Directory.Exists(destinationReleaseDirectory))
            {
                Directory.Delete(destinationReleaseDirectory, recursive: true);
            }

            Directory.Move(tempDirectory, destinationReleaseDirectory);
        }
        catch
        {
            FileSystemOps.TryDeleteDirectory(tempDirectory);
            throw;
        }
    }
}
