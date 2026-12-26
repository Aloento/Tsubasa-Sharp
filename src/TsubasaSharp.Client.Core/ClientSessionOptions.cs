namespace TsubasaSharp.Client.Core;

/// <summary>Configuration for a <see cref="ClientSessionController"/>. The defaults target production use.</summary>
public sealed class ClientSessionOptions
{
    /// <summary>Default maximum number of log entries retained by the controller.</summary>
    public const int DefaultLogCapacity = 500;

    /// <summary>Default maximum number of per-connection telemetry rows retained by the controller.</summary>
    public const int DefaultConnectionCapacity = 500;

    /// <summary>Default maximum length of a single redacted log message.</summary>
    public const int DefaultMaxLogMessageLength = 1024;

    /// <summary>Default time to wait for the engine ready event before failing the session.</summary>
    public static readonly TimeSpan DefaultReadyTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Default grace period the process host allows before killing the engine process tree.</summary>
    public static readonly TimeSpan DefaultStopTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Default time without new stats after ready before engine health becomes unverified.</summary>
    public static readonly TimeSpan DefaultHealthTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Time to wait for the engine ready event. Must be positive. Defaults to 10 seconds.</summary>
    public TimeSpan ReadyTimeout { get; init; } = DefaultReadyTimeout;

    /// <summary>
    /// Time allowed between fresh stats events after ready before health is marked unverified. Must be
    /// positive. Defaults to 3 seconds. This is control-stream liveness evidence, not an independent
    /// end-to-end reachability probe.
    /// </summary>
    public TimeSpan HealthTimeout { get; init; } = DefaultHealthTimeout;

    /// <summary>
    /// Grace period passed to the engine process before it is forcibly killed. Must not be negative.
    /// Defaults to 2 seconds.
    /// </summary>
    public TimeSpan StopTimeout { get; init; } = DefaultStopTimeout;

    /// <summary>Maximum number of retained log entries. Must be positive. Defaults to 500.</summary>
    public int LogCapacity { get; init; } = DefaultLogCapacity;

    /// <summary>
    /// Maximum number of per-connection telemetry rows retained in <see cref="ClientSessionSnapshot.ConnectionRows"/>.
    /// Must be positive. Defaults to 500. Older rows are evicted; aggregate totals are unaffected.
    /// </summary>
    public int ConnectionCapacity { get; init; } = DefaultConnectionCapacity;

    /// <summary>Maximum length of one redacted log message. Must be positive. Defaults to 1024.</summary>
    public int MaxLogMessageLength { get; init; } = DefaultMaxLogMessageLength;

    /// <summary>
    /// Optional in-memory password source consulted once for every engine launch. When null,
    /// the controller reads <see cref="ClientProfile.PasswordEnvironmentVariable"/> from the
    /// environment at launch time. When set, the callback receives the profile passed to
    /// <see cref="ClientSessionController.StartAsync"/>; returning null or an empty string fails the
    /// start with <see cref="ClientConnectionState.Error"/> and does not fall back to the environment.
    /// The returned value is handed to the engine host only through
    /// <see cref="ClientEngineStartInfo.PasswordValue"/> and is never logged or persisted. Callback
    /// exceptions fail the start without exposing the exception message.
    /// </summary>
    public Func<ClientProfile, string?>? PasswordProvider { get; init; }

    /// <summary>
    /// Listener role for the local ordinary proxy engine. Mixed is the default. The provider is consulted
    /// when a session starts, so changing the persisted preference between sessions takes effect without
    /// rebuilding the controller. Invalid values fail the start or system capture without changing proxy state.
    /// </summary>
    public ClientProxyProtocol ProxyProtocol { get; init; } = ClientProxyProtocol.Mixed;

    /// <summary>Optional live override for <see cref="ProxyProtocol"/>, normally supplied by the desktop preferences service.</summary>
    public Func<ClientProxyProtocol>? ProxyProtocolProvider { get; init; }

    /// <summary>Engine process host. Defaults to <see cref="ProcessClientEngineHost.Instance"/> on desktop; iOS fails closed.</summary>
#if IOS
    public IClientEngineHost EngineHost { get; init; } = new UnsupportedEngineHost();

    private sealed class UnsupportedEngineHost : IClientEngineHost
    {
        public Task<IClientEngineProcess> StartAsync(ClientEngineStartInfo startInfo, CancellationToken cancellationToken = default) =>
            throw new PlatformNotSupportedException("Out-of-process engine hosting is not available on iOS.");
    }
#else
    public IClientEngineHost EngineHost { get; init; } = ProcessClientEngineHost.Instance;
#endif

    /// <summary>
    /// Optional CLI executable or .dll override. When set it takes precedence over
    /// <c>TSUBASA_CLI_PATH</c> and the production search order. Intended for tests and embedding.
    /// </summary>
    public string? CliPath { get; init; }

    /// <summary>
    /// Optional parent directory for per-session temporary profile directories. Defaults to the
    /// platform temporary directory. Tests can point it at a path containing spaces.
    /// </summary>
    public string? TempDirectoryRoot { get; init; }

    /// <summary>
    /// Clock used for timestamps and the ready/health timeouts. Defaults to <see cref="TimeProvider.System"/>.
    /// Tests inject a manual time provider so ready and health transitions are deterministic.
    /// </summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}
