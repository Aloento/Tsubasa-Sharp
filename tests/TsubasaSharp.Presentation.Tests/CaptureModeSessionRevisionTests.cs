using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation.Localization;
using Xunit;

namespace TsubasaSharp.Presentation.Tests;

public sealed class CaptureModeSessionRevisionTests
{
    private sealed class CaptureStore : ICapturePreferencesStore
    {
        public CapturePreferences Current { get; set; } = CapturePreferences.Default;
        public Exception? SaveError { get; set; }
        public int SaveCalls { get; private set; }

        public CapturePreferences Load() => Current;

        public void Save(CapturePreferences preferences)
        {
            SaveCalls++;
            if (SaveError is not null) throw SaveError;
            Current = preferences.Normalize();
        }
    }

    private sealed class ProxyControl : ISystemProxySessionControl
    {
        public bool IsSystemProxySupported { get; set; } = true;
        public Func<bool, ClientCaptureControlResult>? OnSet;
        public Func<bool, CancellationToken, Task<ClientCaptureControlResult>>? OnSetAsync;
        public List<bool> Calls { get; } = new();

        public Task<ClientCaptureControlResult> SetSystemProxyEnabledAsync(bool enabled, CancellationToken ct = default)
        {
            Calls.Add(enabled);
            if (OnSetAsync is not null) return OnSetAsync(enabled, ct);
            return Task.FromResult(OnSet?.Invoke(enabled)
                ?? new ClientCaptureControlResult(true, ClientCaptureState.Inactive, null, SystemProxyCaptureFailure.None));
        }
    }

    private static ClientSessionSnapshot TunRunning(long revision, long bytesDown = 60) =>
        FakeSession.MakeSnapshot(revision, ClientConnectionState.Connected, ClientProfile.Basic, null, null, null, 1, 3, 40, bytesDown, DateTimeOffset.UnixEpoch) with
        {
            Lifecycle = ClientLifecycleState.Running,
            CaptureMode = ClientCaptureMode.Tun,
            CaptureState = ClientCaptureState.Active,
            CaptureRoles = SystemProxyEndpointRole.All,
            Health = ClientSessionHealth.Healthy,
            HealthEvidenceAt = DateTimeOffset.UnixEpoch,
        };

    private static ClientSessionSnapshot ProxyRunning(long revision, long bytesDown = 60) =>
        FakeSession.MakeSnapshot(revision, ClientConnectionState.Connected, ClientProfile.Basic, "127.0.0.1", 1080, null, 2, 5, 100, bytesDown, DateTimeOffset.UnixEpoch) with
        {
            Lifecycle = ClientLifecycleState.Running,
            CaptureMode = ClientCaptureMode.SystemProxy,
            CaptureState = ClientCaptureState.Active,
            CaptureRoles = SystemProxyEndpointRole.All,
            Health = ClientSessionHealth.Healthy,
            HealthEvidenceAt = DateTimeOffset.UnixEpoch,
        };

    private static ClientSessionSnapshot Stopped(long revision, ClientCaptureMode mode) =>
        FakeSession.MakeSnapshot(revision, ClientConnectionState.Disconnected) with
        {
            Lifecycle = ClientLifecycleState.Stopped,
            CaptureMode = mode,
            CaptureState = ClientCaptureState.Inactive,
            CaptureRoles = SystemProxyEndpointRole.None,
            Health = ClientSessionHealth.Unknown,
        };

    [Fact]
    public async Task TunToSystemProxy_StartAndEvents_AreAcceptedAfterHighTunRevisions()
    {
        var store = new CaptureStore { Current = new CapturePreferences { Mode = ClientCaptureMode.Tun } };
        var proxy = new FakeSession(FakeSession.MakeSnapshot(revision: 0));
        var tun = new FakeSession();
        var control = new ProxyControl();
        await using var service = new CaptureModeSessionService(proxy, control, tun, store);
        var loc = LocalizationService.Shared;
        var profiles = new FakeActiveProfile();
        profiles.Set(ClientProfile.Basic);
        using var dashboard = new DashboardViewModel(service, loc, profiles);
        using var connections = new ConnectionsViewModel(service, loc);

        tun.OnStart = (_, _) =>
        {
            ClientSessionSnapshot snapshot = TunRunning(9000);
            tun.SetSnapshot(snapshot);
            return Task.FromResult(snapshot);
        };
        await dashboard.StartAsync();
        Assert.True(dashboard.IsProtected);
        Assert.Equal(ClientCaptureMode.Tun, dashboard.CaptureMode);

        tun.OnStop = _ =>
        {
            ClientSessionSnapshot snapshot = Stopped(9005, ClientCaptureMode.Tun);
            tun.SetSnapshot(snapshot);
            return Task.FromResult(snapshot);
        };
        await dashboard.StopAsync();
        Assert.False(dashboard.IsProtected);
        long afterTunStop = service.Snapshot.Revision;

        ClientCaptureControlResult switched = await service.SetCaptureModeAsync(ClientCaptureMode.SystemProxy);
        Assert.True(switched.Succeeded);
        Assert.Equal(new[] { true }, control.Calls);
        Assert.Equal(ClientCaptureMode.SystemProxy, service.Preferences.Mode);
        Assert.Equal(ClientCaptureMode.SystemProxy, store.Current.Mode);
        Assert.Equal(ClientCaptureMode.SystemProxy, dashboard.CaptureMode);
        Assert.Equal(ClientCaptureMode.SystemProxy, service.Snapshot.CaptureMode);
        Assert.True(service.Snapshot.Revision > afterTunStop);

        // Coordinator-backed proxy revisions are far below TUN's stream (now at 9005).
        long beforeProxyStart = service.Snapshot.Revision;
        proxy.OnStart = (_, _) =>
        {
            ClientSessionSnapshot snapshot = ProxyRunning(2);
            proxy.SetSnapshot(snapshot);
            return Task.FromResult(snapshot);
        };
        await dashboard.StartAsync();
        ClientSessionSnapshot started = service.Snapshot;
        Assert.True(started.Revision > beforeProxyStart);
        Assert.True(started.IsProtected);
        Assert.Equal(ClientCaptureMode.SystemProxy, started.CaptureMode);
        Assert.True(dashboard.IsProtected);
        Assert.True(dashboard.IsRunning);
        Assert.Equal(ClientCaptureMode.SystemProxy, dashboard.CaptureMode);
        Assert.True(connections.IsProtected);
        Assert.True(connections.IsConnected);
        Assert.True(connections.IsActive);

        // A later stats event (raw revision 3) must also pass the view models' stale-revision filter.
        long afterProxyStart = service.Snapshot.Revision;
        proxy.SetSnapshot(ProxyRunning(3, bytesDown: 4096));
        Assert.True(service.Snapshot.Revision > afterProxyStart);
        Assert.Equal(4096, service.Snapshot.BytesDown);
        Assert.True(dashboard.IsProtected);
        Assert.True(dashboard.IsRunning);
        Assert.True(connections.IsProtected);
        Assert.True(connections.IsActive);
    }

    [Fact]
    public async Task SystemProxyToTun_StartRestartAndEvents_AreAcceptedAfterHighProxyRevisions()
    {
        var store = new CaptureStore { Current = new CapturePreferences { Mode = ClientCaptureMode.SystemProxy } };
        var proxy = new FakeSession();
        var tun = new FakeSession();
        var control = new ProxyControl();
        await using var service = new CaptureModeSessionService(proxy, control, tun, store);
        var loc = LocalizationService.Shared;
        var profiles = new FakeActiveProfile();
        profiles.Set(ClientProfile.Basic);
        using var dashboard = new DashboardViewModel(service, loc, profiles);
        using var connections = new ConnectionsViewModel(service, loc);

        proxy.OnStart = (_, _) =>
        {
            ClientSessionSnapshot snapshot = ProxyRunning(7000);
            proxy.SetSnapshot(snapshot);
            return Task.FromResult(snapshot);
        };
        await dashboard.StartAsync();
        Assert.True(dashboard.IsProtected);
        Assert.Equal(ClientCaptureMode.SystemProxy, dashboard.CaptureMode);

        proxy.OnStop = _ =>
        {
            ClientSessionSnapshot snapshot = Stopped(7050, ClientCaptureMode.SystemProxy);
            proxy.SetSnapshot(snapshot);
            return Task.FromResult(snapshot);
        };
        await dashboard.StopAsync();
        long afterProxyStop = service.Snapshot.Revision;

        ClientCaptureControlResult switched = await service.SetCaptureModeAsync(ClientCaptureMode.Tun);
        Assert.True(switched.Succeeded);
        Assert.Equal(new[] { false }, control.Calls);
        Assert.Equal(ClientCaptureMode.Tun, service.Preferences.Mode);
        Assert.Equal(ClientCaptureMode.Tun, store.Current.Mode);
        Assert.Equal(ClientCaptureMode.Tun, dashboard.CaptureMode);
        Assert.Equal(ClientCaptureMode.Tun, service.Snapshot.CaptureMode);
        Assert.True(service.Snapshot.Revision > afterProxyStop);

        // TUN raw revisions are far below the coordinator's stream (now at 7050).
        long beforeTunStart = service.Snapshot.Revision;
        tun.OnStart = (_, _) =>
        {
            ClientSessionSnapshot snapshot = TunRunning(4);
            tun.SetSnapshot(snapshot);
            return Task.FromResult(snapshot);
        };
        await dashboard.StartAsync();
        ClientSessionSnapshot started = service.Snapshot;
        Assert.True(started.Revision > beforeTunStart);
        Assert.True(started.IsProtected);
        Assert.Equal(ClientCaptureMode.Tun, started.CaptureMode);
        Assert.True(dashboard.IsProtected);
        Assert.Equal(ClientCaptureMode.Tun, dashboard.CaptureMode);
        Assert.True(connections.IsProtected);

        // Restart also goes through the service-owned revision stream.
        tun.OnStart = (_, _) =>
        {
            ClientSessionSnapshot snapshot = TunRunning(5, bytesDown: 8192);
            tun.SetSnapshot(snapshot);
            return Task.FromResult(snapshot);
        };
        long beforeRestart = service.Snapshot.Revision;
        ClientSessionSnapshot restarted = await service.RestartAsync(ClientProfile.Basic);
        Assert.True(restarted.Revision > beforeRestart);
        Assert.True(dashboard.IsProtected);
        Assert.Equal(8192, service.Snapshot.BytesDown);

        long beforeEvent = service.Snapshot.Revision;
        tun.SetSnapshot(TunRunning(6, bytesDown: 12288));
        Assert.True(service.Snapshot.Revision > beforeEvent);
        Assert.Equal(12288, service.Snapshot.BytesDown);
        Assert.True(dashboard.IsProtected);
        Assert.True(connections.IsProtected);
    }

    [Fact]
    public async Task FreshInstance_StartsAtRevisionZero_AndNeverLeaksHighBackendRevisions()
    {
        var store = new CaptureStore { Current = new CapturePreferences { Mode = ClientCaptureMode.Tun } };
        var proxy = new FakeSession(ProxyRunning(7000));
        var tun = new FakeSession(TunRunning(9000));
        var control = new ProxyControl();
        await using var service = new CaptureModeSessionService(proxy, control, tun, store);

        Assert.Equal(0, service.Snapshot.Revision);
        Assert.Equal(ClientConnectionState.Disconnected, service.Snapshot.State);
        Assert.False(service.Snapshot.IsProtected);
        Assert.Equal(ClientCaptureMode.Tun, service.Snapshot.CaptureMode);

        tun.OnStart = (_, _) =>
        {
            ClientSessionSnapshot snapshot = TunRunning(9001);
            tun.SetSnapshot(snapshot);
            return Task.FromResult(snapshot);
        };
        ClientSessionSnapshot started = await service.StartAsync(ClientProfile.Basic);
        Assert.True(started.Revision > 0);
        Assert.True(started.Revision < 9000);
        Assert.Equal(service.Snapshot.Revision, started.Revision);
        Assert.True(started.IsProtected);
    }

    [Fact]
    public async Task SaveFailure_RollsBackArmingAndLeavesStoredAndPublishedModeUnchanged()
    {
        var store = new CaptureStore { Current = new CapturePreferences { Mode = ClientCaptureMode.Tun } };
        var proxy = new FakeSession(FakeSession.MakeSnapshot());
        var tun = new FakeSession(FakeSession.MakeSnapshot());
        var control = new ProxyControl();
        await using var service = new CaptureModeSessionService(proxy, control, tun, store);
        ClientSessionSnapshot before = service.Snapshot;

        store.SaveError = new IOException("disk full");
        ClientCaptureControlResult armFailed = await service.SetCaptureModeAsync(ClientCaptureMode.SystemProxy);
        Assert.False(armFailed.Succeeded);
        Assert.Contains("Could not save capture preferences", armFailed.ErrorMessage);
        Assert.Equal(new[] { true, false }, control.Calls);
        Assert.Equal(ClientCaptureMode.Tun, service.Preferences.Mode);
        Assert.Equal(ClientCaptureMode.Tun, store.Current.Mode);
        Assert.Equal(ClientCaptureMode.Tun, service.Snapshot.CaptureMode);
        Assert.Equal(before.Revision, service.Snapshot.Revision);
        Assert.Equal(before.State, service.Snapshot.State);

        // The rollback must not poison a later retry of the same transition.
        store.SaveError = null;
        ClientCaptureControlResult switched = await service.SetCaptureModeAsync(ClientCaptureMode.SystemProxy);
        Assert.True(switched.Succeeded);
        Assert.Equal(new[] { true, false, true }, control.Calls);
        Assert.Equal(ClientCaptureMode.SystemProxy, store.Current.Mode);
        Assert.True(service.Snapshot.Revision > before.Revision);

        // Reverse direction: disarm before saving, re-arm when Save fails.
        long beforeReverse = service.Snapshot.Revision;
        store.SaveError = new IOException("disk full");
        ClientCaptureControlResult disarmFailed = await service.SetCaptureModeAsync(ClientCaptureMode.Tun);
        Assert.False(disarmFailed.Succeeded);
        Assert.Equal(new[] { true, false, true, false, true }, control.Calls);
        Assert.Equal(ClientCaptureMode.SystemProxy, service.Preferences.Mode);
        Assert.Equal(ClientCaptureMode.SystemProxy, store.Current.Mode);
        Assert.Equal(ClientCaptureMode.SystemProxy, service.Snapshot.CaptureMode);
        Assert.Equal(beforeReverse, service.Snapshot.Revision);
    }

    [Fact]
    public async Task ArmFailure_DoesNotPersistOrPublishTheUnappliedMode()
    {
        var store = new CaptureStore { Current = new CapturePreferences { Mode = ClientCaptureMode.Tun } };
        var control = new ProxyControl
        {
            OnSet = _ => new ClientCaptureControlResult(false, ClientCaptureState.Inactive,
                "coordinator rejected the capture change", SystemProxyCaptureFailure.Unknown),
        };
        await using (var service = new CaptureModeSessionService(new FakeSession(), control, new FakeSession(), store))
        {
            ClientSessionSnapshot before = service.Snapshot;
            ClientCaptureControlResult result = await service.SetCaptureModeAsync(ClientCaptureMode.SystemProxy);
            Assert.False(result.Succeeded);
            Assert.Equal("coordinator rejected the capture change", result.ErrorMessage);
            Assert.Equal(SystemProxyCaptureFailure.Unknown, result.Failure);
            Assert.Equal(new[] { true }, control.Calls);
            Assert.Equal(0, store.SaveCalls);
            Assert.Equal(ClientCaptureMode.Tun, store.Current.Mode);
            Assert.Equal(ClientCaptureMode.Tun, service.Preferences.Mode);
            Assert.Equal(ClientCaptureMode.Tun, service.Snapshot.CaptureMode);
            Assert.Equal(before.Revision, service.Snapshot.Revision);
        }

        // A failed disarm is also an arming failure: the stored SystemProxy mode remains applied.
        store.Current = new CapturePreferences { Mode = ClientCaptureMode.SystemProxy };
        control.Calls.Clear();
        await using (var service = new CaptureModeSessionService(new FakeSession(), control, new FakeSession(), store))
        {
            ClientSessionSnapshot before = service.Snapshot;
            ClientCaptureControlResult result = await service.SetCaptureModeAsync(ClientCaptureMode.Tun);
            Assert.False(result.Succeeded);
            Assert.Equal(new[] { false }, control.Calls);
            Assert.Equal(0, store.SaveCalls);
            Assert.Equal(ClientCaptureMode.SystemProxy, store.Current.Mode);
            Assert.Equal(ClientCaptureMode.SystemProxy, service.Preferences.Mode);
            Assert.Equal(ClientCaptureMode.SystemProxy, service.Snapshot.CaptureMode);
            Assert.Equal(before.Revision, service.Snapshot.Revision);
        }
    }

    [Fact]
    public async Task FailedRollback_IsReportedWithoutClaimingTheModeWasRestored()
    {
        var store = new CaptureStore { Current = new CapturePreferences { Mode = ClientCaptureMode.Tun } };
        var control = new ProxyControl
        {
            OnSet = enabled => enabled
                ? new ClientCaptureControlResult(true, ClientCaptureState.Inactive, null, SystemProxyCaptureFailure.None)
                : new ClientCaptureControlResult(false, ClientCaptureState.Inactive,
                    "rollback rejected", SystemProxyCaptureFailure.ApplyFailed),
        };
        await using var service = new CaptureModeSessionService(new FakeSession(), control, new FakeSession(), store);
        store.SaveError = new IOException("disk full");

        ClientCaptureControlResult result = await service.SetCaptureModeAsync(ClientCaptureMode.SystemProxy);
        Assert.False(result.Succeeded);
        Assert.Contains("disk full", result.ErrorMessage);
        Assert.Contains("could not be restored", result.ErrorMessage);
        Assert.Contains("rollback rejected", result.ErrorMessage);
        Assert.Equal(new[] { true, false }, control.Calls);
        Assert.Equal(ClientCaptureMode.Tun, service.Preferences.Mode);
        Assert.Equal(ClientCaptureMode.Tun, store.Current.Mode);
        Assert.Equal(ClientCaptureMode.Tun, service.Snapshot.CaptureMode);
    }

    [Fact]
    public async Task EventsAndReturnedSnapshots_AreStrictlyIncreasingAcrossEveryOperation()
    {
        var store = new CaptureStore { Current = new CapturePreferences { Mode = ClientCaptureMode.Tun } };
        var proxy = new FakeSession();
        var tun = new FakeSession();
        var control = new ProxyControl();
        await using var service = new CaptureModeSessionService(proxy, control, tun, store);
        var eventRevisions = new List<long>();
        service.Changed += (_, _) => eventRevisions.Add(service.Snapshot.Revision);
        var returned = new List<ClientSessionSnapshot>();

        returned.Add(await service.StartAsync(ClientProfile.Basic));
        returned.Add(await service.RestartAsync(ClientProfile.Basic));
        tun.SetSnapshot(FakeSession.MakeSnapshot(tun.Snapshot.Revision + 1, ClientConnectionState.Error,
            ClientProfile.Basic, null, null, "boom") with
        {
            Lifecycle = ClientLifecycleState.Error,
            CaptureMode = ClientCaptureMode.Tun,
            CaptureState = ClientCaptureState.Failed,
            CaptureError = "boom",
        });
        Assert.Equal(ClientConnectionState.Error, service.Snapshot.State);
        returned.Add(await service.StopAsync());
        returned.Add(service.ClearLogs());

        Assert.True((await service.SetCaptureModeAsync(ClientCaptureMode.SystemProxy)).Succeeded);
        returned.Add(await service.StartAsync(ClientProfile.Basic));
        returned.Add(service.ClearLogs());
        returned.Add(await service.StopAsync());
        Assert.True((await service.SetCaptureModeAsync(ClientCaptureMode.Tun)).Succeeded);

        await service.DisposeAsync();
        returned.Add(service.Snapshot);
        returned.Add(await service.StopAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => service.StartAsync(ClientProfile.Basic));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => service.RestartAsync(ClientProfile.Basic));

        Assert.NotEmpty(eventRevisions);
        for (int i = 1; i < eventRevisions.Count; i++)
            Assert.True(eventRevisions[i] > eventRevisions[i - 1],
                $"Event revision {eventRevisions[i]} did not advance past {eventRevisions[i - 1]}.");

        long last = long.MinValue;
        foreach (ClientSessionSnapshot snapshot in returned)
        {
            Assert.True(snapshot.Revision >= last, $"Returned revision {snapshot.Revision} regressed below {last}.");
            last = snapshot.Revision;
        }
        Assert.Equal(eventRevisions[^1], service.Snapshot.Revision);
    }

    [Fact]
    public async Task ModeSwitch_DuringStart_IsSerializedAndDoesNotOrphanTheLaunchedBackend()
    {
        var store = new CaptureStore { Current = new CapturePreferences { Mode = ClientCaptureMode.Tun } };
        var proxy = new FakeSession(FakeSession.MakeSnapshot(revision: 0));
        var tun = new FakeSession();
        var armEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseArm = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var control = new ProxyControl
        {
            OnSetAsync = async (enabled, ct) =>
            {
                armEntered.TrySetResult(true);
                await releaseArm.Task.WaitAsync(ct);
                return new ClientCaptureControlResult(true, ClientCaptureState.Inactive, null, SystemProxyCaptureFailure.None);
            },
        };
        await using var service = new CaptureModeSessionService(proxy, control, tun, store);
        tun.OnStart = (_, _) =>
        {
            ClientSessionSnapshot snapshot = TunRunning(100);
            tun.SetSnapshot(snapshot);
            return Task.FromResult(snapshot);
        };
        proxy.OnStart = (_, _) =>
        {
            ClientSessionSnapshot snapshot = ProxyRunning(200);
            proxy.SetSnapshot(snapshot);
            return Task.FromResult(snapshot);
        };

        Task<ClientCaptureControlResult> switchTask = service.SetCaptureModeAsync(ClientCaptureMode.SystemProxy);
        await armEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task<ClientSessionSnapshot> startTask = service.StartAsync(ClientProfile.Basic);

        // Start must not race past the in-flight mode switch and then be orphaned by its cleanup.
        await Task.Delay(100);
        Assert.False(startTask.IsCompleted);
        Assert.Equal(0, tun.StartCalls);
        Assert.Equal(0, proxy.StartCalls);

        releaseArm.TrySetResult(true);
        ClientCaptureControlResult switched = await switchTask.WaitAsync(TimeSpan.FromSeconds(5));
        ClientSessionSnapshot started = await startTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(switched.Succeeded);
        Assert.Equal(new[] { true }, control.Calls);
        Assert.Equal(ClientCaptureMode.SystemProxy, store.Current.Mode);
        // Start runs after the switch, samples the new preferences, and launches the matching backend.
        Assert.Equal(0, tun.StartCalls);
        Assert.Equal(1, proxy.StartCalls);
        Assert.True(started.IsProtected);
        Assert.Equal(ClientCaptureMode.SystemProxy, started.CaptureMode);
        Assert.Equal(ClientConnectionState.Connected, service.Snapshot.State);
        Assert.Equal(ClientCaptureMode.SystemProxy, service.Snapshot.CaptureMode);

        ClientSessionSnapshot stopped = await service.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, proxy.StopCalls);
        Assert.Equal(0, tun.StopCalls);
        Assert.Equal(ClientConnectionState.Disconnected, stopped.State);
        Assert.Equal(ClientCaptureMode.SystemProxy, service.Snapshot.CaptureMode);
    }

    [Fact]
    public async Task ModeSwitch_DuringGatedStart_IsRejectedAndNeverClearsTheActiveBackend()
    {
        var store = new CaptureStore { Current = new CapturePreferences { Mode = ClientCaptureMode.Tun } };
        var proxy = new FakeSession();
        var tun = new FakeSession();
        var control = new ProxyControl();
        var startEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStart = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var service = new CaptureModeSessionService(proxy, control, tun, store);
        tun.OnStart = async (_, _) =>
        {
            startEntered.TrySetResult(true);
            await releaseStart.Task.WaitAsync(TimeSpan.FromSeconds(5));
            ClientSessionSnapshot snapshot = TunRunning(300);
            tun.SetSnapshot(snapshot);
            return snapshot;
        };

        Task<ClientSessionSnapshot> startTask = service.StartAsync(ClientProfile.Basic);
        await startEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task<ClientCaptureControlResult> switchTask = service.SetCaptureModeAsync(ClientCaptureMode.SystemProxy);

        await Task.Delay(100);
        Assert.False(switchTask.IsCompleted);
        Assert.Empty(control.Calls);
        Assert.Equal(ClientCaptureMode.Tun, store.Current.Mode);

        releaseStart.TrySetResult(true);
        ClientSessionSnapshot started = await startTask.WaitAsync(TimeSpan.FromSeconds(5));
        ClientCaptureControlResult switched = await switchTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(started.IsProtected);
        Assert.Equal(ClientCaptureMode.Tun, started.CaptureMode);
        Assert.False(switched.Succeeded);
        Assert.Contains("Stop the current connection", switched.ErrorMessage);
        Assert.Empty(control.Calls);
        Assert.Equal(ClientCaptureMode.Tun, store.Current.Mode);
        Assert.Equal(ClientCaptureMode.Tun, service.Preferences.Mode);
        Assert.True(service.Snapshot.IsProtected);

        tun.OnStop = _ =>
        {
            ClientSessionSnapshot snapshot = Stopped(301, ClientCaptureMode.Tun);
            tun.SetSnapshot(snapshot);
            return Task.FromResult(snapshot);
        };
        ClientSessionSnapshot stopped = await service.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, tun.StopCalls);
        Assert.Equal(0, proxy.StopCalls);
        Assert.False(stopped.IsProtected);
        Assert.Equal(ClientCaptureMode.Tun, stopped.CaptureMode);
    }

    [Fact]
    public async Task PreferencesUpdate_DuringGatedStart_IsRejectedInsteadOfSavingOverInFlightOptions()
    {
        var store = new CaptureStore { Current = new CapturePreferences { Mode = ClientCaptureMode.Tun } };
        var proxy = new FakeSession();
        var tun = new FakeSession();
        var control = new ProxyControl();
        var startEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStart = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var service = new CaptureModeSessionService(proxy, control, tun, store);
        tun.OnStart = async (_, _) =>
        {
            startEntered.TrySetResult(true);
            await releaseStart.Task.WaitAsync(TimeSpan.FromSeconds(5));
            ClientSessionSnapshot snapshot = TunRunning(400);
            tun.SetSnapshot(snapshot);
            return snapshot;
        };
        CapturePreferences before = service.Preferences;
        CapturePreferences next = before with { EnableIpv6 = !before.EnableIpv6, RulesPath = "/new/rules.json" };

        Task<ClientSessionSnapshot> startTask = service.StartAsync(ClientProfile.Basic);
        await startEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task<ClientCaptureControlResult> updateTask = service.UpdateCapturePreferencesAsync(next);

        // The options save must wait for the in-flight start, then refuse rather than report Saved
        // while the backend that just launched used the old options.
        await Task.Delay(100);
        Assert.False(updateTask.IsCompleted);
        Assert.Equal(0, store.SaveCalls);
        Assert.Equal(before.EnableIpv6, store.Current.EnableIpv6);
        Assert.Equal(before.RulesPath, store.Current.RulesPath);

        releaseStart.TrySetResult(true);
        ClientSessionSnapshot started = await startTask.WaitAsync(TimeSpan.FromSeconds(5));
        ClientCaptureControlResult updated = await updateTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(started.IsProtected);
        Assert.Equal(ClientCaptureMode.Tun, started.CaptureMode);
        Assert.False(updated.Succeeded);
        Assert.Contains("Stop the current connection", updated.ErrorMessage);
        Assert.Equal(0, store.SaveCalls);
        Assert.Equal(before.EnableIpv6, store.Current.EnableIpv6);
        Assert.Equal(before.RulesPath, store.Current.RulesPath);
        Assert.Equal(before.EnableIpv6, service.Preferences.EnableIpv6);
        Assert.Equal(before.RulesPath, service.Preferences.RulesPath);
        Assert.True(service.Snapshot.IsProtected);

        await service.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        ClientCaptureControlResult savedAfterStop = await service.UpdateCapturePreferencesAsync(next);
        Assert.True(savedAfterStop.Succeeded);
        Assert.Equal(1, store.SaveCalls);
        Assert.Equal(next.EnableIpv6, store.Current.EnableIpv6);
        Assert.Equal("/new/rules.json", store.Current.RulesPath);
        Assert.Equal(next.EnableIpv6, service.Preferences.EnableIpv6);
        Assert.Equal("/new/rules.json", service.Preferences.RulesPath);
    }
}
