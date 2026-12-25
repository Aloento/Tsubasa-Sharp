using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Net;
using Android.OS;
using System.Threading;

namespace TsubasaSharp.App.Avalonia.Platforms.Android;

/// <summary>Observable VPN lifecycle. Running is published only after a real data-plane engine reports ready.</summary>
public enum TsubasaVpnState
{
    Stopped,
    PermissionRequired,
    Preparing,
    Running,
    Stopping,
    Blocked,
}

/// <summary>The reason attached to a PermissionRequired or Blocked status; None for all other states.</summary>
public enum TsubasaVpnIssue
{
    None,
    ConsentPending,
    ConsentDenied,
    ConsentMissing,
    EngineUnavailable,
    EngineStartFailed,
    EngineRuntimeFailed,
    InvalidConfiguration,
    TunnelEstablishFailed,
    UnexpectedError,
}

/// <summary>Immutable status snapshot. Detail is a developer diagnostic, never a localized UI string.</summary>
public sealed record TsubasaVpnStatus(TsubasaVpnState State, TsubasaVpnIssue Issue, string? Detail);

public sealed class TsubasaVpnStatusChangedEventArgs : EventArgs
{
    public TsubasaVpnStatusChangedEventArgs(TsubasaVpnStatus status)
    {
        Status = status;
    }

    public TsubasaVpnStatus Status { get; }
}

/// <summary>
/// Static entry point for the future UI. Activity hosts forward OnActivityResult and OnRequestPermissionsResult
/// to <see cref="HandleActivityResult"/> and <see cref="HandleRequestPermissionsResult"/>.
/// <see cref="StatusChanged"/> may be raised on any thread; UI code must marshal to its own thread.
/// </summary>
public static class TsubasaVpnController
{
    internal const string ActionStart = "TsubasaSharp.App.Avalonia.action.VPN_START";
    internal const string ActionStop = "TsubasaSharp.App.Avalonia.action.VPN_STOP";
    internal const int NotificationId = 0x5453;
    internal const int ConsentRequestCode = 0x5454;
    internal const int NotificationPermissionRequestCode = 0x5455;
    internal const int StopActionRequestCode = 0x5456;

    private static readonly object Gate = new();
    private static readonly object StartGate = new();
    private static TsubasaVpnStatus _status = new(TsubasaVpnState.Stopped, TsubasaVpnIssue.None, null);
    private static int _notificationPermissionPending;

    /// <summary>The last lifecycle status in this process. The service is the only writer.</summary>
    public static TsubasaVpnStatus Status
    {
        get
        {
            lock (Gate)
            {
                return _status;
            }
        }
    }

    /// <summary>Raised after a status transition. Handlers run on the thread that changed the state and must not throw.</summary>
    public static event EventHandler<TsubasaVpnStatusChangedEventArgs>? StatusChanged;

    /// <summary>
    /// Starts the consent/start flow. Returns true only when the foreground VPN service start was requested;
    /// false when notification/VPN permission UI was shown or an operation is already active.
    /// Call from the Activity's UI thread.
    /// </summary>
    public static bool RequestStart(Activity activity)
    {
        ArgumentNullException.ThrowIfNull(activity);
        TsubasaVpnAndroidHost.EnsureInitialized();
        var status = Status;
        if (status.State is TsubasaVpnState.Preparing or TsubasaVpnState.Running or TsubasaVpnState.Stopping)
            return false;
        if (status.State == TsubasaVpnState.PermissionRequired && status.Issue == TsubasaVpnIssue.ConsentPending)
            return false;

        if (OperatingSystem.IsAndroidVersionAtLeast(33) &&
            activity.CheckSelfPermission(global::Android.Manifest.Permission.PostNotifications) != Permission.Granted)
        {
            // Notifications are optional: after the prompt (granted or not) the VPN consent flow continues.
            if (Interlocked.CompareExchange(ref _notificationPermissionPending, 1, 0) != 0)
                return false;
            try
            {
                activity.RequestPermissions(new[] { global::Android.Manifest.Permission.PostNotifications }, NotificationPermissionRequestCode);
            }
            catch (Java.Lang.Exception)
            {
                Interlocked.Exchange(ref _notificationPermissionPending, 0);
                SetStatus(new TsubasaVpnStatus(TsubasaVpnState.Blocked, TsubasaVpnIssue.UnexpectedError, "Android could not request the notification permission."));
            }
            return false;
        }

        return PrepareOrStart(activity);
    }

    /// <summary>Requests a clean stop of an active service; returns false when nothing is active or the request failed.</summary>
    public static bool Stop(Context context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var status = Status;
        if (status.State is not (TsubasaVpnState.Preparing or TsubasaVpnState.Running))
            return false;
        try
        {
            context.StartService(new Intent(context, typeof(TsubasaVpnService)).SetAction(ActionStop));
            return true;
        }
        catch (Java.Lang.Exception)
        {
            // The service is still active and will publish its own terminal status.
            return false;
        }
    }

    /// <summary>Forward from Activity.OnActivityResult. Returns true when the result belonged to the VPN consent flow.</summary>
    public static bool HandleActivityResult(Activity activity, int requestCode, Result resultCode)
    {
        ArgumentNullException.ThrowIfNull(activity);
        if (requestCode != ConsentRequestCode)
            return false;
        TsubasaVpnAndroidHost.EnsureInitialized();
        if (Status.State is TsubasaVpnState.Preparing or TsubasaVpnState.Running or TsubasaVpnState.Stopping)
        {
            // A stale dialog result must not overwrite a newer service-owned state.
            return true;
        }
        if (resultCode == Result.Ok)
            StartService(activity);
        else
            SetStatus(new TsubasaVpnStatus(TsubasaVpnState.PermissionRequired, TsubasaVpnIssue.ConsentDenied, null));
        return true;
    }

    /// <summary>Forward from Activity.OnRequestPermissionsResult. Returns true when the result belonged to the VPN flow.</summary>
    public static bool HandleRequestPermissionsResult(Activity activity, int requestCode)
    {
        ArgumentNullException.ThrowIfNull(activity);
        if (requestCode != NotificationPermissionRequestCode)
            return false;
        TsubasaVpnAndroidHost.EnsureInitialized();
        Interlocked.Exchange(ref _notificationPermissionPending, 0);
        // A denied notification permission does not disable the VPN: foreground services still run without it.
        PrepareOrStart(activity);
        return true;
    }

    private static bool PrepareOrStart(Activity activity)
    {
        Intent? consent;
        try
        {
            consent = VpnService.Prepare(activity);
        }
        catch (Java.Lang.Exception)
        {
            SetStatus(new TsubasaVpnStatus(TsubasaVpnState.Blocked, TsubasaVpnIssue.UnexpectedError, "Android could not prepare VPN consent."));
            return false;
        }

        if (consent is not null)
        {
            SetStatus(new TsubasaVpnStatus(TsubasaVpnState.PermissionRequired, TsubasaVpnIssue.ConsentPending, null));
            try
            {
                activity.StartActivityForResult(consent, ConsentRequestCode);
                return false;
            }
            catch (ActivityNotFoundException)
            {
                SetStatus(new TsubasaVpnStatus(TsubasaVpnState.Blocked, TsubasaVpnIssue.UnexpectedError, "No Android activity can display the VPN consent prompt."));
                return false;
            }
        }

        return StartService(activity);
    }

    private static bool StartService(Context context)
    {
        TsubasaVpnAndroidHost.EnsureInitialized();
        // Serialize the check-and-start so only one caller can request a start for an idle controller.
        lock (StartGate)
        {
            var status = Status;
            if (status.State is TsubasaVpnState.Preparing or TsubasaVpnState.Running or TsubasaVpnState.Stopping)
                return false;
            SetStatus(new TsubasaVpnStatus(TsubasaVpnState.Preparing, TsubasaVpnIssue.None, null));
            try
            {
                context.StartForegroundService(new Intent(context, typeof(TsubasaVpnService)).SetAction(ActionStart));
                return true;
            }
            catch (Java.Lang.Exception)
            {
                SetStatus(new TsubasaVpnStatus(TsubasaVpnState.Blocked, TsubasaVpnIssue.UnexpectedError, "Android could not start the VPN service."));
                return false;
            }
        }
    }

    internal static void SetStatus(TsubasaVpnStatus status)
    {
        lock (Gate)
        {
            if (_status == status)
                return;
            _status = status;
        }

        var handlers = StatusChanged;
        if (handlers is null)
            return;
        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((EventHandler<TsubasaVpnStatusChangedEventArgs>)handler)(null, new TsubasaVpnStatusChangedEventArgs(status));
            }
            catch (Exception)
            {
                // A misbehaving observer must not break the VPN service or the start sequence.
            }
        }
    }
}
