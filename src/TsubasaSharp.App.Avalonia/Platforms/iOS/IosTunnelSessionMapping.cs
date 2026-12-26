using TsubasaSharp.Client.Core;
using TsubasaSharp.Carrier;

namespace TsubasaSharp.App.Avalonia.Platforms.iOS;

/// <summary>Lifecycle phases the iOS session adapter can publish. Reasserting is a Network Extension reconnect in progress.</summary>
internal enum IosTunnelPhase
{
    Stopped = 0,
    Starting = 1,
    Connected = 2,
    Reasserting = 3,
    Stopping = 4,
    Failed = 5,
}

/// <summary>Fixed failure classes used to select safe, user-facing text. Raw platform errors are never shown.</summary>
internal enum IosTunnelFailure
{
    None = 0,
    ProfileUnavailable = 1,
    PasswordMissing = 2,
    SecretStorageFailed = 3,
    ConfigurationInvalid = 4,
    TunnelStartFailed = 5,
    TunnelStoppedUnexpectedly = 6,
    VpnConfigurationInvalid = 7,
    VpnConfigurationDisabled = 8,
    VpnConfigurationReadWriteFailed = 9,
    TunnelStopUnconfirmed = 10,
    UnsupportedCarrier = 11,
    UnsupportedUpstreamStreams = 12,
}

/// <summary>
/// Pure projection from the iOS tunnel lifecycle to the shared session model. It has no Apple framework
/// dependencies so it can be exercised on any host. The packet tunnel is not a local proxy: ProxyHost and
/// ProxyPort stay null, and only a Connected phase carries the TUN capture roles and health evidence
/// required by the shared protection predicate.
/// </summary>
internal static class IosTunnelSessionMapping
{
    internal const int LogCapacity = 100;

    /// <summary>Maps one phase. The caller supplies revision, profile and timestamps so the mapping stays deterministic.</summary>
    internal static ClientSessionSnapshot Map(
        IosTunnelPhase phase,
        long revision,
        ClientProfile? profile,
        DateTimeOffset now,
        DateTimeOffset? connectedSince,
        IosTunnelFailure failure = IosTunnelFailure.None,
        ClientTunnelStatus? tunnel = null)
    {
        bool running = phase == IosTunnelPhase.Connected;
        string? error = phase == IosTunnelPhase.Failed ? DescribeError(failure) : null;
        ClientTunnelStatus? tunnelStatus = running ? tunnel : null;

        ClientConnectionState state = phase switch
        {
            IosTunnelPhase.Stopped => ClientConnectionState.Disconnected,
            IosTunnelPhase.Starting or IosTunnelPhase.Reasserting => ClientConnectionState.Connecting,
            IosTunnelPhase.Connected => ClientConnectionState.Connected,
            IosTunnelPhase.Stopping => ClientConnectionState.Disconnected,
            _ => ClientConnectionState.Error,
        };

        ClientLifecycleState lifecycle = phase switch
        {
            IosTunnelPhase.Stopped => ClientLifecycleState.Stopped,
            IosTunnelPhase.Starting or IosTunnelPhase.Reasserting => ClientLifecycleState.Starting,
            IosTunnelPhase.Connected => ClientLifecycleState.Running,
            IosTunnelPhase.Stopping => ClientLifecycleState.Stopping,
            // Failed is surfaced as Error so Dashboard keeps Start retryable.
            _ => ClientLifecycleState.Error,
        };

        ClientCaptureState captureState = phase switch
        {
            IosTunnelPhase.Starting or IosTunnelPhase.Reasserting => ClientCaptureState.Applying,
            IosTunnelPhase.Connected => ClientCaptureState.Active,
            IosTunnelPhase.Stopping => ClientCaptureState.Restoring,
            IosTunnelPhase.Failed => ClientCaptureState.Failed,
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
            tunnelStatus?.BytesToTunnel ?? 0,
            tunnelStatus?.BytesFromTunnel ?? 0,
            running ? connectedSince ?? now : null,
            null,
            now)
        {
            Lifecycle = lifecycle,
            CaptureMode = ClientCaptureMode.Tun,
            CaptureState = captureState,
            // A packet tunnel captures every role. The role set only feeds the shared coverage predicate;
            // no system proxy is installed and ProxyHost/ProxyPort remain null.
            CaptureRoles = running ? SystemProxyEndpointRole.All : SystemProxyEndpointRole.None,
            CaptureError = error,
            // The Network Extension only reports Connected after packetTunnelProvider startTunnel succeeded and
            // the system installed the tunnel network settings. That transition is the health evidence.
            // Byte totals come only from a running extension's published Layer 3 snapshot; connection rows stay empty.
            Health = running ? ClientSessionHealth.Healthy : ClientSessionHealth.Unknown,
            HealthEvidenceAt = running ? now : null,
            TunnelStatus = tunnelStatus,
        };
    }

    /// <summary>Safe user-facing message for each failure class; fixed text, never a raw platform error or profile field.</summary>
    internal static string DescribeError(IosTunnelFailure failure) => failure switch
    {
        IosTunnelFailure.ProfileUnavailable => "The selected profile is no longer available. Reload profiles and try again.",
        IosTunnelFailure.PasswordMissing => "No credential is available for this profile. Enter the profile credential to connect.",
        IosTunnelFailure.SecretStorageFailed => "The tunnel session key could not be stored in the shared keychain. Check the App Group configuration and try again.",
        IosTunnelFailure.ConfigurationInvalid => "The tunnel configuration is invalid. Check the profile and try again.",
        IosTunnelFailure.TunnelStartFailed => "iOS could not start the tunnel. Check that this build has the Network Extension entitlement and try again.",
        IosTunnelFailure.TunnelStoppedUnexpectedly => "The tunnel stopped unexpectedly. Start the connection again to restore protection.",
        IosTunnelFailure.VpnConfigurationInvalid => "iOS rejected the VPN configuration. Check the tunnel profile and try again.",
        IosTunnelFailure.VpnConfigurationDisabled => "The iOS VPN configuration is not permitted. Check the Network Extension entitlement and try again.",
        IosTunnelFailure.VpnConfigurationReadWriteFailed => "iOS could not save the VPN configuration. Check the Network Extension entitlement and try again.",
        IosTunnelFailure.TunnelStopUnconfirmed => "iOS did not confirm that the tunnel stopped. The VPN may still be active. Try stopping again.",
        IosTunnelFailure.UnsupportedCarrier => "The iOS raw-IP tunnel does not support the fake-TCP carrier. Use UDP or Auto.",
        IosTunnelFailure.UnsupportedUpstreamStreams => "The iOS raw-IP tunnel does not support upstream proxy streams. Disable the option and try again.",
        _ => "iOS could not start the tunnel. Check the VPN configuration and try again.",
    };

    /// <summary>Fixed transition text for the bounded adapter log; it never contains platform error detail or profile fields.</summary>
    internal static string DescribeLog(IosTunnelPhase phase, IosTunnelFailure failure = IosTunnelFailure.None) => phase switch
    {
        IosTunnelPhase.Stopped => "iOS tunnel stopped.",
        IosTunnelPhase.Starting => "iOS tunnel is starting.",
        IosTunnelPhase.Connected => "iOS tunnel is connected.",
        IosTunnelPhase.Reasserting => "iOS tunnel is reasserting the network connection.",
        IosTunnelPhase.Stopping => "iOS tunnel is stopping.",
        _ => "iOS tunnel failed: " + DescribeError(failure),
    };

    internal static ClientSessionLogLevel DescribeLogLevel(IosTunnelPhase phase) => phase switch
    {
        IosTunnelPhase.Failed => ClientSessionLogLevel.Error,
        IosTunnelPhase.Reasserting => ClientSessionLogLevel.Warning,
        _ => ClientSessionLogLevel.Info,
    };

    /// <summary>Copies a validated client profile into the non-secret provider configuration.</summary>
    internal static IosTunnelConfiguration CreateConfiguration(ClientProfile profile, string profileId)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentException.ThrowIfNullOrEmpty(profileId);

        return new IosTunnelConfiguration
        {
            SchemaVersion = IosTunnelConstants.ConfigurationSchemaVersion,
            ProfileId = profileId,
            ProfileName = profile.Name,
            ServerHost = profile.ServerHost,
            ServerPort = profile.ServerPort,
            FecGeneration = profile.FecGeneration,
            FecRepairs = profile.FecRepairs,
            Harq = profile.Harq,
            Reorder = profile.Reorder,
            ObfsPrefix = (int)profile.ObfsPrefix,
            Carrier = (int)profile.Carrier,
            UpstreamStreams = profile.UpstreamStreams,
            LookName = profile.LookName,
            TunAddr = IosTunnelConstants.DefaultTunAddr,
            Ipv6Enabled = true,
            Mtu = IosTunnelConstants.DefaultMtu,
        };
    }

    /// <summary>Builds a display profile for an extension that is already active when the app relaunches.</summary>
    internal static ClientProfile CreateDisplayProfile(IosTunnelConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return new ClientProfile
        {
            Name = configuration.ProfileName,
            ServerHost = configuration.ServerHost,
            ServerPort = configuration.ServerPort,
            PasswordEnvironmentVariable = "TSUBASA_PASSWORD",
            FecGeneration = configuration.FecGeneration,
            FecRepairs = configuration.FecRepairs,
            Harq = configuration.Harq,
            Reorder = configuration.Reorder,
            ObfsPrefix = (ObfsPrefix)configuration.ObfsPrefix,
            Carrier = (CarrierSelectionMode)configuration.Carrier,
            UpstreamStreams = configuration.UpstreamStreams,
            LookName = configuration.LookName,
        };
    }
}
