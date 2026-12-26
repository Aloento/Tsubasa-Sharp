using Foundation;
using NetworkExtension;
using System.Security.Cryptography;
using TsubasaSharp.Carrier;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Crypto;
using TsubasaSharp.Presentation;
using UIKit;

namespace TsubasaSharp.App.Avalonia.Platforms.iOS;

/// <summary>
/// Presentation session service for the iOS head. It owns the app-side NETunnelProviderManager and
/// NETunnelProviderSession: starting a profile saves its non-secret tunnel configuration in
/// NETunnelProviderProtocol.ProviderConfiguration and saves the credential-derived session key in the shared App Group keychain, then
/// starts the TsubasaPacketTunnelProvider extension. Status notifications from the system VPN connection
/// drive the shared session snapshot; when the app relaunches while its extension is already connected the
/// service adopts the existing manager so the running tunnel can still be observed and stopped.
/// </summary>
/// <remarks>
/// Starting a packet tunnel requires an Apple-granted Network Extension entitlement and an App Groups
/// provisioning profile on both the app and the extension bundle; an ad-hoc or self-signed IPA cannot
/// start one. The session model carries only generic failure text and never exposes raw platform errors.
/// </remarks>
internal sealed class IosSessionService : IClientSessionService, IAsyncDisposable
{
    private static readonly TimeSpan StopObservationTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan TunnelStatusPollInterval = TimeSpan.FromMilliseconds(500);

    private readonly object _gate = new();
    private readonly object _secretGate = new();
    private readonly List<ClientSessionLogEntry> _logs = new();
    private readonly Action<Action> _dispatch;
    private readonly ProfilePasswordStore _passwords;
    private readonly SemaphoreSlim _operations = new(1, 1);
    private readonly IosAdoptionGate _adoption = new();
    private readonly CancellationTokenSource _tunnelStatusPollCancellation = new();
    private ClientSessionSnapshot _snapshot;
    private long _revision = 1;
    private long _operation;
    private long _inFlightOperation;
    private long _secretSequence;
    private readonly IosTunnelSecretLedger _secrets = new();
    private IosTunnelPhase _phase = IosTunnelPhase.Stopped;
    private ClientProfile? _profile;
    private NETunnelProviderManager? _manager;
    private NETunnelProviderSession? _session;
    private string? _sessionSecretProfileId;
    private string? _sessionProfileId;
    private long _sessionSecretGeneration;
    private NSObject? _statusObserver;
    private NSObject? _foregroundObserver;
    private DateTimeOffset? _connectedSince;
    private List<TaskCompletionSource<bool>>? _terminalWaiters;
    private bool _disposed;

    internal IosSessionService(Action<Action> dispatch, ProfilePasswordStore passwords)
    {
        _dispatch = dispatch ?? throw new ArgumentNullException(nameof(dispatch));
        _passwords = passwords ?? throw new ArgumentNullException(nameof(passwords));
        _snapshot = IosTunnelSessionMapping.Map(IosTunnelPhase.Stopped, _revision, null, DateTimeOffset.UtcNow, null);
        _ = Task.Run(() => PollTunnelStatusAsync(_tunnelStatusPollCancellation.Token));

        try
        {
            // The extension is a separate process: on returning to the foreground the VPN connection may have
            // changed while the app was suspended, so re-read its status (or adopt it after an early launch).
            _foregroundObserver = UIApplication.Notifications.ObserveDidBecomeActive((_, _) => OnForeground());
        }
        catch (Exception)
        {
            _foregroundObserver = null;
        }

        BeginAdoption();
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
        return StartAfterAdoptionAsync(profile, ct);
    }

    private async Task<ClientSessionSnapshot> StartAfterAdoptionAsync(ClientProfile profile, CancellationToken ct)
    {
        ClientSessionSnapshot snapshot;
        List<TaskCompletionSource<bool>>? waiters = null;
        bool notify = false;
        bool schedule = false;
        long operation = 0;
        string? profileId = null;
        string? password = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(IosSessionService));
                if (!_adoption.IsPending)
                {
                    if (_phase == IosTunnelPhase.Failed && _session is not null)
                    {
                        // A failed stop may still own a live tunnel. Never overwrite it with a new start;
                        // the same profile can be observed/stopped again, while another profile conflicts.
                        if (Equals(_profile, profile))
                            return _snapshot;
                        throw new ClientSessionConflictException(_profile!, profile);
                    }
                    if (_phase is IosTunnelPhase.Stopped or IosTunnelPhase.Failed)
                    {
                        profileId = _passwords.FindProfileId(profile);
                        password = _passwords.ResolveFor(profile);
                        if (profileId is null)
                        {
                            _connectedSince = null;
                            waiters = PublishLocked(profile, IosTunnelPhase.Failed, IosTunnelFailure.ProfileUnavailable);
                            notify = true;
                        }
                        else if (string.IsNullOrEmpty(password))
                        {
                            _connectedSince = null;
                            waiters = PublishLocked(profile, IosTunnelPhase.Failed, IosTunnelFailure.PasswordMissing);
                            notify = true;
                        }
                        else
                        {
                            _connectedSince = null;
                            operation = ++_operation;
                            waiters = PublishLocked(profile, IosTunnelPhase.Starting, IosTunnelFailure.None);
                            _inFlightOperation = operation;
                            notify = true;
                            schedule = true;
                        }
                        snapshot = _snapshot;
                    }
                    else if (_phase == IosTunnelPhase.Connected)
                    {
                        if (Equals(_profile, profile))
                            return _snapshot;
                        throw new ClientSessionConflictException(_profile!, profile);
                    }
                    else
                    {
                        // Starting, reasserting or stopping: the in-flight transition already owns the session.
                        return _snapshot;
                    }
                    break;
                }
            }
            ct.ThrowIfCancellationRequested();
            // An early user Start must wait for the initial/foreground adoption pass instead of cancelling it
            // through _operation and racing its platform reads.
            await _adoption.WaitAsync(ct).ConfigureAwait(false);
        }

        if (schedule)
            _ = Task.Run(() => StartCoreAsync(operation, profile, profileId!, password!));
        if (notify)
            NotifyChanged();
        SignalWaiters(waiters);
        return snapshot;
    }

    public Task<ClientSessionSnapshot> StopAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (ct.IsCancellationRequested)
            return Task.FromCanceled<ClientSessionSnapshot>(ct);
        return StopAfterAdoptionAsync(ct);
    }

    private async Task<ClientSessionSnapshot> StopAfterAdoptionAsync(CancellationToken ct)
    {
        StopPlan plan;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(IosSessionService));
                if (!_adoption.IsPending)
                {
                    plan = PlanStopLocked();
                    break;
                }
            }
            ct.ThrowIfCancellationRequested();
            // Stopping during the adoption window must first observe what the system VPN is doing; otherwise
            // publishing Stopped with a null _session would leave a running extension untracked and unstoppable.
            await _adoption.WaitAsync(ct).ConfigureAwait(false);
        }
        return ExecuteStopPlan(plan);
    }

    public async Task<ClientSessionSnapshot> RestartAsync(ClientProfile profile, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();
        profile.Validate();

        TaskCompletionSource<bool>? waiter = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(IosSessionService));
                if (!_adoption.IsPending)
                {
                    if (!IsTerminal(_phase) || _session is not null)
                    {
                        waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        (_terminalWaiters ??= new List<TaskCompletionSource<bool>>()).Add(waiter);
                    }
                    break;
                }
            }
            ct.ThrowIfCancellationRequested();
            await _adoption.WaitAsync(ct).ConfigureAwait(false);
        }

        if (waiter is not null)
        {
            await StopAfterAdoptionAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                await waiter.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                lock (_gate)
                    _terminalWaiters?.Remove(waiter);
            }
        }

        ThrowIfDisposed();
        ct.ThrowIfCancellationRequested();
        return await StartAsync(profile, ct).ConfigureAwait(false);
    }

    public ClientSessionSnapshot ClearLogs()
    {
        ThrowIfDisposed();
        ClientSessionSnapshot snapshot;
        bool cleared;
        lock (_gate)
        {
            cleared = _logs.Count != 0;
            _logs.Clear();
            if (cleared)
                _snapshot = _snapshot with { Revision = ++_revision, UpdatedAt = DateTimeOffset.UtcNow };
            snapshot = _snapshot;
        }

        if (cleared)
            NotifyChanged();
        return snapshot;
    }

    public ValueTask DisposeAsync()
    {
        NSObject? foreground;
        NSObject? observer;
        NETunnelProviderSession? session;
        NETunnelProviderManager? manager;
        List<TaskCompletionSource<bool>>? waiters;
        lock (_gate)
        {
            if (_disposed)
                return ValueTask.CompletedTask;
            _disposed = true;
            _operation++;
            _inFlightOperation = 0;
            Changed = null;
            foreground = _foregroundObserver;
            observer = _statusObserver;
            session = _session;
            manager = _manager;
            waiters = _terminalWaiters;
            _foregroundObserver = null;
            _statusObserver = null;
            _session = null;
            _manager = null;
            _sessionSecretProfileId = null;
            _sessionProfileId = null;
            _sessionSecretGeneration = 0;
            _terminalWaiters = null;
            _tunnelStatusPollCancellation.Cancel();
        }

        if (foreground is not null)
        {
            try { foreground.Dispose(); } catch (Exception) { }
        }
        DisposeQuietly(observer, session, manager, stop: true);
        if (waiters is not null)
        {
            foreach (TaskCompletionSource<bool> waiter in waiters)
                waiter.TrySetException(new ObjectDisposedException(nameof(IosSessionService)));
        }
        return ValueTask.CompletedTask;
    }

    private readonly record struct StopPlan(
        ClientSessionSnapshot Snapshot,
        List<TaskCompletionSource<bool>>? Waiters,
        bool Notify,
        bool ScheduleStop,
        long Operation);

    /// <summary>Plans a stop while the caller holds _gate; the returned plan is executed after releasing it.</summary>
    private StopPlan PlanStopLocked()
    {
        List<TaskCompletionSource<bool>>? waiters = null;
        bool notify = false;
        bool scheduleStop = false;
        long operation = 0;
        if (_disposed)
            throw new ObjectDisposedException(nameof(IosSessionService));
        if (_phase == IosTunnelPhase.Stopped)
            return new StopPlan(_snapshot, null, false, false, 0);
        if (_phase == IosTunnelPhase.Stopping && _session is null)
            return new StopPlan(_snapshot, null, false, false, 0);

        operation = ++_operation;
        if (_session is null)
        {
            // Once adoption has completed there is no platform session attached (or the start has not attached
            // one yet): bumping _operation makes any in-flight start stale.
            _connectedSince = null;
            _sessionProfileId = null;
            waiters = PublishLocked(null, IosTunnelPhase.Stopped, IosTunnelFailure.None);
            notify = true;
        }
        else
        {
            if (_phase != IosTunnelPhase.Stopping)
            {
                waiters = PublishLocked(_profile, IosTunnelPhase.Stopping, IosTunnelFailure.None);
                notify = true;
            }
            scheduleStop = true;
            _inFlightOperation = operation;
        }
        return new StopPlan(_snapshot, waiters, notify, scheduleStop, operation);
    }

    private ClientSessionSnapshot ExecuteStopPlan(StopPlan plan)
    {
        if (plan.Notify)
            NotifyChanged();
        SignalWaiters(plan.Waiters);
        if (plan.ScheduleStop)
            _ = Task.Run(() => StopCoreAsync(plan.Operation));
        return plan.Snapshot;
    }

    /// <summary>
    /// Starts one adoption/foreground re-check pass. User commands wait on the gate instead of cancelling
    /// the pass, so an early Start/Stop observes the real system VPN state before deciding what to do.
    /// </summary>
    private void BeginAdoption()
    {
        TaskCompletionSource<bool>? completion = _adoption.TryBegin();
        if (completion is null)
            return;
        _ = Task.Run(async () =>
        {
            try
            {
                await InitializeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
            finally
            {
                _adoption.Complete(completion);
            }
        });
    }

    private async Task InitializeAsync()
    {
        try
        {
            NSArray loaded = await NETunnelProviderManager.LoadAllFromPreferencesAsync().ConfigureAwait(false);
            foreach (NSObject item in loaded)
            {
                if (item is not NETunnelProviderManager manager)
                    continue;
                if (manager.ProtocolConfiguration is not NETunnelProviderProtocol protocol)
                    continue;
                if (!string.Equals(protocol.ProviderBundleIdentifier, IosTunnelConstants.ExtensionBundleId, StringComparison.Ordinal))
                    continue;
                if (ReadConfiguration(protocol) is not { } configuration)
                    continue;
                if (manager.Connection is not NETunnelProviderSession session)
                    continue;

                NEVpnStatus status = session.Status;
                if (status is not (NEVpnStatus.Connecting or NEVpnStatus.Connected or NEVpnStatus.Reasserting or NEVpnStatus.Disconnecting))
                    continue;

                List<TaskCompletionSource<bool>>? waiters = null;
                lock (_secretGate)
                {
                    lock (_gate)
                    {
                        if (!IosTunnelLifecyclePolicy.CanAdopt(_disposed, _phase, _session is not null, _inFlightOperation != 0))
                            return;
                        _manager = manager;
                        _session = session;
                        _profile = IosTunnelSessionMapping.CreateDisplayProfile(configuration);
                        long secretGeneration = ++_secretSequence;
                        _secrets.Record(configuration.ProfileId, secretGeneration);
                        _sessionSecretProfileId = configuration.ProfileId;
                        _sessionProfileId = configuration.ProfileId;
                        _sessionSecretGeneration = secretGeneration;
                        try
                        {
                            _statusObserver = NEVpnConnection.Notifications.ObserveStatusDidChange(session, (_, _) => OnSessionStatusChanged(session));
                        }
                        catch (Exception)
                        {
                            _statusObserver = null;
                        }
                        _connectedSince = status == NEVpnStatus.Connected ? DateTimeOffset.UtcNow : null;
                        IosTunnelPhase phase = status switch
                        {
                            NEVpnStatus.Connected => IosTunnelPhase.Connected,
                            NEVpnStatus.Reasserting => IosTunnelPhase.Reasserting,
                            NEVpnStatus.Disconnecting => IosTunnelPhase.Stopping,
                            _ => IosTunnelPhase.Starting,
                        };
                        waiters = PublishLocked(_profile, phase, IosTunnelFailure.None);
                    }
                }
                NotifyChanged();
                SignalWaiters(waiters);
                return;
            }
        }
        catch (Exception)
        {
        }
    }

    private void OnForeground()
    {
        NETunnelProviderSession? session;
        lock (_gate)
        {
            if (_disposed)
                return;
            session = _session;
            if (IosTunnelLifecyclePolicy.CanAdopt(_disposed, _phase, _session is not null, _inFlightOperation != 0))
                BeginAdoption();
        }

        if (session is not null)
            OnSessionStatusChanged(session);
    }

    private async Task StartCoreAsync(long operation, ClientProfile profile, string profileId, string password)
    {
        await _operations.WaitAsync().ConfigureAwait(false);
        NETunnelProviderManager? manager = null;
        NETunnelProviderSession? session = null;
        NSObject? observer = null;
        bool attached = false;
        bool secretSaved = false;
        bool tunnelStarted = false;
        long secretGeneration = 0;
        try
        {
            if (!IsCurrent(operation))
                return;

            if (profile.UpstreamStreams)
            {
                FailStart(operation, profile, IosTunnelFailure.UnsupportedUpstreamStreams);
                return;
            }
            if (profile.Carrier == CarrierSelectionMode.FakeTcp)
            {
                FailStart(operation, profile, IosTunnelFailure.UnsupportedCarrier);
                return;
            }

            try
            {
                byte[] psk = PasswordKeyDerivation.DerivePsk(password);
                lock (_secretGate)
                {
                    try
                    {
                        IosTunnelSecretStore.Save(profileId, psk);
                        secretSaved = true;
                        lock (_gate)
                        {
                            secretGeneration = ++_secretSequence;
                            _secrets.Record(profileId, secretGeneration);
                        }
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(psk);
                    }
                }
            }
            catch (Exception)
            {
                FailStart(operation, profile, IosTunnelFailure.SecretStorageFailed);
                return;
            }

            if (!IsCurrent(operation))
                return;

            try
            {
                IosTunnelConfiguration configuration = IosTunnelSessionMapping.CreateConfiguration(profile, profileId);
                if (!configuration.Validate(out _))
                {
                    FailStart(operation, profile, IosTunnelFailure.ConfigurationInvalid);
                    return;
                }

                NSArray loaded = await NETunnelProviderManager.LoadAllFromPreferencesAsync().ConfigureAwait(false);
                if (!IsCurrent(operation))
                    return;

                manager = FindManager(loaded, profileId) ?? new NETunnelProviderManager();
                var protocol = new NETunnelProviderProtocol
                {
                    ProviderBundleIdentifier = IosTunnelConstants.ExtensionBundleId,
                    ServerAddress = profile.ServerHost,
                    // Only the non-secret profile settings are stored here; the derived session key stays in the keychain.
                    ProviderConfiguration = new NSDictionary<NSString, NSObject>(
                        new[] { new NSString(IosTunnelConstants.ProviderConfigurationKey) },
                        new NSObject[] { new NSString(configuration.ToJson()) }),
                };
                manager.LocalizedDescription = "Tsubasa-Sharp - " + profile.Name;
                manager.OnDemandEnabled = false;
                manager.Enabled = true;
                manager.ProtocolConfiguration = protocol;

                await manager.SaveToPreferencesAsync().ConfigureAwait(false);
                if (!IsCurrent(operation))
                    return;
                await manager.LoadFromPreferencesAsync().ConfigureAwait(false);
                if (!IsCurrent(operation))
                    return;

                session = manager.Connection as NETunnelProviderSession;
                if (session is null)
                {
                    FailStart(operation, profile, IosTunnelFailure.VpnConfigurationInvalid);
                    return;
                }

                observer = NEVpnConnection.Notifications.ObserveStatusDidChange(session, (_, _) => OnSessionStatusChanged(session));
                lock (_gate)
                {
                    if (_disposed || _operation != operation)
                        return;
                    _manager = manager;
                    _session = session;
                    _statusObserver = observer;
                    _sessionSecretProfileId = profileId;
                    _sessionProfileId = profileId;
                    _sessionSecretGeneration = secretGeneration;
                    attached = true;
                }

                bool started;
                NSError? error = null;
                // Discard counters published by a previous extension run before this session starts.
                IosTunnelStatusDefaults.Clear();
                try
                {
                    started = session.StartTunnel(null, out error);
                }
                catch (NSErrorException ex)
                {
                    FailStart(operation, profile, ClassifyVpnError(ex.Error));
                    return;
                }
                catch (Exception)
                {
                    FailStart(operation, profile, IosTunnelFailure.TunnelStartFailed);
                    return;
                }

                if (!started)
                    FailStart(operation, profile, ClassifyVpnError(error));
                else
                    tunnelStarted = true;
                // Success: the attached session stays owned by this service; VPN status notifications drive
                // Connecting -> Connected -> Reasserting/Disconnecting -> Stopped or Failed.
            }
            catch (NSErrorException ex)
            {
                FailStart(operation, profile, ClassifyVpnError(ex.Error));
            }
            catch (Exception)
            {
                FailStart(operation, profile, IosTunnelFailure.TunnelStartFailed);
            }
        }
        finally
        {
            if (!attached)
            {
                if (observer is not null)
                {
                    try { observer.Dispose(); } catch (Exception) { }
                }
                if (session is not null)
                {
                    try { session.Dispose(); } catch (Exception) { }
                }
                if (manager is not null)
                {
                    try { manager.Dispose(); } catch (Exception) { }
                }
            }
            if (secretSaved && !tunnelStarted)
            {
                // A failed or superseded start (including a stop before StartTunnel completed) must not leave
                // the derived session key in the App Group keychain; a later start saves it again first.
                RemoveSecretIfOwned(profileId, secretGeneration);
            }
            lock (_gate)
            {
                if (_inFlightOperation == operation)
                    _inFlightOperation = 0;
            }
            _operations.Release();
        }
    }

    private async Task StopCoreAsync(long operation)
    {
        await _operations.WaitAsync().ConfigureAwait(false);
        NETunnelProviderSession? session = null;
        NSObject? toDisposeObserver = null;
        NETunnelProviderSession? toDisposeSession = null;
        NETunnelProviderManager? toDisposeManager = null;
        string? secretProfileId = null;
        long secretGeneration = 0;
        List<TaskCompletionSource<bool>>? waiters = null;
        bool notify = false;
        try
        {
            lock (_gate)
            {
                if (_disposed || _operation != operation || _phase != IosTunnelPhase.Stopping)
                    return;
                session = _session;
                if (session is null)
                    return;
            }

            try { session.StopTunnel(); } catch (Exception) { }

            // StopTunnel has no completion callback; observe the connection status until iOS reports it ended,
            // bounded so a slow or unreachable system VPN daemon cannot keep the UI in Stopping. The status
            // observer stays attached meanwhile, so an asynchronous Disconnected event can finish the stop.
            IosObservedVpnStatus lastStatus = IosObservedVpnStatus.Unknown;
            bool statusQueryFailed = false;
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            while (elapsed.Elapsed < StopObservationTimeout)
            {
                try
                {
                    lastStatus = MapObservedVpnStatus(session.Status);
                }
                catch (Exception)
                {
                    statusQueryFailed = true;
                    break;
                }
                if (IosTunnelLifecyclePolicy.IsVerifiedStopped(lastStatus))
                    break;
                await Task.Delay(50).ConfigureAwait(false);
            }

            IosStopResolution resolution = IosTunnelLifecyclePolicy.ResolveStop(lastStatus, statusQueryFailed);
            lock (_gate)
            {
                if (_disposed || _operation != operation || _phase != IosTunnelPhase.Stopping)
                    return;
                if (!ReferenceEquals(_session, session))
                    return;
                if (resolution == IosStopResolution.VerifiedStopped)
                {
                    toDisposeObserver = _statusObserver;
                    toDisposeSession = _session;
                    toDisposeManager = _manager;
                    secretProfileId = _sessionSecretProfileId;
                    secretGeneration = _sessionSecretGeneration;
                    _session = null;
                    _manager = null;
                    _statusObserver = null;
                    _sessionSecretProfileId = null;
                    _sessionProfileId = null;
                    _sessionSecretGeneration = 0;
                    _connectedSince = null;
                    waiters = PublishLocked(null, IosTunnelPhase.Stopped, IosTunnelFailure.None);
                    notify = true;
                }
                else
                {
                    // The stop was not verified: the system may still be connected/connecting or status
                    // queries may be failing. Keep session, manager, observer and keychain session key owned so
                    // a later foreground re-check or stop retry can still control the live VPN.
                    waiters = PublishLocked(_profile, IosTunnelPhase.Failed, IosTunnelFailure.TunnelStopUnconfirmed);
                    notify = true;
                }
            }
        }
        finally
        {
            DisposeQuietly(toDisposeObserver, toDisposeSession, toDisposeManager, stop: false);
            if (secretProfileId is { Length: > 0 })
                RemoveSecretIfOwned(secretProfileId, secretGeneration);
            lock (_gate)
            {
                if (_inFlightOperation == operation)
                    _inFlightOperation = 0;
            }
            _operations.Release();
            if (notify)
                NotifyChanged();
            SignalWaiters(waiters);
        }
    }

    private void FailStart(long operation, ClientProfile profile, IosTunnelFailure failure)
    {
        NETunnelProviderSession? session;
        NSObject? observer;
        NETunnelProviderManager? manager;
        List<TaskCompletionSource<bool>>? waiters;
        lock (_gate)
        {
            if (_disposed || _operation != operation)
                return;
            session = _session;
            observer = _statusObserver;
            manager = _manager;
            _session = null;
            _statusObserver = null;
            _manager = null;
            _sessionSecretProfileId = null;
            _sessionProfileId = null;
            _sessionSecretGeneration = 0;
            _connectedSince = null;
            waiters = PublishLocked(_profile ?? profile, IosTunnelPhase.Failed, failure);
        }

        DisposeQuietly(observer, session, manager, stop: true);
        NotifyChanged();
        SignalWaiters(waiters);
    }

    private void OnSessionStatusChanged(NETunnelProviderSession session)
    {
        NEVpnStatus status;
        try
        {
            status = session.Status;
        }
        catch (Exception)
        {
            return;
        }

        NSObject? observerToDispose = null;
        NETunnelProviderSession? sessionToDispose = null;
        NETunnelProviderManager? managerToDispose = null;
        string? secretProfileId = null;
        long secretGeneration = 0;
        List<TaskCompletionSource<bool>>? waiters = null;
        bool notify = false;

        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(_session, session))
                return;

            IosTunnelPhase phase = _phase;
            switch (status)
            {
                case NEVpnStatus.Connected:
                    if (phase is IosTunnelPhase.Starting or IosTunnelPhase.Reasserting or IosTunnelPhase.Failed)
                    {
                        _connectedSince = DateTimeOffset.UtcNow;
                        waiters = PublishLocked(_profile, IosTunnelPhase.Connected, IosTunnelFailure.None);
                        notify = true;
                    }
                    break;
                case NEVpnStatus.Connecting:
                    if (phase is IosTunnelPhase.Connected or IosTunnelPhase.Failed)
                    {
                        _connectedSince = null;
                        waiters = PublishLocked(_profile, IosTunnelPhase.Starting, IosTunnelFailure.None);
                        notify = true;
                    }
                    break;
                case NEVpnStatus.Reasserting:
                    if (phase is IosTunnelPhase.Connected or IosTunnelPhase.Starting or IosTunnelPhase.Failed)
                    {
                        waiters = PublishLocked(_profile, IosTunnelPhase.Reasserting, IosTunnelFailure.None);
                        notify = true;
                    }
                    break;
                case NEVpnStatus.Disconnecting:
                    if (phase is IosTunnelPhase.Starting or IosTunnelPhase.Connected or IosTunnelPhase.Reasserting or IosTunnelPhase.Failed)
                    {
                        waiters = PublishLocked(_profile, IosTunnelPhase.Stopping, IosTunnelFailure.None);
                        notify = true;
                    }
                    break;
                case NEVpnStatus.Disconnected:
                case NEVpnStatus.Invalid:
                    if (phase is IosTunnelPhase.Starting or IosTunnelPhase.Connected or IosTunnelPhase.Reasserting)
                    {
                        // iOS ended the tunnel while the user still expected it to be up.
                        observerToDispose = _statusObserver;
                        sessionToDispose = _session;
                        managerToDispose = _manager;
                        secretProfileId = _sessionSecretProfileId;
                        secretGeneration = _sessionSecretGeneration;
                        _statusObserver = null;
                        _session = null;
                        _manager = null;
                        _sessionSecretProfileId = null;
                        _sessionProfileId = null;
                        _sessionSecretGeneration = 0;
                        _connectedSince = null;
                        waiters = PublishLocked(_profile, IosTunnelPhase.Failed, IosTunnelFailure.TunnelStoppedUnexpectedly);
                        notify = true;
                    }
                    else if (phase is IosTunnelPhase.Stopping or IosTunnelPhase.Failed)
                    {
                        // Finish a stop (including a retry after an unconfirmed stop): once iOS reports
                        // Disconnected/Invalid, detach everything and let the verified stop release the secret.
                        observerToDispose = _statusObserver;
                        sessionToDispose = _session;
                        managerToDispose = _manager;
                        secretProfileId = _sessionSecretProfileId;
                        secretGeneration = _sessionSecretGeneration;
                        _statusObserver = null;
                        _session = null;
                        _manager = null;
                        _sessionSecretProfileId = null;
                        _sessionProfileId = null;
                        _sessionSecretGeneration = 0;
                        _connectedSince = null;
                        waiters = PublishLocked(null, IosTunnelPhase.Stopped, IosTunnelFailure.None);
                        notify = true;
                    }
                    break;
            }
        }

        if (observerToDispose is not null || sessionToDispose is not null || managerToDispose is not null)
            DisposeQuietly(observerToDispose, sessionToDispose, managerToDispose, stop: false);
        if (secretProfileId is { Length: > 0 })
            ScheduleSecretCleanup(secretProfileId, secretGeneration);
        if (notify)
            NotifyChanged();
        SignalWaiters(waiters);
    }

    private List<TaskCompletionSource<bool>>? PublishLocked(ClientProfile? profile, IosTunnelPhase phase, IosTunnelFailure failure)
    {
        if (_disposed)
            return null;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        _phase = phase;
        _profile = profile;
        _revision++;
        _snapshot = IosTunnelSessionMapping.Map(phase, _revision, profile, now, _connectedSince, failure);
        _logs.Add(new ClientSessionLogEntry(now, IosTunnelSessionMapping.DescribeLogLevel(phase), IosTunnelSessionMapping.DescribeLog(phase, failure)));
        while (_logs.Count > IosTunnelSessionMapping.LogCapacity)
            _logs.RemoveAt(0);

        if (!IsTerminal(phase))
            return null;
        List<TaskCompletionSource<bool>>? waiters = _terminalWaiters;
        _terminalWaiters = null;
        return waiters;
    }

    private void NotifyChanged()
    {
        try
        {
            _dispatch(() =>
            {
                EventHandler? handler;
                lock (_gate)
                {
                    if (_disposed)
                        return;
                    handler = Changed;
                }
                if (handler is null)
                    return;
                foreach (Delegate target in handler.GetInvocationList())
                {
                    try
                    {
                        ((EventHandler)target)(this, EventArgs.Empty);
                    }
                    catch (Exception)
                    {
                    }
                }
            });
        }
        catch (Exception)
        {
        }
    }

    private static void SignalWaiters(List<TaskCompletionSource<bool>>? waiters)
    {
        if (waiters is null)
            return;
        foreach (TaskCompletionSource<bool> waiter in waiters)
            waiter.TrySetResult(true);
    }

    private async Task PollTunnelStatusAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TunnelStatusPollInterval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            try
            {
                RefreshTunnelStatus();
            }
            catch (Exception)
            {
            }
        }
    }

    private void RefreshTunnelStatus()
    {
        string profileId;
        lock (_gate)
        {
            if (_disposed || _phase != IosTunnelPhase.Connected || _profile is null || _sessionProfileId is null)
                return;
            profileId = _sessionProfileId;
        }

        ClientTunnelStatus? tunnel = IosTunnelStatusDefaults.TryRead(profileId);
        ClientSessionSnapshot? changed = null;
        lock (_gate)
        {
            if (_disposed || _phase != IosTunnelPhase.Connected || _profile is null ||
                !string.Equals(_sessionProfileId, profileId, StringComparison.Ordinal) ||
                Equals(_snapshot.TunnelStatus, tunnel))
                return;
            _revision++;
            _snapshot = IosTunnelSessionMapping.Map(
                _phase, _revision, _profile, DateTimeOffset.UtcNow, _connectedSince, IosTunnelFailure.None, tunnel);
            changed = _snapshot;
        }

        if (changed is not null)
            NotifyChanged();
    }

    private static bool IsTerminal(IosTunnelPhase phase) => phase is IosTunnelPhase.Stopped or IosTunnelPhase.Failed;

    private bool IsCurrent(long operation)
    {
        lock (_gate)
            return !_disposed && _operation == operation;
    }

    private static IosObservedVpnStatus MapObservedVpnStatus(NEVpnStatus status) => status switch
    {
        NEVpnStatus.Invalid => IosObservedVpnStatus.Invalid,
        NEVpnStatus.Disconnected => IosObservedVpnStatus.Disconnected,
        NEVpnStatus.Connecting => IosObservedVpnStatus.Connecting,
        NEVpnStatus.Connected => IosObservedVpnStatus.Connected,
        NEVpnStatus.Reasserting => IosObservedVpnStatus.Reasserting,
        NEVpnStatus.Disconnecting => IosObservedVpnStatus.Disconnecting,
        _ => IosObservedVpnStatus.Unknown,
    };

    private void ScheduleSecretCleanup(string profileId, long generation)
    {
        if (generation <= 0)
            return;
        _ = Task.Run(async () =>
        {
            try
            {
                await _operations.WaitAsync().ConfigureAwait(false);
                try { RemoveSecretIfOwned(profileId, generation); }
                finally { _operations.Release(); }
            }
            catch (Exception)
            {
            }
        });
    }

    private void RemoveSecretIfOwned(string profileId, long generation)
    {
        if (generation <= 0)
            return;
        lock (_secretGate)
        {
            lock (_gate)
            {
                if (!_secrets.IsCurrent(profileId, generation))
                    return;
            }
            try
            {
                IosTunnelSecretStore.Remove(profileId);
                lock (_gate)
                    _secrets.Forget(profileId, generation);
            }
            catch (Exception)
            {
                // Keep the ledger entry so a later cleanup for this exact generation can retry.
            }
        }
    }

    private void ThrowIfDisposed()
    {
        lock (_gate)
            ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private static NETunnelProviderManager? FindManager(NSArray loaded, string profileId)
    {
        foreach (NSObject item in loaded)
        {
            if (item is not NETunnelProviderManager manager)
                continue;
            if (manager.ProtocolConfiguration is not NETunnelProviderProtocol protocol)
                continue;
            if (!string.Equals(protocol.ProviderBundleIdentifier, IosTunnelConstants.ExtensionBundleId, StringComparison.Ordinal))
                continue;
            if (ReadConfiguration(protocol) is not { } configuration)
                continue;
            if (string.Equals(configuration.ProfileId, profileId, StringComparison.Ordinal))
                return manager;
        }
        return null;
    }

    private static IosTunnelConfiguration? ReadConfiguration(NETunnelProviderProtocol protocol)
    {
        NSDictionary<NSString, NSObject>? providerConfiguration = protocol.ProviderConfiguration;
        if (providerConfiguration is null)
            return null;
        NSObject? value = providerConfiguration[new NSString(IosTunnelConstants.ProviderConfigurationKey)];
        string? json = (value as NSString)?.ToString();
        return IosTunnelConfiguration.TryParse(json, out IosTunnelConfiguration? configuration, out _) ? configuration : null;
    }

    private static IosTunnelFailure ClassifyVpnError(NSError? error)
    {
        if (error is not null && string.Equals(error.Domain, "NEVPNErrorDomain", StringComparison.Ordinal))
        {
            return (NEVpnError)(long)error.Code switch
            {
                NEVpnError.ConfigurationInvalid => IosTunnelFailure.VpnConfigurationInvalid,
                NEVpnError.ConfigurationDisabled => IosTunnelFailure.VpnConfigurationDisabled,
                NEVpnError.ConfigurationReadWriteFailed => IosTunnelFailure.VpnConfigurationReadWriteFailed,
                _ => IosTunnelFailure.TunnelStartFailed,
            };
        }
        return IosTunnelFailure.TunnelStartFailed;
    }

    private static void DisposeQuietly(NSObject? observer, NETunnelProviderSession? session, NETunnelProviderManager? manager, bool stop)
    {
        if (observer is not null)
        {
            try { observer.Dispose(); } catch (Exception) { }
        }
        if (session is not null)
        {
            if (stop)
            {
                try { session.StopTunnel(); } catch (Exception) { }
            }
            try { session.Dispose(); } catch (Exception) { }
        }
        if (manager is not null)
        {
            try { manager.Dispose(); } catch (Exception) { }
        }
    }
}
