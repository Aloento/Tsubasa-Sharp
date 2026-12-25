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

    public static string ObfsKey(ObfsPrefix prefix) => prefix switch
    {
        ObfsPrefix.Tls => LocKeys.ObfsTls,
        ObfsPrefix.Random => LocKeys.ObfsRandom,
        _ => LocKeys.ObfsOff,
    };

    public static string ObfsLabel(LocalizationService loc, ObfsPrefix prefix) => loc[ObfsKey(prefix)];

    public static string OnOff(LocalizationService loc, bool value) =>
        loc[value ? LocKeys.CommonOn : LocKeys.CommonOff];

    public static string ProfileSummary(LocalizationService loc, ClientProfile profile) =>
        loc.Format(
            LocKeys.ProfileSummaryFormat,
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
}
