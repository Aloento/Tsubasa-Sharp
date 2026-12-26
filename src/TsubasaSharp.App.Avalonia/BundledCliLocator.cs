#if !ANDROID && !IOS
namespace TsubasaSharp.App.Avalonia;

/// <summary>
/// Finds the CLI executable shipped alongside the desktop payload: next to the app (Linux archive
/// root), in a sibling <c>cli/</c> folder (Windows app/ + cli/), or up to three levels above the app
/// binary (the macOS bundle's Contents/MacOS inside TsubasaSharp.app with the sibling cli/ folder).
/// On macOS it also resolves the CLI installed by install.zsh at the default per-user prefix
/// (<c>~/.local/share/tsubasa-sharp/tsubasa-sharp</c>); nondefault --prefix installs set
/// <c>TSUBASA_CLI_PATH</c>, which is applied by the caller before this locator's result.
/// </summary>
internal static class BundledCliLocator
{
    public static string? TryFind(string? baseDirectory = null)
    {
        return TryFind(
            baseDirectory,
            OperatingSystem.IsWindows(),
            OperatingSystem.IsMacOS(),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
    }

    /// <summary>Pure platform/home overload so the installed macOS fallback is testable on any host.</summary>
    internal static string? TryFind(string? baseDirectory, bool isWindows, bool isMacOS, string? homeDirectory)
    {
        string start;
        try
        {
            start = Path.GetFullPath(baseDirectory ?? AppContext.BaseDirectory);
        }
        catch (Exception)
        {
            return null;
        }

        string executable = isWindows ? "tsubasa-sharp.exe" : "tsubasa-sharp";
        string? directory = start;
        for (int depth = 0; depth < 4 && !string.IsNullOrEmpty(directory); depth++)
        {
            if (depth == 0)
            {
                string beside = Path.Combine(directory, executable);
                if (File.Exists(beside))
                    return beside;
            }
            // Linux archive root: <root>/cli/tsubasa-sharp; Windows: <stage>/app next to <stage>/cli;
            // macOS: TsubasaSharp.app/Contents/MacOS three levels below <stage>/cli.
            string candidate = Path.Combine(directory, "cli", executable);
            if (File.Exists(candidate))
                return candidate;
            directory = Path.GetDirectoryName(directory);
        }

        // macOS install.zsh default: ~/.local/share/tsubasa-sharp/tsubasa-sharp. The app lives in
        // ~/Applications/TsubasaSharp.app, outside the share tree, so the archive-relative walk above
        // cannot reach this separately installed CLI. Only the default prefix is probed here; a
        // custom --prefix requires TSUBASA_CLI_PATH, which the app composition honors first.
        if (isMacOS && !string.IsNullOrWhiteSpace(homeDirectory))
        {
            try
            {
                string installed = Path.GetFullPath(Path.Combine(homeDirectory, ".local", "share", "tsubasa-sharp", executable));
                if (File.Exists(installed))
                    return installed;
            }
            catch (Exception)
            {
                return null;
            }
        }
        return null;
    }
}
#endif
