using Avalonia;
using TsubasaSharp.Presentation;

namespace TsubasaSharp.App.Avalonia;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // An elevated child receives the invoking user's data directory through one dedicated internal
        // switch or environment variable. Strip it here and apply the override before the Avalonia app
        // (and therefore AppComposition and every AppPaths consumer) is created. Invalid or absent
        // overrides leave the ordinary per-user location unchanged; never log the path.
        string[] launchArguments = DesktopElevationHandoff.ConsumeStartupArguments(args, out DesktopElevationHandoffClient? handoff);
        App.PendingElevationHandoff = handoff;
        launchArguments = DesktopElevationDataPath.ApplyStartupOverride(
            launchArguments,
            Environment.GetEnvironmentVariable(DesktopElevationDataPath.EnvironmentVariable));
        try { BuildAvaloniaApp().StartWithClassicDesktopLifetime(launchArguments); }
        finally { App.PendingElevationHandoff = null; }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
