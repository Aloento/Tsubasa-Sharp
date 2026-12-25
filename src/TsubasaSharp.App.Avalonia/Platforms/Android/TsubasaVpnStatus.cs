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
