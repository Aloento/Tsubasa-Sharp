using System.Security.Cryptography;

namespace TsubasaSharp.Update;

/// <summary>
/// Read/prune/cleanup access to the private staging tree: &lt;updatesRoot&gt;/staged/&lt;platform&gt;/&lt;version&gt;/&lt;kind&gt;/&lt;arch&gt;/
/// containing the asset and state.json. Only entries whose state describes their own directory, whose asset exists
/// with the recorded size and whose files are not reparse points are returned.
/// </summary>
public sealed class UpdateStagingStore
{
    public UpdateStagingStore(string updatesRoot)
    {
        UpdatesRoot = UpdateStagingPaths.NormalizeRoot(updatesRoot);
        StagedRoot = Path.Combine(UpdatesRoot, UpdateStagingPaths.StagedDirectoryName);
    }

    public string UpdatesRoot { get; }
    internal string StagedRoot { get; }

    private static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Returns the staged update for a verified feed asset when it exists and matches version, URL, digest and size.</summary>
    public StagedUpdate? FindStagedUpdate(VerifiedUpdateFeed feed, VerifiedUpdateAsset asset, bool verifyHash = false)
    {
        ArgumentNullException.ThrowIfNull(feed);
        ArgumentNullException.ThrowIfNull(asset);
        if (!feed.Assets.Contains(asset)) return null;

        string directory;
        try
        {
            directory = UpdateStagingPaths.GetEntryDirectory(UpdatesRoot, asset.Platform, feed.Version, asset.Kind, asset.Rid, asset.Abis);
        }
        catch (ArgumentException)
        {
            return null;
        }

        StagedUpdate? update = TryReadEntry(directory, verifyHash);
        if (update is null) return null;
        if (update.Platform != asset.Platform || update.Kind != asset.Kind || update.Version != feed.Version) return null;
        if (!string.Equals(update.Rid, asset.Rid, StringComparison.Ordinal)) return null;
        if (!SequencesEqual(update.Abis, asset.Abis)) return null;
        if (!string.Equals(update.DownloadUri.AbsoluteUri, asset.DownloadUri.AbsoluteUri, StringComparison.Ordinal)) return null;
        if (!string.Equals(update.Sha256, asset.Sha256, StringComparison.Ordinal) || update.SizeBytes != asset.SizeBytes) return null;
        return update;
    }

    /// <summary>Lists valid staged updates, newest first, optionally re-hashing each asset file.</summary>
    public IReadOnlyList<StagedUpdate> GetStagedUpdates(bool verifyHash = false)
    {
        if (!Directory.Exists(StagedRoot)) return [];
        var updates = new List<StagedUpdate>();
        foreach (string platformDir in SafeSubdirectories(StagedRoot))
        {
            if (!UpdatePlatforms.TryParsePlatform(Path.GetFileName(platformDir), out _)) continue;
            foreach (string versionDir in SafeSubdirectories(platformDir))
            {
                if (!UpdateSemanticVersion.TryParse(Path.GetFileName(versionDir), out _)) continue;
                foreach (string kindDir in SafeSubdirectories(versionDir))
                {
                    if (!UpdatePlatforms.TryParseAssetKind(Path.GetFileName(kindDir), out _)) continue;
                    foreach (string archDir in SafeSubdirectories(kindDir))
                    {
                        StagedUpdate? update = TryReadEntry(archDir, verifyHash);
                        if (update is not null) updates.Add(update);
                    }
                }
            }
        }

        return updates
            .OrderByDescending(update => update.StagedAt)
            .ThenBy(update => UpdatePlatforms.ToFeedValue(update.Platform), StringComparer.Ordinal)
            .ThenBy(update => UpdatePlatforms.ToFeedValue(update.Kind), StringComparer.Ordinal)
            .ThenBy(update => update.Version)
            .ThenBy(update => update.AssetPath, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Removes one staged update: its state file, asset file and known temp files, then empty parent directories up
    /// to (but not including) the staged root. Only files described by the state and at the deterministic layout
    /// location are touched. The current state.json must still identify the same asset, digest, size, source,
    /// timestamp and variant as the supplied handle; a stale handle after a later restage is a no-op returning
    /// false, so it can never delete the newer staged entry. Returns true if a state or asset file was removed.
    /// </summary>
    public bool Remove(StagedUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        string directory;
        try
        {
            directory = UpdateStagingPaths.GetEntryDirectory(UpdatesRoot, update.Platform, update.Version, update.Kind, update.Rid, update.Abis);
        }
        catch (ArgumentException ex)
        {
            throw new ArgumentException("The staged update does not belong to this store.", nameof(update), ex);
        }

        string statePath = Path.Combine(directory, UpdateStagingPaths.StateFileName);
        string assetPath = Path.GetFullPath(update.AssetPath);
        string assetFileName = Path.GetFileName(assetPath);
        if (!PathsEqual(Path.GetFullPath(update.StatePath), statePath) ||
            !UpdateStagingPaths.IsDirectPlainFile(directory, assetPath) ||
            !UpdateStagingPaths.IsValidStagedAssetFileName(UpdateStagingPaths.GetSafeAssetFileName(update.DownloadUri), assetFileName))
        {
            throw new ArgumentException("The staged update does not belong to this store.", nameof(update));
        }

        // A handle from an earlier download is not authority to delete whatever is in this slot now. Re-read
        // state.json and require full identity before touching either the current state or its asset. Without
        // this check, removing a superseded handle would erase the new state and orphan its unique asset file.
        StagedUpdateRecord? current = TryReadStateRecord(directory, out string currentDirectory, out string currentStatePath);
        if (current is null || !PathsEqual(currentDirectory, directory) || !PathsEqual(currentStatePath, statePath)) return false;
        if (current.Platform != update.Platform || current.Kind != update.Kind || current.Version != update.Version ||
            !string.Equals(current.Rid, update.Rid, StringComparison.Ordinal) || !SequencesEqual(current.Abis, update.Abis) ||
            !string.Equals(current.DownloadUri.AbsoluteUri, update.DownloadUri.AbsoluteUri, StringComparison.Ordinal) ||
            !string.Equals(current.Sha256, update.Sha256, StringComparison.Ordinal) || current.SizeBytes != update.SizeBytes ||
            current.StagedAt != update.StagedAt || current.State != update.State ||
            !string.Equals(current.AssetFile, assetFileName, StringComparison.Ordinal))
        {
            return false;
        }

        bool removed = DeleteFileIfExists(statePath);
        DeleteFileIfExists(Path.Combine(directory, UpdateStagingPaths.StateTempFileName));
        removed |= DeleteFileIfExists(assetPath);
        DeleteFileIfExists(assetPath + UpdateStagingPaths.PartialSuffix);
        DeleteEmptyParents(directory);
        return removed;
    }

    /// <summary>
    /// Removes staged updates older than olderThan (strictly before now - olderThan), or all valid staged updates
    /// when olderThan is null. Returns the number of staged entries removed. Unreadable/corrupt entries are ignored
    /// here and handled by CleanupIncomplete.
    /// </summary>
    public int Prune(TimeSpan? olderThan = null, DateTimeOffset? utcNow = null)
    {
        if (olderThan is { } age && age < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(olderThan));
        DateTimeOffset now = (utcNow ?? DateTimeOffset.UtcNow).ToUniversalTime();
        int removed = 0;
        foreach (StagedUpdate update in GetStagedUpdates(verifyHash: false))
        {
            if (olderThan is { } maxAge && update.StagedAt >= now - maxAge) continue;
            if (Remove(update)) removed++;
        }
        return removed;
    }

    /// <summary>
    /// Restart cleanup for files left behind by a crash or failed download. Deletes temp files (*.partial,
    /// *.tmp) older than the cutoff anywhere in the staging tree, then removes entry directories that have no
    /// valid staged state and whose entire contents are older than the cutoff. Returns the number of files removed.
    /// Valid staged entries and directories with recent writes (for example a live download) are left untouched.
    /// </summary>
    public int CleanupIncomplete(TimeSpan minimumAge, DateTimeOffset? utcNow = null)
    {
        if (minimumAge < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(minimumAge));
        if (!Directory.Exists(StagedRoot)) return 0;
        DateTime cutoff = (utcNow ?? DateTimeOffset.UtcNow).ToUniversalTime().Subtract(minimumAge).UtcDateTime;
        int removed = 0;

        foreach (string file in CollectFilesRecursive(StagedRoot))
        {
            string name = Path.GetFileName(file);
            bool isTemp = name.EndsWith(UpdateStagingPaths.PartialSuffix, StringComparison.OrdinalIgnoreCase) ||
                          name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
            if (!isTemp || !UpdateStagingPaths.IsPathUnderRoot(StagedRoot, file)) continue;
            DateTime written;
            try { written = File.GetLastWriteTimeUtc(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            if (written <= cutoff && DeleteFileIfExists(file)) removed++;
        }

        foreach (string entryDir in EnumerateEntryDirectories())
        {
            if (!Directory.Exists(entryDir) || UpdateStagingPaths.IsReparsePoint(entryDir)) continue;
            if (TryReadEntry(entryDir, verifyHash: false) is not null) continue;
            if (!IsTreeStaleAndPlain(entryDir, cutoff, out int fileCount)) continue;
            try
            {
                Directory.Delete(entryDir, recursive: true);
                removed += fileCount;
                DeleteEmptyParents(entryDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort cleanup; leave entries that cannot be removed for the next attempt.
            }
        }
        return removed;
    }

    private StagedUpdate? TryReadEntry(string directory, bool verifyHash)
    {
        StagedUpdateRecord? record = TryReadStateRecord(directory, out string fullDirectory, out string statePath);
        if (record is null) return null;
        try
        {
            if (!TryResolveAssetPath(fullDirectory, record, out string assetPath)) return null;
            var assetInfo = new FileInfo(assetPath);
            if (!assetInfo.Exists || assetInfo.Length != record.SizeBytes || UpdateStagingPaths.IsReparsePoint(assetPath)) return null;
            if (verifyHash && !HashMatches(assetPath, record.Sha256)) return null;
            return new StagedUpdate(record, assetPath, statePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads the asset path named by an existing, structurally valid state.json even if that asset is missing or
    /// corrupted. The downloader uses this only to remove the superseded asset after a successful state commit.
    /// </summary>
    internal string? ReadReferencedAssetPathForCutover(string directory)
    {
        StagedUpdateRecord? record = TryReadStateRecord(directory, out string fullDirectory, out _);
        if (record is null) return null;
        return TryResolveAssetPath(fullDirectory, record, out string assetPath) ? assetPath : null;
    }

    private StagedUpdateRecord? TryReadStateRecord(string directory, out string fullDirectory, out string statePath)
    {
        fullDirectory = string.Empty;
        statePath = string.Empty;
        try
        {
            string candidateDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            if (!Directory.Exists(candidateDirectory) || UpdateStagingPaths.IsReparsePoint(candidateDirectory)) return null;
            string candidateStatePath = Path.Combine(candidateDirectory, UpdateStagingPaths.StateFileName);
            var stateInfo = new FileInfo(candidateStatePath);
            if (!stateInfo.Exists || stateInfo.Length > UpdateLimits.MaxStateBytes || UpdateStagingPaths.IsReparsePoint(candidateStatePath)) return null;
            StagedUpdateRecord? record = StagedUpdateStateJson.TryParse(File.ReadAllBytes(candidateStatePath));
            if (record is null) return null;

            string expectedDirectory = UpdateStagingPaths.GetEntryDirectory(UpdatesRoot, record.Platform, record.Version, record.Kind, record.Rid, record.Abis);
            if (!PathsEqual(expectedDirectory, candidateDirectory)) return null;
            fullDirectory = candidateDirectory;
            statePath = candidateStatePath;
            return record;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static bool TryResolveAssetPath(string directory, StagedUpdateRecord record, out string assetPath)
    {
        assetPath = string.Empty;
        string canonicalAssetFileName = UpdateStagingPaths.GetSafeAssetFileName(record.DownloadUri);
        if (!UpdateStagingPaths.IsValidStagedAssetFileName(canonicalAssetFileName, record.AssetFile)) return false;
        string candidate = Path.Combine(directory, record.AssetFile);
        if (!UpdateStagingPaths.IsDirectPlainFile(directory, candidate)) return false;
        assetPath = Path.GetFullPath(candidate);
        return true;
    }

    private static bool HashMatches(string path, string expectedHex)
    {
        try
        {
            byte[] expected = Convert.FromHexString(expectedHex);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            byte[] actual = SHA256.HashData(stream);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            return false;
        }
    }

    private void DeleteEmptyParents(string directory)
    {
        string? current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        while (current is not null &&
               UpdateStagingPaths.IsPathUnderRoot(StagedRoot, current) &&
               !PathsEqual(current, StagedRoot))
        {
            try
            {
                if (!Directory.Exists(current)) { current = Path.GetDirectoryName(current); continue; }
                if (Directory.EnumerateFileSystemEntries(current).Any()) break;
                Directory.Delete(current, recursive: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                break;
            }
            current = Path.GetDirectoryName(current);
        }
    }

    private IEnumerable<string> EnumerateEntryDirectories()
    {
        foreach (string platformDir in SafeSubdirectories(StagedRoot))
        {
            foreach (string versionDir in SafeSubdirectories(platformDir))
            {
                foreach (string kindDir in SafeSubdirectories(versionDir))
                {
                    foreach (string archDir in SafeSubdirectories(kindDir))
                        yield return archDir;
                }
            }
        }
    }

    private static List<string> SafeSubdirectories(string path)
    {
        var result = new List<string>();
        string[] dirs;
        try
        {
            dirs = Directory.GetDirectories(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return result;
        }
        Array.Sort(dirs, StringComparer.Ordinal);
        foreach (string dir in dirs)
        {
            if (!UpdateStagingPaths.IsReparsePoint(dir)) result.Add(Path.TrimEndingDirectorySeparator(dir));
        }
        return result;
    }

    private static List<string> CollectFilesRecursive(string directory)
    {
        var results = new List<string>();
        CollectFiles(directory, results, depth: 0);
        return results;
    }

    private static void CollectFiles(string directory, List<string> results, int depth)
    {
        if (depth > 32) return;
        string[] entries;
        try
        {
            entries = Directory.GetFileSystemEntries(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }
        foreach (string entry in entries)
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(entry); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
            if ((attributes & FileAttributes.Directory) != 0) CollectFiles(entry, results, depth + 1);
            else results.Add(entry);
        }
    }

    private static bool IsTreeStaleAndPlain(string directory, DateTime cutoff, out int fileCount)
    {
        fileCount = 0;
        try
        {
            if (Directory.GetLastWriteTimeUtc(directory) > cutoff) return false;
            foreach (string entry in Directory.GetFileSystemEntries(directory))
            {
                FileAttributes attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0) return false;
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if (!IsTreeStaleAndPlain(entry, cutoff, out int nested)) return false;
                    fileCount += nested;
                }
                else
                {
                    if (File.GetLastWriteTimeUtc(entry) > cutoff) return false;
                    fileCount++;
                }
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool DeleteFileIfExists(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool SequencesEqual(IReadOnlyList<string>? left, IReadOnlyList<string>? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null || left.Count != right.Count) return false;
        for (int i = 0; i < left.Count; i++)
        {
            if (!string.Equals(left[i], right[i], StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static bool PathsEqual(string left, string right) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)), PathComparison);
}
