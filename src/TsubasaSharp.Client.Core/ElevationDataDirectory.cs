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
    /// Validates an explicit data-directory override using the narrow existing rules: non-blank, no NUL,
    /// fully qualified, and canonicalized without a trailing separator. Invalid values return false.
    /// </summary>
    public static bool TryNormalize(string? candidate, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(candidate))
            return false;

        string trimmed = candidate.Trim();
        if (trimmed.IndexOf('\0') >= 0 || !Path.IsPathFullyQualified(trimmed))
            return false;

        try
        {
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
            if (full.Length == 0)
                return false;
            normalized = full;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>Reads <see cref="EnvironmentVariable"/> from this process's environment and validates it.</summary>
    public static bool TryResolveProcessOverride(out string dataDirectory) =>
        TryNormalize(Environment.GetEnvironmentVariable(EnvironmentVariable), out dataDirectory);
}
