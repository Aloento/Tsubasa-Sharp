using System.Net;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics.Drawables;
using Android.Net;
using Android.OS;
using Android.Runtime;
using TsubasaSharp.Client.Core.Tunneling;
using OperationCanceledException = System.OperationCanceledException;

namespace TsubasaSharp.App.Avalonia.Platforms.Android;

/// <summary>
/// Android VPN host. It owns consent verification, the foreground notification and the platform TUN. Packet
/// processing is delegated to the registered <see cref="ITsubasaVpnEngine"/> and Running is published only after
/// that engine has attached to the TUN and reports ready. The Java name is pinned by [Register] to match the
/// explicit manifest declaration.
/// </summary>
[Register("tsubasasharp.vpn.TsubasaVpnService")]
public class TsubasaVpnService : VpnService
{
    public const string JavaClassName = "tsubasasharp.vpn.TsubasaVpnService";

    private const string NotificationChannelId = "tsubasa_vpn_status";
    private const string EnginePrepareFailedDetail = "The VPN data-plane engine could not be prepared.";
    private const string EngineStartFailedDetail = "The VPN data-plane engine failed to start.";
    private const string EngineRuntimeFailedDetail = "The VPN data-plane engine stopped unexpectedly.";
    private const string TunnelFailedDetail = "Android could not establish the VPN tunnel.";
    private const string UnexpectedErrorDetail = "The VPN service encountered an unexpected error.";

    private readonly object _gate = new();
    private ParcelFileDescriptor? _tunnel;
    private ITsubasaVpnEngine? _engine;
    private CancellationTokenSource? _startCancellation;
    private int _generation;
    private bool _startFaultReported;
    private TsubasaVpnState _state = TsubasaVpnState.Stopped;

    public TsubasaVpnService()
    {
    }

    protected TsubasaVpnService(nint javaReference, JniHandleOwnership transfer) : base(javaReference, transfer)
    {
    }

    /// <summary>Protects a raw socket descriptor from the VPN; returns false if Android could not protect it.</summary>
    public bool ProtectSocket(int socketFileDescriptor) => Protect(socketFileDescriptor);

    /// <summary>Protects a managed Java socket from the VPN; returns false if Android could not protect it.</summary>
    public bool ProtectSocket(Java.Net.Socket socket)
    {
        ArgumentNullException.ThrowIfNull(socket);
        return Protect(socket);
    }

    /// <summary>Protects a managed Java datagram socket from the VPN; returns false if Android could not protect it.</summary>
    public bool ProtectSocket(Java.Net.DatagramSocket socket)
    {
        ArgumentNullException.ThrowIfNull(socket);
        return Protect(socket);
    }

    public override void OnCreate()
    {
        base.OnCreate();
        TsubasaVpnAndroidHost.EnsureInitialized();
        EnsureNotificationChannel();
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        switch (intent?.Action)
        {
            case TsubasaVpnController.ActionStart:
                BeginStart();
                break;
            case TsubasaVpnController.ActionStop:
                StopTunnel(revoked: false);
                break;
            default:
                // NotSticky means Android does not relaunch us without a start action; nothing to clean up here.
                break;
        }
        // A restarted service has no engine instance, so a sticky restart would only resurrect a dead VPN.
        return StartCommandResult.NotSticky;
    }

    public override void OnRevoke()
    {
        StopTunnel(revoked: true);
        base.OnRevoke();
    }

    public override void OnDestroy()
    {
        StopTunnel(revoked: false);
        base.OnDestroy();
    }

    private void BeginStart()
    {
        CancellationToken token;
        int generation;
        lock (_gate)
        {
            if (_state is TsubasaVpnState.Preparing or TsubasaVpnState.Running or TsubasaVpnState.Stopping)
                return;
            _startCancellation?.Dispose();
            _startCancellation = new CancellationTokenSource();
            token = _startCancellation.Token;
            generation = ++_generation;
            _startFaultReported = false;
            _state = TsubasaVpnState.Preparing;
        }

        // The platform requires startForeground within five seconds of startForegroundService; do it before any I/O.
        TsubasaVpnController.SetStatus(new TsubasaVpnStatus(TsubasaVpnState.Preparing, TsubasaVpnIssue.None, null));
        try
        {
            var notification = BuildNotification(Resource.String.vpn_notification_preparing);
            if (OperatingSystem.IsAndroidVersionAtLeast(34))
                StartForeground(TsubasaVpnController.NotificationId, notification, ForegroundService.TypeSpecialUse);
            else
                StartForeground(TsubasaVpnController.NotificationId, notification);
        }
        catch (Exception)
        {
            FailStart(generation, TsubasaVpnState.Blocked, TsubasaVpnIssue.UnexpectedError, UnexpectedErrorDetail);
            return;
        }

        _ = StartCoreAsync(generation, token);
    }

    private async Task StartCoreAsync(int generation, CancellationToken cancellationToken)
    {
        try
        {
            await PrepareAndEstablishAsync(generation, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // StopTunnel/FailStart already own cleanup and the terminal status.
        }
        catch (Exception)
        {
            FailStart(generation, TsubasaVpnState.Blocked, TsubasaVpnIssue.UnexpectedError, UnexpectedErrorDetail);
        }
    }

    private async Task PrepareAndEstablishAsync(int generation, CancellationToken cancellationToken)
    {
        if (!IsCurrent(generation))
            return;

        // VpnService.Prepare returns null only while consent for this app is already granted.
        if (Prepare(this) is not null)
        {
            FailStart(generation, TsubasaVpnState.PermissionRequired, TsubasaVpnIssue.ConsentMissing, "Android VPN consent has not been granted.");
            return;
        }

        var factory = TsubasaVpnEngineRegistry.CurrentFactory;
        if (factory is null)
        {
            FailStart(generation, TsubasaVpnState.Blocked, TsubasaVpnIssue.EngineUnavailable, "No VPN data-plane engine factory is registered.");
            return;
        }

        TsubasaVpnOptions options;
        try
        {
            options = TsubasaVpnOptionsStore.Load(this);
        }
        catch (TsubasaVpnConfigurationException ex)
        {
            FailStart(generation, TsubasaVpnState.Blocked, TsubasaVpnIssue.InvalidConfiguration, ex.Message);
            return;
        }

        // Phase 1: the engine starts and protects its outbound sockets before any platform TUN exists.
        ITsubasaVpnEngine? engine;
        try
        {
            engine = await factory.CreateAsync(new TsubasaVpnEngineContext(this, options, generation), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (TsubasaVpnConfigurationException ex)
        {
            FailStart(generation, TsubasaVpnState.Blocked, TsubasaVpnIssue.InvalidConfiguration, ex.Message);
            return;
        }
        catch (TsubasaVpnEngineUnavailableException ex)
        {
            FailStart(generation, TsubasaVpnState.Blocked, TsubasaVpnIssue.EngineUnavailable, ex.Message);
            return;
        }
        catch (Exception)
        {
            FailStart(generation, TsubasaVpnState.Blocked, TsubasaVpnIssue.EngineStartFailed, EnginePrepareFailedDetail);
            return;
        }

        if (engine is null)
        {
            FailStart(generation, TsubasaVpnState.Blocked, TsubasaVpnIssue.EngineUnavailable, "The VPN data-plane engine factory returned no engine.");
            return;
        }

        if (!IsCurrent(generation) || cancellationToken.IsCancellationRequested)
        {
            QuietDisposeEngine(engine);
            return;
        }

        // Phase 2: build the Android TUN from the engine's local Layer 3 plan. The engine has already
        // opened its protected raw-IP session, so address families, routes and MTU are applied before attach.
        TunnelInterfacePlan plan = engine.Plan;
        ParcelFileDescriptor? tunnel;
        try
        {
            tunnel = EstablishTunnel(options, plan);
        }
        catch (Exception)
        {
            QuietDisposeEngine(engine);
            FailStart(generation, TsubasaVpnState.Blocked, TsubasaVpnIssue.TunnelEstablishFailed, TunnelFailedDetail);
            return;
        }

        if (tunnel is null)
        {
            QuietDisposeEngine(engine);
            FailStart(generation, TsubasaVpnState.Blocked, TsubasaVpnIssue.TunnelEstablishFailed, "The Android VPN builder returned no tunnel descriptor.");
            return;
        }

        // Phase 3: hand the TUN to the engine and enter Running only if it reports ready.
        try
        {
            await engine.AttachAsync(new TsubasaVpnTunnel(tunnel), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            DisposeEngineAndTunnel(engine, tunnel);
            return;
        }
        catch (Exception)
        {
            DisposeEngineAndTunnel(engine, tunnel);
            FailStart(generation, TsubasaVpnState.Blocked, TsubasaVpnIssue.EngineStartFailed, EngineStartFailedDetail);
            return;
        }

        if (!IsCurrent(generation) || cancellationToken.IsCancellationRequested)
        {
            DisposeEngineAndTunnel(engine, tunnel);
            return;
        }

        if (!engine.IsReady)
        {
            DisposeEngineAndTunnel(engine, tunnel);
            FailStart(generation, TsubasaVpnState.Blocked, TsubasaVpnIssue.EngineStartFailed, "The VPN data-plane engine reported that it is not ready.");
            return;
        }

        bool committed;
        bool startFaulted;
        lock (_gate)
        {
            startFaulted = _startFaultReported;
            committed = !startFaulted && _generation == generation && !cancellationToken.IsCancellationRequested && _state == TsubasaVpnState.Preparing;
            if (committed)
            {
                _engine = engine;
                _tunnel = tunnel;
                _state = TsubasaVpnState.Running;
            }
        }

        if (!committed)
        {
            // Stop/revoke won the race after the readiness check: dispose this uncommitted attempt.
            DisposeEngineAndTunnel(engine, tunnel);
            if (startFaulted)
                FailStart(generation, TsubasaVpnState.Blocked, TsubasaVpnIssue.EngineRuntimeFailed, EngineRuntimeFailedDetail);
            return;
        }

        TsubasaVpnController.SetStatus(new TsubasaVpnStatus(TsubasaVpnState.Running, TsubasaVpnIssue.None, null));
        if (engine.TunnelStatus is { } initialTunnelStatus)
            ReportTunnelStatus(generation, initialTunnelStatus);
        try
        {
            var notification = BuildNotification(Resource.String.vpn_notification_running);
            GetNotificationManager()?.Notify(TsubasaVpnController.NotificationId, notification);
        }
        catch (Exception)
        {
            // The engine is genuinely ready; keeping Running is honest even if the text refresh failed.
        }
    }

    private ParcelFileDescriptor? EstablishTunnel(TsubasaVpnOptions options, TunnelInterfacePlan plan)
    {
        using var builder = new Builder(this);
        builder.SetSession(options.SessionName);
        builder.SetMtu(plan.Mtu);
        builder.SetBlocking(false);
        builder.AddAddress(plan.Ipv4Address.Address.ToString(), plan.Ipv4Address.PrefixLength);
        if (plan.Ipv6Enabled && plan.Ipv6Address is { } ipv6)
        {
            builder.AddAddress(ipv6.Address.ToString(), ipv6.PrefixLength);
        }
        else if (plan.Ipv6BlockAddress is { } ipv6Block)
        {
            // A local-only discard address and the two IPv6 halves capture IPv6 for the adapter to drop.
            // The block address is not advertised as an active IPv6 interface in the session status.
            builder.AddAddress(ipv6Block.Address.ToString(), ipv6Block.PrefixLength);
        }
        foreach (TunnelCidr route in plan.IncludedRoutes)
            builder.AddRoute(route.Address.ToString(), route.PrefixLength);
        // Android has no portable exclude-route builder across this app's supported API levels. The
        // excluded server host is reached by the protected runtime sockets rather than the VPN interface.
        // DNS choices are local only; an empty list leaves the OS resolver selection intact and sends
        // its raw DNS packets through the TUN instead of a fake local resolver.
        foreach (IPAddress dns in plan.DnsServers)
            builder.AddDnsServer(dns.ToString());

        if (options.AllowedPackages.Count > 0)
        {
            // Per-app allow list: everything else bypasses the VPN.
            foreach (var packageName in options.AllowedPackages)
                builder.AddAllowedApplication(packageName);
        }
        else
        {
            // Empty lists mean all apps use the VPN; a populated disallow list excludes just those packages.
            foreach (var packageName in options.DisallowedPackages)
                builder.AddDisallowedApplication(packageName);
        }

        return builder.Establish();
    }
    private bool IsCurrent(int generation)
    {
        lock (_gate)
        {
            return _generation == generation && _state == TsubasaVpnState.Preparing;
        }
    }

    private void FailStart(int generation, TsubasaVpnState terminalState, TsubasaVpnIssue issue, string? detail)
    {
        if (terminalState is not (TsubasaVpnState.Blocked or TsubasaVpnState.PermissionRequired))
            throw new ArgumentOutOfRangeException(nameof(terminalState));

        CancellationTokenSource? cancellation;
        ITsubasaVpnEngine? engine;
        ParcelFileDescriptor? tunnel;
        lock (_gate)
        {
            if (_generation != generation || _state != TsubasaVpnState.Preparing)
                return;
            _generation++;
            cancellation = _startCancellation;
            _startCancellation = null;
            _state = terminalState;
            engine = _engine;
            _engine = null;
            tunnel = _tunnel;
            _tunnel = null;
        }

        QuietCancel(cancellation);
        DisposeEngineAndTunnel(engine, tunnel);
        TsubasaVpnController.SetStatus(new TsubasaVpnStatus(terminalState, issue, detail));
        StopForegroundAndSelf();
    }

    /// <summary>Accepts adapter-owned Layer 3 status only for the current Running service generation.</summary>
    internal void ReportTunnelStatus(int generation, ClientTunnelStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        bool accept;
        lock (_gate)
            accept = _generation == generation && _state == TsubasaVpnState.Running;
        if (accept)
            TsubasaVpnController.UpdateTunnelStatus(status);
    }

    /// <summary>
    /// A ready engine's data plane stopped unexpectedly. A report during Preparing is remembered so the
    /// readiness commit fails; a report while Running tears the session down and publishes Blocked.
    /// Reports for stale generations or a stopping/stopped session are ignored.
    /// </summary>
    internal void ReportEngineFault(int generation)
    {
        CancellationTokenSource? cancellation = null;
        ITsubasaVpnEngine? engine = null;
        ParcelFileDescriptor? tunnel = null;
        lock (_gate)
        {
            if (_generation != generation)
                return;
            if (_state == TsubasaVpnState.Preparing)
            {
                _startFaultReported = true;
                return;
            }
            if (_state != TsubasaVpnState.Running)
                return;

            _generation++;
            cancellation = _startCancellation;
            _startCancellation = null;
            engine = _engine;
            _engine = null;
            tunnel = _tunnel;
            _tunnel = null;
            _state = TsubasaVpnState.Stopping;
        }

        QuietCancel(cancellation);
        DisposeEngineAndTunnel(engine, tunnel);
        lock (_gate)
        {
            // StopTunnel/OnDestroy may have won the race while cleanup ran; it owns the terminal status then.
            if (_generation != generation + 1 || _state != TsubasaVpnState.Stopping)
                return;
            _state = TsubasaVpnState.Blocked;
        }

        TsubasaVpnController.SetStatus(new TsubasaVpnStatus(
            TsubasaVpnState.Blocked,
            TsubasaVpnIssue.EngineRuntimeFailed,
            EngineRuntimeFailedDetail));
        StopForegroundAndSelf();
    }

    private void StopTunnel(bool revoked)
    {
        CancellationTokenSource? cancellation;
        ITsubasaVpnEngine? engine;
        ParcelFileDescriptor? tunnel;
        bool wasActive;
        bool announceStopping;
        lock (_gate)
        {
            wasActive = _state is TsubasaVpnState.Preparing or TsubasaVpnState.Running or TsubasaVpnState.Stopping;
            // Publish Stopping only for the first user-requested transition out of an active state,
            // while holding the state lock so a concurrent stop cannot publish Stopped before it.
            // Revocation goes straight to Stopped; fail paths publish their own terminal status.
            announceStopping = _state is TsubasaVpnState.Preparing or TsubasaVpnState.Running && !revoked;
            _generation++;
            cancellation = _startCancellation;
            _startCancellation = null;
            engine = _engine;
            _engine = null;
            tunnel = _tunnel;
            _tunnel = null;
            _state = TsubasaVpnState.Stopping;
            if (announceStopping)
                TsubasaVpnController.SetStatus(new TsubasaVpnStatus(TsubasaVpnState.Stopping, TsubasaVpnIssue.None, null));
        }

        QuietCancel(cancellation);
        DisposeEngineAndTunnel(engine, tunnel);
        lock (_gate)
        {
            _state = TsubasaVpnState.Stopped;
        }

        // FailStart already published its terminal Blocked/PermissionRequired status; OnDestroy must not erase it.
        if (revoked || wasActive)
        {
            TsubasaVpnController.SetStatus(new TsubasaVpnStatus(
                TsubasaVpnState.Stopped,
                TsubasaVpnIssue.None,
                revoked ? "Android revoked the VPN permission." : null));
        }

        StopForegroundAndSelf();
    }

    private static void QuietCancel(CancellationTokenSource? cancellation)
    {
        if (cancellation is null)
            return;
        try
        {
            cancellation.Cancel();
        }
        catch (Exception)
        {
            // Cleanup must still continue if an engine cancellation callback misbehaves.
        }
        finally
        {
            cancellation.Dispose();
        }
    }

    private static void QuietDisposeEngine(ITsubasaVpnEngine engine)
    {
        try
        {
            engine.Dispose();
        }
        catch (Exception)
        {
        }
    }

    private static void DisposeEngineAndTunnel(ITsubasaVpnEngine? engine, ParcelFileDescriptor? tunnel)
    {
        if (engine is not null)
            QuietDisposeEngine(engine);
        if (tunnel is not null)
        {
            try
            {
                tunnel.Close();
            }
            catch (Exception)
            {
            }
        }
    }

    private void StopForegroundAndSelf()
    {
        try
        {
            StopForeground(StopForegroundFlags.Remove);
        }
        catch (Java.Lang.Exception)
        {
        }
        StopSelf();
    }

    private NotificationManager? GetNotificationManager() =>
        GetSystemService(Context.NotificationService) as NotificationManager;

    private void EnsureNotificationChannel()
    {
        var manager = GetNotificationManager();
        if (manager is null)
            return;
        using var channel = new NotificationChannel(
            NotificationChannelId,
            GetString(Resource.String.vpn_notification_channel_name),
            NotificationImportance.Low);
        channel.Description = GetString(Resource.String.vpn_notification_channel_description);
        channel.SetShowBadge(false);
        manager.CreateNotificationChannel(channel);
    }

    private Notification BuildNotification(int textResource)
    {
        using var builder = new Notification.Builder(this, NotificationChannelId);
        builder.SetSmallIcon(Resource.Drawable.ic_vpn_notification);
        builder.SetContentTitle(GetString(Resource.String.vpn_notification_title));
        builder.SetContentText(GetString(textResource));
        builder.SetColor(GetColor(Resource.Color.vpn_notification_color));
        builder.SetCategory(Notification.CategoryService);
        builder.SetOngoing(true);
        builder.SetOnlyAlertOnce(true);
        builder.SetShowWhen(false);
        builder.SetVisibility(NotificationVisibility.Public);

        var stopIntent = new Intent(this, typeof(TsubasaVpnService)).SetAction(TsubasaVpnController.ActionStop);
        var stopPendingIntent = PendingIntent.GetService(
            this,
            TsubasaVpnController.StopActionRequestCode,
            stopIntent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
        if (stopPendingIntent is not null)
        {
            using var icon = Icon.CreateWithResource(this, Resource.Drawable.ic_vpn_notification);
            using var actionBuilder = new Notification.Action.Builder(
                icon,
                GetString(Resource.String.vpn_notification_stop),
                stopPendingIntent);
            using var action = actionBuilder.Build();
            builder.AddAction(action);
        }

        return builder.Build();
    }
}
