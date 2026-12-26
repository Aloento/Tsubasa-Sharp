using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Net;
using Android.OS;
using System.Threading;
using TsubasaSharp.Client.Core;

namespace TsubasaSharp.App.Avalonia.Platforms.Android;

/// <summary>
/// Static entry point used by the Android activity hosts. They forward OnActivityResult and OnRequestPermissionsResult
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
    private static PendingPrompt _pendingPrompt;
    private static WeakReference<Activity>? _pendingActivity;

    private enum PendingPrompt
    {
        None,
        NotificationPermission,
        VpnConsent,
    }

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
        if (HasPendingPrompt())
            return false;

        if (OperatingSystem.IsAndroidVersionAtLeast(33) &&
            activity.CheckSelfPermission(global::Android.Manifest.Permission.PostNotifications) != Permission.Granted)
        {
            // Notifications are optional: after the prompt (granted or not) the VPN consent flow continues.
            // Publish a permission-pending status immediately so a UI that only observes StatusChanged does not
            // stay in Stopped while Android is showing the prompt. The pending request is owned by this Activity:
            // if it is destroyed before delivering a result, OnDestroy releases the request and resets the state.
            var pendingStatus = new TsubasaVpnStatus(
                TsubasaVpnState.PermissionRequired,
                TsubasaVpnIssue.ConsentPending,
                "Waiting for Android notification permission.");
            if (!TryBeginPendingPrompt(activity, PendingPrompt.NotificationPermission, pendingStatus))
                return false;
            try
            {
                activity.RequestPermissions(new[] { global::Android.Manifest.Permission.PostNotifications }, NotificationPermissionRequestCode);
            }
            catch (Java.Lang.Exception)
            {
                ClearPendingPrompt(activity, PendingPrompt.NotificationPermission);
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
        // Only the Activity that owns the currently pending prompt may resolve it. A late result from a
        // destroyed Activity (or a different Activity) must neither overwrite nor clear a newer request.
        if (!TryTakePendingPrompt(activity, PendingPrompt.VpnConsent))
            return true;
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
        // Ignore a late notification-permission result that does not belong to this Activity's pending request.
        if (!TryTakePendingPrompt(activity, PendingPrompt.NotificationPermission))
            return true;
        // A denied notification permission does not disable the VPN: foreground services still run without it.
        PrepareOrStart(activity);
        return true;
    }

    /// <summary>
    /// Forward from Activity.OnDestroy. Releases a notification/VPN consent request owned by the destroyed
    /// Activity and, if its prompt was still pending, returns to Stopped so a new Activity can request consent.
    /// Service-owned states (Preparing/Running/Stopping and service failures) are never overwritten here, and
    /// callbacks delivered later by the old Activity are ignored.
    /// </summary>
    public static void HandleActivityDestroyed(Activity activity)
    {
        ArgumentNullException.ThrowIfNull(activity);
        TsubasaVpnStatus? reset = null;
        lock (Gate)
        {
            if (!IsPendingOwnerLocked(activity))
                return;
            _pendingPrompt = PendingPrompt.None;
            _pendingActivity = null;
            if (_status.State == TsubasaVpnState.PermissionRequired && _status.Issue == TsubasaVpnIssue.ConsentPending)
            {
                reset = new TsubasaVpnStatus(TsubasaVpnState.Stopped, TsubasaVpnIssue.None, null);
                _status = reset;
            }
        }
        if (reset is not null)
            RaiseStatusChanged(reset);
    }

    private static bool HasPendingPrompt()
    {
        lock (Gate)
            return _pendingPrompt != PendingPrompt.None;
    }

    private static bool IsPendingOwnerLocked(Activity activity) =>
        _pendingPrompt != PendingPrompt.None &&
        _pendingActivity is not null &&
        _pendingActivity.TryGetTarget(out var owner) &&
        ReferenceEquals(owner, activity);

    /// <summary>
    /// Atomically publishes a PermissionRequired/ConsentPending status and records its owning Activity. Returns
    /// false when another prompt is already pending (or a racing owner claimed it first).
    /// </summary>
    private static bool TryBeginPendingPrompt(Activity activity, PendingPrompt prompt, TsubasaVpnStatus pendingStatus)
    {
        TsubasaVpnStatus? changed = null;
        lock (Gate)
        {
            if (_pendingPrompt != PendingPrompt.None)
                return false;
            _pendingPrompt = prompt;
            _pendingActivity = new WeakReference<Activity>(activity);
            if (_status != pendingStatus)
            {
                _status = pendingStatus;
                changed = pendingStatus;
            }
        }
        if (changed is not null)
            RaiseStatusChanged(changed);
        return true;
    }

    private static bool TryTakePendingPrompt(Activity activity, PendingPrompt prompt)
    {
        lock (Gate)
        {
            if (!IsPendingOwnerLocked(activity) || _pendingPrompt != prompt)
                return false;
            _pendingPrompt = PendingPrompt.None;
            _pendingActivity = null;
            return true;
        }
    }

    private static void ClearPendingPrompt(Activity activity, PendingPrompt prompt)
    {
        TryTakePendingPrompt(activity, prompt);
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
            var pendingStatus = new TsubasaVpnStatus(TsubasaVpnState.PermissionRequired, TsubasaVpnIssue.ConsentPending, null);
            if (!TryBeginPendingPrompt(activity, PendingPrompt.VpnConsent, pendingStatus))
                return false;
            try
            {
                activity.StartActivityForResult(consent, ConsentRequestCode);
                return false;
            }
            catch (ActivityNotFoundException)
            {
                ClearPendingPrompt(activity, PendingPrompt.VpnConsent);
                SetStatus(new TsubasaVpnStatus(TsubasaVpnState.Blocked, TsubasaVpnIssue.UnexpectedError, "No Android activity can display the VPN consent prompt."));
                return false;
            }
            catch (Java.Lang.Exception)
            {
                ClearPendingPrompt(activity, PendingPrompt.VpnConsent);
                SetStatus(new TsubasaVpnStatus(TsubasaVpnState.Blocked, TsubasaVpnIssue.UnexpectedError, "Android could not show the VPN consent prompt."));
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
            // A service-owned transition supersedes any consent/permission prompt that was still pending.
            // The only status that keeps an owning prompt is PermissionRequired/ConsentPending itself.
            if (status.State != TsubasaVpnState.PermissionRequired || status.Issue != TsubasaVpnIssue.ConsentPending)
            {
                _pendingPrompt = PendingPrompt.None;
                _pendingActivity = null;
            }
        }
        RaiseStatusChanged(status);
    }

    /// <summary>
    /// Replaces only the tunnel snapshot of a Running status. Lifecycle, issue and detail stay unchanged;
    /// an unchanged snapshot is ignored so counter polling does not churn shared session revisions.
    /// </summary>
    internal static void UpdateTunnelStatus(ClientTunnelStatus tunnelStatus)
    {
        ArgumentNullException.ThrowIfNull(tunnelStatus);
        TsubasaVpnStatus? updated = null;
        lock (Gate)
        {
            if (_status.State != TsubasaVpnState.Running || Equals(_status.TunnelStatus, tunnelStatus))
                return;
            updated = _status with { TunnelStatus = tunnelStatus };
            _status = updated;
        }
        RaiseStatusChanged(updated);
    }

    private static void RaiseStatusChanged(TsubasaVpnStatus status)
    {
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
