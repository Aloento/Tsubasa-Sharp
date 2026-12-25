using System.Runtime.InteropServices;

namespace TsubasaSharp.Rollout;

/// <summary>Atomically points a stable active-release link at a payload directory. Internal so tests can observe the ordering without real links.</summary>
internal interface IActiveReleaseLinkSwitcher
{
    void PointTo(string linkPath, string targetDirectory);
}

/// <summary>
/// Default switcher: creates a symbolic link with a unique temporary name in the link's parent directory and renames it
/// over the link path. On Unix this replacement is a single rename(2), so readers see either the old or the new target.
/// Windows cannot replace a directory symbolic link in one MoveFileEx call; there the prepared link is moved into place
/// after removing the old link, and a failed move recreates the old link. Held rollout lock serializes writers, but
/// Windows readers can briefly see no active link during the switch.
/// It refuses to replace a real directory or file, treats a link already aimed at the target as a no-op, and removes
/// its temporary link on failure. The rollout lock is the serialization boundary; callers must hold it (the orchestrator does).
/// Creating symbolic links may require privileges on platforms other than Linux; this adapter targets systemd hosts.
/// </summary>
internal sealed partial class SymbolicLinkActiveReleaseLinkSwitcher : IActiveReleaseLinkSwitcher
{
    private const uint MoveFileReplaceExisting = 0x00000001;
    private const uint MoveFileWriteThrough = 0x00000008;
    private const int WindowsErrorAccessDenied = 5;

    // File.Move does not reliably move directory symbolic links on every platform (.NET treats
    // a directory link as a directory there). On Unix rename(2) atomically replaces the old link.
    [LibraryImport("libc", EntryPoint = "rename", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int UnixRename(string oldPath, string newPath);

    [LibraryImport("kernel32.dll", EntryPoint = "MoveFileExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool MoveFileEx(string existingFileName, string newFileName, uint flags);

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
        string? previousTarget = null;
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

            if (resolved.Length != 0)
            {
                previousTarget = resolved;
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
            ReplaceLink(temporaryLink, link, previousTarget);
        }
        finally
        {
            TryDeleteLink(temporaryLink);
        }
    }

    private static void ReplaceLink(string temporaryLink, string linkPath, string? previousTarget)
    {
        if (OperatingSystem.IsWindows())
        {
            if (!MoveFileEx(temporaryLink, linkPath, MoveFileReplaceExisting | MoveFileWriteThrough))
            {
                int error = Marshal.GetLastPInvokeError();
                // MoveFileEx rejects replacing a directory entry (including a directory symlink) with
                // ERROR_ACCESS_DENIED. Fall back to replacing an existing link only; never delete a real
                // directory or file. On failure, recreate the previous link and surface the move error.
                if (error != WindowsErrorAccessDenied || previousTarget is null || TryReadLinkTarget(linkPath) is null)
                {
                    throw new IOException($"Could not move the active release link into place at '{linkPath}' (Win32 error {error}).");
                }

                Directory.Delete(linkPath, recursive: false);
                if (MoveFileEx(temporaryLink, linkPath, MoveFileWriteThrough))
                {
                    return;
                }

                int moveError = Marshal.GetLastPInvokeError();
                try
                {
                    Directory.CreateSymbolicLink(linkPath, previousTarget);
                }
                catch (Exception restoreError) when (restoreError is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
                {
                    throw new IOException($"Could not replace active release link '{linkPath}' (Win32 error {moveError}); restoring the previous link also failed: {restoreError.Message}");
                }

                throw new IOException($"Could not replace active release link '{linkPath}' (Win32 error {moveError}); the previous link was restored.");
            }
            return;
        }

        if (UnixRename(temporaryLink, linkPath) != 0)
        {
            int error = Marshal.GetLastPInvokeError();
            throw new IOException($"Could not replace active release link '{linkPath}' (errno {error}).");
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
