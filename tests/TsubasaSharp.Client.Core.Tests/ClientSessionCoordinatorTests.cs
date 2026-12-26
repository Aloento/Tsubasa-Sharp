using static TsubasaSharp.Client.Core.Tests.ClientSessionTestKit;

namespace TsubasaSharp.Client.Core.Tests;

public sealed class ClientSessionCoordinatorTests
{
    private static readonly TimeSpan HealthTimeout = TimeSpan.FromSeconds(3);

    [Fact]
    public async Task ReadyWithoutCapture_IsEngineReadyAndNeverProtected()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        var time = new ManualTimeProvider();
        var proxy = new FakeSystemProxyCapture { SupportedRoles = SystemProxyEndpointRole.Http | SystemProxyEndpointRole.Https };
        string cliPath = temp.CreateFakeCli();
        await using var coordinator = new ClientSessionCoordinator(MakeOptions(host, temp, cliPath, time), proxy);
        ClientProfile profile = MakeProfile();

        Assert.Equal(ClientLifecycleState.Stopped, coordinator.Snapshot.Lifecycle);
        Task<ClientSessionSnapshot> start = coordinator.StartAsync(profile);
        FakeEngineProcess process = await host.NextProcessAsync();
        Assert.Equal(ClientLifecycleState.Starting, coordinator.Snapshot.Lifecycle);
        Assert.Equal(ClientConnectionState.Connecting, coordinator.Snapshot.State);

        process.EmitReady("127.0.0.1:43111");
        ClientSessionSnapshot ready = await start;
        Assert.Equal(ClientLifecycleState.EngineReady, ready.Lifecycle);
        Assert.Equal(ClientConnectionState.Connected, ready.State);
        Assert.True(ready.IsEngineReady);
        Assert.True(ready.IsLocalOnly);
        Assert.False(ready.IsProtected);
        Assert.Equal(ClientCaptureMode.None, ready.CaptureMode);
        Assert.Equal(ClientCaptureState.Inactive, ready.CaptureState);
        Assert.Equal(0, proxy.ApplyCount);
        Assert.Equal(0, proxy.RestoreCount);

        process.EmitStats(1, 1, 10, 20);
        await ClientSessionTestKit.WaitUntilAsync(() => coordinator.Snapshot.Health == ClientSessionHealth.Healthy);
        ClientSessionSnapshot healthy = coordinator.Snapshot;
        Assert.Equal(ClientLifecycleState.EngineReady, healthy.Lifecycle);
        Assert.False(healthy.IsProtected);
        Assert.Equal(ClientSessionHealth.Healthy, healthy.Health);
    }

    [Fact]
    public async Task SystemProxy_SocksOnlyCapture_StaysDegradedEvenWithHealthyEngine()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        var time = new ManualTimeProvider();
        var proxy = new FakeSystemProxyCapture { SupportedRoles = SystemProxyEndpointRole.Socks };
        string cliPath = temp.CreateFakeCli();
        await using var coordinator = new ClientSessionCoordinator(
            MakeOptions(host, temp, cliPath, time),
            proxy,
            ClientCaptureMode.SystemProxy);

        Task<ClientSessionSnapshot> start = coordinator.StartAsync(MakeProfile());
        FakeEngineProcess process = await host.NextProcessAsync();
        Assert.Equal(0, proxy.ApplyCount);
        Assert.Equal(ClientLifecycleState.Starting, coordinator.Snapshot.Lifecycle);

        process.EmitReady("127.0.0.1:43112");
        ClientSessionSnapshot ready = await start;
        Assert.Equal(1, proxy.ApplyCount);
        Assert.Equal("127.0.0.1", proxy.AppliedHost);
        Assert.Equal(43112, proxy.AppliedPort);
        Assert.Equal(ClientCaptureState.Active, ready.CaptureState);
        Assert.Equal(SystemProxyEndpointRole.Socks, ready.CaptureRoles);
        Assert.Equal(ClientLifecycleState.Degraded, ready.Lifecycle);
        Assert.False(ready.IsProtected);
        Assert.True(ready.IsCaptureActive);

        process.EmitStats(0, 1, 10, 20);
        await ClientSessionTestKit.WaitUntilAsync(() => coordinator.Snapshot.Health == ClientSessionHealth.Healthy);
        ClientSessionSnapshot healthy = coordinator.Snapshot;
        Assert.Equal(ClientConnectionState.Connected, healthy.State);
        Assert.Equal(ClientLifecycleState.Degraded, healthy.Lifecycle);
        Assert.False(healthy.IsProtected);
        Assert.False(healthy.IsLocalOnly);
        Assert.Equal(1, proxy.ApplyCount);
    }

    [Fact]
    public async Task SystemProxy_HttpOnly_WithSocksCapableBackend_FailsClosedWithoutApplying()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        var time = new ManualTimeProvider();
        var proxy = new FakeSystemProxyCapture { SupportedRoles = SystemProxyEndpointRole.All };
        string cliPath = temp.CreateFakeCli();
        await using var coordinator = new ClientSessionCoordinator(
            MakeOptions(
                host,
                temp,
                cliPath,
                time,
                proxyProtocolProvider: () => ClientProxyProtocol.HttpOnly),
            proxy,
            ClientCaptureMode.SystemProxy);

        Task<ClientSessionSnapshot> start = coordinator.StartAsync(MakeProfile());
        FakeEngineProcess process = await host.NextProcessAsync();
        Assert.Equal(0, proxy.ApplyCount);
        process.EmitReady("127.0.0.1:43115");
        ClientSessionSnapshot failed = await start;

        Assert.Equal(ClientLifecycleState.Error, failed.Lifecycle);
        Assert.Equal(ClientConnectionState.Error, failed.State);
        Assert.Equal(ClientCaptureState.Failed, failed.CaptureState);
        Assert.Null(failed.ProxyHost);
        Assert.Null(failed.ProxyPort);
        Assert.False(failed.IsProtected);
        Assert.Contains("also routes SOCKS5", failed.CaptureError, StringComparison.Ordinal);
        Assert.Contains("also routes SOCKS5", failed.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(0, proxy.ApplyCount);
        Assert.Equal(0, proxy.RestoreCount);
        Assert.True(process.StopCallCount >= 1);
        Assert.NotEqual(ClientLifecycleState.Running, coordinator.Snapshot.Lifecycle);
    }

    [Fact]
    public async Task SystemProxy_ProtocolProviderFailure_FailsClosedWithoutApplying()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        var time = new ManualTimeProvider();
        var proxy = new FakeSystemProxyCapture { SupportedRoles = SystemProxyEndpointRole.All };
        string cliPath = temp.CreateFakeCli();
        int providerCalls = 0;
        await using var coordinator = new ClientSessionCoordinator(
            MakeOptions(
                host,
                temp,
                cliPath,
                time,
                proxyProtocolProvider: () => ++providerCalls == 1
                    ? ClientProxyProtocol.Mixed
                    : throw new InvalidOperationException("preferences unavailable")),
            proxy,
            ClientCaptureMode.SystemProxy);

        Task<ClientSessionSnapshot> start = coordinator.StartAsync(MakeProfile());
        FakeEngineProcess process = await host.NextProcessAsync();
        process.EmitReady("127.0.0.1:43116");
        ClientSessionSnapshot failed = await start;

        Assert.Equal(ClientLifecycleState.Error, failed.Lifecycle);
        Assert.Equal(ClientCaptureState.Failed, failed.CaptureState);
        Assert.Contains("could not be resolved", failed.CaptureError, StringComparison.Ordinal);
        Assert.Equal(0, proxy.ApplyCount);
        Assert.Equal(0, proxy.RestoreCount);
        Assert.True(process.StopCallCount >= 1);
        Assert.Equal(2, providerCalls);
    }

    [Fact]
    public async Task FullRoleCaptureWithFreshStats_BecomesRunning_AndStaleHealthBecomesBlocked()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        var time = new ManualTimeProvider();
        var proxy = new FakeSystemProxyCapture { SupportedRoles = SystemProxyEndpointRole.Http | SystemProxyEndpointRole.Https };
        string cliPath = temp.CreateFakeCli();
        await using var coordinator = new ClientSessionCoordinator(
            MakeOptions(host, temp, cliPath, time),
            proxy,
            ClientCaptureMode.SystemProxy);

        Task<ClientSessionSnapshot> start = coordinator.StartAsync(MakeProfile());
        FakeEngineProcess process = await host.NextProcessAsync();
        process.EmitReady("127.0.0.1:43113");
        ClientSessionSnapshot ready = await start;
        Assert.Equal(ClientLifecycleState.Degraded, ready.Lifecycle);
        Assert.False(ready.IsProtected);

        process.EmitStats(2, 3, 100, 200);
        await ClientSessionTestKit.WaitUntilAsync(
            () => coordinator.Snapshot.Lifecycle == ClientLifecycleState.Running && coordinator.Snapshot.IsProtected,
            "Capture was active but fresh stats never produced Running.");
        ClientSessionSnapshot running = coordinator.Snapshot;
        Assert.Equal(ClientLifecycleState.Running, running.Lifecycle);
        Assert.True(running.IsProtected);
        Assert.False(running.IsLocalOnly);
        Assert.Equal(ClientConnectionState.Connected, running.State);
        Assert.Equal(ClientCaptureState.Active, running.CaptureState);
        Assert.Equal(ClientSessionHealth.Healthy, running.Health);

        time.Advance(HealthTimeout);
        await ClientSessionTestKit.WaitUntilAsync(
            () => coordinator.Snapshot.Lifecycle == ClientLifecycleState.Blocked,
            "Stale health evidence did not block the captured session.");
        ClientSessionSnapshot blocked = coordinator.Snapshot;
        Assert.Equal(ClientLifecycleState.Blocked, blocked.Lifecycle);
        Assert.Equal(ClientSessionHealth.Unhealthy, blocked.Health);
        Assert.False(blocked.IsProtected);
        Assert.False(blocked.IsLocalOnly);
        Assert.Equal(ClientCaptureState.Active, blocked.CaptureState);
        Assert.Equal(1, proxy.ApplyCount);
        Assert.Equal(0, proxy.RestoreCount);
        Assert.Contains(coordinator.Logs, entry => entry.Message.Contains("health is unverified", StringComparison.Ordinal));

        process.EmitStats(2, 4, 150, 300);
        await ClientSessionTestKit.WaitUntilAsync(
            () => coordinator.Snapshot.Lifecycle == ClientLifecycleState.Running,
            "Fresh stats did not restore Running after health degraded.");
        Assert.True(coordinator.Snapshot.IsProtected);
    }

    [Fact]
    public async Task UnreachablePeerHealth_BlocksRunningEvenWhileActivityStatsStayFresh()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        var time = new ManualTimeProvider();
        var proxy = new FakeSystemProxyCapture { SupportedRoles = SystemProxyEndpointRole.All };
        string cliPath = temp.CreateFakeCli();
        await using var coordinator = new ClientSessionCoordinator(
            MakeOptions(host, temp, cliPath, time),
            proxy,
            ClientCaptureMode.SystemProxy);

        Task<ClientSessionSnapshot> start = coordinator.StartAsync(MakeProfile());
        FakeEngineProcess process = await host.NextProcessAsync();
        process.EmitReady("127.0.0.1:43116");
        await start;

        process.EmitHealth(reachable: false);
        process.EmitStats(1, 1, 10, 20);
        await ClientSessionTestKit.WaitUntilAsync(
            () => coordinator.Snapshot.Health == ClientSessionHealth.Unhealthy &&
                  coordinator.Snapshot.Lifecycle == ClientLifecycleState.Blocked,
            "An unreachable relay did not block the captured session.");
        Assert.False(coordinator.Snapshot.IsProtected);
        Assert.Equal(ClientCaptureState.Active, coordinator.Snapshot.CaptureState);
        Assert.Equal(1, proxy.ApplyCount);

        process.EmitStats(2, 2, 30, 40);
        await ClientSessionTestKit.WaitUntilAsync(
            () => coordinator.Snapshot.TotalConnections == 2,
            "The fresh stats never reached the coordinator.");
        Assert.Equal(ClientSessionHealth.Unhealthy, coordinator.Snapshot.Health);
        Assert.Equal(ClientLifecycleState.Blocked, coordinator.Snapshot.Lifecycle);

        process.EmitHealth(reachable: true);
        await ClientSessionTestKit.WaitUntilAsync(
            () => coordinator.Snapshot.Lifecycle == ClientLifecycleState.Running && coordinator.Snapshot.IsProtected,
            "Recovered peer health did not restore Running.");
    }

    [Fact]
    public async Task ApplyFailure_FailsClosed_RestoresProxyStopsEngine_AndNeverReportsRunning()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        var time = new ManualTimeProvider();
        var proxy = new FakeSystemProxyCapture
        {
            SupportedRoles = SystemProxyEndpointRole.Http | SystemProxyEndpointRole.Https,
            ApplyHandler = (_, _, _) => Task.FromResult(SystemProxyCaptureResult.Fail(SystemProxyCaptureFailure.ApplyFailed, "settings denied")),
        };
        string cliPath = temp.CreateFakeCli();
        await using var coordinator = new ClientSessionCoordinator(
            MakeOptions(host, temp, cliPath, time),
            proxy,
            ClientCaptureMode.SystemProxy);

        var observed = new List<ClientLifecycleState>();
        coordinator.Changed += () =>
        {
            lock (observed)
            {
                observed.Add(coordinator.Snapshot.Lifecycle);
            }
        };

        Task<ClientSessionSnapshot> start = coordinator.StartAsync(MakeProfile());
        FakeEngineProcess process = await host.NextProcessAsync();
        process.EmitReady("127.0.0.1:43114");
        ClientSessionSnapshot result = await start;

        Assert.Equal(ClientLifecycleState.Error, result.Lifecycle);
        Assert.Equal(ClientConnectionState.Error, result.State);
        Assert.Equal(ClientCaptureState.Failed, result.CaptureState);
        Assert.False(result.IsProtected);
        Assert.Null(result.ProxyHost);
        Assert.Null(result.ProxyPort);
        Assert.Contains("Could not apply the system proxy", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("settings denied", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(1, proxy.ApplyCount);
        Assert.True(proxy.RestoreCount >= 1);
        Assert.True(process.StopCallCount >= 1);
        lock (observed)
        {
            Assert.DoesNotContain(ClientLifecycleState.Running, observed);
            Assert.DoesNotContain(ClientLifecycleState.Degraded, observed);
        }
    }

    [Fact]
    public async Task Stop_RestoresProxyBeforeReportingStopped_AndKeepsArmedPreference()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        var time = new ManualTimeProvider();
        var proxy = new FakeSystemProxyCapture { SupportedRoles = SystemProxyEndpointRole.Http | SystemProxyEndpointRole.Https };
        string cliPath = temp.CreateFakeCli();
        await using var coordinator = new ClientSessionCoordinator(
            MakeOptions(host, temp, cliPath, time),
            proxy,
            ClientCaptureMode.SystemProxy);

        Task<ClientSessionSnapshot> start = coordinator.StartAsync(MakeProfile());
        FakeEngineProcess process = await host.NextProcessAsync();
        process.EmitReady("127.0.0.1:43115");
        await start;
        process.EmitStats(0, 1, 10, 20);
        await ClientSessionTestKit.WaitUntilAsync(() => coordinator.Snapshot.IsProtected);

        ClientSessionSnapshot stopped = await coordinator.StopAsync();
        Assert.Equal(ClientLifecycleState.Stopped, stopped.Lifecycle);
        Assert.Equal(ClientConnectionState.Disconnected, stopped.State);
        Assert.Equal(ClientCaptureState.Inactive, stopped.CaptureState);
        Assert.Equal(SystemProxyEndpointRole.None, stopped.CaptureRoles);
        Assert.Equal(ClientCaptureMode.SystemProxy, stopped.CaptureMode);
        Assert.False(stopped.IsProtected);
        Assert.Null(stopped.ProxyHost);
        Assert.Equal(1, proxy.RestoreCount);
        Assert.True(process.StopCallCount >= 1);
        Assert.Equal(1, proxy.RecoverCount);
        Assert.Contains("apply", proxy.Operations);
        Assert.Equal("restore", proxy.Operations[^1]);
    }

    [Fact]
    public async Task UnexpectedEngineExit_RestoresProxyAndSurfacesError()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        var time = new ManualTimeProvider();
        var proxy = new FakeSystemProxyCapture { SupportedRoles = SystemProxyEndpointRole.Http | SystemProxyEndpointRole.Https };
        string cliPath = temp.CreateFakeCli();
        await using var coordinator = new ClientSessionCoordinator(
            MakeOptions(host, temp, cliPath, time),
            proxy,
            ClientCaptureMode.SystemProxy);

        Task<ClientSessionSnapshot> start = coordinator.StartAsync(MakeProfile());
        FakeEngineProcess process = await host.NextProcessAsync();
        process.EmitReady("127.0.0.1:43116");
        await start;
        process.EmitStats(0, 1, 10, 20);
        await ClientSessionTestKit.WaitUntilAsync(() => coordinator.Snapshot.IsProtected);

        process.Exit(9);
        await ClientSessionTestKit.WaitUntilAsync(
            () => proxy.RestoreCount >= 1 && coordinator.Snapshot.Lifecycle == ClientLifecycleState.Error && coordinator.Snapshot.CaptureState == ClientCaptureState.Inactive,
            "Unexpected engine exit did not restore the proxy and enter Error.");

        ClientSessionSnapshot failed = coordinator.Snapshot;
        Assert.Equal(ClientConnectionState.Error, failed.State);
        Assert.Equal(ClientLifecycleState.Error, failed.Lifecycle);
        Assert.Equal(ClientCaptureState.Inactive, failed.CaptureState);
        Assert.False(failed.IsProtected);
        Assert.Contains("exited unexpectedly", failed.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StopRestoreFailure_StopsEngineReportsError_ThenRetrySucceeds()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        var time = new ManualTimeProvider();
        var proxy = new FakeSystemProxyCapture { SupportedRoles = SystemProxyEndpointRole.Http | SystemProxyEndpointRole.Https };
        string cliPath = temp.CreateFakeCli();
        await using var coordinator = new ClientSessionCoordinator(
            MakeOptions(host, temp, cliPath, time),
            proxy,
            ClientCaptureMode.SystemProxy);

        Task<ClientSessionSnapshot> start = coordinator.StartAsync(MakeProfile());
        FakeEngineProcess process = await host.NextProcessAsync();
        process.EmitReady("127.0.0.1:43117");
        await start;
        process.EmitStats(0, 1, 10, 20);
        await ClientSessionTestKit.WaitUntilAsync(() => coordinator.Snapshot.IsProtected);

        proxy.RestoreHandler = () => Task.FromResult(SystemProxyCaptureResult.Fail(SystemProxyCaptureFailure.RestoreFailed, "registry busy"));
        ClientSessionSnapshot failedStop = await coordinator.StopAsync();
        Assert.Equal(ClientLifecycleState.Error, failedStop.Lifecycle);
        Assert.Equal(ClientConnectionState.Disconnected, failedStop.State);
        Assert.Equal(ClientCaptureState.Failed, failedStop.CaptureState);
        Assert.False(failedStop.IsProtected);
        Assert.Contains("Could not restore the system proxy settings", failedStop.ErrorMessage, StringComparison.Ordinal);
        Assert.True(process.StopCallCount >= 1);
        Assert.Equal(1, proxy.RestoreCount);

        proxy.RestoreHandler = null;
        ClientSessionSnapshot stopped = await coordinator.StopAsync();
        Assert.Equal(ClientLifecycleState.Stopped, stopped.Lifecycle);
        Assert.Equal(ClientConnectionState.Disconnected, stopped.State);
        Assert.Equal(ClientCaptureState.Inactive, stopped.CaptureState);
        Assert.Null(stopped.ErrorMessage);
        Assert.Equal(2, proxy.RestoreCount);
    }

    [Fact]
    public async Task DisableRestoreFailure_DoesNotRearmSystemProxy_AfterRecoveryAndNextStart()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        var time = new ManualTimeProvider();
        var proxy = new FakeSystemProxyCapture { SupportedRoles = SystemProxyEndpointRole.All };
        string cliPath = temp.CreateFakeCli();
        await using var coordinator = new ClientSessionCoordinator(
            MakeOptions(host, temp, cliPath, time),
            proxy,
            ClientCaptureMode.SystemProxy);

        Task<ClientSessionSnapshot> start = coordinator.StartAsync(MakeProfile());
        FakeEngineProcess firstProcess = await host.NextProcessAsync();
        firstProcess.EmitReady("127.0.0.1:43130");
        await start;
        firstProcess.EmitStats(0, 1, 10, 20);
        await ClientSessionTestKit.WaitUntilAsync(() => coordinator.Snapshot.IsProtected);

        proxy.RestoreHandler = () => Task.FromResult(SystemProxyCaptureResult.Fail(SystemProxyCaptureFailure.RestoreFailed, "registry busy"));
        ClientCaptureControlResult disable = await coordinator.SetSystemProxyEnabledAsync(false);
        Assert.False(disable.Succeeded);
        ClientSessionSnapshot failed = coordinator.Snapshot;
        Assert.Equal(ClientCaptureMode.None, failed.CaptureMode);
        Assert.Equal(ClientCaptureState.Failed, failed.CaptureState);
        Assert.Equal(ClientLifecycleState.Error, failed.Lifecycle);
        Assert.True(firstProcess.StopCallCount >= 1);

        proxy.RestoreHandler = null;
        ClientSessionSnapshot stopped = await coordinator.StopAsync();
        Assert.Equal(ClientLifecycleState.Stopped, stopped.Lifecycle);
        Assert.Equal(ClientCaptureState.Inactive, stopped.CaptureState);
        Assert.Equal(ClientCaptureMode.None, stopped.CaptureMode);

        Task<ClientSessionSnapshot> secondStart = coordinator.StartAsync(MakeProfile());
        FakeEngineProcess secondProcess = await host.NextProcessAsync();
        secondProcess.EmitReady("127.0.0.1:43131");
        ClientSessionSnapshot started = await secondStart;
        Assert.Equal(ClientConnectionState.Connected, started.State);
        Assert.Equal(ClientLifecycleState.EngineReady, started.Lifecycle);
        Assert.Equal(ClientCaptureMode.None, started.CaptureMode);
        Assert.Equal(ClientCaptureState.Inactive, started.CaptureState);
        Assert.Equal(1, proxy.ApplyCount);
        Assert.True(proxy.RestoreCount >= 2);
        Assert.Equal(0, proxy.ActiveOperations);
        Assert.False(started.IsProtected);
    }

    [Fact]
    public async Task Dispose_RestoresProxyStopsEngine_AndRejectsFurtherStarts()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        var time = new ManualTimeProvider();
        var proxy = new FakeSystemProxyCapture { SupportedRoles = SystemProxyEndpointRole.Http | SystemProxyEndpointRole.Https };
        string cliPath = temp.CreateFakeCli();
        var coordinator = new ClientSessionCoordinator(
            MakeOptions(host, temp, cliPath, time),
            proxy,
            ClientCaptureMode.SystemProxy);

        Task<ClientSessionSnapshot> start = coordinator.StartAsync(MakeProfile());
        FakeEngineProcess process = await host.NextProcessAsync();
        process.EmitReady("127.0.0.1:43118");
        await start;
        process.EmitStats(0, 1, 10, 20);
        await ClientSessionTestKit.WaitUntilAsync(() => coordinator.Snapshot.IsProtected);

        await coordinator.DisposeAsync();
        await coordinator.DisposeAsync();

        Assert.Equal(1, proxy.RestoreCount);
        Assert.True(process.StopCallCount >= 1);
        Assert.True(process.IsDisposed);
        ClientSessionSnapshot disposed = coordinator.Snapshot;
        Assert.Equal(ClientLifecycleState.Stopped, disposed.Lifecycle);
        Assert.Equal(ClientCaptureState.Inactive, disposed.CaptureState);
        Assert.False(disposed.IsProtected);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => coordinator.StartAsync(MakeProfile()));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => coordinator.SetSystemProxyEnabledAsync(true));
    }

    [Fact]
    public async Task CancellationDuringApply_FailsClosed_RestoresProxyStopsEngine_AndThrows()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        var time = new ManualTimeProvider();
        var applyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseApply = new TaskCompletionSource<SystemProxyCaptureResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var proxy = new FakeSystemProxyCapture
        {
            SupportedRoles = SystemProxyEndpointRole.Http | SystemProxyEndpointRole.Https,
            ApplyHandler = async (_, _, _) =>
            {
                applyStarted.TrySetResult();
                return await releaseApply.Task;
            },
        };
        string cliPath = temp.CreateFakeCli();
        await using var coordinator = new ClientSessionCoordinator(
            MakeOptions(host, temp, cliPath, time),
            proxy,
            ClientCaptureMode.SystemProxy);
        using var cts = new CancellationTokenSource();

        Task<ClientSessionSnapshot> start = coordinator.StartAsync(MakeProfile(), cts.Token);
        FakeEngineProcess process = await host.NextProcessAsync();
        process.EmitReady("127.0.0.1:43119");
        await applyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ClientLifecycleState.Starting, coordinator.Snapshot.Lifecycle);
        Assert.False(coordinator.Snapshot.IsProtected);

        cts.Cancel();
        releaseApply.TrySetResult(SystemProxyCaptureResult.Success);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await start);

        await ClientSessionTestKit.WaitUntilAsync(
            () => coordinator.Snapshot.Lifecycle == ClientLifecycleState.Error && proxy.RestoreCount >= 1,
            "Cancellation during apply did not fail closed.");
        ClientSessionSnapshot canceled = coordinator.Snapshot;
        Assert.Equal(ClientCaptureState.Failed, canceled.CaptureState);
        Assert.False(canceled.IsProtected);
        Assert.Null(canceled.ProxyHost);
        Assert.Contains("canceled while applying", canceled.ErrorMessage, StringComparison.Ordinal);
        Assert.True(proxy.RestoreCount >= 1);
        Assert.True(process.StopCallCount >= 1);
    }

    [Fact]
    public async Task ConcurrentCommands_AreSerialized_AndWaiterCancellationDoesNotInterruptApply()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        var time = new ManualTimeProvider();
        var applyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseApply = new TaskCompletionSource<SystemProxyCaptureResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var proxy = new FakeSystemProxyCapture
        {
            SupportedRoles = SystemProxyEndpointRole.Http | SystemProxyEndpointRole.Https,
            ApplyHandler = async (_, _, _) =>
            {
                applyStarted.TrySetResult();
                return await releaseApply.Task;
            },
        };
        string cliPath = temp.CreateFakeCli();
        await using var coordinator = new ClientSessionCoordinator(
            MakeOptions(host, temp, cliPath, time),
            proxy,
            ClientCaptureMode.SystemProxy);

        Task<ClientSessionSnapshot> start = coordinator.StartAsync(MakeProfile("first"));
        FakeEngineProcess process = await host.NextProcessAsync();
        process.EmitReady("127.0.0.1:43120");
        await applyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using var waiterCts = new CancellationTokenSource();
        Task<ClientSessionSnapshot> secondStart = coordinator.StartAsync(MakeProfile("second"), waiterCts.Token);
        Task<ClientSessionSnapshot> stop = coordinator.StopAsync();
        Task<ClientCaptureControlResult> disable = coordinator.SetSystemProxyEnabledAsync(false);
        await Task.Delay(100);
        Assert.Single(host.Requests);
        Assert.Equal(1, proxy.ApplyCount);
        Assert.Equal(0, proxy.RestoreCount);
        Assert.False(secondStart.IsCompleted);
        Assert.False(stop.IsCompleted);
        Assert.False(disable.IsCompleted);

        waiterCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await secondStart);
        Assert.Single(host.Requests);
        Assert.Equal(0, proxy.RestoreCount);

        releaseApply.TrySetResult(SystemProxyCaptureResult.Success);
        ClientSessionSnapshot started = await start;
        Assert.True(started.IsCaptureActive);
        Assert.Equal(ClientLifecycleState.Degraded, started.Lifecycle);
        await stop;
        await disable;
        await ClientSessionTestKit.WaitUntilAsync(() => coordinator.Snapshot.Lifecycle == ClientLifecycleState.Stopped);
        Assert.Single(host.Requests);
        Assert.Equal(1, proxy.ApplyCount);
        Assert.Equal(1, proxy.RestoreCount);
        Assert.Equal(0, proxy.ActiveOperations);
        Assert.Equal(ClientCaptureState.Inactive, coordinator.Snapshot.CaptureState);
    }

    [Fact]
    public async Task RecoveryFailure_BlocksStartAndRetryingAfterRecoverySucceedsStartsEngine()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        var time = new ManualTimeProvider();
        int recoverCalls = 0;
        var proxy = new FakeSystemProxyCapture
        {
            SupportedRoles = SystemProxyEndpointRole.Http | SystemProxyEndpointRole.Https,
            RecoverHandler = () => Task.FromResult(
                Interlocked.Increment(ref recoverCalls) == 1
                    ? SystemProxyCaptureResult.Fail(SystemProxyCaptureFailure.LedgerCorrupt, "stale ledger is unreadable")
                    : SystemProxyCaptureResult.Success),
        };
        string cliPath = temp.CreateFakeCli();
        await using var coordinator = new ClientSessionCoordinator(MakeOptions(host, temp, cliPath, time), proxy);

        ClientSessionSnapshot blocked = await coordinator.StartAsync(MakeProfile());
        Assert.Equal(ClientLifecycleState.Error, blocked.Lifecycle);
        Assert.Equal(ClientCaptureState.Failed, blocked.CaptureState);
        Assert.Contains("Could not recover the system proxy", blocked.ErrorMessage, StringComparison.Ordinal);
        Assert.Empty(host.Requests);
        Assert.Equal(1, proxy.RecoverCount);
        Assert.Equal(0, proxy.ApplyCount);

        Task<ClientSessionSnapshot> retry = coordinator.StartAsync(MakeProfile());
        FakeEngineProcess process = await host.NextProcessAsync();
        process.EmitReady("127.0.0.1:43121");
        ClientSessionSnapshot started = await retry;
        Assert.Equal(ClientLifecycleState.EngineReady, started.Lifecycle);
        Assert.Equal(ClientConnectionState.Connected, started.State);
        Assert.False(started.IsProtected);
        Assert.Equal(2, proxy.RecoverCount);
        Assert.Single(host.Requests);
    }

    [Fact]
    public async Task RetryStart_AfterApplyFailure_RestoresAgainReappliesCapture_AndOnlyRunsWithHealth()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        var time = new ManualTimeProvider();
        int applyCalls = 0;
        var proxy = new FakeSystemProxyCapture
        {
            SupportedRoles = SystemProxyEndpointRole.Http | SystemProxyEndpointRole.Https,
            ApplyHandler = (_, _, _) => Task.FromResult(
                Interlocked.Increment(ref applyCalls) == 1
                    ? SystemProxyCaptureResult.Fail(SystemProxyCaptureFailure.ApplyFailed, "transient failure")
                    : SystemProxyCaptureResult.Success),
        };
        string cliPath = temp.CreateFakeCli();
        await using var coordinator = new ClientSessionCoordinator(
            MakeOptions(host, temp, cliPath, time),
            proxy,
            ClientCaptureMode.SystemProxy);

        Task<ClientSessionSnapshot> first = coordinator.StartAsync(MakeProfile());
        FakeEngineProcess firstProcess = await host.NextProcessAsync();
        firstProcess.EmitReady("127.0.0.1:43122");
        ClientSessionSnapshot failed = await first;
        Assert.Equal(ClientLifecycleState.Error, failed.Lifecycle);
        Assert.Equal(ClientCaptureState.Failed, failed.CaptureState);
        Assert.Equal(1, proxy.ApplyCount);
        Assert.True(proxy.RestoreCount >= 1);

        Task<ClientSessionSnapshot> second = coordinator.StartAsync(MakeProfile());
        FakeEngineProcess secondProcess = await host.NextProcessAsync();
        secondProcess.EmitReady("127.0.0.1:43123");
        ClientSessionSnapshot retried = await second;
        Assert.Equal(ClientLifecycleState.Degraded, retried.Lifecycle);
        Assert.Equal(ClientCaptureState.Active, retried.CaptureState);
        Assert.Equal(2, proxy.ApplyCount);
        Assert.True(proxy.RestoreCount >= 2);
        Assert.False(retried.IsProtected);
        Assert.Equal(2, host.Requests.Count);

        secondProcess.EmitStats(0, 1, 10, 20);
        await ClientSessionTestKit.WaitUntilAsync(() => coordinator.Snapshot.IsProtected);
        Assert.Equal(ClientLifecycleState.Running, coordinator.Snapshot.Lifecycle);
    }

    [Fact]
    public async Task Dispose_RestoreFailure_StillStopsEngineAndReportsError()
    {
        using var temp = new TempTestDirectory();
        var host = new FakeEngineHost();
        var time = new ManualTimeProvider();
        var proxy = new FakeSystemProxyCapture { SupportedRoles = SystemProxyEndpointRole.Http | SystemProxyEndpointRole.Https };
        string cliPath = temp.CreateFakeCli();
        var coordinator = new ClientSessionCoordinator(
            MakeOptions(host, temp, cliPath, time),
            proxy,
            ClientCaptureMode.SystemProxy);

        Task<ClientSessionSnapshot> start = coordinator.StartAsync(MakeProfile());
        FakeEngineProcess process = await host.NextProcessAsync();
        process.EmitReady("127.0.0.1:43124");
        await start;
        process.EmitStats(0, 1, 10, 20);
        await ClientSessionTestKit.WaitUntilAsync(() => coordinator.Snapshot.IsProtected);

        proxy.RestoreHandler = () => Task.FromResult(SystemProxyCaptureResult.Fail(SystemProxyCaptureFailure.RestoreFailed, "ledger locked"));
        await coordinator.DisposeAsync();

        ClientSessionSnapshot disposed = coordinator.Snapshot;
        Assert.True(process.StopCallCount >= 1);
        Assert.True(process.IsDisposed);
        Assert.Equal(1, proxy.RestoreCount);
        Assert.Equal(ClientCaptureState.Failed, disposed.CaptureState);
        Assert.Equal(ClientLifecycleState.Error, disposed.Lifecycle);
        Assert.Contains("Could not restore the system proxy settings", disposed.ErrorMessage, StringComparison.Ordinal);
        Assert.False(disposed.IsProtected);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => coordinator.StartAsync(MakeProfile()));
    }

    private static ClientSessionOptions MakeOptions(
        FakeEngineHost host,
        TempTestDirectory temp,
        string cliPath,
        ManualTimeProvider time,
        Func<ClientProxyProtocol>? proxyProtocolProvider = null) => new()
        {
            EngineHost = host,
            CliPath = cliPath,
            TempDirectoryRoot = ClientSessionTestKit.SessionsRoot(temp),
            ReadyTimeout = TimeSpan.FromDays(1),
            HealthTimeout = HealthTimeout,
            StopTimeout = TimeSpan.FromMilliseconds(600),
            PasswordProvider = static _ => ClientSessionTestKit.DefaultProviderPassword,
            ProxyProtocolProvider = proxyProtocolProvider,
            TimeProvider = time,
        };
}

internal sealed class FakeSystemProxyCapture : ISystemProxyCapture
{
    private readonly object _sync = new();
    private readonly List<string> _operations = [];

    public bool IsSupported { get; set; } = true;

    public SystemProxyEndpointRole SupportedRoles { get; set; } = SystemProxyEndpointRole.None;

    public Func<string, int, CancellationToken, Task<SystemProxyCaptureResult>>? ApplyHandler { get; set; }

    public Func<Task<SystemProxyCaptureResult>>? RestoreHandler { get; set; }

    public Func<Task<SystemProxyCaptureResult>>? RecoverHandler { get; set; }

    public int ApplyCount { get; private set; }

    public int RestoreCount { get; private set; }

    public int RecoverCount { get; private set; }

    public string? AppliedHost { get; private set; }

    public int? AppliedPort { get; private set; }

    public List<string> Operations
    {
        get
        {
            lock (_sync)
            {
                return [.. _operations];
            }
        }
    }

    public int ActiveOperations { get; private set; }

    public async Task<SystemProxyCaptureResult> ApplyAsync(string host, int port, CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            ApplyCount++;
            AppliedHost = host;
            AppliedPort = port;
            _operations.Add("apply");
            ActiveOperations++;
        }

        try
        {
            return ApplyHandler is null
                ? SystemProxyCaptureResult.Success
                : await ApplyHandler(host, port, cancellationToken);
        }
        finally
        {
            lock (_sync)
            {
                ActiveOperations--;
            }
        }
    }

    public async Task<SystemProxyCaptureResult> RestoreAsync(CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            RestoreCount++;
            _operations.Add("restore");
            ActiveOperations++;
        }

        try
        {
            return RestoreHandler is null
                ? SystemProxyCaptureResult.Success
                : await RestoreHandler();
        }
        finally
        {
            lock (_sync)
            {
                ActiveOperations--;
            }
        }
    }

    public async Task<SystemProxyCaptureResult> RecoverAsync(CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            RecoverCount++;
            _operations.Add("recover");
            ActiveOperations++;
        }

        try
        {
            return RecoverHandler is null
                ? SystemProxyCaptureResult.Success
                : await RecoverHandler();
        }
        finally
        {
            lock (_sync)
            {
                ActiveOperations--;
            }
        }
    }
}

internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly object _sync = new();
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow()
    {
        lock (_sync)
        {
            return _now;
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        lock (_sync)
        {
            _timers.Add(timer);
        }

        return timer;
    }

    public void Advance(TimeSpan delta)
    {
        if (delta < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(delta));
        }

        lock (_sync)
        {
            _now = _now.Add(delta);
        }

        while (true)
        {
            List<(TimerCallback Callback, object? State)> due = [];
            lock (_sync)
            {
                foreach (ManualTimer timer in _timers)
                {
                    if (timer.IsDue(_now))
                    {
                        timer.MarkFired(_now);
                        due.Add((timer.Callback, timer.State));
                    }
                }
            }

            if (due.Count == 0)
            {
                return;
            }

            foreach ((TimerCallback callback, object? state) in due)
            {
                callback(state);
            }
        }
    }

    private sealed class ManualTimer : ITimer
    {
        private readonly ManualTimeProvider _owner;
        private DateTimeOffset? _due;
        private TimeSpan _period;
        private bool _disposed;

        public ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state)
        {
            _owner = owner;
            Callback = callback;
            State = state;
        }

        public TimerCallback Callback { get; }

        public object? State { get; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (_owner._sync)
            {
                if (_disposed)
                {
                    return false;
                }

                _due = dueTime == Timeout.InfiniteTimeSpan ? null : _owner._now + dueTime;
                _period = period;
                return true;
            }
        }

        public bool IsDue(DateTimeOffset now)
        {
            lock (_owner._sync)
            {
                return !_disposed && _due is not null && _due <= now;
            }
        }

        public void MarkFired(DateTimeOffset now)
        {
            lock (_owner._sync)
            {
                if (_due is null)
                {
                    return;
                }

                _due = _period > TimeSpan.Zero && _period != Timeout.InfiniteTimeSpan
                    ? now + _period
                    : null;
            }
        }

        public void Dispose()
        {
            lock (_owner._sync)
            {
                _disposed = true;
                _due = null;
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
