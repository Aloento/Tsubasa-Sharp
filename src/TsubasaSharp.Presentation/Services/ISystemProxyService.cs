namespace TsubasaSharp.Presentation;

public enum SystemProxyStatus
{
    Disabled,
    Enabled,
    Unsupported,
    Error,
    /// <summary>The user opted in, but capture has not been applied yet (armed for the next start).</summary>
    Armed,
}

/// <summary>Stable failure categories mirrored from the system proxy host without referencing it from UI code.</summary>
public enum SystemProxyFailure
{
    None,
    Unsupported,
    NotApplied,
    SettingsUnavailable,
    LedgerCorrupt,
    LedgerUnavailable,
    ApplyFailed,
    RestoreFailed,
    Unknown,
}

public enum SystemProxyRecoveryNotice
{
    None,
    Restored,
    SkippedUserModified,
}

/// <summary>Immutable UI-facing system proxy state. <see cref="Detail"/> is raw backend text, shown as diagnostic data.</summary>
public sealed record SystemProxyStateView
{
    public required SystemProxyStatus Status { get; init; }
    public SystemProxyFailure Failure { get; init; } = SystemProxyFailure.None;
    public string? Detail { get; init; }
    public string? BackendName { get; init; }
    public string? Host { get; init; }
    public int? Port { get; init; }
    public SystemProxyRecoveryNotice Recovery { get; init; } = SystemProxyRecoveryNotice.None;

    public bool IsSupported => Status != SystemProxyStatus.Unsupported;
    public bool IsEnabled => Status == SystemProxyStatus.Enabled;

    public string? EndpointText => Host is not null && Port is > 0 ? DisplayFormat.Endpoint(Host, Port.Value) : null;

    public static SystemProxyStateView UnsupportedView { get; } = new()
    {
        Status = SystemProxyStatus.Unsupported,
        Failure = SystemProxyFailure.Unsupported,
    };
}

/// <summary>Adapter boundary over TsubasaSharp.SystemProxy. Implementations return error states instead of throwing for expected failures.</summary>
public interface ISystemProxyService
{
    Task<SystemProxyStateView> GetStatusAsync(CancellationToken ct = default);
    Task<SystemProxyStateView> EnableAsync(string host, int port, CancellationToken ct = default);
    Task<SystemProxyStateView> DisableAsync(CancellationToken ct = default);
}
