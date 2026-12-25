namespace TsubasaSharp.Presentation;

/// <summary>Local, user-scoped locations used by the client UI. Nothing here is synced or uploaded.</summary>
public static class AppPaths
{
    public const string DirectoryName = "TsubasaSharp";
    public const string ThemeFileName = "shell-theme.txt";
    public const string LanguageFileName = "shell-language.txt";
    public const string ProfilesDirectoryName = "profiles";

    public static string DataDirectory
    {
        get
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(root))
                root = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(root))
                root = Path.GetTempPath();
            return Path.Combine(root, DirectoryName);
        }
    }

    /// <summary>Kept under the historical name and format so existing theme choices keep working.</summary>
    public static string ThemeFile => Path.Combine(DataDirectory, ThemeFileName);

    public static string LanguageFile => Path.Combine(DataDirectory, LanguageFileName);

    public static string ProfilesDirectory => Path.Combine(DataDirectory, ProfilesDirectoryName);
}
