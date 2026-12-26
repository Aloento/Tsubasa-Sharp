using Android.App;
using Android.Content;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation;

namespace TsubasaSharp.App.Avalonia.Platforms.Android;

/// <summary>
/// Android-only presentation session adapter. Start/Stop delegate to the static VpnService consent/start
/// controller instead of spawning the desktop CLI host. Async calls only initiate the Android flow and return
/// immediately; Android permission UI and service lifecycle transitions arrive later through StatusChanged.
/// </summary>
internal sealed class TsubasaVpnSessionService : IClientSessionService, IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly Queue<ClientSessionLogEntry> _logs = new();
    private readonly Action<Action> _dispatch;
    private readonly Func<Activity?> _activityProvider;
    private readonly Func<Context?> _applicationContextProvider;
    private ClientSessionSnapshot _snapshot;
    private ClientProfile? _profile;
    private DateTimeOffset? _connectedSince;
    private TsubasaVpnState _lastState;
    private TsubasaVpnIssue _lastIssue;
    private ClientTunnelStatus? _lastTunnelStatus;
    private List<TaskCompletionSource<bool>>? _terminalWaiters;
    private List<TaskCompletionSource<bool>>? _restartReadyWaiters;
    private long _revision;
    private bool _disposed;

    public TsubasaVpnSessionService(
        Action<Action> dispatch,
        Func<Activity?> activityProvider,
        Func<Context?> applicationContextProvider)
    {
        _dispatch = dispatch ?? throw new ArgumentNullException(nameof(dispatch));
        _activityProvider = activityProvider ?? throw new ArgumentNullException(nameof(activityProvider));
        _applicationContextProvider = applicationContextProvider ?? throw new ArgumentNullException(nameof(applicationContextProvider));
        TsubasaVpnAndroidHost.EnsureInitialized();

        var initial = TsubasaVpnController.Status;
        var now = DateTimeOffset.UtcNow;
        DateTimeOffset? initialConnectedSince = initial.State == TsubasaVpnState.Running ? now : null;
        lock (_gate)
        {
            _revision = 1;
            _lastState = initial.State;
            _lastIssue = initial.Issue;
            _lastTunnelStatus = initial.TunnelStatus;
            _connectedSince = initialConnectedSince;
            _snapshot = TsubasaVpnSessionMapping.Map(initial, _revision, null, now, initialConnectedSince);
            if (initial.State != TsubasaVpnState.Stopped)
                AppendStatusLogLocked(initial, now);
        }

        // Subscribe before the reconciliation read so a transition cannot slip between reading the initial
        // state and becoming an observer. ApplyStatus deduplicates a notification already handled inline.
        TsubasaVpnController.StatusChanged += OnVpnStatusChanged;
        var latest = TsubasaVpnController.Status;
        if (latest.State != initial.State || latest.Issue != initial.Issue ||
            !Equals(latest.TunnelStatus, initial.TunnelStatus))
            ApplyStatus(latest, notify: false);
    }

    public event EventHandler? Changed;

    public ClientSessionSnapshot Snapshot
    {
        get
        {
            lock (_gate)
                return _snapshot;
        }
    }

    public IReadOnlyList<ClientSessionLogEntry> Logs
    {
        get
        {
            lock (_gate)
                return _logs.ToArray();
        }
    }

    public Task<ClientSessionSnapshot> StartAsync(ClientProfile profile, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ThrowIfDisposed();
        if (ct.IsCancellationRequested)
            return Task.FromCanceled<ClientSessionSnapshot>(ct);
        profile.Validate();

        var status = TsubasaVpnController.Status;
        if (status.State is TsubasaVpnState.Preparing or TsubasaVpnState.Running or TsubasaVpnState.Stopping)
            return Task.FromResult(Snapshot);

        if (!TryDispatch(() => StartOnUiThread(profile, ct)))
            PublishLocalStatus(new TsubasaVpnStatus(TsubasaVpnState.Blocked, TsubasaVpnIssue.UnexpectedError, "The Android UI dispatcher is unavailable."));
        return Task.FromResult(Snapshot);
    }

    public Task<ClientSessionSnapshot> StopAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (ct.IsCancellationRequested)
            return Task.FromCanceled<ClientSessionSnapshot>(ct);

        if (!TryDispatch(StopOnUiThread))
            AppendLogEntry(ClientSessionLogLevel.Warning, "Android VPN stop request could not be dispatched.");
        return Task.FromResult(Snapshot);
    }

    public async Task<ClientSessionSnapshot> RestartAsync(ClientProfile profile, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();
        profile.Validate();

        while (true)
        {
            var status = TsubasaVpnController.Status;
            if (status.State == TsubasaVpnState.Preparing)
            {
                // Preparing normally becomes Running. Waiting only for a terminal state would never
                // finish after a successful start, so wait until the tunnel is ready to stop (Running)
                // or the attempt has already failed, then re-evaluate and take the normal stop path.
                await WaitForRestartReadyAsync(ct).ConfigureAwait(false);
                ThrowIfDisposed();
                ct.ThrowIfCancellationRequested();
                continue;
            }

            if (status.State == TsubasaVpnState.Stopping)
            {
                await WaitForTerminalAsync(ct).ConfigureAwait(false);
                ThrowIfDisposed();
                ct.ThrowIfCancellationRequested();
                continue;
            }

            if (status.State != TsubasaVpnState.Running)
                return await StartAsync(profile, ct).ConfigureAwait(false);

            var waiter = AddTerminalWaiter();
            // Cover a stop/fault that landed between the Running check above and adding the waiter.
            if (IsTerminalState(TsubasaVpnController.Status))
                waiter.TrySetResult(true);
            if (!waiter.Task.IsCompleted && !TryDispatch(() => RequestStopForRestartOnUiThread(waiter)))
                ResolveRestartStopWithoutRequest(waiter, "The Android UI dispatcher is unavailable for the restart stop request.");

            try
            {
                await waiter.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                RemoveTerminalWaiter(waiter);
            }

            ThrowIfDisposed();
            ct.ThrowIfCancellationRequested();
            // Re-evaluate: another caller may have started the next transition while this stop completed.
        }
    }

    private TaskCompletionSource<bool> AddTerminalWaiter()
    {
        var waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _terminalWaiters ??= new List<TaskCompletionSource<bool>>();
            _terminalWaiters.Add(waiter);
        }
        return waiter;
    }

    private void RemoveTerminalWaiter(TaskCompletionSource<bool> waiter)
    {
        lock (_gate)
            _terminalWaiters?.Remove(waiter);
    }

    private TaskCompletionSource<bool> AddRestartReadyWaiter()
    {
        var waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _restartReadyWaiters ??= new List<TaskCompletionSource<bool>>();
            _restartReadyWaiters.Add(waiter);
        }
        return waiter;
    }

    private void RemoveRestartReadyWaiter(TaskCompletionSource<bool> waiter)
    {
        lock (_gate)
            _restartReadyWaiters?.Remove(waiter);
    }

    private async Task WaitForRestartReadyAsync(CancellationToken ct)
    {
        var waiter = AddRestartReadyWaiter();
        if (IsRestartReady(TsubasaVpnController.Status))
            waiter.TrySetResult(true);
        try
        {
            await waiter.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            RemoveRestartReadyWaiter(waiter);
        }
    }

    private async Task WaitForTerminalAsync(CancellationToken ct)
    {
        var waiter = AddTerminalWaiter();
        if (IsTerminalState(TsubasaVpnController.Status))
            waiter.TrySetResult(true);
        try
        {
            await waiter.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            RemoveTerminalWaiter(waiter);
        }
    }

    private static bool IsTerminalState(TsubasaVpnStatus status) =>
        status.State is not (TsubasaVpnState.Preparing or TsubasaVpnState.Running or TsubasaVpnState.Stopping);

    private static bool IsRestartReady(TsubasaVpnStatus status) =>
        status.State is not (TsubasaVpnState.Preparing or TsubasaVpnState.Stopping);

    private bool TrySetRestartFailure(TaskCompletionSource<bool> waiter, string message)
    {
        lock (_gate)
        {
            // A cancelled or disposed restart no longer awaits this waiter; never create an unobserved fault.
            if (_terminalWaiters?.Contains(waiter) != true)
                return false;
        }
        return waiter.TrySetException(new InvalidOperationException(message));
    }

    /// <summary>
    /// Called when this restart did not get a stop request accepted. A terminal state completes the wait;
    /// an already-running stop/start transition (Preparing/Stopping) will publish a terminal status and
    /// complete the waiter through ApplyStatus, so a concurrently issued Stop must not fail the restart.
    /// Only when the tunnel is still Running and no stop can be requested is the restart failed.
    /// </summary>
    private void ResolveRestartStopWithoutRequest(TaskCompletionSource<bool> waiter, string failureMessage)
    {
        var status = TsubasaVpnController.Status;
        if (IsTerminalState(status))
        {
            waiter.TrySetResult(true);
            return;
        }
        if (status.State is TsubasaVpnState.Preparing or TsubasaVpnState.Stopping)
            return;
        TrySetRestartFailure(waiter, failureMessage);
    }

    private void RequestStopForRestartOnUiThread(TaskCompletionSource<bool> waiter)
    {
        lock (_gate)
        {
            if (_disposed)
                return;
        }

        Context? context = _applicationContextProvider();
        if (context is null)
        {
            ResolveRestartStopWithoutRequest(waiter, "Android VPN stop request has no application context.");
            return;
        }

        try
        {
            bool requested = TsubasaVpnController.Stop(context);
            if (requested)
                return;
            // Stop() returns false both for a rejected stop and for the Running -> Stopping race where another
            // caller already requested the stop. Re-check the state: wait for that transition instead of faulting.
            ResolveRestartStopWithoutRequest(waiter, "Android rejected the VPN stop request for restart.");
        }
        catch (Exception)
        {
            ResolveRestartStopWithoutRequest(waiter, "Android VPN stop request failed for restart.");
        }
    }

    public ClientSessionSnapshot ClearLogs()
    {
        ThrowIfDisposed();
        bool cleared;
        lock (_gate)
        {
            cleared = _logs.Count != 0;
            _logs.Clear();
            if (cleared)
                _snapshot = _snapshot with { Revision = ++_revision, UpdatedAt = DateTimeOffset.UtcNow };
        }
        if (cleared)
            NotifyChanged();
        return Snapshot;
    }

    public ValueTask DisposeAsync()
    {
        List<TaskCompletionSource<bool>>? waiters;
        List<TaskCompletionSource<bool>>? readyWaiters;
        lock (_gate)
        {
            if (_disposed)
                return ValueTask.CompletedTask;
            _disposed = true;
            TsubasaVpnController.StatusChanged -= OnVpnStatusChanged;
            Changed = null;
            waiters = _terminalWaiters;
            _terminalWaiters = null;
            readyWaiters = _restartReadyWaiters;
            _restartReadyWaiters = null;
        }

        if (waiters is not null)
        {
            foreach (var waiter in waiters)
                waiter.TrySetException(new ObjectDisposedException(nameof(TsubasaVpnSessionService)));
        }
        if (readyWaiters is not null)
        {
            foreach (var waiter in readyWaiters)
                waiter.TrySetException(new ObjectDisposedException(nameof(TsubasaVpnSessionService)));
        }
        return ValueTask.CompletedTask;
    }

    private void StartOnUiThread(ClientProfile profile, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_disposed)
                return;
        }
        if (ct.IsCancellationRequested)
            return;

        var status = TsubasaVpnController.Status;
        if (status.State is TsubasaVpnState.Preparing or TsubasaVpnState.Running or TsubasaVpnState.Stopping)
            return;

        SetProfile(profile);

        Activity? activity = _activityProvider();
        if (activity is null)
        {
            // Do not touch the service authority: without a resumed Activity no system consent can be shown.
            PublishLocalStatus(new TsubasaVpnStatus(
                TsubasaVpnState.PermissionRequired,
                TsubasaVpnIssue.ConsentMissing,
                "No resumed Android activity is available for VPN consent."));
            return;
        }

        try
        {
            TsubasaVpnController.RequestStart(activity);
        }
        catch (Exception)
        {
            PublishLocalStatus(new TsubasaVpnStatus(TsubasaVpnState.Blocked, TsubasaVpnIssue.UnexpectedError, null));
        }
    }

    private void StopOnUiThread()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
        }

        Context? context = _applicationContextProvider();
        if (context is null)
        {
            AppendLogEntry(ClientSessionLogLevel.Warning, "Android VPN stop request has no application context.");
            return;
        }

        bool requested;
        try
        {
            requested = TsubasaVpnController.Stop(context);
        }
        catch (Exception)
        {
            AppendLogEntry(ClientSessionLogLevel.Warning, "Android VPN stop request failed.");
            return;
        }

        if (!requested)
        {
            // PermissionRequired/Blocked are mapped to Error, so Dashboard keeps Stop enabled. No tunnel is
            // active in that state; never invent Stopped while a system consent/permission prompt may still
            // resolve and start the service later.
            AppendLogEntry(ClientSessionLogLevel.Info, "No active Android VPN tunnel to stop.");
        }
    }

    private void SetProfile(ClientProfile profile)
    {
        bool changed = false;
        lock (_gate)
        {
            if (_disposed)
                return;
            if (!Equals(_profile, profile))
            {
                _profile = profile;
                _snapshot = _snapshot with
                {
                    Revision = ++_revision,
                    Profile = profile,
                    UpdatedAt = DateTimeOffset.UtcNow,
                };
                changed = true;
            }
        }
        if (changed)
            NotifyChanged();
    }

    private void OnVpnStatusChanged(object? sender, TsubasaVpnStatusChangedEventArgs e) => ApplyStatus(e.Status, notify: true);

    private void PublishLocalStatus(TsubasaVpnStatus status) => ApplyStatus(status, notify: true);

    private void ApplyStatus(TsubasaVpnStatus status, bool notify)
    {
        List<TaskCompletionSource<bool>>? waiters = null;
        List<TaskCompletionSource<bool>>? readyWaiters = null;
        bool countersOnly = false;
        lock (_gate)
        {
            if (_disposed)
                return;
            if (_lastState == status.State && _lastIssue == status.Issue)
            {
                if (status.State != TsubasaVpnState.Running || Equals(_lastTunnelStatus, status.TunnelStatus))
                    return;
                // Snapshot polling changes only the Layer 3 counters and interface state. Keep the
                // lifecycle revision separate from the log so periodic status updates do not add entries.
                _lastTunnelStatus = status.TunnelStatus;
                _snapshot = TsubasaVpnSessionMapping.Map(
                    status,
                    ++_revision,
                    _profile,
                    DateTimeOffset.UtcNow,
                    _connectedSince);
                countersOnly = true;
            }
            else
            {
                var now = DateTimeOffset.UtcNow;
                if (status.State == TsubasaVpnState.Running)
                {
                    if (_lastState != TsubasaVpnState.Running || _connectedSince is null)
                        _connectedSince = now;
                }
                else
                {
                    _connectedSince = null;
                }

                _lastState = status.State;
                _lastIssue = status.Issue;
                _lastTunnelStatus = status.TunnelStatus;
                _snapshot = TsubasaVpnSessionMapping.Map(
                    status,
                    ++_revision,
                    _profile,
                    now,
                    _connectedSince);
                AppendStatusLogLocked(status, now);

                if (status.State is not (TsubasaVpnState.Preparing or TsubasaVpnState.Running or TsubasaVpnState.Stopping))
                {
                    waiters = _terminalWaiters;
                    _terminalWaiters = null;
                }
                if (IsRestartReady(status))
                {
                    readyWaiters = _restartReadyWaiters;
                    _restartReadyWaiters = null;
                }
            }
        }

        if (notify)
            NotifyChanged();
        if (countersOnly)
            return;
        if (waiters is not null)
        {
            foreach (var waiter in waiters)
                waiter.TrySetResult(true);
        }
        if (readyWaiters is not null)
        {
            foreach (var waiter in readyWaiters)
                waiter.TrySetResult(true);
        }
    }
    private void AppendStatusLogLocked(TsubasaVpnStatus status, DateTimeOffset timestamp)
    {
        _logs.Enqueue(new ClientSessionLogEntry(
            timestamp,
            TsubasaVpnSessionMapping.DescribeLogLevel(status.State),
            TsubasaVpnSessionMapping.DescribeLog(status)));
        TrimLogsLocked();
    }

    private void AppendLogEntry(ClientSessionLogLevel level, string message)
    {
        bool appended;
        lock (_gate)
        {
            if (_disposed)
                return;
            _logs.Enqueue(new ClientSessionLogEntry(DateTimeOffset.UtcNow, level, message));
            TrimLogsLocked();
            appended = true;
        }
        if (appended)
            NotifyChanged();
    }

    private void TrimLogsLocked()
    {
        while (_logs.Count > TsubasaVpnSessionMapping.LogCapacity)
            _logs.Dequeue();
    }

    private bool TryDispatch(Action action)
    {
        try
        {
            _dispatch(action);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void NotifyChanged()
    {
        try
        {
            _dispatch(() =>
            {
                lock (_gate)
                {
                    if (_disposed)
                        return;
                }
                var handlers = Changed;
                if (handlers is null)
                    return;
                foreach (var handler in handlers.GetInvocationList())
                {
                    try
                    {
                        ((EventHandler)handler)(this, EventArgs.Empty);
                    }
                    catch (Exception)
                    {
                        // A UI subscriber must not break the VPN controller's event dispatch.
                    }
                }
            });
        }
        catch (Exception)
        {
            // The dispatcher may already be shutting down while the activity is being destroyed.
        }
    }

    private void ThrowIfDisposed()
    {
        lock (_gate)
            ObjectDisposedException.ThrowIf(_disposed, this);
    }
}
