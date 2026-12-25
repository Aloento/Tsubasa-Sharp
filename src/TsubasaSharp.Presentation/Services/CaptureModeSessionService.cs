#if !ANDROID && !IOS
using TsubasaSharp.Client.Core;

namespace TsubasaSharp.Presentation;

/// <summary>
/// Desktop capture-mode router. TUN (the default) is served by a <see cref="DesktopTunSessionService"/> child
/// process; system proxy and no-capture sessions keep using the coordinator-backed service. The choice and the
/// TUN options are persisted through <see cref="ICapturePreferencesStore"/> and survive restarts. Capture mode
/// or options can only change while no session is connecting or connected. Starting a TUN session without
/// elevation returns the TUN backend's informative error snapshot instead of launching a child.
/// </summary>
public sealed class CaptureModeSessionService : IClientSessionService, ISystemProxySessionControl, ICaptureModeSessionControl, IAsyncDisposable
{
    private readonly IClientSessionService _proxySession;
    private readonly ISystemProxySessionControl _proxyControl;
    private readonly IClientSessionService _tunSession;
    private readonly ICapturePreferencesStore _store;
    private readonly ICaptureElevationService? _elevation;
    private readonly Action<Action> _dispatch;
    private readonly SemaphoreSlim _mutationGate = new(1, 1);
    private readonly object _stateLock = new();
    private readonly TimeProvider _time;
    private CapturePreferences _preferences;
    private ClientCaptureMode? _activeMode;
    private ClientSessionSnapshot _idle;
    private long _revision;
    private bool _disposed;

    public CaptureModeSessionService(
        IClientSessionService proxySession,
        ISystemProxySessionControl proxyControl,
        IClientSessionService tunSession,
        ICapturePreferencesStore store,
        ICaptureElevationService? elevation = null,
        Action<Action>? dispatch = null,
        TimeProvider? timeProvider = null)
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
        _time = timeProvider ?? TimeProvider.System;

        CapturePreferences loaded;
        try { loaded = (store.Load() ?? CapturePreferences.Default).Normalize(); }
        catch (Exception) { loaded = CapturePreferences.Default; }
        _preferences = loaded;
        _idle = CreateIdle(loaded.Mode, revision: 0);
        _proxySession.Changed += OnBackendChanged;
        _tunSession.Changed += OnBackendChanged;
    }

    public event EventHandler? Changed;

    public ClientSessionSnapshot Snapshot
    {
        get
        {
            lock (_stateLock)
            {
                return _activeMode is { } mode ? ServiceFor(mode).Snapshot : _idle;
            }
        }
    }

    public IReadOnlyList<ClientSessionLogEntry> Logs
    {
        get
        {
            lock (_stateLock) return ServiceFor(_activeMode ?? _preferences.Mode).Logs;
        }
    }

    public CapturePreferences Preferences
    {
        get
        {
            lock (_stateLock) return _preferences;
        }
    }

    public bool IsElevated => _elevation?.IsElevated ?? false;

    public bool IsSystemProxySupported => _proxyControl.IsSystemProxySupported;

    public Task<ClientSessionSnapshot> StartAsync(ClientProfile profile, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ClientCaptureMode mode;
        lock (_stateLock)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(CaptureModeSessionService));
            mode = _preferences.Mode;
            _activeMode = mode;
        }
        RaiseChanged();
        return ServiceFor(mode).StartAsync(profile, ct);
    }

    public async Task<ClientSessionSnapshot> StopAsync(CancellationToken ct = default)
    {
        ClientCaptureMode mode;
        lock (_stateLock)
        {
            if (_disposed) return Snapshot;
            mode = _activeMode ?? _preferences.Mode;
        }
        ClientSessionSnapshot result = await ServiceFor(mode).StopAsync(ct).ConfigureAwait(false);
        lock (_stateLock)
        {
            if (_activeMode == mode && result.State == ClientConnectionState.Disconnected && result.CaptureState != ClientCaptureState.Failed)
            {
                _activeMode = null;
                _idle = CreateIdle(_preferences.Mode, NextIdleRevision());
            }
        }
        RaiseChanged();
        return Snapshot;
    }

    public Task<ClientSessionSnapshot> RestartAsync(ClientProfile profile, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ClientCaptureMode? mode;
        lock (_stateLock) mode = _activeMode;
        return mode is { } active
            ? ServiceFor(active).RestartAsync(profile, ct)
            : StartAsync(profile, ct);
    }

    public ClientSessionSnapshot ClearLogs()
    {
        ClientCaptureMode mode;
        lock (_stateLock) mode = _activeMode ?? _preferences.Mode;
        ServiceFor(mode).ClearLogs();
        return Snapshot;
    }

    public async Task<ClientCaptureControlResult> SetSystemProxyEnabledAsync(bool enabled, CancellationToken ct = default)
    {
        return await SetCaptureModeAsync(enabled ? ClientCaptureMode.SystemProxy : ClientCaptureMode.None, ct).ConfigureAwait(false);
    }

    public async Task<ClientCaptureControlResult> SetCaptureModeAsync(ClientCaptureMode mode, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(mode)) return Failure("Unsupported capture method.");
        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ClientSessionSnapshot current;
            lock (_stateLock)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(CaptureModeSessionService));
                current = _activeMode is { } active ? ServiceFor(active).Snapshot : _idle;
            }
            if (IsSessionLive(current))
                return Failure("Stop the current connection before changing the capture method.");
            if (mode == ClientCaptureMode.SystemProxy && !_proxyControl.IsSystemProxySupported)
                return new ClientCaptureControlResult(false, ClientCaptureState.Inactive,
                    "System proxy capture is not supported in this build or on this platform.", SystemProxyCaptureFailure.Unsupported);

            // Keep the coordinator's armed preference in step with the selected capture mode: arming only
            // selects system proxy; it does not start a session. Disarming clears the preference and, if
            // something was still applied, would restore it first.
            if (_proxyControl.IsSystemProxySupported)
            {
                ClientCaptureControlResult proxyResult = await _proxyControl
                    .SetSystemProxyEnabledAsync(mode == ClientCaptureMode.SystemProxy, ct).ConfigureAwait(false);
                if (!proxyResult.Succeeded) return proxyResult;
            }

            CapturePreferences next = _preferences with { Mode = mode };
            try
            {
                _store.Save(next);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return Failure("Could not save capture preferences: " + ex.Message);
            }

            lock (_stateLock)
            {
                _preferences = next;
                _activeMode = null;
                _idle = CreateIdle(mode, NextIdleRevision());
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

        await _mutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ClientSessionSnapshot current;
            lock (_stateLock)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(CaptureModeSessionService));
                if (normalized.Mode != _preferences.Mode) return Failure("Change the capture method with SetCaptureModeAsync.");
                current = _activeMode is { } active ? ServiceFor(active).Snapshot : _idle;
            }
            if (IsSessionLive(current))
                return Failure("Stop the current connection before changing TUN options.");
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
                if (_activeMode is null) _idle = CreateIdle(normalized.Mode, NextIdleRevision());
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
        try { return await _elevation.RequestElevationAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return ElevationRequestResult.Failed(TunElevationMessages.LaunchFailed); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or PlatformNotSupportedException)
        {
            return ElevationRequestResult.Failed(string.IsNullOrWhiteSpace(ex.Message) ? TunElevationMessages.LaunchFailed : ex.Message);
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

    // Idle snapshots must sort after every snapshot either backend has published, otherwise
    // consumers that ignore lower revisions would keep showing a stale capture mode.
    private long NextIdleRevision()
    {
        long observed = Math.Max(_proxySession.Snapshot.Revision, _tunSession.Snapshot.Revision);
        long next = Math.Max(_revision + 1, observed + 1);
        _revision = next;
        return next;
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

    private static ClientCaptureControlResult Failure(string message) =>
        new(false, ClientCaptureState.Inactive, message, SystemProxyCaptureFailure.Unknown);

    private void OnBackendChanged(object? sender, EventArgs e)
    {
        bool raise;
        lock (_stateLock)
        {
            if (_disposed) return;
            raise = ReferenceEquals(sender, ServiceFor(_activeMode ?? _preferences.Mode));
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
