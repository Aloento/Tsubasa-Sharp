namespace TsubasaSharp.Client.Core;

/// <summary>Severity of an entry in the bounded client session log.</summary>
public enum ClientSessionLogLevel
{
    /// <summary>Diagnostic detail.</summary>
    Debug = 0,

    /// <summary>Normal lifecycle or engine information.</summary>
    Info = 1,

    /// <summary>A recoverable problem, such as malformed engine output.</summary>
    Warning = 2,

    /// <summary>A failure that moved the session to the error state or failed cleanup.</summary>
    Error = 3,
}

/// <summary>An immutable log entry recorded by <see cref="ClientSessionController"/>.</summary>
/// <param name="Timestamp">UTC time at which the controller recorded the entry.</param>
/// <param name="Level">Severity of the entry.</param>
/// <param name="Message">Redacted, single-line entry text.</param>
public sealed record ClientSessionLogEntry(DateTimeOffset Timestamp, ClientSessionLogLevel Level, string Message);

/// <summary>
/// Immutable view of the client session. <see cref="Revision"/> increases by at least one for
/// every published state, statistics, or log mutation, so consumers can discard snapshots whose
/// revision is older than the last snapshot they applied.
/// </summary>
/// <param name="Revision">Monotonically increasing revision of the controller state.</param>
/// <param name="State">
/// Legacy transport-level engine state. <see cref="ClientConnectionState.Connected"/> only means the
/// local engine reported ready; it is not traffic protection. New UI code must use <see cref="Lifecycle"/>.
/// </param>
/// <param name="Profile">Profile of the current session; null while stopped.</param>
/// <param name="ProxyHost">Host of the ready local proxy endpoint, or null when the engine is not ready.</param>
/// <param name="ProxyPort">Port of the ready local proxy endpoint, or null when the engine is not ready.</param>
/// <param name="ErrorMessage">Safe, redacted description of the last failure, or null.</param>
/// <param name="ActiveConnections">Last reported number of active proxy connections.</param>
/// <param name="TotalConnections">Last reported cumulative number of proxy connections.</param>
/// <param name="BytesUp">Last reported number of bytes sent through the proxy.</param>
/// <param name="BytesDown">Last reported number of bytes received through the proxy.</param>
/// <param name="ConnectedSince">UTC time at which the engine reported ready, or null when not ready.</param>
/// <param name="LastStatsAt">UTC local time at which the last stats event was applied, or null.</param>
/// <param name="UpdatedAt">UTC time of the last snapshot or log update.</param>
public sealed record ClientSessionSnapshot(
    long Revision,
    ClientConnectionState State,
    ClientProfile? Profile,
    string? ProxyHost,
    int? ProxyPort,
    string? ErrorMessage,
    long ActiveConnections,
    long TotalConnections,
    long BytesUp,
    long BytesDown,
    DateTimeOffset? ConnectedSince,
    DateTimeOffset? LastStatsAt,
    DateTimeOffset UpdatedAt)
{
    private readonly ClientLifecycleState? _lifecycle;
    private readonly IReadOnlyList<ClientConnectionRow>? _connectionRows;

    /// <summary>
    /// Honest lifecycle state. When not set explicitly it is derived from capture, role, and health
    /// evidence. Running is never returned unless capture is active, HTTP and HTTPS roles are covered,
    /// and health evidence is fresh; a mismatched explicit Running value falls back to the derived state.
    /// </summary>
    public ClientLifecycleState Lifecycle
    {
        get
        {
            if (_lifecycle == ClientLifecycleState.Running && !HasRunningEvidence)
            {
                return DeriveLifecycle();
            }

            return _lifecycle ?? DeriveLifecycle();
        }
        init => _lifecycle = value;
    }

    /// <summary>Requested capture mode for this session (SystemProxy may be armed while stopped).</summary>
    public ClientCaptureMode CaptureMode { get; init; } = ClientCaptureMode.None;

    /// <summary>Actual state of the capture operation owned by the coordinator.</summary>
    public ClientCaptureState CaptureState { get; init; } = ClientCaptureState.Inactive;

    /// <summary>OS proxy roles effectively configured by the active capture.</summary>
    public SystemProxyEndpointRole CaptureRoles { get; init; } = SystemProxyEndpointRole.None;

    /// <summary>Stable description of why capture failed or was restored, or null.</summary>
    public string? CaptureError { get; init; }

    /// <summary>Engine health evidence (fresh stats after ready). Unknown and Unhealthy never count as protected.</summary>
    public ClientSessionHealth Health { get; init; } = ClientSessionHealth.Unknown;

    /// <summary>UTC time of the last health evidence, or null when none has been observed.</summary>
    public DateTimeOffset? HealthEvidenceAt { get; init; }

    /// <summary>Increments for every engine launch; asynchronous results from older launches are discarded.</summary>
    public long SessionGeneration { get; init; }

    /// <summary>Local Layer 3 TUN interface facts and counters when a mobile TUN session publishes them; null otherwise.</summary>
    public ClientTunnelStatus? TunnelStatus { get; init; }

    /// <summary>
    /// Immutable bounded per-connection telemetry, newest flow id first (index 0). Rows are updated
    /// from additive engine connection events and cleared when the session stops or fails; aggregate
    /// connection and byte totals remain authoritative and are unaffected by this cap. The collection
    /// is defensively copied, so callers cannot mutate a published snapshot.
    /// </summary>
    public IReadOnlyList<ClientConnectionRow> ConnectionRows
    {
        get => _connectionRows ?? Array.Empty<ClientConnectionRow>();
        init => _connectionRows = value is null || value.Count == 0
            ? Array.Empty<ClientConnectionRow>()
            : Array.AsReadOnly(value.ToArray());
    }

    /// <summary>True while the controller is starting or has a ready engine (legacy transport meaning).</summary>
    public bool IsActive => State is ClientConnectionState.Connecting or ClientConnectionState.Connected;

    /// <summary>True when a ready local engine endpoint is available, regardless of capture.</summary>
    public bool IsEngineReady => ProxyHost is not null && ProxyPort is not null;

    /// <summary>True when OS capture is applied and the coordinator has not begun restoring it.</summary>
    public bool IsCaptureActive => CaptureState == ClientCaptureState.Active;

    /// <summary>
    /// True only when the session is Running: capture is active, HTTP and HTTPS are covered, and recent
    /// health evidence exists. A local SOCKS-only endpoint is never protected.
    /// </summary>
    public bool IsProtected =>
        Lifecycle == ClientLifecycleState.Running &&
        CaptureState == ClientCaptureState.Active &&
        SystemProxyRoleSet.CoversRequired(CaptureRoles) &&
        Health == ClientSessionHealth.Healthy;

    /// <summary>True when the engine is ready but no capture is active; only a local proxy endpoint exists.</summary>
    public bool IsLocalOnly => Lifecycle == ClientLifecycleState.EngineReady && CaptureState == ClientCaptureState.Inactive;

    private bool HasRunningEvidence =>
        CaptureState == ClientCaptureState.Active &&
        SystemProxyRoleSet.CoversRequired(CaptureRoles) &&
        Health == ClientSessionHealth.Healthy;

    private ClientLifecycleState DeriveLifecycle()
    {
        if (State == ClientConnectionState.Error || CaptureState == ClientCaptureState.Failed)
            return ClientLifecycleState.Error;
        if (CaptureState == ClientCaptureState.Applying || State == ClientConnectionState.Connecting)
            return ClientLifecycleState.Starting;
        if (CaptureState == ClientCaptureState.Restoring)
            return ClientLifecycleState.Stopping;
        if (State == ClientConnectionState.Disconnected)
            return ClientLifecycleState.Stopped;

        if (CaptureState == ClientCaptureState.Active)
        {
            if (Health == ClientSessionHealth.Unhealthy)
                return ClientLifecycleState.Blocked;
            if (Health == ClientSessionHealth.Healthy && SystemProxyRoleSet.CoversRequired(CaptureRoles))
                return ClientLifecycleState.Running;
            return ClientLifecycleState.Degraded;
        }

        return ClientLifecycleState.EngineReady;
    }
}
