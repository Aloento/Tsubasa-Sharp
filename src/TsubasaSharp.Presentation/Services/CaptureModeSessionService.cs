#if !ANDROID && !IOS
using System.Runtime.InteropServices;
using TsubasaSharp.Client.Core;

namespace TsubasaSharp.Presentation;

/// <summary>
/// Desktop capture-mode router. TUN (the fresh-install default on Windows, Linux and macOS) is served by a <see cref="DesktopTunSessionService"/> child
/// process; system proxy and no-capture sessions keep using the coordinator-backed service. The choice and the
/// TUN options are persisted through <see cref="ICapturePreferencesStore"/> and survive restarts. Capture mode
/// or options can only change while no session is connecting or connected. Starting a TUN session without
/// elevation returns the TUN backend's informative error snapshot instead of launching a child. An existing but
/// unreadable or invalid capture.json fails closed instead of launching with the platform's plaintext defaults;
/// explicitly saving valid settings replaces the file and clears that guard.
/// </summary>
public sealed class CaptureModeSessionService : IClientSessionService, ISystemProxySessionControl, ICaptureModeSessionControl, ITunSessionStatusSource, IAsyncDisposable
{
    /// <summary>Stable error used when capture refuses to launch from an unreadable or invalid stored configuration.</summary>
    public const string InvalidStoredPreferencesMessage =
        "Saved capture preferences could not be read or are invalid. No capture was started. Open Settings, review the capture options, and save them to replace the stored file.";

    private readonly IClientSessionService _proxySession;
    private readonly ISystemProxySessionControl _proxyControl;
    private readonly IClientSessionService _tunSession;
    private readonly ICapturePreferencesStore _store;
    private readonly ICaptureElevationService? _elevation;
    private readonly Action<Action> _dispatch;
    private readonly Action? _onElevationHandoffCompleted;
    private readonly object _elevationGate = new();
    private Task<ElevationRequestResult>? _pendingElevation;
    private readonly OSPlatform _platform;
    private readonly SemaphoreSlim _mutationGate = new(1, 1);
    private readonly object _stateLock = new();
    private readonly TimeProvider _time;
    private CapturePreferences _preferences;
    private bool _invalidPersistedPreferences;
    private ClientCaptureMode? _activeMode;
    private ClientSessionSnapshot _snapshot;
    private long _revision;
    private long _proxyObservedRevision = long.MinValue;
    private long _tunObservedRevision = long.MinValue;
    private bool _disposed;

    public CaptureModeSessionService(
        IClientSessionService proxySession,
        ISystemProxySessionControl proxyControl,
        IClientSessionService tunSession,
        ICapturePreferencesStore store,
        ICaptureElevationService? elevation = null,
        Action<Action>? dispatch = null,
        TimeProvider? timeProvider = null,
        OSPlatform? platform = null,
        Action? onElevationHandoffCompleted = null)
    {
        ArgumentNullException.ThrowIfNull(proxySession);
        ArgumentNullException.ThrowIfNull(proxyControl);
        ArgumentNullException.ThrowIfNull(tunSession);
        ArgumentNullException.ThrowIfNull(store);
        _proxySession = proxySession;
        _proxyControl = proxyControl;
        _tunSession = tunSession;
        _store = store;
        _elevation = elevation;
        _dispatch = dispatch ?? (static action => action());
        _onElevationHandoffCompleted = onElevationHandoffCompleted;
        _time = timeProvider ?? TimeProvider.System;
        _platform = platform ?? CapturePreferences.CurrentPlatform;

        CapturePreferences loaded = CapturePreferences.DefaultForPlatform(_platform);
        bool invalidStored = false;
        try
        {
            CapturePreferencesLoadResult stored = store.LoadWithStatus();
            if (stored.Status == CapturePreferencesLoadStatus.Invalid) invalidStored = true;
            // A missing (or invalid) store has no user choices to preserve. Keep the defaults
            // built for this service's platform instead of the store's host-platform default, so
            // a fresh macOS session gets the macOS interface name even when the platform is injected.
            if (stored.Status == CapturePreferencesLoadStatus.Valid && stored.Preferences is not null)
                loaded = stored.Preferences.NormalizeForPlatform(_platform);
        }
        catch (Exception)
        {
            // A store returning unusable data must not degrade to plaintext capture. Refuse launches
            // until an explicit save replaces the stored file.
            invalidStored = true;
            loaded = CapturePreferences.DefaultForPlatform(_platform);
        }
        _preferences = loaded;
        _invalidPersistedPreferences = invalidStored;
        _snapshot = CreateIdle(loaded.Mode, revision: 0);
        _proxySession.Changed += OnBackendChanged;
        _tunSession.Changed += OnBackendChanged;
    }

    public event EventHandler? Changed;

    public ClientSessionSnapshot Snapshot
    {
        get
        {
            lock (_stateLock) return _snapshot;
        }
    }

    public IReadOnlyList<ClientSessionLogEntry> Logs
    {
        get
        {
            lock (_stateLock) return ServiceFor(_activeMode ?? _preferences.Mode).Logs;
        }
    }

    /// <summary>Negotiated interface facts from the desktop TUN backend while a Layer 3 session is connected.</summary>
    public TunSessionStatus? TunStatus => (_tunSession as ITunSessionStatusSource)?.TunStatus;

    public CapturePreferences Preferences
    {
        get
        {
            lock (_stateLock) return _preferences;
        }
    }

    public bool IsElevated => _elevation?.IsElevated ?? false;

    public bool IsSystemProxySupported => _proxyControl.IsSystemProxySupported;

    public SystemProxyEndpointRole SupportedProxyRoles => _proxyControl.SupportedProxyRoles;

    /// <summary>
    /// Capabilities for the protocol selector. Local-only capture supports every role and TUN ignores the
    /// selector. System capture needs an available backend whose real roles can honour the chosen listener.
    /// </summary>
    public bool IsProxyProtocolSupported(ClientProxyProtocol protocol, ClientCaptureMode mode)
    {
        if (!CapturePreferences.IsProxyProtocolSupported(protocol, mode, _platform)) return false;
        if (mode != ClientCaptureMode.SystemProxy) return true;
        if (!_proxyControl.IsSystemProxySupported) return false;
        return ClientProxyProtocolRules.ValidateSystemProxy(protocol, _proxyControl.SupportedProxyRoles) is null;
    }

    public bool IsTunSupported => CapturePreferences.IsModeSupported(ClientCaptureMode.Tun, _platform);

    public bool HasInvalidStoredPreferences
    {
        get
        {
            lock (_stateLock) return _invalidPersistedPreferences;
        }
    }

    public Task<ClientSessionSnapshot> StartAsync(ClientProfile profile, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return StartGuardedAsync(profile, ct);
    }

    private async Task<ClientSessionSnapshot> StartGuardedAsync(ClientProfile profile, CancellationToken ct)
    {
        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await StartCoreAsync(profile, ct).ConfigureAwait(false);
        }
        finally
        {
            _mutationGate.Release();
        }
    }

    private Task<ClientSessionSnapshot> StartCoreAsync(ClientProfile profile, CancellationToken ct)
    {
        ClientCaptureMode mode;
        ClientSessionSnapshot? refused = null;
        lock (_stateLock)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(CaptureModeSessionService));
            mode = _preferences.Mode;
            if (_invalidPersistedPreferences)
            {
                _activeMode = null;
                _snapshot = CreateInvalidPreferencesFailure(profile, NextRevisionLocked());
                refused = _snapshot;
            }
            else
            {
                _activeMode = mode;
                PublishBackendSnapshotLocked(mode, ServiceFor(mode).Snapshot);
            }
        }
        RaiseChanged();
        if (refused is not null) return Task.FromResult(refused);
        return StartAndPublishAsync(mode, profile, ct);
    }

    private async Task<ClientSessionSnapshot> StartAndPublishAsync(ClientCaptureMode mode, ClientProfile profile, CancellationToken ct)
    {
        ClientSessionSnapshot backendResult = await ServiceFor(mode).StartAsync(profile, ct).ConfigureAwait(false);
        ClientSessionSnapshot result;
        bool publish = false;
        lock (_stateLock)
        {
            if (_activeMode == mode)
            {
                PublishResolvedResultLocked(mode, backendResult);
                publish = true;
            }
            result = _snapshot;
        }
        if (publish) RaiseChanged();
        return result;
    }

    public async Task<ClientSessionSnapshot> StopAsync(CancellationToken ct = default)
    {
        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ClientCaptureMode mode;
            lock (_stateLock)
            {
                if (_disposed) return _snapshot;
                mode = _activeMode ?? _preferences.Mode;
            }
            ClientSessionSnapshot backendResult = await ServiceFor(mode).StopAsync(ct).ConfigureAwait(false);
            ClientSessionSnapshot result;
            bool publish = false;
            lock (_stateLock)
            {
                if (_activeMode == mode)
                {
                    ClientSessionSnapshot current = ResolveBackendResultLocked(mode, backendResult);
                    if (current.State == ClientConnectionState.Disconnected && current.CaptureState != ClientCaptureState.Failed)
                    {
                        _activeMode = null;
                        _snapshot = CreateIdle(_preferences.Mode, NextRevisionLocked());
                    }
                    else
                    {
                        PublishLocked(current);
                    }
                    publish = true;
                }
                result = _snapshot;
            }
            if (publish) RaiseChanged();
            return result;
        }
        finally
        {
            _mutationGate.Release();
        }
    }

    public async Task<ClientSessionSnapshot> RestartAsync(ClientProfile profile, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ClientCaptureMode? mode;
            lock (_stateLock)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(CaptureModeSessionService));
                mode = _activeMode;
            }
            if (mode is not { } active) return await StartCoreAsync(profile, ct).ConfigureAwait(false);

            ClientSessionSnapshot backendResult = await ServiceFor(active).RestartAsync(profile, ct).ConfigureAwait(false);
            ClientSessionSnapshot result;
            bool publish = false;
            lock (_stateLock)
            {
                if (_activeMode == active)
                {
                    PublishResolvedResultLocked(active, backendResult);
                    publish = true;
                }
                result = _snapshot;
            }
            if (publish) RaiseChanged();
            return result;
        }
        finally
        {
            _mutationGate.Release();
        }
    }

    public ClientSessionSnapshot ClearLogs()
    {
        ClientCaptureMode mode;
        lock (_stateLock) mode = _activeMode ?? _preferences.Mode;
        ClientSessionSnapshot backendResult = ServiceFor(mode).ClearLogs();
        ClientSessionSnapshot result;
        bool publish = false;
        lock (_stateLock)
        {
            if (_disposed) return _snapshot;
            if (_activeMode == mode) PublishResolvedResultLocked(mode, backendResult);
            else _snapshot = _snapshot with { Revision = NextRevisionLocked() };
            result = _snapshot;
            publish = true;
        }
        if (publish) RaiseChanged();
        return result;
    }

    public async Task<ClientCaptureControlResult> SetSystemProxyEnabledAsync(bool enabled, CancellationToken ct = default)
    {
        return await SetCaptureModeAsync(enabled ? ClientCaptureMode.SystemProxy : ClientCaptureMode.None, ct).ConfigureAwait(false);
    }

    public async Task<ClientCaptureControlResult> SetCaptureModeAsync(ClientCaptureMode mode, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(mode)) return Failure("Unsupported capture method.");
        if (!CapturePreferences.IsModeSupported(mode, _platform))
            return Failure("Capture method is not supported on this platform.");
        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ClientSessionSnapshot current;
            CapturePreferences previous;
            lock (_stateLock)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(CaptureModeSessionService));
                current = _snapshot;
                previous = _preferences;
            }
            if (IsSessionLive(current))
                return Failure("Stop the current connection before changing the capture method.");
            if (mode == ClientCaptureMode.SystemProxy && !_proxyControl.IsSystemProxySupported)
                return new ClientCaptureControlResult(false, ClientCaptureState.Inactive,
                    "System proxy capture is not supported in this build or on this platform.", SystemProxyCaptureFailure.Unsupported);

            // Selecting system capture keeps the user's listener choice when the backend can honour it.
            // For example a local SOCKS5-only choice on Linux must not leave system capture armed with
            // an endpoint that cannot serve the HTTP/HTTPS roles that backend also programs. Fall back
            // to Mixed atomically with the mode change (the common one-click path stays mixed everywhere).
            ClientProxyProtocol protocol = previous.ProxyProtocol;
            if (mode == ClientCaptureMode.SystemProxy && !IsProxyProtocolSupported(protocol, mode))
                protocol = ClientProxyProtocol.Mixed;

            // Keep the coordinator's armed preference in step with the selected capture mode: arming only
            // selects system proxy; it does not start a session. Disarming clears the preference and, if
            // something was still applied, would restore it first.
            bool desiredArmed = mode == ClientCaptureMode.SystemProxy;
            bool previousArmed = previous.Mode == ClientCaptureMode.SystemProxy;
            bool armingAttempted = false;
            if (_proxyControl.IsSystemProxySupported)
            {
                ClientCaptureControlResult proxyResult = await _proxyControl
                    .SetSystemProxyEnabledAsync(desiredArmed, ct).ConfigureAwait(false);
                if (!proxyResult.Succeeded) return proxyResult;
                armingAttempted = true;
            }

            CapturePreferences next = previous with { Mode = mode, ProxyProtocol = protocol };
            try
            {
                _store.Save(next);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                string message = "Could not save capture preferences: " + ex.Message;
                // The coordinator was already armed/disarmed for the requested mode. Restore the arming
                // that matches the still-persisted preference so a failed Save never leaves it out of step.
                if (armingAttempted && desiredArmed != previousArmed)
                {
                    ClientCaptureControlResult rollback;
                    try
                    {
                        rollback = await _proxyControl
                            .SetSystemProxyEnabledAsync(previousArmed, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception rollbackException)
                    {
                        return Failure(message + " The capture method could not be restored: " + rollbackException.Message);
                    }
                    if (!rollback.Succeeded)
                    {
                        string detail = string.IsNullOrWhiteSpace(rollback.ErrorMessage)
                            ? "the coordinator rejected the rollback."
                            : rollback.ErrorMessage;
                        return Failure(message + " The capture method could not be restored: " + detail);
                    }
                }
                return Failure(message);
            }

            lock (_stateLock)
            {
                _preferences = next;
                _invalidPersistedPreferences = false;
                _activeMode = null;
                _snapshot = CreateIdle(mode, NextRevisionLocked());
            }
            RaiseChanged();
            return new ClientCaptureControlResult(true, ClientCaptureState.Inactive, null, SystemProxyCaptureFailure.None);
        }
        finally
        {
            _mutationGate.Release();
        }
    }

    public async Task<ClientCaptureControlResult> UpdateCapturePreferencesAsync(CapturePreferences preferences, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        CapturePreferences normalized;
        try { normalized = preferences.Normalize(); }
        catch (ArgumentException ex) { return Failure(ex.Message); }
        if (!CapturePreferences.IsModeSupported(normalized.Mode, _platform))
            return Failure("Capture method is not supported on this platform.");
        if (!CapturePreferences.IsProxyProtocolSupported(normalized.ProxyProtocol, normalized.Mode, _platform))
        {
            return Failure(normalized.Mode == ClientCaptureMode.SystemProxy && normalized.ProxyProtocol == ClientProxyProtocol.HttpOnly
                ? "An HTTP-only listener can only back system proxy capture on Windows. Choose Mixed, or select Local proxy only."
                : "This local proxy protocol cannot be combined with system proxy capture. Choose Mixed, or select Local proxy only.");
        }
        // Windows-only adapter creation is cleared on other platforms.
        try { normalized = normalized.NormalizeForPlatform(_platform); }
        catch (ArgumentException ex) { return Failure(ex.Message); }

        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ClientSessionSnapshot current;
            lock (_stateLock)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(CaptureModeSessionService));
                if (normalized.Mode != _preferences.Mode) return Failure("Change the capture method with SetCaptureModeAsync.");
                current = _snapshot;
            }
            if (IsSessionLive(current))
                return Failure("Stop the current connection before changing capture options.");
            if (normalized.Mode == ClientCaptureMode.SystemProxy)
            {
                if (!_proxyControl.IsSystemProxySupported)
                    return Failure("System proxy capture is not supported in this build or on this platform.");
                if (ClientProxyProtocolRules.ValidateSystemProxy(normalized.ProxyProtocol, _proxyControl.SupportedProxyRoles) is { } protocolError)
                    return Failure(protocolError);
            }
            try
            {
                _store.Save(normalized);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return Failure("Could not save capture preferences: " + ex.Message);
            }
            lock (_stateLock)
            {
                _preferences = normalized;
                _invalidPersistedPreferences = false;
                if (_activeMode is null) _snapshot = CreateIdle(normalized.Mode, NextRevisionLocked());
                else _snapshot = _snapshot with { Revision = NextRevisionLocked() };
            }
            RaiseChanged();
            return new ClientCaptureControlResult(true, ClientCaptureState.Inactive, null, SystemProxyCaptureFailure.None);
        }
        finally
        {
            _mutationGate.Release();
        }
    }

    public async Task<ElevationRequestResult> RequestElevationAsync(CancellationToken ct = default)
    {
        if (_elevation is null) return ElevationRequestResult.Failed(TunElevationMessages.LaunchFailed);
        if (_elevation.IsElevated) return ElevationRequestResult.Success;
        TaskCompletionSource<ElevationRequestResult>? owner = null;
        Task<ElevationRequestResult> pending;
        lock (_elevationGate)
        {
            if (_pendingElevation is null || _pendingElevation.IsCompleted)
            {
                owner = new TaskCompletionSource<ElevationRequestResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pendingElevation = owner.Task;
            }
            pending = _pendingElevation;
        }
        if (owner is not null) _ = CompleteElevationAsync(owner, ct);
        try
        {
            // A second controller (Dashboard vs Settings) joins the in-flight OS prompt. Its
            // cancellation stops only its own wait, not the shared prompt belonging to the caller
            // that started it.
            return await pending.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return ElevationRequestResult.Failed(TunElevationMessages.LaunchFailed); }
    }

    private async Task CompleteElevationAsync(TaskCompletionSource<ElevationRequestResult> completion, CancellationToken ct)
    {
        try
        {
            ElevationRequestResult result;
            try
            {
                result = await _elevation!.RequestElevationAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { result = ElevationRequestResult.Failed(TunElevationMessages.LaunchFailed); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or PlatformNotSupportedException)
            {
                result = ElevationRequestResult.Failed(string.IsNullOrWhiteSpace(ex.Message) ? TunElevationMessages.LaunchFailed : ex.Message);
            }
            if (result.Succeeded)
            {
                // The elevated copy has opened its main window and reported readiness. Ask the desktop
                // shell to retire this original instance so two windows cannot control capture at once.
                // A shell callback failure must not turn a successful handoff into an apparent failure
                // or leave the shared completion unresolved for every waiting controller.
                try { _onElevationHandoffCompleted?.Invoke(); }
                catch (Exception) { }
            }
            completion.TrySetResult(result);
        }
        catch (Exception ex)
        {
            // An unexpected fault must reach every waiter instead of leaving the shared prompt
            // permanently pending. No operation remains to cancel at this point.
            completion.TrySetException(ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _proxySession.Changed -= OnBackendChanged;
        _tunSession.Changed -= OnBackendChanged;
        try
        {
            if (_tunSession is IAsyncDisposable tun) await tun.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception) { }
        try
        {
            if (_proxySession is IAsyncDisposable proxy) await proxy.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception) { }
    }

    private static bool IsSessionLive(ClientSessionSnapshot snapshot) =>
        snapshot.State is ClientConnectionState.Connecting or ClientConnectionState.Connected &&
        snapshot.CaptureState != ClientCaptureState.Failed;

    private IClientSessionService ServiceFor(ClientCaptureMode mode) =>
        mode == ClientCaptureMode.Tun ? _tunSession : _proxySession;

    // This service owns the revision stream for consumers. Backends have independent streams and
    // raw backend revisions must never leak into a published snapshot, so every snapshot handed out
    // or published is stamped with the next service revision (starting at zero in the constructor).
    private long NextRevisionLocked() => checked(++_revision);

    private ClientSessionSnapshot PublishLocked(ClientSessionSnapshot snapshot)
    {
        _snapshot = snapshot with { Revision = NextRevisionLocked() };
        return _snapshot;
    }

    private long ObservedRevision(ClientCaptureMode mode) =>
        mode == ClientCaptureMode.Tun ? _tunObservedRevision : _proxyObservedRevision;

    private void SetObservedRevision(ClientCaptureMode mode, long revision)
    {
        if (mode == ClientCaptureMode.Tun) _tunObservedRevision = revision;
        else _proxyObservedRevision = revision;
    }

    // A snapshot returned by a backend call can be older than an event that was already published
    // while the call was completing. Accept it only when it is at least as new as this backend's
    // last observed snapshot; otherwise the already published state wins and is re-stamped.
    private ClientSessionSnapshot PublishResolvedResultLocked(ClientCaptureMode mode, ClientSessionSnapshot result)
    {
        if (result.Revision < ObservedRevision(mode))
        {
            _snapshot = _snapshot with { Revision = NextRevisionLocked() };
            return _snapshot;
        }
        return PublishBackendSnapshotLocked(mode, result);
    }

    private ClientSessionSnapshot ResolveBackendResultLocked(ClientCaptureMode mode, ClientSessionSnapshot result)
    {
        if (result.Revision < ObservedRevision(mode)) return _snapshot;
        SetObservedRevision(mode, result.Revision);
        return result;
    }

    private ClientSessionSnapshot PublishBackendSnapshotLocked(ClientCaptureMode mode, ClientSessionSnapshot snapshot)
    {
        SetObservedRevision(mode, snapshot.Revision);
        return PublishLocked(snapshot);
    }

    private ClientSessionSnapshot CreateIdle(ClientCaptureMode mode, long revision)
    {
        return new ClientSessionSnapshot(revision, ClientConnectionState.Disconnected, null, null, null, null, 0, 0, 0, 0, null, null, _time.GetUtcNow())
        {
            Lifecycle = ClientLifecycleState.Stopped,
            CaptureMode = mode,
            CaptureState = ClientCaptureState.Inactive,
            CaptureRoles = SystemProxyEndpointRole.None,
            Health = ClientSessionHealth.Unknown,
            ConnectionRows = Array.Empty<ClientConnectionRow>(),
        };
    }

    private ClientSessionSnapshot CreateInvalidPreferencesFailure(ClientProfile profile, long revision)
    {
        const string message = InvalidStoredPreferencesMessage;
        return new ClientSessionSnapshot(revision, ClientConnectionState.Error, profile, null, null, message, 0, 0, 0, 0, null, null, _time.GetUtcNow())
        {
            Lifecycle = ClientLifecycleState.Error,
            CaptureMode = _preferences.Mode,
            CaptureState = ClientCaptureState.Failed,
            CaptureRoles = SystemProxyEndpointRole.None,
            CaptureError = message,
            Health = ClientSessionHealth.Unknown,
            SessionGeneration = _snapshot.SessionGeneration,
            ConnectionRows = Array.Empty<ClientConnectionRow>(),
        };
    }

    private static ClientCaptureControlResult Failure(string message) =>
        new(false, ClientCaptureState.Inactive, message, SystemProxyCaptureFailure.Unknown);

    private void OnBackendChanged(object? sender, EventArgs e)
    {
        bool raise = false;
        lock (_stateLock)
        {
            if (_disposed) return;
            ClientCaptureMode selected = _activeMode ?? _preferences.Mode;
            if (!ReferenceEquals(sender, ServiceFor(selected))) return;
            // Events read the backend's current snapshot and always get a fresh service revision, even
            // for log-only notifications whose backend snapshot revision did not change.
            if (_activeMode is { } active)
            {
                ClientSessionSnapshot current = ServiceFor(active).Snapshot;
                if (current.Revision >= ObservedRevision(active)) PublishBackendSnapshotLocked(active, current);
                else _snapshot = _snapshot with { Revision = NextRevisionLocked() };
            }
            else
            {
                _snapshot = _snapshot with { Revision = NextRevisionLocked() };
            }
            raise = true;
        }
        if (raise) RaiseChanged();
    }

    private void RaiseChanged()
    {
        if (Changed is null) return;
        _dispatch(() => Changed?.Invoke(this, EventArgs.Empty));
    }
}
#endif
