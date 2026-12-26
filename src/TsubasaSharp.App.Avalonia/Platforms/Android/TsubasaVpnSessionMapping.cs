using TsubasaSharp.Client.Core;

namespace TsubasaSharp.App.Avalonia.Platforms.Android;

/// <summary>
/// Pure projection from the Android VPN host's lifecycle status to the presentation session model.
/// It deliberately has no Android dependencies so it can be exercised on any host. The Android TUN is
/// not a local proxy: ProxyHost/ProxyPort stay null and Running still carries TUN capture roles for the
/// shared IClientSessionService coverage model (CaptureRoles = All) with Healthy lifecycle evidence.
/// </summary>
internal static class TsubasaVpnSessionMapping
{
    public const int LogCapacity = 100;

    /// <summary>Maps one status. The caller supplies revision, profile and timestamps so this stays deterministic.</summary>
    public static ClientSessionSnapshot Map(
        TsubasaVpnStatus status,
        long revision,
        ClientProfile? profile,
        DateTimeOffset now,
        DateTimeOffset? connectedSince)
    {
        ArgumentNullException.ThrowIfNull(status);

        bool running = status.State == TsubasaVpnState.Running;
        ClientTunnelStatus? tunnel = running ? status.TunnelStatus : null;
        string? error = DescribeError(status.State, status.Issue);

        ClientConnectionState state = status.State switch
        {
            TsubasaVpnState.Stopped => ClientConnectionState.Disconnected,
            TsubasaVpnState.Preparing => ClientConnectionState.Connecting,
            TsubasaVpnState.Running => ClientConnectionState.Connected,
            TsubasaVpnState.Stopping => ClientConnectionState.Disconnected,
            _ => ClientConnectionState.Error,
        };

        ClientLifecycleState lifecycle = status.State switch
        {
            TsubasaVpnState.Stopped => ClientLifecycleState.Stopped,
            TsubasaVpnState.Preparing => ClientLifecycleState.Starting,
            TsubasaVpnState.Running => ClientLifecycleState.Running,
            TsubasaVpnState.Stopping => ClientLifecycleState.Stopping,
            // Permission failures and engine/blocked failures are surfaced as Error so Dashboard's
            // Start command (enabled for Stopped or Error) stays retryable. A ClientLifecycleState.Blocked
            // snapshot would leave Dashboard with a Stop button but no way to retry Start.
            _ => ClientLifecycleState.Error,
        };

        ClientCaptureState captureState = status.State switch
        {
            TsubasaVpnState.Preparing => ClientCaptureState.Applying,
            TsubasaVpnState.Running => ClientCaptureState.Active,
            TsubasaVpnState.Stopping => ClientCaptureState.Restoring,
            TsubasaVpnState.Blocked => ClientCaptureState.Failed,
            // Stopped and PermissionRequired never had an applied capture on this session.
            _ => ClientCaptureState.Inactive,
        };

        return new ClientSessionSnapshot(
            revision,
            state,
            profile,
            null,
            null,
            error,
            0,
            0,
            tunnel?.BytesToTunnel ?? 0,
            tunnel?.BytesFromTunnel ?? 0,
            running ? connectedSince : null,
            null,
            now)
        {
            Lifecycle = lifecycle,
            CaptureMode = ClientCaptureMode.Tun,
            CaptureState = captureState,
            // TUN captures every role. The role set only feeds the shared coverage predicate; no system
            // proxy is installed and ProxyHost/ProxyPort remain null.
            CaptureRoles = running ? SystemProxyEndpointRole.All : SystemProxyEndpointRole.None,
            CaptureError = error,
            // The Android controller reports Running only after the raw-IP engine attached and completed
            // its session start, so that transition is the liveness evidence. Byte totals come only from
            // the engine's Layer 3 snapshot; connection rows stay empty because a TUN has no proxy rows.
            Health = running ? ClientSessionHealth.Healthy : ClientSessionHealth.Unknown,
            HealthEvidenceAt = running ? now : null,
            TunnelStatus = tunnel,
        };
    }

    /// <summary>Safe user-facing message for Error states; fixed text, never the host detail or profile data.</summary>
    public static string? DescribeError(TsubasaVpnState state, TsubasaVpnIssue issue) => state switch
    {
        TsubasaVpnState.PermissionRequired => issue switch
        {
            TsubasaVpnIssue.ConsentPending => "Waiting for Android permission to start the VPN.",
            TsubasaVpnIssue.ConsentDenied => "Android VPN permission was denied. Tap Start to try again.",
            TsubasaVpnIssue.ConsentMissing => "Android VPN permission is required. Tap Start and approve the prompt.",
            _ => "Android VPN permission is required.",
        },
        TsubasaVpnState.Blocked => issue switch
        {
            TsubasaVpnIssue.EngineUnavailable => "The native raw-IP tunnel runtime is unavailable. Install a build that provides the VPN runtime and try again.",
            TsubasaVpnIssue.EngineStartFailed => "The VPN engine could not start.",
            TsubasaVpnIssue.EngineRuntimeFailed => "The VPN engine stopped unexpectedly. Tap Start to try again.",
            TsubasaVpnIssue.InvalidConfiguration => "The active VPN profile or settings are invalid. Use Auto or UDP without upstream proxy streams on Android, then try again.",
            TsubasaVpnIssue.TunnelEstablishFailed => "Android could not establish the VPN tunnel.",
            TsubasaVpnIssue.ConsentDenied => "Android VPN permission was denied. Tap Start to try again.",
            TsubasaVpnIssue.ConsentMissing or TsubasaVpnIssue.ConsentPending => "Android VPN permission is required. Tap Start and approve the prompt.",
            _ => "The VPN could not start. Tap Start to try again.",
        },
        _ => null,
    };

    /// <summary>Fixed transition text for the bounded adapter log. It never includes status.Detail or profile fields.</summary>
    public static string DescribeLog(TsubasaVpnStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        string? error = DescribeError(status.State, status.Issue);
        return status.State switch
        {
            TsubasaVpnState.Stopped => "Android VPN stopped.",
            TsubasaVpnState.Preparing => "Android VPN is preparing the tunnel.",
            TsubasaVpnState.Running => "Android VPN tunnel is ready.",
            TsubasaVpnState.Stopping => "Android VPN is stopping.",
            TsubasaVpnState.PermissionRequired => "Android VPN permission: " + error,
            TsubasaVpnState.Blocked => "Android VPN blocked: " + error,
            _ => "Android VPN state changed.",
        };
    }

    public static ClientSessionLogLevel DescribeLogLevel(TsubasaVpnState state) => state switch
    {
        TsubasaVpnState.Blocked => ClientSessionLogLevel.Error,
        TsubasaVpnState.PermissionRequired => ClientSessionLogLevel.Warning,
        _ => ClientSessionLogLevel.Info,
    };
}
