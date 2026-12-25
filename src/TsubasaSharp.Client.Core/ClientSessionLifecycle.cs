namespace TsubasaSharp.Client.Core;

/// <summary>
/// User-visible lifecycle of a client session. Running means the engine is ready, capture is active
/// for every required endpoint role, and recent engine health evidence exists. Merely having a ready
/// local proxy never produces Running.
/// </summary>
public enum ClientLifecycleState
{
    Stopped = 0,
    Starting = 1,

    /// <summary>The local engine is ready, but no traffic capture is active; the endpoint is not protection.</summary>
    EngineReady = 2,

    /// <summary>Capture is active for the required roles and recent engine health evidence exists.</summary>
    Running = 3,

    /// <summary>Capture is only partially effective (incomplete roles or health not yet verified); never protected.</summary>
    Degraded = 4,

    /// <summary>Capture is active but engine health evidence is stale or unhealthy; traffic fails closed.</summary>
    Blocked = 5,

    /// <summary>Reserved for automatic carrier switching; no automatic switch is implemented.</summary>
    SwitchingCarrier = 6,
    Stopping = 7,
    Error = 8,
}

/// <summary>Requested capture method. The core coordinator handles None and SystemProxy; TUN is composed by the capture services.</summary>
public enum ClientCaptureMode
{
    None = 0,
    SystemProxy = 1,
    Tun = 2,
}

/// <summary>Actual state of traffic capture owned by the current session.</summary>
public enum ClientCaptureState
{
    Inactive = 0,
    Applying = 1,
    Active = 2,
    Failed = 3,
    Restoring = 4,
}

/// <summary>
/// Engine control-stream health evidence. Healthy is set only by a fresh stats event received after
/// the engine reported ready; it is liveness evidence, not an independent end-to-end reachability probe.
/// </summary>
public enum ClientSessionHealth
{
    Unknown = 0,
    Healthy = 1,
    Unhealthy = 2,
}

/// <summary>Operating-system proxy roles this app can program. A single SOCKS endpoint is not enough for the required roles.</summary>
[Flags]
public enum SystemProxyEndpointRole
{
    None = 0,
    Http = 1,
    Https = 2,
    Socks = 4,
    All = Http | Https | Socks,
}

/// <summary>Role rules used to decide whether system proxy capture protects the expected traffic.</summary>
public static class SystemProxyRoleSet
{
    /// <summary>HTTP and HTTPS applications only understand HTTP proxy roles; SOCKS alone is not full capture.</summary>
    public const SystemProxyEndpointRole RequiredForProtection = SystemProxyEndpointRole.Http | SystemProxyEndpointRole.Https;

    /// <summary>True when <paramref name="roles"/> covers both HTTP and HTTPS.</summary>
    public static bool CoversRequired(SystemProxyEndpointRole roles) =>
        (roles & RequiredForProtection) == RequiredForProtection;
}

/// <summary>Stable failure categories of the injectable OS system-proxy adapter.</summary>
public enum SystemProxyCaptureFailure
{
    None = 0,
    Unsupported = 1,
    NotApplied = 2,
    SettingsUnavailable = 3,
    LedgerCorrupt = 4,
    LedgerUnavailable = 5,
    ApplyFailed = 6,
    RestoreFailed = 7,
    Unknown = 8,
}

/// <summary>Result of applying, restoring, or recovering OS proxy settings. Expected failures are returned, not thrown.</summary>
/// <param name="Succeeded">True only when the adapter confirmed the requested OS state.</param>
/// <param name="Failure">Stable failure category when <paramref name="Succeeded"/> is false.</param>
/// <param name="Detail">Diagnostic detail for display; never contains credentials.</param>
public sealed record SystemProxyCaptureResult(bool Succeeded, SystemProxyCaptureFailure Failure, string? Detail)
{
    /// <summary>The operation completed successfully.</summary>
    public static SystemProxyCaptureResult Success { get; } = new(true, SystemProxyCaptureFailure.None, null);

    /// <summary>Creates a failure result, normalizing an empty failure category to <see cref="SystemProxyCaptureFailure.Unknown"/>.</summary>
    public static SystemProxyCaptureResult Fail(SystemProxyCaptureFailure failure, string? detail = null) =>
        new(false, failure == SystemProxyCaptureFailure.None ? SystemProxyCaptureFailure.Unknown : failure, detail);
}

/// <summary>
/// Platform boundary for the OS system proxy. The coordinator applies capture only after the engine is ready
/// and restores it on stop, failure, and dispose. Implementations serialize access to the OS settings and
/// keep their own durable restore ledger; the coordinator never edits OS settings directly.
/// </summary>
public interface ISystemProxyCapture
{
    /// <summary>False when this build/platform cannot change the OS system proxy.</summary>
    bool IsSupported { get; }

    /// <summary>
    /// Roles this capture can program correctly for the current engine. The mixed listener serves
    /// HTTP, HTTPS via CONNECT and SOCKS5, but adapters report only what the OS backend actually
    /// programs: for example, Windows WinINet uses the HTTP proxy for HTTP/HTTPS and cannot drive
    /// SOCKS5. Adapters that program a subset must report that subset so incomplete capture is never
    /// presented as protection.
    /// </summary>
    SystemProxyEndpointRole SupportedRoles { get; }

    /// <summary>Applies the OS manual proxy for the local engine endpoint.</summary>
    Task<SystemProxyCaptureResult> ApplyAsync(string host, int port, CancellationToken cancellationToken = default);

    /// <summary>Restores the original settings from the restore ledger; a missing ledger is a successful no-op.</summary>
    Task<SystemProxyCaptureResult> RestoreAsync(CancellationToken cancellationToken = default);

    /// <summary>Startup recovery for a stale ledger left by an earlier run. A missing ledger is a successful no-op.</summary>
    Task<SystemProxyCaptureResult> RecoverAsync(CancellationToken cancellationToken = default);
}

/// <summary>Outcome of a user-requested system proxy capture toggle.</summary>
public sealed record ClientCaptureControlResult(
    bool Succeeded,
    ClientCaptureState CaptureState,
    string? ErrorMessage,
    SystemProxyCaptureFailure Failure = SystemProxyCaptureFailure.None);
