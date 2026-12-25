using Avalonia;
using Avalonia.iOS;
using Foundation;

namespace TsubasaSharp.App.Avalonia.Platforms.iOS;

/// <summary>
/// The iOS application delegate. Lifecycle and the single-view host come from Avalonia.iOS;
/// the shared App instance supplies the shell and the presentation services.
/// </summary>
[Register("AppDelegate")]
public partial class AppDelegate : AvaloniaAppDelegate<App>
{
    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        return base.CustomizeAppBuilder(builder)
            .WithInterFont();
    }
}
