namespace TsubasaSharp.Presentation;

/// <summary>Local, user-scoped locations used by the client UI. Nothing here is synced or uploaded.</summary>
public static class AppPaths
{
    public const string DirectoryName = "TsubasaSharp";
    public const string ThemeFileName = "shell-theme.txt";
    public const string LanguageFileName = "shell-language.txt";
    public const string ProfilesDirectoryName = "profiles";

    private static string? s_dataDirectoryOverride;

    public static string DataDirectory
    {
        get
        {
            string? overridden = Volatile.Read(ref s_dataDirectoryOverride);
            if (overridden is not null)
                return overridden;

            // An elevated launch publishes the invoking user's data directory through the narrow
            // elevation variable. Child processes that never call ApplyStartupOverride still honor it.
            if (DesktopElevationDataPath.TryResolveProcessOverride(out string published))
                return published;

            string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(root))
                root = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(root))
                root = Path.GetTempPath();
            return Path.Combine(root, DirectoryName);
        }
    }

    /// <summary>
    /// Applies an explicit, absolute data directory for this process; used before composition when an
    /// elevated child is asked to operate on the invoking user's directory. Returns false and restores
    /// the default location when <paramref name="path"/> is null, relative or otherwise invalid.
    /// </summary>
    public static bool SetDataDirectoryOverride(string? path)
    {
        if (DesktopElevationDataPath.TryNormalizeDataDirectory(path, out string normalized))
        {
            Volatile.Write(ref s_dataDirectoryOverride, normalized);
            return true;
        }
        Volatile.Write(ref s_dataDirectoryOverride, null);
        return false;
    }

    /// <summary>Removes the in-process override so the published elevation override or default location is used.</summary>
    public static void ClearDataDirectoryOverride() => Volatile.Write(ref s_dataDirectoryOverride, null);

    /// <summary>Kept under the historical name and format so existing theme choices keep working.</summary>
    public static string ThemeFile => Path.Combine(DataDirectory, ThemeFileName);

    public static string LanguageFile => Path.Combine(DataDirectory, LanguageFileName);

    public static string ProfilesDirectory => Path.Combine(DataDirectory, ProfilesDirectoryName);
}
