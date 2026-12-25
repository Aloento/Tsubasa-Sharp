namespace TsubasaSharp.Rollout;

/// <summary>One entry below an installed payload directory.</summary>
internal readonly record struct PayloadDirectoryEntry(string RelativePath, string SourcePath, bool IsDirectory);

/// <summary>
/// Walks an installed payload directory without following links and validates every relative path with the same
/// portable-path rules as archive extraction. The tree is rejected when it contains links, junctions, other reparse
/// points, unsafe path names or missing required files; callers never copy a tree that has not passed this scan.
/// </summary>
internal static class InstalledPayloadScanner
{
    public static List<PayloadDirectoryEntry> Scan(string directory, IReadOnlyList<string> requiredFiles)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(requiredFiles);
        var entries = new List<PayloadDirectoryEntry>();
        var files = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<(string Directory, string Relative)>();
        pending.Push((directory, string.Empty));
        while (pending.Count > 0)
        {
            var (currentDirectory, currentRelative) = pending.Pop();
            string[] children;
            try
            {
                children = Directory.GetFileSystemEntries(currentDirectory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new ReleasePayloadException(RolloutFailureCode.PayloadInvalid, "The installed payload could not be read: " + ex.Message);
            }

            Array.Sort(children, StringComparer.Ordinal);
            foreach (var child in children)
            {
                var name = Path.GetFileName(child);
                var relative = currentRelative.Length == 0 ? name : currentRelative + "/" + name;
                ValidatePortableRelativePath(relative);
                FileAttributes attributes;
                try
                {
                    attributes = File.GetAttributes(child);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new ReleasePayloadException(RolloutFailureCode.PayloadInvalid, "The installed payload entry could not be inspected: " + ex.Message);
                }

                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new ReleasePayloadException(RolloutFailureCode.PayloadUnsafe,
                        $"The installed payload contains a symbolic link, junction or other reparse point: '{relative}'.");
                }

                if ((attributes & FileAttributes.Directory) != 0)
                {
                    entries.Add(new PayloadDirectoryEntry(relative, child, IsDirectory: true));
                    pending.Push((child, relative));
                    continue;
                }

                if (!File.Exists(child))
                {
                    throw new ReleasePayloadException(RolloutFailureCode.PayloadUnsafe,
                        $"The installed payload contains an entry that is not a regular file or directory: '{relative}'.");
                }

                entries.Add(new PayloadDirectoryEntry(relative, child, IsDirectory: false));
                files.Add(relative);
            }
        }

        entries.Sort(static (left, right) => string.CompareOrdinal(left.RelativePath, right.RelativePath));
        var missing = requiredFiles.Where(required => !files.Contains(required)).ToArray();
        if (missing.Length > 0)
        {
            throw new ReleasePayloadException(RolloutFailureCode.RequiredPayloadMissing,
                "The installed payload is missing required regular files: " + string.Join(", ", missing) + ".");
        }

        return entries;
    }

    /// <summary>Validates one payload-relative path. Exposed internally so tests can cover names Windows cannot create.</summary>
    internal static void ValidatePortableRelativePath(string relativePath)
    {
        if (!PathRules.TryValidateRelativeFilePath(relativePath, out var normalized, out var error) ||
            !string.Equals(normalized, relativePath, StringComparison.Ordinal))
        {
            throw new ReleasePayloadException(RolloutFailureCode.PayloadUnsafe,
                $"The installed payload contains an unsafe path '{relativePath}': {error}.");
        }
    }
}
