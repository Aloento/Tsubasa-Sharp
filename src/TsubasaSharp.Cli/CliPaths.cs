namespace TsubasaSharp.Cli;

internal static class CliPaths
{
    /// <summary>Default server configuration path: system-wide on Linux, per-user elsewhere.</summary>
    public static string DefaultServerConfigPath()
    {
        if (OperatingSystem.IsLinux()) return "/etc/tsubasa-sharp/server.json";
        if (OperatingSystem.IsMacOS())
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(home)) home = AppContext.BaseDirectory;
            return Path.Combine(home, "Library", "Application Support", "TsubasaSharp", "server.json");
        }

        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(root)) root = AppContext.BaseDirectory;
        return Path.Combine(root, "TsubasaSharp", "server.json");
    }
}
