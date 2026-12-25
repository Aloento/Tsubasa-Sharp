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
    private List<TaskCompletionSource<bool>>? _terminalWaiters;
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
        lock (_gate)
        {
            _revision = 1;
            _lastState = initial.State;
            _lastIssue = initial.Issue;
            _snapshot = TsubasaVpnSessionMapping.Map(initial, _revision, null, now, null);
            if (initial.State != TsubasaVpnState.Stopped)
                AppendStatusLogLocked(initial, now);
        }

        // Subscribe before the reconciliation read so a transition cannot slip between reading the initial
        // state and becoming an observer. ApplyStatus deduplicates a notification already handled inline.
        TsubasaVpnController.StatusChanged += OnVpnStatusChanged;
        var latest = TsubasaVpnController.Status;
        if (latest.State != initial.State || latest.Issue != initial.Issue)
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

        var status = TsubasaVpnController.Status;
        if (status.State != TsubasaVpnState.Running)
            return await StartAsync(profile, ct).ConfigureAwait(false);

        var waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _terminalWaiters ??= new List<TaskCompletionSource<bool>>();
            _terminalWaiters.Add(waiter);
        }
        // Cover a stop/fault that landed between the Running check above and adding the waiter.
        if (TsubasaVpnController.Status.State is not (TsubasaVpnState.Preparing or TsubasaVpnState.Running or TsubasaVpnState.Stopping))
            waiter.TrySetResult(true);

        try
        {
            await StopAsync(ct).ConfigureAwait(false);
            await waiter.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
                _terminalWaiters?.Remove(waiter);
        }

        return await StartAsync(profile, ct).ConfigureAwait(false);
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
        lock (_gate)
        {
            if (_disposed)
                return ValueTask.CompletedTask;
            _disposed = true;
            TsubasaVpnController.StatusChanged -= OnVpnStatusChanged;
            Changed = null;
            waiters = _terminalWaiters;
            _terminalWaiters = null;
        }

        if (waiters is not null)
        {
            foreach (var waiter in waiters)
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
        lock (_gate)
        {
            if (_disposed)
                return;
            if (_lastState == status.State && _lastIssue == status.Issue)
                return;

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
        }

        if (notify)
            NotifyChanged();
        if (waiters is not null)
        {
            foreach (var waiter in waiters)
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
