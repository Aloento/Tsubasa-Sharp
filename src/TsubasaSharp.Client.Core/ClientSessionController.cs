using System.Globalization;
using System.Text.Json;

namespace TsubasaSharp.Client.Core;

/// <summary>
/// Owns one client engine session: validates and persists the profile, launches the CLI engine,
/// tracks its JSONL control stream, and exposes an immutable snapshot with a bounded redacted log.
/// </summary>
/// <remarks>
/// <para>
/// Command semantics:
/// </para>
/// <list type="bullet">
/// <item><description>
/// <see cref="StartAsync"/> validates the profile first (invalid input throws
/// <see cref="ClientProfileValidationException"/> without changing state). Starting while connected
/// or connecting with an equal profile is idempotent: connected returns the current snapshot
/// immediately and a pending start is joined. Starting with a different profile while active throws
/// <see cref="ClientSessionConflictException"/> and leaves the active session untouched. Launch,
/// persistence, ready-timeout, and early-exit failures publish <see cref="ClientConnectionState.Error"/>
/// and are returned as the task result rather than thrown. Cancelling a caller that owns the pending
/// start aborts that startup and throws <see cref="OperationCanceledException"/>; cancelling a caller
/// that joined another caller's pending start only cancels that caller's wait.
/// </description></item>
/// <item><description>
/// Each real launch resolves a password before spawning: <see cref="ClientSessionOptions.PasswordProvider"/>
/// when configured, otherwise the profile's environment variable. A missing value or provider
/// exception publishes <see cref="ClientConnectionState.Error"/> without throwing or starting a
/// process. The value is handed to the engine only through
/// <see cref="ClientEngineStartInfo.PasswordValue"/> and is never logged, persisted, or included
/// in the snapshot; engine text is additionally redacted against the literal value.
/// </description></item>
/// <item><description>
/// <see cref="StopAsync"/> is idempotent from every state. It immediately publishes
/// <see cref="ClientConnectionState.Disconnected"/>, clears the proxy endpoint, counters, profile,
/// and error, and waits for the engine process tree to stop. Cancelling only cancels the wait;
/// cleanup continues in the background. Stopping from <see cref="ClientConnectionState.Error"/>
/// clears the error.
/// </description></item>
/// <item><description>
/// <see cref="RestartAsync"/> validates the profile, stops the current session, then starts again.
/// Concurrent commands may interleave between those two steps and are governed by the same
/// <see cref="StartAsync"/> conflict rules.
/// </description></item>
/// <item><description>
/// After <see cref="DisposeAsync"/> begins, the engine is stopped and <see cref="StartAsync"/> and
/// <see cref="RestartAsync"/> throw <see cref="ObjectDisposedException"/>; <see cref="StopAsync"/> and
/// <see cref="DisposeAsync"/> remain safe. <see cref="Changed"/> handlers are invoked outside the
/// internal lock, so they may read <see cref="Snapshot"/> or <see cref="Logs"/> and marshal to a UI
/// thread. Handler exceptions are isolated and never fail the controller.
/// </description></item>
/// </list>
/// </remarks>
public sealed class ClientSessionController : IAsyncDisposable
{
    private const int MaxEngineLineLength = 64 * 1024;
    private const int EngineLineExcerptLength = 160;
    private static readonly TimeSpan ExitDrainGrace = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan LoopDrainGrace = TimeSpan.FromSeconds(1);

    private readonly object _gate = new();
    private readonly ClientSessionOptions _options;
    private readonly TimeProvider _time;
    private readonly ClientControlModel _control = new();
    private readonly Queue<ClientSessionLogEntry> _logs = new();
    private ClientSessionSnapshot _snapshot;
    private EngineSession? _engine;
    private EngineSession? _cleanupSession;
    private Task? _pendingCleanup;
    private bool _disposed;
    private TaskCompletionSource? _disposeCompletion;

    /// <summary>Creates a controller with the supplied options, or production defaults when null.</summary>
    /// <param name="options">Timeouts, log bounds, CLI override, and engine host.</param>
    /// <exception cref="ArgumentOutOfRangeException">An option is outside its documented range.</exception>
    /// <exception cref="ArgumentException">An option is null or blank where not allowed.</exception>
    public ClientSessionController(ClientSessionOptions? options = null)
    {
        _options = options ?? new ClientSessionOptions();
        ValidateOptions(_options);
        _time = _options.TimeProvider ?? TimeProvider.System;
        _snapshot = new ClientSessionSnapshot(
            Revision: 0,
            State: ClientConnectionState.Disconnected,
            Profile: null,
            ProxyHost: null,
            ProxyPort: null,
            ErrorMessage: null,
            ActiveConnections: 0,
            TotalConnections: 0,
            BytesUp: 0,
            BytesDown: 0,
            ConnectedSince: null,
            LastStatsAt: null,
            UpdatedAt: _time.GetUtcNow())
        {
            Lifecycle = ClientLifecycleState.Stopped,
        };
    }

    /// <summary>
    /// Raised after any snapshot or log mutation, never while the controller holds its internal
    /// lock. The event may be raised on a worker or reader thread; marshal to the UI thread as needed.
    /// </summary>
    public event Action? Changed;

    /// <summary>Returns the latest immutable session snapshot.</summary>
    public ClientSessionSnapshot Snapshot
    {
        get
        {
            lock (_gate)
            {
                return _snapshot;
            }
        }
    }

    /// <summary>Returns a bounded copy of the retained log, oldest entry first.</summary>
    public IReadOnlyList<ClientSessionLogEntry> Logs
    {
        get
        {
            lock (_gate)
            {
                return Array.AsReadOnly(_logs.ToArray());
            }
        }
    }

    /// <summary>
    /// Starts the engine for <paramref name="profile"/> and completes when the engine becomes ready,
    /// fails, is stopped by another caller, or the caller cancels. See the type remarks for the
    /// idempotency, conflict, and cancellation contract.
    /// </summary>
    /// <param name="profile">Profile to validate and launch; compared by record value equality.</param>
    /// <param name="ct">Cancels this caller's wait; an owned startup is aborted first.</param>
    /// <returns>The terminal snapshot observed by this call.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="profile"/> is null.</exception>
    /// <exception cref="ClientProfileValidationException"><paramref name="profile"/> fails validation.</exception>
    /// <exception cref="ClientSessionConflictException">A different profile is connecting or connected.</exception>
    /// <exception cref="ObjectDisposedException">The controller has been disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public async Task<ClientSessionSnapshot> StartAsync(ClientProfile profile, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        profile.Validate();
        ct.ThrowIfCancellationRequested();

        while (true)
        {
            EngineSession? owned = null;
            Task<ClientSessionSnapshot>? inFlight = null;
            Task? pendingCleanup = null;
            ClientSessionConflictException? conflict = null;
            ClientSessionSnapshot immediate = default!;
            bool returnImmediate = false;

            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                ClientConnectionState state = _snapshot.State;
                if (state is ClientConnectionState.Connecting or ClientConnectionState.Connected)
                {
                    ClientProfile activeProfile = _snapshot.Profile
                        ?? throw new InvalidOperationException("An active session has no profile.");

                    if (!Equals(activeProfile, profile))
                    {
                        conflict = new ClientSessionConflictException(activeProfile, profile);
                    }
                    else if (state == ClientConnectionState.Connected)
                    {
                        immediate = _snapshot;
                        returnImmediate = true;
                    }
                    else if (_engine is { } active)
                    {
                        inFlight = active.StartCompletion.Task;
                    }
                    else
                    {
                        immediate = _snapshot;
                        returnImmediate = true;
                    }
                }
                else if (_pendingCleanup is not null)
                {
                    pendingCleanup = _pendingCleanup;
                }
                else
                {
                    owned = CreateSessionLocked(profile, ct);
                }
            }

            if (conflict is not null)
            {
                throw conflict;
            }

            if (returnImmediate)
            {
                return immediate;
            }

            if (inFlight is not null)
            {
                return await inFlight.WaitAsync(ct).ConfigureAwait(false);
            }

            if (pendingCleanup is not null)
            {
                await pendingCleanup.WaitAsync(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                continue;
            }

            RaiseChanged();
            return await RunOwnedStartAsync(owned!, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Stops the engine, clears the proxy endpoint and session fields, and publishes
    /// <see cref="ClientConnectionState.Disconnected"/>. Safe and idempotent in any state. Cancelling
    /// only cancels this caller's wait; process cleanup continues in the background.
    /// </summary>
    /// <param name="ct">Cancels this caller's wait for process cleanup.</param>
    /// <returns>The disconnected snapshot produced (or observed) by this call.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled while waiting.</exception>
    public async Task<ClientSessionSnapshot> StopAsync(CancellationToken ct = default)
    {
        EngineSession? cleanupSession = null;
        EngineSession? waitedSession = null;
        ClientSessionSnapshot result;
        bool changed = false;

        lock (_gate)
        {
            ClientConnectionState state = _snapshot.State;
            if ((state is ClientConnectionState.Connecting or ClientConnectionState.Connected) && _engine is not null)
            {
                cleanupSession = InitiateDisconnectLocked(_engine);
                waitedSession = cleanupSession;
                result = _snapshot;
                changed = true;
            }
            else if (state == ClientConnectionState.Error)
            {
                ResetToDisconnectedLocked();
                result = _snapshot;
                waitedSession = _cleanupSession;
                changed = true;
            }
            else
            {
                result = _snapshot;
                waitedSession = _cleanupSession;
            }
        }

        if (changed)
        {
            RaiseChanged();
        }

        if (cleanupSession is not null)
        {
            StartCleanup(cleanupSession);
        }

        // Disconnect and cleanup have already been initiated above. WaitAsync returns an
        // already-completed task even when the token is canceled, so observe the token explicitly
        // here to keep cancellation of only this caller's wait deterministic when cleanup is fast.
        ct.ThrowIfCancellationRequested();

        if (waitedSession?.CleanupCompletion is { } completion)
        {
            await completion.Task.WaitAsync(ct).ConfigureAwait(false);
            // The cleanup finalization publishes the terminal Stopped (or Error) snapshot and
            // stores it on the session, so a concurrent new start cannot change what this call returns.
            result = waitedSession.CompletionSnapshot ?? result;
        }

        return result;
    }

    /// <summary>
    /// Stops any current session and starts <paramref name="profile"/>. The profile is validated
    /// before the current session is stopped.
    /// </summary>
    /// <param name="profile">Profile to start after stopping the current session.</param>
    /// <param name="ct">Cancellation for the stop wait and start operation.</param>
    /// <returns>The terminal snapshot of the new start operation.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="profile"/> is null.</exception>
    /// <exception cref="ClientProfileValidationException"><paramref name="profile"/> fails validation.</exception>
    /// <exception cref="ObjectDisposedException">The controller has been disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public async Task<ClientSessionSnapshot> RestartAsync(ClientProfile profile, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        profile.Validate();
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        await StopAsync(ct).ConfigureAwait(false);
        return await StartAsync(profile, ct).ConfigureAwait(false);
    }

    /// <summary>Clears retained log entries and returns the resulting snapshot.</summary>
    /// <returns>The current snapshot; the revision advances only when there was something to clear.</returns>
    public ClientSessionSnapshot ClearLogs()
    {
        ClientSessionSnapshot snapshot;
        bool changed = false;

        lock (_gate)
        {
            if (_logs.Count == 0)
            {
                return _snapshot;
            }

            _logs.Clear();
            _snapshot = _snapshot with
            {
                Revision = checked(_snapshot.Revision + 1),
                UpdatedAt = _time.GetUtcNow(),
            };
            snapshot = _snapshot;
            changed = true;
        }

        if (changed)
        {
            RaiseChanged();
        }

        return snapshot;
    }

    /// <summary>
    /// Stops the engine, waits for its process tree to terminate, clears all <see cref="Changed"/>
    /// subscribers, and makes future starts throw <see cref="ObjectDisposedException"/>. Repeated and
    /// concurrent calls are safe and all wait for the same cleanup.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        Task waitTask;
        TaskCompletionSource? ownedCompletion = null;

        lock (_gate)
        {
            if (_disposeCompletion is null)
            {
                _disposed = true;
                ownedCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _disposeCompletion = ownedCompletion;
                waitTask = ownedCompletion.Task;
            }
            else
            {
                waitTask = _disposeCompletion.Task;
            }
        }

        if (ownedCompletion is not null)
        {
            _ = DisposeCoreAsync(ownedCompletion);
        }

        return new ValueTask(waitTask);
    }

    private async Task DisposeCoreAsync(TaskCompletionSource completion)
    {
        try
        {
            await StopAsync(CancellationToken.None).ConfigureAwait(false);
            Changed = null;
            completion.TrySetResult();
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
        }
    }

    private async Task<ClientSessionSnapshot> RunOwnedStartAsync(EngineSession session, CancellationToken ct)
    {
        try
        {
            await LaunchAsync(session, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await AbortOwnedStartupAsync(session).ConfigureAwait(false);
            throw new OperationCanceledException("Starting the client session was canceled.", ct);
        }
        catch (SessionPasswordException ex)
        {
            FailSession(session, ex.Message);
        }
        catch (Exception ex)
        {
            FailSession(session, "Could not start the engine: " + ex.Message);
        }

        try
        {
            return await session.StartCompletion.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (session.StartCompletion.Task.IsCompletedSuccessfully)
            {
                return session.StartCompletion.Task.Result;
            }

            await AbortOwnedStartupAsync(session).ConfigureAwait(false);
            throw new OperationCanceledException("Starting the client session was canceled.", ct);
        }
    }

    private async Task AbortOwnedStartupAsync(EngineSession session)
    {
        Task? cleanupTask = null;
        bool changed = false;

        lock (_gate)
        {
            if (ReferenceEquals(_engine, session) && _snapshot.State is ClientConnectionState.Connecting or ClientConnectionState.Connected)
            {
                InitiateDisconnectLocked(session);
                cleanupTask = session.CleanupCompletion!.Task;
                changed = true;
            }
        }

        if (changed)
        {
            RaiseChanged();
            StartCleanup(session);
            await cleanupTask!.ConfigureAwait(false);
        }
    }

    private EngineSession CreateSessionLocked(ClientProfile profile, CancellationToken ownerToken)
    {
        ClientTransitionResult begin = _control.BeginConnect(profile);
        if (!begin.Succeeded)
        {
            throw new InvalidOperationException($"The client session could not enter the connecting state ({begin.Status}).");
        }

        var session = new EngineSession(profile, ownerToken);
        var now = _time.GetUtcNow();
        long generation = checked(_snapshot.SessionGeneration + 1);
        session.Generation = generation;
        _snapshot = _snapshot with
        {
            Revision = checked(_snapshot.Revision + 1),
            State = ClientConnectionState.Connecting,
            Profile = profile,
            ProxyHost = null,
            ProxyPort = null,
            ErrorMessage = null,
            ActiveConnections = 0,
            TotalConnections = 0,
            BytesUp = 0,
            BytesDown = 0,
            ConnectedSince = null,
            LastStatsAt = null,
            UpdatedAt = now,
            Lifecycle = ClientLifecycleState.Starting,
            CaptureState = ClientCaptureState.Inactive,
            CaptureRoles = SystemProxyEndpointRole.None,
            CaptureError = null,
            Health = ClientSessionHealth.Unknown,
            HealthEvidenceAt = null,
            SessionGeneration = generation,
            ConnectionRows = Array.Empty<ClientConnectionRow>(),
        };
        AppendLogLocked(ClientSessionLogLevel.Info, $"Starting engine for profile '{profile.Name}'.");
        _engine = session;
        return session;
    }

    private async Task LaunchAsync(EngineSession session, CancellationToken ct)
    {
        IClientEngineProcess? process = null;
        bool attached = false;

        try
        {
            ct.ThrowIfCancellationRequested();
            session.LaunchCts.Token.ThrowIfCancellationRequested();

            CreateTempProfile(session);
            ClientCliExecutable executable = ClientCliLocator.Locate(new ClientCliSearchContext
            {
                ExplicitCliPath = _options.CliPath,
                EnvironmentCliPath = Environment.GetEnvironmentVariable(ClientCliLocator.EnvironmentVariable),
                BaseDirectory = AppContext.BaseDirectory,
            });
            string password = ResolvePassword(session, ct);
            ClientProxyProtocol proxyProtocol = _options.ProxyProtocolProvider?.Invoke() ?? _options.ProxyProtocol;
            if (!Enum.IsDefined(proxyProtocol))
                throw new InvalidOperationException("The selected local proxy protocol is not supported.");

            ct.ThrowIfCancellationRequested();
            session.LaunchCts.Token.ThrowIfCancellationRequested();

            IReadOnlyList<string> arguments = executable.BuildEngineArguments(session.ProfilePath!, proxyProtocol);
            var startInfo = new ClientEngineStartInfo(
                executable.FileName,
                arguments,
                session.ProfilePath!,
                session.Profile.PasswordEnvironmentVariable)
            {
                PasswordValue = password,
            };

            ct.ThrowIfCancellationRequested();
            session.LaunchCts.Token.ThrowIfCancellationRequested();

            process = await _options.EngineHost.StartAsync(startInfo, session.LaunchCts.Token).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The engine host did not return a process.");

            lock (_gate)
            {
                if (ReferenceEquals(_engine, session) && _snapshot.State == ClientConnectionState.Connecting)
                {
                    attached = true;
                }
            }

            if (attached)
            {
                StartRuntimeLoops(session, process);
            }
        }
        finally
        {
            session.LaunchSettled.TrySetResult(process);
        }
    }

    private string ResolvePassword(EngineSession session, CancellationToken ct)
    {
        string? password;
        if (_options.PasswordProvider is { } provider)
        {
            try
            {
                password = provider(session.Profile);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // Provider exception text may contain user input; never copy it into the snapshot.
                throw new SessionPasswordException($"The password provider failed for profile '{session.Profile.Name}'.");
            }
        }
        else
        {
            password = Environment.GetEnvironmentVariable(session.Profile.PasswordEnvironmentVariable);
        }

        if (string.IsNullOrEmpty(password))
        {
            throw new SessionPasswordException(
                $"No password is available for profile '{session.Profile.Name}'. Provide a password for the profile or set the {session.Profile.PasswordEnvironmentVariable} environment variable.");
        }

        // Held in memory only so log/error redaction can remove literal occurrences. It is never
        // copied to the snapshot, log text, or profile envelope, and is cleared after cleanup.
        session.PasswordValue = password;
        return password;
    }

    private void StartRuntimeLoops(EngineSession session, IClientEngineProcess process)
    {
        CancellationToken token = session.SessionCts.Token;
        Task outputPump = Task.Run(() => PumpOutputAsync(session, process, token), CancellationToken.None);
        Task errorPump = Task.Run(() => PumpErrorAsync(session, process, token), CancellationToken.None);
        Task pumps = Task.WhenAll(outputPump, errorPump);
        Task exitMonitor = Task.Run(() => MonitorExitAsync(session, process, pumps, token), CancellationToken.None);
        Task timeoutMonitor = Task.Run(() => MonitorReadyTimeoutAsync(session, token), CancellationToken.None);
        Task healthMonitor = Task.Run(() => MonitorHealthAsync(session, token), CancellationToken.None);
        session.Loops = Task.WhenAll(outputPump, errorPump, exitMonitor, timeoutMonitor, healthMonitor);
    }

    private void CreateTempProfile(EngineSession session)
    {
        string root = string.IsNullOrWhiteSpace(_options.TempDirectoryRoot)
            ? Path.GetTempPath()
            : Path.GetFullPath(_options.TempDirectoryRoot);
        Directory.CreateDirectory(root);

        string directory = Path.Combine(root, "tsubasa-sharp-session-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(
                    directory,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
            }
        }

        session.TempDirectory = directory;
        string profilePath = Path.Combine(directory, "profile.json");
        new ProfileStore(profilePath).Save(session.Profile);
        session.ProfilePath = profilePath;
    }

    private void DeleteTempDirectory(EngineSession session)
    {
        string? directory = session.TempDirectory;
        if (string.IsNullOrEmpty(directory))
        {
            return;
        }

        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }

            session.TempDirectory = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AddCleanupLog(
                session,
                ClientSessionLogLevel.Warning,
                "Could not delete the temporary profile directory: " + ex.Message);
        }
    }

    private async Task PumpOutputAsync(EngineSession session, IClientEngineProcess process, CancellationToken token)
    {
        try
        {
            await foreach (string line in process.ReadStandardOutputLinesAsync(token).WithCancellation(token).ConfigureAwait(false))
            {
                HandleOutputLine(session, line);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            FailSession(session, "Reading engine output failed: " + ex.Message);
        }
    }

    private async Task PumpErrorAsync(EngineSession session, IClientEngineProcess process, CancellationToken token)
    {
        try
        {
            await foreach (string line in process.ReadStandardErrorLinesAsync(token).WithCancellation(token).ConfigureAwait(false))
            {
                string trimmed = line.Trim();
                if (trimmed.Length == 0)
                {
                    continue;
                }

                AddSessionLog(session, ClassifyStderr(trimmed), trimmed);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            FailSession(session, "Reading engine error output failed: " + ex.Message);
        }
    }

    private async Task MonitorExitAsync(EngineSession session, IClientEngineProcess process, Task pumps, CancellationToken token)
    {
        int exitCode;
        try
        {
            exitCode = await process.WaitForExitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            FailSession(session, "The engine process could not be monitored: " + ex.Message);
            return;
        }

        try
        {
            await pumps.WaitAsync(ExitDrainGrace, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (TimeoutException)
        {
        }
        catch (Exception)
        {
        }

        FailSession(
            session,
            $"The engine exited before it became ready (exit code {exitCode}).",
            connectedMessage: $"The engine exited unexpectedly (exit code {exitCode}).");
    }

    private async Task MonitorReadyTimeoutAsync(EngineSession session, CancellationToken token)
    {
        try
        {
            await Task.Delay(_options.ReadyTimeout, _time, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        FailSession(session, "Timed out waiting for the engine to become ready.", connectingOnly: true);
    }

    private async Task MonitorHealthAsync(EngineSession session, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(_options.HealthTimeout, _time, token).ConfigureAwait(false);
                bool changed = false;
                bool stop = false;

                lock (_gate)
                {
                    if (!ReferenceEquals(_engine, session))
                    {
                        stop = true;
                    }
                    else if (_snapshot.State == ClientConnectionState.Connected)
                    {
                        DateTimeOffset? baseline = _snapshot.HealthEvidenceAt ?? _snapshot.ConnectedSince;
                        DateTimeOffset now = _time.GetUtcNow();
                        if (baseline is not null &&
                            now - baseline.Value >= _options.HealthTimeout &&
                            _snapshot.Health != ClientSessionHealth.Unhealthy)
                        {
                            _snapshot = _snapshot with
                            {
                                Revision = checked(_snapshot.Revision + 1),
                                Health = ClientSessionHealth.Unhealthy,
                                UpdatedAt = now,
                            };
                            AppendLogLocked(
                                ClientSessionLogLevel.Warning,
                                $"No fresh engine stats were received for {_options.HealthTimeout.TotalSeconds:0.#} seconds; engine health is unverified.");
                            changed = true;
                        }
                    }
                }

                if (changed)
                {
                    RaiseChanged();
                }

                if (stop)
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private void HandleOutputLine(EngineSession session, string line)
    {
        string trimmed = line.Trim();
        if (trimmed.Length == 0)
        {
            return;
        }

        if (trimmed.Length > MaxEngineLineLength)
        {
            AddSessionLog(session, ClientSessionLogLevel.Warning, "Ignored an oversized engine output line.");
            return;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(trimmed);
            JsonElement root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("v", out JsonElement versionElement) ||
                versionElement.ValueKind != JsonValueKind.Number ||
                !versionElement.TryGetInt32(out int version) ||
                !root.TryGetProperty("event", out JsonElement eventElement) ||
                eventElement.ValueKind != JsonValueKind.String)
            {
                AddSessionLog(session, ClientSessionLogLevel.Warning, "Ignored malformed engine output line: " + Excerpt(trimmed));
                return;
            }

            if (version != 1)
            {
                AddSessionLog(session, ClientSessionLogLevel.Warning, $"Ignored engine output with unsupported protocol version {version}.");
                return;
            }

            switch (eventElement.GetString())
            {
                case "ready":
                    HandleReadyEvent(session, root);
                    break;
                case "stats":
                    HandleStatsEvent(session, root);
                    break;
                case "health":
                    HandleHealthEvent(session, root);
                    break;
                case "connection":
                    HandleConnectionEvent(session, root);
                    break;
                default:
                    break;
            }
        }
        catch (JsonException)
        {
            AddSessionLog(session, ClientSessionLogLevel.Warning, "Ignored malformed engine output line: " + Excerpt(trimmed));
        }
    }

    private void HandleReadyEvent(EngineSession session, JsonElement root)
    {
        if (!root.TryGetProperty("listen", out JsonElement listenElement) ||
            listenElement.ValueKind != JsonValueKind.String ||
            !TryParseListenEndpoint(listenElement.GetString(), out string host, out int port))
        {
            AddSessionLog(session, ClientSessionLogLevel.Warning, "Ignored ready event with an invalid listen endpoint.");
            return;
        }

        ApplyReady(session, host, port);
    }

    private void ApplyReady(EngineSession session, string host, int port)
    {
        bool changed = false;

        lock (_gate)
        {
            if (!ReferenceEquals(_engine, session) || _snapshot.State != ClientConnectionState.Connecting)
            {
                return;
            }

            ClientTransitionResult connected = _control.MarkConnected(session.Profile);
            if (!connected.Succeeded)
            {
                return;
            }

            var now = _time.GetUtcNow();
            _snapshot = _snapshot with
            {
                Revision = checked(_snapshot.Revision + 1),
                State = ClientConnectionState.Connected,
                ProxyHost = host,
                ProxyPort = port,
                ErrorMessage = null,
                ConnectedSince = now,
                UpdatedAt = now,
                Lifecycle = ClientLifecycleState.EngineReady,
                Health = ClientSessionHealth.Unknown,
                HealthEvidenceAt = null,
            };
            AppendLogLocked(ClientSessionLogLevel.Info, $"Engine ready at {FormatEndpoint(host, port)}.");
            session.StartCompletion.TrySetResult(_snapshot);
            changed = true;
        }

        if (changed)
        {
            RaiseChanged();
        }
    }

    private void HandleStatsEvent(EngineSession session, JsonElement root)
    {
        if (!TryGetNonNegativeInt64(root, "timestampMs", out _) ||
            !TryGetNonNegativeInt64(root, "activeConnections", out long active) ||
            !TryGetNonNegativeInt64(root, "totalConnections", out long total) ||
            !TryGetNonNegativeInt64(root, "bytesUp", out long bytesUp) ||
            !TryGetNonNegativeInt64(root, "bytesDown", out long bytesDown))
        {
            AddSessionLog(session, ClientSessionLogLevel.Warning, "Ignored malformed stats event.");
            return;
        }

        bool changed = false;

        lock (_gate)
        {
            if (!ReferenceEquals(_engine, session) || _snapshot.State != ClientConnectionState.Connected)
            {
                return;
            }

            var now = _time.GetUtcNow();
            _snapshot = _snapshot with
            {
                Revision = checked(_snapshot.Revision + 1),
                ActiveConnections = active,
                TotalConnections = total,
                BytesUp = bytesUp,
                BytesDown = bytesDown,
                LastStatsAt = now,
                UpdatedAt = now,
                // Older engines only emit activity counters. Once an engine reports dedicated peer
                // health, counters keep flowing even when the relay is gone, so they must not revive
                // a healthy verdict.
                Health = session.PeerHealthReported ? _snapshot.Health : ClientSessionHealth.Healthy,
                HealthEvidenceAt = session.PeerHealthReported ? _snapshot.HealthEvidenceAt : now,
                Lifecycle = ClientLifecycleState.EngineReady,
            };
            changed = true;
        }

        if (changed)
        {
            RaiseChanged();
        }
    }

    private void HandleHealthEvent(EngineSession session, JsonElement root)
    {
        if (!root.TryGetProperty("peerReachable", out JsonElement reachable) ||
            reachable.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            AddSessionLog(session, ClientSessionLogLevel.Warning, "Ignored malformed health event.");
            return;
        }

        bool healthy = reachable.GetBoolean();
        bool changed = false;
        lock (_gate)
        {
            if (!ReferenceEquals(_engine, session) || _snapshot.State != ClientConnectionState.Connected)
            {
                return;
            }

            var now = _time.GetUtcNow();
            session.PeerHealthReported = true;
            _snapshot = _snapshot with
            {
                Revision = checked(_snapshot.Revision + 1),
                UpdatedAt = now,
                Health = healthy ? ClientSessionHealth.Healthy : ClientSessionHealth.Unhealthy,
                HealthEvidenceAt = now,
            };
            changed = true;
        }

        if (changed)
        {
            RaiseChanged();
        }
    }

    private void HandleConnectionEvent(EngineSession session, JsonElement root)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_engine, session) || _snapshot.State != ClientConnectionState.Connected)
            {
                return;
            }
        }

        if (!ClientConnectionRowCodec.TryParse(
                root,
                session.Profile.PasswordEnvironmentVariable,
                session.PasswordValue,
                out ClientConnectionRow row))
        {
            AddSessionLog(session, ClientSessionLogLevel.Warning, "Ignored malformed connection event.");
            return;
        }

        bool changed = false;
        lock (_gate)
        {
            if (!ReferenceEquals(_engine, session) || _snapshot.State != ClientConnectionState.Connected)
            {
                return;
            }

            var now = _time.GetUtcNow();
            _snapshot = _snapshot with
            {
                Revision = checked(_snapshot.Revision + 1),
                ConnectionRows = ClientConnectionRowCodec.Apply(
                    _snapshot.ConnectionRows,
                    row,
                    _options.ConnectionCapacity),
                UpdatedAt = now,
            };
            changed = true;
        }

        if (changed)
        {
            RaiseChanged();
        }
    }

    private void FailSession(EngineSession session, string message, string? connectedMessage = null, bool connectingOnly = false)
    {
        bool changed = false;

        lock (_gate)
        {
            if (!ReferenceEquals(_engine, session))
            {
                return;
            }

            ClientConnectionState state = _snapshot.State;
            if (state is not (ClientConnectionState.Connecting or ClientConnectionState.Connected))
            {
                return;
            }

            if (connectingOnly && state != ClientConnectionState.Connecting)
            {
                return;
            }

            string selected = state == ClientConnectionState.Connected && connectedMessage is not null
                ? connectedMessage
                : message;
            string safe = ClientSessionTextRedactor.Redact(
                selected,
                session.Profile.PasswordEnvironmentVariable,
                int.MaxValue,
                session.PasswordValue);
            ClientTransitionResult failed = _control.Fail(safe);
            if (!failed.Succeeded)
            {
                return;
            }

            string errorText = failed.Snapshot.ErrorMessage ?? "Connection failed.";
            var now = _time.GetUtcNow();
            _snapshot = _snapshot with
            {
                Revision = checked(_snapshot.Revision + 1),
                State = ClientConnectionState.Error,
                ProxyHost = null,
                ProxyPort = null,
                ErrorMessage = errorText,
                ConnectedSince = null,
                UpdatedAt = now,
                Lifecycle = ClientLifecycleState.Error,
                Health = ClientSessionHealth.Unknown,
                HealthEvidenceAt = null,
                ConnectionRows = Array.Empty<ClientConnectionRow>(),
            };
            AppendLogLocked(ClientSessionLogLevel.Error, errorText);
            _engine = null;
            BeginCleanupLocked(session, _snapshot);
            changed = true;
        }

        if (changed)
        {
            RaiseChanged();
            StartCleanup(session);
        }
    }

    /// <summary>
    /// Fails the active session from outside the engine (for example when OS system proxy capture cannot
    /// be applied). Publishes <see cref="ClientLifecycleState.Error"/> immediately, clears the endpoint,
    /// marks capture as failed, and stops the engine in the background. Returns the terminal snapshot after
    /// engine cleanup. Cancelling <paramref name="ct"/> cancels only the wait; cleanup continues.
    /// </summary>
    /// <param name="message">User-readable failure description; redacted before publication.</param>
    /// <param name="captureError">Optional capture-specific diagnostic; defaults to <paramref name="message"/>.</param>
    /// <param name="ct">Cancels this caller's wait only.</param>
    /// <returns>The Error snapshot after cleanup, or the current snapshot when no session is active.</returns>
    public async Task<ClientSessionSnapshot> FailAsync(string message, string? captureError = null, CancellationToken ct = default)
    {
        EngineSession? session = null;
        Task<ClientSessionSnapshot>? cleanup = null;
        bool changed = false;

        lock (_gate)
        {
            session = _engine;
            if (session is null || _snapshot.State is not (ClientConnectionState.Connecting or ClientConnectionState.Connected))
            {
                return _snapshot;
            }

            string safe = ClientSessionTextRedactor.Redact(
                message,
                session.Profile.PasswordEnvironmentVariable,
                int.MaxValue,
                session.PasswordValue);
            string safeCapture = captureError is null
                ? safe
                : ClientSessionTextRedactor.Redact(
                    captureError,
                    session.Profile.PasswordEnvironmentVariable,
                    int.MaxValue,
                    session.PasswordValue);
            ClientTransitionResult failed = _control.Fail(safe);
            if (!failed.Succeeded)
            {
                return _snapshot;
            }

            string errorText = failed.Snapshot.ErrorMessage ?? "Connection failed.";
            DateTimeOffset now = _time.GetUtcNow();
            _snapshot = _snapshot with
            {
                Revision = checked(_snapshot.Revision + 1),
                State = ClientConnectionState.Error,
                ProxyHost = null,
                ProxyPort = null,
                ErrorMessage = errorText,
                ConnectedSince = null,
                UpdatedAt = now,
                Lifecycle = ClientLifecycleState.Error,
                CaptureState = ClientCaptureState.Failed,
                CaptureError = safeCapture,
                Health = ClientSessionHealth.Unknown,
                HealthEvidenceAt = null,
                ConnectionRows = Array.Empty<ClientConnectionRow>(),
            };
            AppendLogLocked(ClientSessionLogLevel.Error, errorText);
            _engine = null;
            BeginCleanupLocked(session, _snapshot);
            cleanup = session.CleanupCompletion!.Task;
            changed = true;
        }

        if (!changed)
        {
            return Snapshot;
        }

        RaiseChanged();
        StartCleanup(session!);
        if (cleanup is not null && !cleanup.IsCompleted)
        {
            await cleanup.WaitAsync(ct).ConfigureAwait(false);
        }

        return session!.CompletionSnapshot ?? Snapshot;
    }

    private EngineSession InitiateDisconnectLocked(EngineSession session)
    {
        ClientTransitionResult disconnected = _control.Disconnect();
        if (!disconnected.Succeeded)
        {
            throw new InvalidOperationException($"The client session could not disconnect from state {_snapshot.State}.");
        }

        _snapshot = _snapshot with
        {
            Revision = checked(_snapshot.Revision + 1),
            State = ClientConnectionState.Disconnected,
            Profile = null,
            ProxyHost = null,
            ProxyPort = null,
            ErrorMessage = null,
            ActiveConnections = 0,
            TotalConnections = 0,
            BytesUp = 0,
            BytesDown = 0,
            ConnectedSince = null,
            LastStatsAt = null,
            UpdatedAt = _time.GetUtcNow(),
            Lifecycle = ClientLifecycleState.Stopping,
            CaptureState = ClientCaptureState.Inactive,
            CaptureRoles = SystemProxyEndpointRole.None,
            CaptureError = null,
            Health = ClientSessionHealth.Unknown,
            HealthEvidenceAt = null,
            ConnectionRows = Array.Empty<ClientConnectionRow>(),
        };
        AppendLogLocked(ClientSessionLogLevel.Info, "Stopping engine.");
        _engine = null;
        BeginCleanupLocked(session, _snapshot);
        return session;
    }

    private void ResetToDisconnectedLocked()
    {
        ClientTransitionResult disconnected = _control.Disconnect();
        if (!disconnected.Succeeded)
        {
            throw new InvalidOperationException($"The client session could not disconnect from state {_snapshot.State}.");
        }

        _snapshot = _snapshot with
        {
            Revision = checked(_snapshot.Revision + 1),
            State = ClientConnectionState.Disconnected,
            Profile = null,
            ProxyHost = null,
            ProxyPort = null,
            ErrorMessage = null,
            ActiveConnections = 0,
            TotalConnections = 0,
            BytesUp = 0,
            BytesDown = 0,
            ConnectedSince = null,
            LastStatsAt = null,
            UpdatedAt = _time.GetUtcNow(),
            Lifecycle = ClientLifecycleState.Stopped,
            CaptureState = ClientCaptureState.Inactive,
            CaptureRoles = SystemProxyEndpointRole.None,
            CaptureError = null,
            Health = ClientSessionHealth.Unknown,
            HealthEvidenceAt = null,
            ConnectionRows = Array.Empty<ClientConnectionRow>(),
        };
    }

    private void BeginCleanupLocked(EngineSession session, ClientSessionSnapshot completionSnapshot)
    {
        session.CompletionSnapshot = completionSnapshot;
        session.CleanupCompletion = new TaskCompletionSource<ClientSessionSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingCleanup = session.CleanupCompletion.Task;
        _cleanupSession = session;
    }

    private void StartCleanup(EngineSession session)
    {
        _ = RunCleanupAsync(session);
    }

    private async Task RunCleanupAsync(EngineSession session)
    {
        try
        {
            session.Cancel();

            IClientEngineProcess? process = null;
            try
            {
                process = await session.LaunchSettled.Task.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AddCleanupLog(session, ClientSessionLogLevel.Warning, "Waiting for the engine launch failed: " + ex.Message);
            }

            if (process is not null)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        await process.StopAsync(_options.StopTimeout, CancellationToken.None).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    AddCleanupLog(session, ClientSessionLogLevel.Warning, "Failed to stop the engine process: " + ex.Message);
                }

                try
                {
                    await process.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    AddCleanupLog(session, ClientSessionLogLevel.Warning, "Failed to dispose the engine process: " + ex.Message);
                }
            }

            Task? loops = session.Loops;
            if (loops is not null)
            {
                try
                {
                    await loops.WaitAsync(LoopDrainGrace).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Bounded best-effort drain after cancellation.
                }
            }

            DeleteTempDirectory(session);
        }
        catch (Exception ex)
        {
            try
            {
                AddCleanupLog(session, ClientSessionLogLevel.Warning, "Engine cleanup failed: " + ex.Message);
            }
            catch (Exception)
            {
            }
        }
        finally
        {
            session.PasswordValue = null;
            bool finalizedChanged = false;
            lock (_gate)
            {
                if (ReferenceEquals(_pendingCleanup, session.CleanupCompletion?.Task))
                {
                    if (_snapshot.Lifecycle == ClientLifecycleState.Stopping)
                    {
                        _snapshot = _snapshot with
                        {
                            Revision = checked(_snapshot.Revision + 1),
                            Lifecycle = ClientLifecycleState.Stopped,
                            UpdatedAt = _time.GetUtcNow(),
                        };
                        AppendLogLocked(ClientSessionLogLevel.Info, "Engine stopped.");
                        finalizedChanged = true;
                    }

                    session.CompletionSnapshot = _snapshot;
                    _pendingCleanup = null;
                    _cleanupSession = null;
                }
            }

            if (finalizedChanged)
            {
                RaiseChanged();
            }

            ClientSessionSnapshot completion = session.CompletionSnapshot ?? Snapshot;
            session.StartCompletion.TrySetResult(completion);
            session.CleanupCompletion?.TrySetResult(completion);
        }
    }

    private void AddSessionLog(EngineSession session, ClientSessionLogLevel level, string message)
    {
        string text = ClientSessionTextRedactor.Redact(
            message,
            session.Profile.PasswordEnvironmentVariable,
            _options.MaxLogMessageLength,
            session.PasswordValue);
        if (text.Length == 0)
        {
            return;
        }

        lock (_gate)
        {
            if (!ReferenceEquals(_engine, session))
            {
                return;
            }

            AppendLogLocked(level, text);
        }

        RaiseChanged();
    }

    private void AddCleanupLog(EngineSession session, ClientSessionLogLevel level, string message)
    {
        string text = ClientSessionTextRedactor.Redact(
            message,
            session.Profile.PasswordEnvironmentVariable,
            _options.MaxLogMessageLength,
            session.PasswordValue);
        if (text.Length == 0)
        {
            return;
        }

        lock (_gate)
        {
            AppendLogLocked(level, text);
        }

        RaiseChanged();
    }

    private void AppendLogLocked(ClientSessionLogLevel level, string message)
    {
        var now = _time.GetUtcNow();
        _logs.Enqueue(new ClientSessionLogEntry(now, level, message));
        while (_logs.Count > _options.LogCapacity)
        {
            _logs.Dequeue();
        }

        _snapshot = _snapshot with
        {
            Revision = checked(_snapshot.Revision + 1),
            UpdatedAt = now,
        };
    }

    private void RaiseChanged()
    {
        Action? handlers = Changed;
        if (handlers is null)
        {
            return;
        }

        foreach (Action handler in handlers.GetInvocationList())
        {
            try
            {
                handler();
            }
            catch (Exception)
            {
                // A faulty subscriber must not break engine readers or other subscribers.
            }
        }
    }

    private void ThrowIfDisposed()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
        }
    }

    private static void ValidateOptions(ClientSessionOptions options)
    {
        if (!Enum.IsDefined(options.ProxyProtocol))
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.ProxyProtocol, "ProxyProtocol must be Mixed, HttpOnly or Socks5Only.");
        }

        if (options.ReadyTimeout <= TimeSpan.Zero || options.ReadyTimeout.TotalMilliseconds > uint.MaxValue - 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.ReadyTimeout,
                "ReadyTimeout must be positive and representable by Task.Delay.");
        }

        if (options.HealthTimeout <= TimeSpan.Zero || options.HealthTimeout.TotalMilliseconds > uint.MaxValue - 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.HealthTimeout,
                "HealthTimeout must be positive and representable by Task.Delay.");
        }

        if (options.TimeProvider is null)
        {
            throw new ArgumentException("TimeProvider must not be null.", nameof(options));
        }

        if (options.StopTimeout < TimeSpan.Zero || options.StopTimeout.TotalMilliseconds > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.StopTimeout, "StopTimeout must be non-negative and bounded.");
        }

        if (options.LogCapacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.LogCapacity, "LogCapacity must be positive.");
        }

        if (options.MaxLogMessageLength <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MaxLogMessageLength, "MaxLogMessageLength must be positive.");
        }

        if (options.ConnectionCapacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.ConnectionCapacity, "ConnectionCapacity must be positive.");
        }

        if (options.EngineHost is null)
        {
            throw new ArgumentException("EngineHost must not be null.", nameof(options));
        }

        if (options.TempDirectoryRoot is not null && string.IsNullOrWhiteSpace(options.TempDirectoryRoot))
        {
            throw new ArgumentException("TempDirectoryRoot must not be blank.", nameof(options));
        }
    }

    private static bool TryGetNonNegativeInt64(JsonElement root, string name, out long value)
    {
        value = 0;
        return root.TryGetProperty(name, out JsonElement element) &&
               element.ValueKind == JsonValueKind.Number &&
               element.TryGetInt64(out value) &&
               value >= 0;
    }

    private static bool TryParseListenEndpoint(string? listen, out string host, out int port)
    {
        host = string.Empty;
        port = 0;
        if (string.IsNullOrWhiteSpace(listen))
        {
            return false;
        }

        ReadOnlySpan<char> text = listen.AsSpan().Trim();
        string candidateHost;
        ReadOnlySpan<char> candidatePort;

        if (text[0] == '[')
        {
            int close = text.IndexOf("]:".AsSpan(), StringComparison.Ordinal);
            if (close <= 1)
            {
                return false;
            }

            candidateHost = text.Slice(1, close - 1).ToString();
            candidatePort = text.Slice(close + 2);
        }
        else
        {
            int separator = text.LastIndexOf(':');
            if (separator <= 0 || separator == text.Length - 1)
            {
                return false;
            }

            if (text[..separator].IndexOf(':') >= 0)
            {
                return false;
            }

            candidateHost = text.Slice(0, separator).ToString();
            candidatePort = text.Slice(separator + 1);
        }

        if (candidateHost.Length == 0 ||
            !int.TryParse(candidatePort, NumberStyles.None, CultureInfo.InvariantCulture, out int parsedPort) ||
            parsedPort is < 1 or > 65535)
        {
            return false;
        }

        foreach (char c in candidateHost)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                return false;
            }
        }

        host = candidateHost;
        port = parsedPort;
        return true;
    }

    private static string FormatEndpoint(string host, int port) =>
        host.Contains(':', StringComparison.Ordinal) ? $"[{host}]:{port}" : $"{host}:{port}";

    private static string Excerpt(string text)
    {
        if (text.Length <= EngineLineExcerptLength)
        {
            return text;
        }

        int cut = EngineLineExcerptLength - 1;
        if (char.IsHighSurrogate(text[cut - 1]))
        {
            cut--;
        }

        return string.Concat(text.AsSpan(0, cut), "…");
    }

    private static ClientSessionLogLevel ClassifyStderr(string line)
    {
        if (line.Contains("fatal", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("error", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("exception", StringComparison.OrdinalIgnoreCase))
        {
            return ClientSessionLogLevel.Error;
        }

        if (line.Contains("warn", StringComparison.OrdinalIgnoreCase))
        {
            return ClientSessionLogLevel.Warning;
        }

        return ClientSessionLogLevel.Info;
    }

    private sealed class SessionPasswordException : Exception
    {
        internal SessionPasswordException(string message)
            : base(message)
        {
        }
    }

    private sealed class EngineSession
    {
        private int _canceled;
        private string? _passwordValue;

        internal EngineSession(ClientProfile profile, CancellationToken ownerToken)
        {
            Profile = profile;
            StartCompletion = new TaskCompletionSource<ClientSessionSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            LaunchSettled = new TaskCompletionSource<IClientEngineProcess?>(TaskCreationOptions.RunContinuationsAsynchronously);
            LaunchCts = CancellationTokenSource.CreateLinkedTokenSource(ownerToken);
            SessionCts = new CancellationTokenSource();
        }

        internal ClientProfile Profile { get; }

        internal long Generation { get; set; }

        internal TaskCompletionSource<ClientSessionSnapshot> StartCompletion { get; }

        internal TaskCompletionSource<IClientEngineProcess?> LaunchSettled { get; }

        internal CancellationTokenSource LaunchCts { get; }

        internal CancellationTokenSource SessionCts { get; }

        internal TaskCompletionSource<ClientSessionSnapshot>? CleanupCompletion { get; set; }

        internal ClientSessionSnapshot? CompletionSnapshot { get; set; }

        internal string? TempDirectory { get; set; }

        internal string? ProfilePath { get; set; }

        internal Task? Loops { get; set; }

        internal string? PasswordValue
        {
            get => Volatile.Read(ref _passwordValue);
            set => Volatile.Write(ref _passwordValue, value);
        }

        internal bool PeerHealthReported { get; set; }

        internal void Cancel()
        {
            if (Interlocked.Exchange(ref _canceled, 1) != 0)
            {
                return;
            }

            try
            {
                SessionCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            try
            {
                LaunchCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }
}
