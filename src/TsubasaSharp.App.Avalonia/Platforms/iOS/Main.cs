using UIKit;

namespace TsubasaSharp.App.Avalonia.Platforms.iOS;

/// <summary>Process entry point for the iOS head.</summary>
internal static class IosProgram
{
    private static void Main(string[] args)
    {
        UIApplication.Main(args, null, typeof(AppDelegate));
    }
}
