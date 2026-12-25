namespace TsubasaSharp.Rollout;

/// <summary>Atomically points a stable active-release link at a payload directory. Internal so tests can observe the ordering without real links.</summary>
internal interface IActiveReleaseLinkSwitcher
{
    void PointTo(string linkPath, string targetDirectory);
}

/// <summary>
/// Default switcher: creates a symbolic link with a unique temporary name in the link's parent directory and renames it
/// over the link path. On Unix this replacement is a single rename(2), so readers see either the old or the new target.
/// It refuses to replace a real directory or file, treats a link already aimed at the target as a no-op, and removes
/// its temporary link on failure. The rollout lock is the serialization boundary; callers must hold it (the orchestrator does).
/// Creating symbolic links may require privileges on platforms other than Linux; this adapter targets systemd hosts.
/// </summary>
internal sealed class SymbolicLinkActiveReleaseLinkSwitcher : IActiveReleaseLinkSwitcher
{
    public void PointTo(string linkPath, string targetDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(linkPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetDirectory);
        var link = Path.TrimEndingDirectorySeparator(Path.GetFullPath(linkPath));
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDirectory));
        if (!Directory.Exists(target))
        {
            throw new DirectoryNotFoundException($"The active release link target '{target}' does not exist.");
        }

        var parent = Path.GetDirectoryName(link);
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
        {
            throw new DirectoryNotFoundException($"The parent directory of the active release link '{link}' does not exist.");
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var existingLinkTarget = TryReadLinkTarget(link);
        if (existingLinkTarget is not null)
        {
            string resolved;
            try
            {
                resolved = ResolveTarget(link, existingLinkTarget);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                resolved = string.Empty;
            }

            if (string.Equals(resolved, target, comparison))
            {
                return;
            }
        }
        else if (Directory.Exists(link) || File.Exists(link))
        {
            throw new InvalidOperationException($"The active release link path '{link}' already exists and is not a symbolic link; refusing to replace it.");
        }

        var temporaryLink = Path.Combine(parent, "." + Path.GetFileName(link) + ".rollout-" + Guid.NewGuid().ToString("N")[..12]);
        try
        {
            Directory.CreateSymbolicLink(temporaryLink, target);
            File.Move(temporaryLink, link, overwrite: true);
        }
        finally
        {
            TryDeleteLink(temporaryLink);
        }
    }

    private static string? TryReadLinkTarget(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget ?? new DirectoryInfo(path).LinkTarget;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string ResolveTarget(string linkPath, string linkTarget)
    {
        var combined = Path.IsPathFullyQualified(linkTarget)
            ? linkTarget
            : Path.Combine(Path.GetDirectoryName(linkPath)!, linkTarget);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(combined));
    }

    private static void TryDeleteLink(string path)
    {
        try
        {
            if (TryReadLinkTarget(path) is not null)
            {
                File.Delete(path);
                return;
            }

            if (Directory.Exists(path))
            {
                // Non-recursive, and only after confirming the path is a link, so a real directory is never removed.
                Directory.Delete(path, recursive: false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
        }
    }
}
