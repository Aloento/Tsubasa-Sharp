namespace TsubasaSharp.Client.Core;

/// <summary>
/// Shared, deliberately narrow data-directory override published by an elevated desktop launch.
/// Child processes (CLI, update staging, system-proxy ledger and tunnel journal) use it so they
/// operate on the invoking user's TsubasaSharp directory instead of the administrator/root profile.
/// </summary>
public static class ElevationDataDirectory
{
    /// <summary>Dedicated environment variable containing only the parent's canonical data directory.</summary>
    public const string EnvironmentVariable = "TSUBASA_ELEVATION_DATA_DIR";

    /// <summary>
    /// Validates and canonicalizes an explicit data-directory override. The accepted boundary is a
    /// plain local absolute directory: a classic drive-absolute path (<c>X:\...</c>) on Windows and a
    /// single-leading-slash path on POSIX. UNC/network paths (<c>\\server\share</c>,
    /// <c>//host/share</c>), Windows device/extended namespaces (<c>\\?\...</c>, <c>\\.\...</c>),
    /// drive-relative and root-relative forms, alternate data streams, reserved device names, filesystem
    /// roots and other malformed paths are rejected before any filesystem access. Every existing
    /// component of the target (the directory itself and each ancestor) must be a plain directory: a
    /// symlink, junction, volume mount point or other reparse point, or a plain file, causes rejection.
    /// Missing components are allowed as long as every existing ancestor is a plain directory.
    /// </summary>
    /// <remarks>
    /// Any local plain directory is accepted; a fixed leaf name or ownership/ACL proof is deliberately
    /// not required, because tests use arbitrary temp directories and users may relocate their data.
    /// This check narrows the elevated child's filesystem entry point but is check-then-use and not
    /// atomic: a component can be swapped after validation, so it does not eliminate TOCTOU races or
    /// protect against hostile content inside an otherwise valid directory. Callers validate both when
    /// building the elevation launch and again in the elevated process; validation failure returns false
    /// and the caller falls back to the default location without using the rejected path.
    /// </remarks>
    public static bool TryNormalize(string? candidate, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(candidate))
            return false;

        string trimmed = candidate.Trim();
        if (!HasSupportedLocalPathForm(trimmed) ||
            (OperatingSystem.IsWindows() && HasUnsafeWindowsComponents(trimmed)))
            return false;

        string full;
        try
        {
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (full.Length == 0 || !HasSupportedLocalPathForm(full))
            return false;

        string? root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root) ||
            string.Equals(full, root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return false;

        if (OperatingSystem.IsWindows() && HasUnsafeWindowsComponents(full))
            return false;

        if (!HasPlainExistingComponents(full))
            return false;

        normalized = full;
        return true;
    }

    /// <summary>Reads <see cref="EnvironmentVariable"/> from this process's environment and validates it.</summary>
    public static bool TryResolveProcessOverride(out string dataDirectory) =>
        TryNormalize(Environment.GetEnvironmentVariable(EnvironmentVariable), out dataDirectory);

    /// <summary>
    /// Checks the lexical form before normalizing so UNC/device namespaces never reach
    /// <see cref="Path.GetFullPath(string)"/> and cannot be reinterpreted by platform path rules.
    /// </summary>
    private static bool HasSupportedLocalPathForm(string path)
    {
        if (path.Length == 0)
            return false;
        foreach (char c in path)
        {
            if (char.IsControl(c))
                return false;
        }

        if (OperatingSystem.IsWindows())
        {
            // Drive-absolute only. Everything else is a UNC/device namespace (\\server\share,
            // \\?\..., \\.\..., //host/share), drive-relative (C:foo) or root-relative (\foo) form.
            if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || !IsWindowsSeparator(path[2]))
                return false;
            // Colons after the drive designator are alternate data streams or invalid syntax.
            if (path.IndexOf(':', 2) >= 0)
                return false;
            foreach (char c in path)
            {
                if (c is '<' or '>' or '"' or '|' or '?' or '*')
                    return false;
            }
            return true;
        }

        // POSIX: exactly one leading slash. A leading "//" is implementation-defined and matches the
        // UNC-like spelling rejected on Windows; a drive prefix or backslash is relative here.
        return path[0] == '/' && (path.Length == 1 || path[1] != '/');
    }

    private static bool IsWindowsSeparator(char c) => c is '\\' or '/';

    /// <summary>
    /// Rejects Windows component spellings that Win32 would alias or interpret as devices: reserved
    /// DOS device names (with or without extension), trailing dots/spaces and residual dot segments.
    /// Expects a canonical drive-absolute <paramref name="full"/> path.
    /// </summary>
    private static bool HasUnsafeWindowsComponents(string full)
    {
        string[] components = full.Substring(3).Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
        if (components.Length == 0)
            return true;
        foreach (string component in components)
        {
            if (component is "." or "..")
                return true;
            if (component[^1] is '.' or ' ')
                return true;
            int dot = component.IndexOf('.');
            string baseName = (dot >= 0 ? component[..dot] : component).TrimEnd(' ');
            if (IsReservedWindowsDeviceName(baseName))
                return true;
        }
        return false;
    }

    private static bool IsReservedWindowsDeviceName(string baseName)
    {
        if (baseName.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            baseName.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            baseName.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            baseName.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            baseName.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
            baseName.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase))
            return true;
        return baseName.Length == 4 &&
               (baseName.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                baseName.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
               baseName[3] is >= '1' and <= '9';
    }

    /// <summary>
    /// Walks the target and every existing ancestor, rejecting any component that is not a plain
    /// directory (symlink, junction, other reparse point, or file). Missing components are skipped so
    /// stores can create them, provided their existing ancestors are plain. Inspection failures fail
    /// closed. This is a point-in-time check, not a handle-based traversal.
    /// </summary>
    private static bool HasPlainExistingComponents(string full)
    {
        string? current = full;
        while (!string.IsNullOrEmpty(current))
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(current);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // A missing component will be created by the stores. A dangling link must still be
                // rejected even if an implementation reports it as merely absent.
                if (IsLinkEntry(current))
                    return false;
                try
                {
                    current = Path.GetDirectoryName(current);
                }
                catch (Exception climbError) when (climbError is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    return false;
                }
                continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
            {
                // Fail closed: an existing component we cannot inspect cannot be proven plain.
                return false;
            }

            if ((attributes & FileAttributes.Directory) == 0 ||
                (attributes & FileAttributes.ReparsePoint) != 0 ||
                IsLinkEntry(current))
                return false;

            string? parent;
            try
            {
                parent = Path.GetDirectoryName(current);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return false;
            }

            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal))
                break;
            current = parent;
        }
        return true;
    }

    private static bool IsLinkEntry(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget is not null || new DirectoryInfo(path).LinkTarget is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return false;
        }
    }

}
