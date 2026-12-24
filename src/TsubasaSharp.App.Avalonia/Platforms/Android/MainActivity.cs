using Android.App;
using Android.Content.PM;
using Avalonia.Android;

namespace TsubasaSharp.App.Avalonia.Platforms.Android;

[Activity(
    Label = "Tsubasa-Sharp",
    Theme = "@style/MyTheme.NoActionBar",
    Icon = "@drawable/icon",
    MainLauncher = true,
    Exported = true,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public class MainActivity : AvaloniaMainActivity
{
}
