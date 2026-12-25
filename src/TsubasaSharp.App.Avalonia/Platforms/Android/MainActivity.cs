using Android.App;
using Android.Content;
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
    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        // The static controller owns the VpnService.Prepare consent request and starts the service on approval.
        if (!TsubasaVpnController.HandleActivityResult(this, requestCode, resultCode))
            base.OnActivityResult(requestCode, resultCode, data);
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        // POST_NOTIFICATIONS is optional; a denied result still continues to the VPN consent prompt.
        if (!TsubasaVpnController.HandleRequestPermissionsResult(this, requestCode))
            base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
    }
}
