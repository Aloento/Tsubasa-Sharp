namespace TsubasaSharp.Client.Core;

/// <summary>
/// Owns the client engine session together with OS system-proxy capture. Commands that start, stop,
/// apply, restore, or dispose capture are serialized. The engine must be ready before capture is
/// applied, and capture failure always fails closed: the proxy is restored, the engine is stopped,
/// and the session enters <see cref="ClientLifecycleState.Error"/> without ever reporting Running.
/// </summary>
/// <remarks>
/// <para>
/// Lifecycle semantics: <see cref="ClientLifecycleState.EngineReady"/> is a ready local engine with no
/// traffic capture. Running requires active capture, HTTP+HTTPS role coverage, and fresh engine health
/// evidence (a recent stats event after ready). Incomplete roles or missing health evidence yields
/// Degraded; stale health with active capture yields Blocked. A local SOCKS-only endpoint is never
/// protected. The desktop capture adapter advertises HTTP, HTTPS and SOCKS roles for the mixed
/// listener; any third-party adapter must still report roles that actually match its endpoint.
/// </para>
/// <para>
/// Capture mode is explicit opt-in: <see cref="SetSystemProxyEnabledAsync"/> while stopped arms system
/// proxy capture for the next start; while the engine is ready it applies capture immediately. Stop
/// restores the OS proxy and keeps the armed preference. Explicit disable clears the preference before
/// restoring, so a failed restore retains the ledger for retry but never re-arms capture on the next
/// start. Error, unexpected engine exit, and dispose
/// restore it as well and retain the backend restore ledger when restoration cannot be confirmed.
/// </para>
/// </remarks>
public sealed class ClientSessionCoordinator : IAsyncDisposable
{
    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ClientSessionController _controller;
    private readonly ClientSessionOptions _options;
    private readonly ISystemProxyCapture? _proxy;
    private readonly TimeProvider _time;
    private ClientSessionSnapshot _snapshot;
    private bool _disposed;
    private bool _recoveryDone;
    private ClientCaptureMode _preferredCaptureMode;
    private ClientCaptureState _captureState = ClientCaptureState.Inactive;
    private SystemProxyEndpointRole _captureRoles = SystemProxyEndpointRole.None;
    private string? _captureError;
    private SystemProxyCaptureFailure _lastCaptureFailure = SystemProxyCaptureFailure.None;
    private bool _proxyApplied;
    private long _revision;
    private bool _restoreScheduled;
    private TaskCompletionSource? _disposeCompletion;

    /// <summary>Raised after a composed snapshot mutation, never while holding the coordinator gate.</summary>
    public event Action? Changed;

    /// <summary>Creates a coordinator around a new engine controller and an optional OS proxy capture adapter.</summary>
    /// <param name="sessionOptions">Engine, timeout, log, and time-provider options.</param>
    /// <param name="systemProxy">OS system proxy adapter; null means system proxy capture is unavailable.</param>
    /// <param name="initialCaptureMode">
    /// Initial capture preference. Only <see cref="ClientCaptureMode.None"/> and
    /// <see cref="ClientCaptureMode.SystemProxy"/> are accepted. TUN capture is composed outside this coordinator
    /// by the GUI capture service and the mobile session services.
    /// </param>
    public ClientSessionCoordinator(
        ClientSessionOptions? sessionOptions = null,
        ISystemProxyCapture? systemProxy = null,
        ClientCaptureMode initialCaptureMode = ClientCaptureMode.None)
    {
        ClientSessionOptions options = sessionOptions ?? new ClientSessionOptions();
        _options = options;
        _controller = new ClientSessionController(options);
        _proxy = systemProxy;
        _time = options.TimeProvider ?? TimeProvider.System;
        _preferredCaptureMode = initialCaptureMode == ClientCaptureMode.SystemProxy
            ? ClientCaptureMode.SystemProxy
            : ClientCaptureMode.None;
        _snapshot = ComposeLocked(_controller.Snapshot);
        _controller.Changed += OnControllerChanged;
    }

    /// <summary>Latest composed immutable snapshot.</summary>
    public ClientSessionSnapshot Snapshot
    {
        get
        {
            lock (_stateLock)
            {
                return _snapshot;
            }
        }
    }

    /// <summary>Bounded copy of the engine session log, oldest entry first.</summary>
    public IReadOnlyList<ClientSessionLogEntry> Logs => _controller.Logs;

    /// <summary>True when an OS proxy capture adapter is available in this build/platform.</summary>
    public bool IsSystemProxySupported => _proxy is { IsSupported: true };

    /// <summary>OS proxy roles the capture adapter can program correctly for the current engine.</summary>
    public SystemProxyEndpointRole SupportedProxyRoles => _proxy?.SupportedRoles ?? SystemProxyEndpointRole.None;

    /// <summary>Starts the engine, then applies armed system proxy capture once the engine is ready.</summary>
    /// <param name="profile">Profile to validate and launch.</param>
    /// <param name="ct">
    /// Cancels gate wait or engine startup. Cancellation while capture is being applied triggers fail-closed
    /// restoration and engine stop before <see cref="OperationCanceledException"/> is thrown.
    /// </param>
    public async Task<ClientSessionSnapshot> StartAsync(ClientProfile profile, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        profile.Validate();
        ct.ThrowIfCancellationRequested();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (!await EnsureRecoveryLockedAsync(ct).ConfigureAwait(false))
            {
                return Snapshot;
            }

            return await StartCoreLockedAsync(profile, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Restores OS proxy capture first, then stops the engine. Keeps the armed capture preference for
    /// the next start. If restoration cannot be confirmed, the engine is still stopped and the resulting
    /// snapshot is Error while the backend retains its restore ledger. Cancellation cancels only the wait.
    /// </summary>
    public async Task<ClientSessionSnapshot> StopAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsDisposed)
            {
                return Snapshot;
            }

            return await StopCoreLockedAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Stops the current session, then starts the requested profile under the same serialization.</summary>
    public async Task<ClientSessionSnapshot> RestartAsync(ClientProfile profile, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        profile.Validate();
        ct.ThrowIfCancellationRequested();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            ClientSessionSnapshot stopped = await StopCoreLockedAsync(ct).ConfigureAwait(false);
            if (stopped.Lifecycle == ClientLifecycleState.Error)
            {
                // Restoration failed; do not start another engine while the OS state is uncertain.
                return stopped;
            }

            if (!await EnsureRecoveryLockedAsync(ct).ConfigureAwait(false))
            {
                return Snapshot;
            }

            return await StartCoreLockedAsync(profile, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Arms or disarms system proxy capture. While stopped, enabling arms capture for the next start and
    /// disabling simply disarms it. While the engine is ready, enabling applies the OS proxy immediately
    /// and disabling restores it. Returning a failed result never leaves the session Running.
    /// </summary>
    public async Task<ClientCaptureControlResult> SetSystemProxyEnabledAsync(bool enabled, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (!enabled)
            {
                // Disabling is an explicit user intent. Clear the armed preference before
                // attempting restoration so a failed restore cannot re-enable capture on a
                // later Start. The backend ledger still drives Stop/Dispose recovery.
                lock (_stateLock)
                {
                    _preferredCaptureMode = ClientCaptureMode.None;
                }
            }
            if (enabled && (_proxy is null || !_proxy.IsSupported))
            {
                return new ClientCaptureControlResult(
                    false,
                    _captureState,
                    "System proxy capture is not supported in this build or on this platform.",
                    SystemProxyCaptureFailure.Unsupported);
            }

            if (!await EnsureRecoveryLockedAsync(ct).ConfigureAwait(false))
            {
                return new ClientCaptureControlResult(
                    false,
                    _captureState,
                    _captureError ?? "Could not recover the system proxy from a previous run.",
                    _lastCaptureFailure == SystemProxyCaptureFailure.None
                        ? SystemProxyCaptureFailure.Unknown
                        : _lastCaptureFailure);
            }

            if (enabled)
            {
                ClientSessionSnapshot engine = _controller.Snapshot;
                lock (_stateLock)
                {
                    _preferredCaptureMode = ClientCaptureMode.SystemProxy;
                    if (_captureState == ClientCaptureState.Failed && engine.State != ClientConnectionState.Connected)
                    {
                        _captureState = ClientCaptureState.Inactive;
                        _captureError = null;
                        _lastCaptureFailure = SystemProxyCaptureFailure.None;
                    }
                }

                PublishSnapshot();

                if (engine.State == ClientConnectionState.Connected && engine.Lifecycle == ClientLifecycleState.EngineReady)
                {
                    if (_captureState != ClientCaptureState.Active)
                    {
                        ClientSessionSnapshot result = await ApplySystemProxyCoreLockedAsync(engine, ct).ConfigureAwait(false);
                        bool succeeded = result.Lifecycle != ClientLifecycleState.Error && _captureState != ClientCaptureState.Failed;
                        return new ClientCaptureControlResult(
                            succeeded,
                            _captureState,
                            succeeded ? null : (_captureError ?? result.ErrorMessage),
                            succeeded
                                ? SystemProxyCaptureFailure.None
                                : (_lastCaptureFailure == SystemProxyCaptureFailure.None
                                    ? SystemProxyCaptureFailure.Unknown
                                    : _lastCaptureFailure));
                    }
                }

                return new ClientCaptureControlResult(true, _captureState, null);
            }

            bool mayOwnProxy;
            lock (_stateLock)
            {
                mayOwnProxy = _proxyApplied || _captureState is
                    ClientCaptureState.Active or ClientCaptureState.Applying or ClientCaptureState.Failed or ClientCaptureState.Restoring;
            }

            if (mayOwnProxy)
            {
                SystemProxyCaptureResult restore = await RestoreProxyCoreLockedAsync().ConfigureAwait(false);
                if (!restore.Succeeded)
                {
                    string message = _captureError ?? "Could not restore the system proxy settings.";
                    await _controller.FailAsync(message, message, CancellationToken.None).ConfigureAwait(false);
                    PublishSnapshot();
                    return new ClientCaptureControlResult(
                        false,
                        _captureState,
                        message,
                        restore.Failure == SystemProxyCaptureFailure.None
                            ? SystemProxyCaptureFailure.RestoreFailed
                            : restore.Failure);
                }
            }

            lock (_stateLock)
            {
                _preferredCaptureMode = ClientCaptureMode.None;
                _captureState = ClientCaptureState.Inactive;
                _captureRoles = SystemProxyEndpointRole.None;
                _captureError = null;
                _lastCaptureFailure = SystemProxyCaptureFailure.None;
            }

            PublishSnapshot();
            return new ClientCaptureControlResult(_captureState != ClientCaptureState.Failed, _captureState, _captureError);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Clears the retained engine session log.</summary>
    public ClientSessionSnapshot ClearLogs()
    {
        _controller.ClearLogs();
        return Snapshot;
    }

    /// <summary>
    /// Restores OS proxy settings when this coordinator may have applied them, stops the engine, and
    /// disposes the controller. Repeated and concurrent calls wait for the same cleanup.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        TaskCompletionSource? owned = null;
        Task wait;
        lock (_stateLock)
        {
            if (_disposeCompletion is null)
            {
                _disposed = true;
                owned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _disposeCompletion = owned;
                wait = owned.Task;
            }
            else
            {
                wait = _disposeCompletion.Task;
            }
        }

        if (owned is not null)
        {
            _ = DisposeCoreAsync(owned);
        }

        return new ValueTask(wait);
    }

    private async Task DisposeCoreAsync(TaskCompletionSource completion)
    {
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_proxy is { IsSupported: true })
                {
                    // Unconditional restore is safe: the adapter treats a missing ledger as success and
                    // also recovers a ledger left by an earlier run whose owner did not exit cleanly.
                    await RestoreProxyCoreLockedAsync().ConfigureAwait(false);
                }

                await _controller.DisposeAsync().ConfigureAwait(false);
                _controller.Changed -= OnControllerChanged;
                PublishSnapshot();
                completion.TrySetResult();
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
        }
    }

    private async Task<ClientSessionSnapshot> StartCoreLockedAsync(ClientProfile profile, CancellationToken ct)
    {
        ClientSessionSnapshot before = _controller.Snapshot;
        if (before.State is ClientConnectionState.Disconnected or ClientConnectionState.Error)
        {
            // A previous error, crash, or failed restore may still own the OS proxy. Confirm restoration
            // before starting another engine; if it cannot be confirmed, keep the session failed closed.
            bool restoreNeeded;
            lock (_stateLock)
            {
                restoreNeeded = _proxy is { IsSupported: true } &&
                    (_proxyApplied || _captureState is
                        ClientCaptureState.Active or ClientCaptureState.Applying or ClientCaptureState.Failed or ClientCaptureState.Restoring);
            }

            if (restoreNeeded)
            {
                SystemProxyCaptureResult restore = await RestoreProxyCoreLockedAsync().ConfigureAwait(false);
                if (!restore.Succeeded)
                {
                    PublishSnapshot();
                    return Snapshot;
                }
            }

            lock (_stateLock)
            {
                _captureState = ClientCaptureState.Inactive;
                _captureRoles = SystemProxyEndpointRole.None;
                _captureError = null;
                _lastCaptureFailure = SystemProxyCaptureFailure.None;
                _proxyApplied = false;
            }
        }

        ClientSessionSnapshot engine = await _controller.StartAsync(profile, ct).ConfigureAwait(false);
        if (engine.State != ClientConnectionState.Connected)
        {
            PublishSnapshot();
            return Snapshot;
        }

        if (_preferredCaptureMode != ClientCaptureMode.SystemProxy)
        {
            PublishSnapshot();
            return Snapshot;
        }

        if (_captureState == ClientCaptureState.Active && Snapshot.SessionGeneration == engine.SessionGeneration)
        {
            return Snapshot;
        }

        return await ApplySystemProxyCoreLockedAsync(engine, ct).ConfigureAwait(false);
    }

    private async Task<ClientSessionSnapshot> ApplySystemProxyCoreLockedAsync(ClientSessionSnapshot engine, CancellationToken ct)
    {
        if (_proxy is null || !_proxy.IsSupported)
        {
            const string unsupported = "System proxy capture is not supported in this build or on this platform.";
            lock (_stateLock)
            {
                _captureState = ClientCaptureState.Failed;
                _captureError = unsupported;
                _lastCaptureFailure = SystemProxyCaptureFailure.Unsupported;
            }

            await _controller.FailAsync(unsupported, unsupported, CancellationToken.None).ConfigureAwait(false);
            PublishSnapshot();
            return Snapshot;
        }

        string? protocolMismatch;
        try
        {
            ClientProxyProtocol protocol = _options.ProxyProtocolProvider?.Invoke() ?? _options.ProxyProtocol;
            protocolMismatch = ClientProxyProtocolRules.ValidateSystemProxy(protocol, _proxy.SupportedRoles);
        }
        catch (Exception)
        {
            protocolMismatch = "The selected local proxy protocol could not be resolved.";
        }

        if (protocolMismatch is not null)
        {
            // Do not touch the OS proxy on a configuration the listener cannot honour. The controller
            // has already launched the engine; fail the session so callers never observe Running.
            lock (_stateLock)
            {
                _captureState = ClientCaptureState.Failed;
                _captureError = protocolMismatch;
                _lastCaptureFailure = SystemProxyCaptureFailure.Unsupported;
            }

            await _controller.FailAsync(protocolMismatch, protocolMismatch, CancellationToken.None).ConfigureAwait(false);
            PublishSnapshot();
            return Snapshot;
        }

        long generation = engine.SessionGeneration;
        string host = engine.ProxyHost!;
        int port = engine.ProxyPort!.Value;
        lock (_stateLock)
        {
            _captureState = ClientCaptureState.Applying;
            _captureRoles = SystemProxyEndpointRole.None;
            _captureError = null;
            _lastCaptureFailure = SystemProxyCaptureFailure.None;
            _proxyApplied = false;
        }

        PublishSnapshot();

        SystemProxyCaptureResult apply;
        try
        {
            apply = await _proxy.ApplyAsync(host, port, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            apply = SystemProxyCaptureResult.Fail(SystemProxyCaptureFailure.Unknown, ex.Message);
        }

        bool callerCanceled = ct.IsCancellationRequested;
        ClientSessionSnapshot latest = _controller.Snapshot;
        bool sameReadySession = latest.State == ClientConnectionState.Connected &&
            latest.SessionGeneration == generation &&
            latest.Lifecycle == ClientLifecycleState.EngineReady;

        if (apply.Succeeded && !callerCanceled && sameReadySession)
        {
            lock (_stateLock)
            {
                _proxyApplied = true;
                _captureState = ClientCaptureState.Active;
                _captureRoles = _proxy.SupportedRoles;
                _captureError = null;
                _lastCaptureFailure = SystemProxyCaptureFailure.None;
            }

            PublishSnapshot();
            return Snapshot;
        }

        SystemProxyCaptureFailure primaryFailure = apply.Succeeded
            ? (callerCanceled ? SystemProxyCaptureFailure.None : SystemProxyCaptureFailure.ApplyFailed)
            : apply.Failure;
        string primaryMessage = apply.Succeeded
            ? (callerCanceled
                ? "Starting the session was canceled while applying the system proxy."
                : "The engine stopped before the system proxy could be activated.")
            : "Could not apply the system proxy: " + (apply.Detail ?? apply.Failure.ToString());

        // If apply reported success it may have changed the OS; if it failed, the backend may still
        // have retained a ledger after a failed automatic rollback. Restore in both cases.
        // Even a failed apply may have partially changed settings or left a ledger behind. The restore
        // adapter treats a missing ledger as success, so always attempt restoration here.
        lock (_stateLock)
        {
            _proxyApplied = true;
        }

        SystemProxyCaptureResult restore = await RestoreProxyCoreLockedAsync().ConfigureAwait(false);
        string message = primaryMessage;
        if (!restore.Succeeded)
        {
            message += " Restoring the original system proxy settings also failed; the restore ledger was kept for recovery."
                + (string.IsNullOrWhiteSpace(restore.Detail) ? string.Empty : " " + restore.Detail);
        }

        lock (_stateLock)
        {
            _captureState = ClientCaptureState.Failed;
            _captureError = message;
            _lastCaptureFailure = primaryFailure == SystemProxyCaptureFailure.None
                ? SystemProxyCaptureFailure.Unknown
                : primaryFailure;
        }

        await _controller.FailAsync(message, message, CancellationToken.None).ConfigureAwait(false);
        PublishSnapshot();

        if (callerCanceled)
        {
            throw new OperationCanceledException("Starting the client session was canceled while applying the system proxy.", ct);
        }

        return Snapshot;
    }

    private async Task<SystemProxyCaptureResult> RestoreProxyCoreLockedAsync()
    {
        if (_proxy is null || !_proxy.IsSupported)
        {
            lock (_stateLock)
            {
                _proxyApplied = false;
                _captureState = ClientCaptureState.Inactive;
                _captureRoles = SystemProxyEndpointRole.None;
            }

            PublishSnapshot();
            return SystemProxyCaptureResult.Success;
        }

        lock (_stateLock)
        {
            _captureState = ClientCaptureState.Restoring;
            _captureError = null;
        }

        PublishSnapshot();

        SystemProxyCaptureResult restore;
        try
        {
            restore = await _proxy.RestoreAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            restore = SystemProxyCaptureResult.Fail(SystemProxyCaptureFailure.Unknown, ex.Message);
        }

        lock (_stateLock)
        {
            if (restore.Succeeded)
            {
                _proxyApplied = false;
                _captureState = ClientCaptureState.Inactive;
                _captureRoles = SystemProxyEndpointRole.None;
                _captureError = null;
                _lastCaptureFailure = SystemProxyCaptureFailure.None;
            }
            else
            {
                // Keep _proxyApplied true when it may still be set so Stop/Dispose retry restoration.
                _captureState = ClientCaptureState.Failed;
                _captureError = "Could not restore the system proxy settings: " + (restore.Detail ?? restore.Failure.ToString());
                _lastCaptureFailure = restore.Failure == SystemProxyCaptureFailure.None
                    ? SystemProxyCaptureFailure.RestoreFailed
                    : restore.Failure;
            }
        }

        PublishSnapshot();
        return restore;
    }

    private async Task<bool> EnsureRecoveryLockedAsync(CancellationToken ct)
    {
        if (_recoveryDone || _proxy is null || !_proxy.IsSupported)
        {
            _recoveryDone = true;
            return true;
        }

        SystemProxyCaptureResult result;
        try
        {
            result = await _proxy.RecoverAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            result = SystemProxyCaptureResult.Fail(SystemProxyCaptureFailure.Unknown, ex.Message);
        }

        if (result.Succeeded)
        {
            _recoveryDone = true;
            return true;
        }

        lock (_stateLock)
        {
            _captureState = ClientCaptureState.Failed;
            _captureError = "Could not recover the system proxy from a previous run: " + (result.Detail ?? result.Failure.ToString());
            _lastCaptureFailure = result.Failure == SystemProxyCaptureFailure.None
                ? SystemProxyCaptureFailure.Unknown
                : result.Failure;
        }

        PublishSnapshot();
        return false;
    }

    private async Task<ClientSessionSnapshot> StopCoreLockedAsync(CancellationToken ct)
    {
        bool restoreNeeded;
        lock (_stateLock)
        {
            restoreNeeded = _proxy is { IsSupported: true } &&
                (_proxyApplied || _captureState is ClientCaptureState.Active or ClientCaptureState.Applying or ClientCaptureState.Failed);
        }

        if (restoreNeeded)
        {
            SystemProxyCaptureResult restore = await RestoreProxyCoreLockedAsync().ConfigureAwait(false);
            if (!restore.Succeeded)
            {
                // Fail closed: still stop the engine, then surface Error with the restore diagnostic.
                await _controller.StopAsync(CancellationToken.None).ConfigureAwait(false);
                PublishSnapshot();
                return Snapshot;
            }
        }

        ClientSessionSnapshot stopped;
        try
        {
            stopped = await _controller.StopAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            PublishSnapshot();
            throw;
        }

        lock (_stateLock)
        {
            if (_captureState != ClientCaptureState.Failed)
            {
                _captureState = ClientCaptureState.Inactive;
                _captureRoles = SystemProxyEndpointRole.None;
                _captureError = null;
                _lastCaptureFailure = SystemProxyCaptureFailure.None;
            }
        }

        PublishSnapshot();
        // Return the composed snapshot: the controller's raw result has no capture preference
        // (CaptureMode) or coordinator revision, which would contradict the published state.
        return Snapshot;
    }

    private void OnControllerChanged()
    {
        ClientSessionSnapshot engine = _controller.Snapshot;
        Action? handlers;
        bool scheduleRestore = false;
        lock (_stateLock)
        {
            _snapshot = ComposeLocked(engine);
            handlers = Changed;
            scheduleRestore = engine.State == ClientConnectionState.Error &&
                (_proxyApplied || _captureState is ClientCaptureState.Active or ClientCaptureState.Applying);
        }

        InvokeChanged(handlers);

        if (scheduleRestore)
        {
            ScheduleRestoreAfterFailure();
        }
    }

    private void ScheduleRestoreAfterFailure()
    {
        lock (_stateLock)
        {
            if (_restoreScheduled)
            {
                return;
            }

            _restoreScheduled = true;
        }

        _ = Task.Run(RestoreAfterFailureAsync);
    }

    private async Task RestoreAfterFailureAsync()
    {
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                bool needRestore;
                lock (_stateLock)
                {
                    needRestore = _controller.Snapshot.State == ClientConnectionState.Error &&
                        (_proxyApplied || _captureState is ClientCaptureState.Active or ClientCaptureState.Applying);
                }

                if (needRestore)
                {
                    await RestoreProxyCoreLockedAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (Exception)
        {
            // Restoration failures are recorded in the snapshot; a background fault must not escape.
        }
        finally
        {
            lock (_stateLock)
            {
                _restoreScheduled = false;
            }
        }
    }

    private void PublishSnapshot()
    {
        Action? handlers;
        lock (_stateLock)
        {
            _snapshot = ComposeLocked(_controller.Snapshot);
            handlers = Changed;
        }

        InvokeChanged(handlers);
    }

    private ClientSessionSnapshot ComposeLocked(ClientSessionSnapshot engine)
    {
        ClientLifecycleState lifecycle = DeriveLifecycle(engine);
        string? error = engine.ErrorMessage;
        if (_captureState == ClientCaptureState.Failed &&
            !string.IsNullOrWhiteSpace(_captureError) &&
            !string.Equals(error, _captureError, StringComparison.Ordinal) &&
            error?.Contains(_captureError, StringComparison.Ordinal) != true)
        {
            error = string.IsNullOrWhiteSpace(error) ? _captureError : error + " " + _captureError;
        }

        return engine with
        {
            Revision = checked(++_revision),
            UpdatedAt = _time.GetUtcNow(),
            Lifecycle = lifecycle,
            CaptureMode = _preferredCaptureMode,
            CaptureState = _captureState,
            CaptureRoles = _captureRoles,
            CaptureError = _captureError,
            ErrorMessage = error,
        };
    }

    private ClientLifecycleState DeriveLifecycle(ClientSessionSnapshot engine)
    {
        if (engine.State == ClientConnectionState.Error ||
            engine.Lifecycle == ClientLifecycleState.Error ||
            _captureState == ClientCaptureState.Failed)
        {
            return ClientLifecycleState.Error;
        }

        if (engine.Lifecycle == ClientLifecycleState.Stopping || _captureState == ClientCaptureState.Restoring)
        {
            return ClientLifecycleState.Stopping;
        }

        if (engine.State == ClientConnectionState.Disconnected || engine.Lifecycle == ClientLifecycleState.Stopped)
        {
            return ClientLifecycleState.Stopped;
        }

        if (engine.State == ClientConnectionState.Connecting || engine.Lifecycle == ClientLifecycleState.Starting)
        {
            return ClientLifecycleState.Starting;
        }

        return _captureState switch
        {
            ClientCaptureState.Applying => ClientLifecycleState.Starting,
            ClientCaptureState.Active => engine.Health == ClientSessionHealth.Unhealthy
                ? ClientLifecycleState.Blocked
                : engine.Health == ClientSessionHealth.Healthy && SystemProxyRoleSet.CoversRequired(_captureRoles)
                    ? ClientLifecycleState.Running
                    : ClientLifecycleState.Degraded,
            _ => ClientLifecycleState.EngineReady,
        };
    }

    private static void InvokeChanged(Action? handlers)
    {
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
                // Subscribers must not break engine readers or coordinator cleanup.
            }
        }
    }

    private bool IsDisposed
    {
        get
        {
            lock (_stateLock)
            {
                return _disposed;
            }
        }
    }

    private void ThrowIfDisposed()
    {
        if (IsDisposed)
        {
            throw new ObjectDisposedException(nameof(ClientSessionCoordinator));
        }
    }
}
