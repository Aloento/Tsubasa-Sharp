#if !ANDROID && !IOS
namespace TsubasaSharp.App.Avalonia;

/// <summary>
/// Finds the CLI executable shipped alongside the desktop payload: next to the app (Linux archive
/// root), in a sibling <c>cli/</c> folder (Windows app/ + cli/), or up to three levels above the app
/// binary (the macOS bundle's Contents/MacOS inside TsubasaSharp.app with the sibling cli/ folder).
/// </summary>
internal static class BundledCliLocator
{
    public static string? TryFind(string? baseDirectory = null)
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

        string executable = OperatingSystem.IsWindows() ? "tsubasa-sharp.exe" : "tsubasa-sharp";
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
        return null;
    }
}
#endif
