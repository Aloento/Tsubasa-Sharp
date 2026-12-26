using TsubasaSharp.Carrier;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation.Localization;

namespace TsubasaSharp.Presentation;

/// <summary>Maps model enums to localization keys and composes localized profile descriptions.</summary>
public static class DisplayText
{
    public static string StateKey(ClientConnectionState state) => state switch
    {
        ClientConnectionState.Connecting => LocKeys.DashboardStateConnecting,
        ClientConnectionState.Connected => LocKeys.DashboardStateConnected,
        ClientConnectionState.Error => LocKeys.DashboardStateError,
        _ => LocKeys.DashboardStateDisconnected,
    };

    public static string StateHintKey(ClientConnectionState state) => state switch
    {
        ClientConnectionState.Connecting => LocKeys.DashboardStateHintConnecting,
        ClientConnectionState.Connected => LocKeys.DashboardStateHintConnected,
        ClientConnectionState.Error => LocKeys.DashboardStateHintError,
        _ => LocKeys.DashboardStateHintDisconnected,
    };

    /// <summary>
    /// Maps the capture-aware lifecycle to its label. The legacy <see cref="ClientConnectionState"/>
    /// overload remains for callers that have not moved to <see cref="ClientSessionSnapshot.Lifecycle"/>.
    /// </summary>
    public static string StateKey(ClientLifecycleState state) => state switch
    {
        ClientLifecycleState.Starting => LocKeys.DashboardStateStarting,
        ClientLifecycleState.EngineReady => LocKeys.DashboardStateEngineReady,
        ClientLifecycleState.Running => LocKeys.DashboardStateRunning,
        ClientLifecycleState.Degraded => LocKeys.DashboardStateDegraded,
        ClientLifecycleState.Blocked => LocKeys.DashboardStateBlocked,
        ClientLifecycleState.SwitchingCarrier => LocKeys.DashboardStateSwitchingCarrier,
        ClientLifecycleState.Stopping => LocKeys.DashboardStateStopping,
        ClientLifecycleState.Error => LocKeys.DashboardStateError,
        _ => LocKeys.DashboardStateStopped,
    };

    public static string StateHintKey(ClientLifecycleState state) => state switch
    {
        ClientLifecycleState.Starting => LocKeys.DashboardStateHintStarting,
        ClientLifecycleState.EngineReady => LocKeys.DashboardStateHintEngineReady,
        ClientLifecycleState.Running => LocKeys.DashboardStateHintRunning,
        ClientLifecycleState.Degraded => LocKeys.DashboardStateHintDegraded,
        ClientLifecycleState.Blocked => LocKeys.DashboardStateHintBlocked,
        ClientLifecycleState.SwitchingCarrier => LocKeys.DashboardStateHintSwitchingCarrier,
        ClientLifecycleState.Stopping => LocKeys.DashboardStateHintStopping,
        ClientLifecycleState.Error => LocKeys.DashboardStateHintError,
        _ => LocKeys.DashboardStateHintStopped,
    };

    public static string ObfsKey(ObfsPrefix prefix) => prefix switch
    {
        ObfsPrefix.Tls => LocKeys.ObfsTls,
        ObfsPrefix.Random => LocKeys.ObfsRandom,
        _ => LocKeys.ObfsOff,
    };

    public static string ObfsLabel(LocalizationService loc, ObfsPrefix prefix) => loc[ObfsKey(prefix)];

    public static string CarrierKey(CarrierSelectionMode carrier) => carrier switch
    {
        CarrierSelectionMode.Udp => LocKeys.NodesCarrierUdp,
        CarrierSelectionMode.FakeTcp => LocKeys.NodesCarrierFakeTcp,
        _ => LocKeys.NodesCarrierAuto,
    };

    public static string CarrierLabel(LocalizationService loc, CarrierSelectionMode carrier) => loc[CarrierKey(carrier)];

    public static string PresetLabelKey(ClientPreset preset) => preset switch
    {
        ClientPreset.UpstreamCompatible => LocKeys.NodesEditorPresetUpstreamCompatible,
        _ => LocKeys.NodesEditorPresetRecommended,
    };

    public static string PresetHintKey(ClientPreset preset) => preset switch
    {
        ClientPreset.UpstreamCompatible => LocKeys.NodesEditorPresetUpstreamCompatibleHint,
        _ => LocKeys.NodesEditorPresetRecommendedHint,
    };

    public static string OnOff(LocalizationService loc, bool value) =>
        loc[value ? LocKeys.CommonOn : LocKeys.CommonOff];

    public static string ProfileSummary(LocalizationService loc, ClientProfile profile) =>
        loc.Format(
            LocKeys.ProfileSummaryFormat,
            CarrierLabel(loc, profile.Carrier),
            profile.FecGeneration,
            profile.FecRepairs,
            OnOff(loc, profile.Harq),
            OnOff(loc, profile.Reorder),
            ObfsLabel(loc, profile.ObfsPrefix));

    public static string LogLevelKey(ClientSessionLogLevel? level) => level switch
    {
        ClientSessionLogLevel.Debug => LocKeys.LogsLevelDebug,
        ClientSessionLogLevel.Info => LocKeys.LogsLevelInfo,
        ClientSessionLogLevel.Warning => LocKeys.LogsLevelWarning,
        ClientSessionLogLevel.Error => LocKeys.LogsLevelError,
        _ => LocKeys.LogsLevelAll,
    };

    public static string LogLevelLabel(LocalizationService loc, ClientSessionLogLevel? level) =>
        loc[LogLevelKey(level)];

    public static string ProxyFailureKey(SystemProxyFailure failure) => failure switch
    {
        SystemProxyFailure.Unsupported => LocKeys.SettingsProxyErrorUnsupported,
        SystemProxyFailure.NotApplied => LocKeys.SettingsProxyErrorNotApplied,
        SystemProxyFailure.SettingsUnavailable => LocKeys.SettingsProxyErrorSettingsUnavailable,
        SystemProxyFailure.LedgerCorrupt => LocKeys.SettingsProxyErrorLedgerCorrupt,
        SystemProxyFailure.LedgerUnavailable => LocKeys.SettingsProxyErrorLedgerUnavailable,
        SystemProxyFailure.ApplyFailed => LocKeys.SettingsProxyErrorApplyFailed,
        SystemProxyFailure.RestoreFailed => LocKeys.SettingsProxyErrorRestoreFailed,
        _ => LocKeys.SettingsProxyErrorUnknown,
    };

    public static string ConnectionProtocolKey(ClientConnectionProtocol protocol) => protocol switch
    {
        ClientConnectionProtocol.Socks5 => LocKeys.ConnectionsProtocolSocks5,
        ClientConnectionProtocol.HttpConnect => LocKeys.ConnectionsProtocolHttpConnect,
        ClientConnectionProtocol.HttpPlain => LocKeys.ConnectionsProtocolHttpPlain,
        _ => LocKeys.ConnectionsProtocolUnknown,
    };

    public static string ConnectionRowStateKey(ClientConnectionRowState state) => state switch
    {
        ClientConnectionRowState.Open => LocKeys.ConnectionsRowStateOpen,
        ClientConnectionRowState.Closed => LocKeys.ConnectionsRowStateClosed,
        ClientConnectionRowState.Failed => LocKeys.ConnectionsRowStateFailed,
        ClientConnectionRowState.Rejected => LocKeys.ConnectionsRowStateRejected,
        _ => LocKeys.ConnectionsRowStateUnknown,
    };
}
