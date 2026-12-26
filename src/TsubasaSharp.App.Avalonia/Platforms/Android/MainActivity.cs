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
    private static readonly object CurrentGate = new();
    private static WeakReference<MainActivity>? _current;

    /// <summary>
    /// The most recently resumed activity, or null after it was destroyed. The Android VPN session adapter uses
    /// this only as an Activity source for the system consent/start flow; it never holds a strong reference.
    /// </summary>
    public static MainActivity? Current
    {
        get
        {
            lock (CurrentGate)
            {
                return _current is not null && _current.TryGetTarget(out var activity) ? activity : null;
            }
        }
    }

    protected override void OnResume()
    {
        base.OnResume();
        lock (CurrentGate)
            _current = new WeakReference<MainActivity>(this);
    }

    protected override void OnDestroy()
    {
        // A system consent/permission prompt owned by this Activity cannot deliver its result after destruction;
        // let the controller release that pending request (resetting a pending-only state to Stopped).
        TsubasaVpnController.HandleActivityDestroyed(this);
        lock (CurrentGate)
        {
            if (_current is not null && _current.TryGetTarget(out var current) && ReferenceEquals(current, this))
                _current = null;
        }
        base.OnDestroy();
    }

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
