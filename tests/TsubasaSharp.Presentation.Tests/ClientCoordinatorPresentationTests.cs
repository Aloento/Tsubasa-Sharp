using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation.Localization;
using Xunit;

namespace TsubasaSharp.Presentation.Tests;

public sealed class ClientCoordinatorPresentationTests
{
    [Fact]
    public void Dashboard_WithEvidence_ShowsRunningOnlyWhenProtected_BlockedWhenHealthStale()
    {
        var loc = TestData.Loc(LocalizationService.English);
        var session = new FakeSession();
        var profiles = new FakeActiveProfile();
        using var dashboard = new DashboardViewModel(session, loc, profiles);
        using var connections = new ConnectionsViewModel(session, loc);
        ClientProfile profile = TestData.Profile();
        ClientSessionSnapshot running = FakeSession.MakeSnapshot(
            revision: 1,
            state: ClientConnectionState.Connected,
            profile: profile,
            proxyHost: "127.0.0.1",
            proxyPort: 43140,
            connectedSince: DateTimeOffset.UnixEpoch) with
        {
            Lifecycle = ClientLifecycleState.Running,
            CaptureMode = ClientCaptureMode.SystemProxy,
            CaptureState = ClientCaptureState.Active,
            CaptureRoles = SystemProxyEndpointRole.Http | SystemProxyEndpointRole.Https,
            Health = ClientSessionHealth.Healthy,
        };
        session.SetSnapshot(running);

        Assert.True(dashboard.IsProtected);
        Assert.True(dashboard.IsConnected);
        Assert.True(dashboard.IsRunning);
        Assert.False(dashboard.IsLocalOnly);
        Assert.False(dashboard.IsBlocked);
        Assert.Equal(loc[LocKeys.DashboardStateRunning], dashboard.StateLabel);
        Assert.Equal(loc[LocKeys.DashboardStateHintRunning], dashboard.StateHint);
        Assert.True(connections.IsProtected);
        Assert.True(connections.IsConnected);
        Assert.Equal(loc[LocKeys.DashboardStateRunning], connections.StateLabel);
        Assert.Equal(loc[LocKeys.DashboardStateHintRunning], connections.StateHint);

        ClientSessionSnapshot blocked = running with
        {
            Revision = 2,
            Lifecycle = ClientLifecycleState.Blocked,
            Health = ClientSessionHealth.Unhealthy,
        };
        session.SetSnapshot(blocked);

        Assert.False(dashboard.IsProtected);
        Assert.False(dashboard.IsConnected);
        Assert.False(dashboard.IsRunning);
        Assert.True(dashboard.IsBlocked);
        Assert.Equal(ClientLifecycleState.Blocked, dashboard.Lifecycle);
        Assert.Equal(loc[LocKeys.DashboardStateBlocked], dashboard.StateLabel);
        Assert.Equal(loc[LocKeys.DashboardStateHintBlocked], dashboard.StateHint);
        Assert.False(connections.IsProtected);
        Assert.Equal(ClientLifecycleState.Blocked, connections.Lifecycle);
        Assert.Equal(loc[LocKeys.DashboardStateBlocked], connections.StateLabel);
        Assert.True(dashboard.StopCommand.CanExecute(null));
        Assert.False(dashboard.StartCommand.CanExecute(null));
    }

    [Fact]
    public async Task CoordinatorUi_SocksOnlyCapture_IsUnprotectedEverywhere_AndSettingsToggleDrivesCoordinator()
    {
        using var temp = new TempDirectory();
        var loc = TestData.Loc(LocalizationService.English);
        var host = new PresentationFakeEngineHost();
        var capture = new PresentationFakeCapture { SupportedRoles = SystemProxyEndpointRole.Socks };
        var legacyProxy = new FakeProxyService();
        var profiles = new FakeActiveProfile();
        profiles.Set(TestData.Profile(name: "Node"));
        string cliPath = CreateFakeCli(temp);
        var coordinator = new ClientSessionCoordinator(
            MakeOptions(host, temp, cliPath),
            capture,
            ClientCaptureMode.SystemProxy);
        await using var service = new ClientSessionCoordinatorService(coordinator);
        using var dashboard = new DashboardViewModel(service, loc, profiles);
        using var connections = new ConnectionsViewModel(service, loc);
        using var settings = new SettingsViewModel(loc, new InMemoryPreferences(), legacyProxy, service, AppInfo.Unknown);
        await settings.InitializeAsync();

        Assert.Equal(SystemProxyStatus.Armed, settings.ProxyStatus);
        Assert.Equal(loc[LocKeys.SettingsProxyArmed], settings.ProxyStatusLabel);
        Assert.Equal(loc[LocKeys.SettingsProxyArmedDetail], settings.ProxyStatusDetail);
        Assert.True(dashboard.IsStopped);
        Assert.False(dashboard.IsProtected);
        Assert.True(settings.CanDisableProxy);
        Assert.False(settings.CanEnableProxy);

        Task start = dashboard.StartAsync();
        PresentationFakeEngineProcess process = await host.NextProcessAsync();
        Assert.Equal(ClientLifecycleState.Starting, dashboard.Lifecycle);
        Assert.Equal(loc[LocKeys.DashboardStateStarting], dashboard.StateLabel);
        Assert.False(settings.CanToggleProxy);
        process.EmitReady("127.0.0.1:43131");
        await start;

        Assert.Equal(ClientLifecycleState.Degraded, dashboard.Lifecycle);
        Assert.Equal(loc[LocKeys.DashboardStateDegraded], dashboard.StateLabel);
        Assert.Equal(loc[LocKeys.DashboardStateHintDegraded], dashboard.StateHint);
        Assert.True(dashboard.IsDegraded);
        Assert.False(dashboard.IsProtected);
        Assert.False(dashboard.IsConnected);
        Assert.False(dashboard.IsLocalOnly);
        Assert.False(connections.IsProtected);
        Assert.False(connections.IsConnected);
        Assert.Equal(ClientLifecycleState.Degraded, connections.Lifecycle);
        Assert.True(dashboard.StopCommand.CanExecute(null));
        Assert.False(dashboard.StartCommand.CanExecute(null));

        Assert.Equal(1, capture.ApplyCount);
        Assert.Equal(SystemProxyStatus.Enabled, settings.ProxyStatus);
        Assert.Equal(loc[LocKeys.SettingsProxyAppliedUnprotected], settings.ProxyStatusLabel);
        Assert.Equal(loc[LocKeys.SettingsProxyActiveNotProtected], settings.ProxyStatusDetail);
        Assert.True(settings.IsProxyEnabled);
        Assert.True(settings.CanDisableProxy);
        Assert.False(settings.CanEnableProxy);
        Assert.Equal(loc[LocKeys.SettingsProxyDisable], settings.ProxyActionLabel);
        Assert.Equal("127.0.0.1:43131", settings.ProxyEndpointText);
        Assert.True(settings.HasProxyEndpoint);
        Assert.Equal(loc[LocKeys.SettingsProxyScopeNotice], settings.ProxyScopeNotice);
        Assert.Equal(0, legacyProxy.EnableCalls);
        Assert.Equal(0, legacyProxy.DisableCalls);

        process.EmitStats(0, 1, 10, 20);
        await WaitUntilAsync(
            () => dashboard.Health == ClientSessionHealth.Healthy && settings.ProxyStatus == SystemProxyStatus.Enabled,
            "Stats never arrived in the dashboard.");
        Assert.Equal(ClientLifecycleState.Degraded, dashboard.Lifecycle);
        Assert.False(dashboard.IsProtected);
        Assert.False(connections.IsProtected);
        Assert.Equal(loc[LocKeys.SettingsProxyAppliedUnprotected], settings.ProxyStatusLabel);
        Assert.Equal(loc[LocKeys.SettingsProxyActiveNotProtected], settings.ProxyStatusDetail);

        await settings.ToggleProxyAsync();

        Assert.Equal(0, legacyProxy.EnableCalls);
        Assert.Equal(0, legacyProxy.DisableCalls);
        Assert.Equal(1, capture.RestoreCount);
        Assert.False(settings.IsProxyEnabled);
        Assert.Equal(SystemProxyStatus.Disabled, settings.ProxyStatus);
        Assert.Equal(loc[LocKeys.SettingsProxyDisabled], settings.ProxyStatusLabel);
        Assert.True(settings.CanEnableProxy);
        Assert.False(settings.CanDisableProxy);
        Assert.Equal(ClientLifecycleState.EngineReady, dashboard.Lifecycle);
        Assert.Equal(loc[LocKeys.DashboardStateEngineReady], dashboard.StateLabel);
        Assert.True(dashboard.IsLocalOnly);
        Assert.False(dashboard.IsProtected);
        Assert.True(dashboard.IsEngineReady);

        await dashboard.StopAsync();
        Assert.True(dashboard.IsStopped);
        Assert.Equal(loc[LocKeys.DashboardStateStopped], dashboard.StateLabel);
        Assert.Equal(SystemProxyStatus.Disabled, settings.ProxyStatus);
        Assert.False(settings.IsProxyEnabled);
        Assert.True(process.StopCallCount >= 1);
    }

    [Fact]
    public async Task CoordinatorUi_FullRoleCapture_RequiresHealthBeforeRunning_AndStopLeavesSettingsArmed()
    {
        using var temp = new TempDirectory();
        var loc = TestData.Loc(LocalizationService.English);
        var host = new PresentationFakeEngineHost();
        var capture = new PresentationFakeCapture { SupportedRoles = SystemProxyEndpointRole.Http | SystemProxyEndpointRole.Https };
        var legacyProxy = new FakeProxyService();
        var profiles = new FakeActiveProfile();
        profiles.Set(TestData.Profile(name: "Node"));
        string cliPath = CreateFakeCli(temp);
        var coordinator = new ClientSessionCoordinator(
            MakeOptions(host, temp, cliPath),
            capture,
            ClientCaptureMode.SystemProxy);
        await using var service = new ClientSessionCoordinatorService(coordinator);
        using var dashboard = new DashboardViewModel(service, loc, profiles);
        using var connections = new ConnectionsViewModel(service, loc);
        using var settings = new SettingsViewModel(loc, new InMemoryPreferences(), legacyProxy, service, AppInfo.Unknown);
        await settings.InitializeAsync();

        Task start = dashboard.StartAsync();
        PresentationFakeEngineProcess process = await host.NextProcessAsync();
        process.EmitReady("127.0.0.1:43132");
        await start;

        Assert.Equal(ClientLifecycleState.Degraded, dashboard.Lifecycle);
        Assert.False(dashboard.IsProtected);
        Assert.Equal(loc[LocKeys.DashboardStateDegraded], dashboard.StateLabel);
        Assert.Equal(loc[LocKeys.SettingsProxyAppliedUnprotected], settings.ProxyStatusLabel);
        Assert.Equal(loc[LocKeys.SettingsProxyActiveNotProtected], settings.ProxyStatusDetail);

        process.EmitStats(2, 3, 100, 200);
        await WaitUntilAsync(
            () => dashboard.IsProtected && dashboard.IsRunning && settings.ProxyStatusLabel == loc[LocKeys.SettingsProxyEnabled],
            "Fresh stats and full-role capture did not produce a protected Running state.");
        Assert.Equal(loc[LocKeys.DashboardStateRunning], dashboard.StateLabel);
        Assert.Equal(loc[LocKeys.DashboardStateHintRunning], dashboard.StateHint);
        Assert.True(dashboard.IsConnected);
        Assert.True(dashboard.IsProtected);
        Assert.False(dashboard.IsLocalOnly);
        Assert.True(connections.IsProtected);
        Assert.Equal(loc[LocKeys.DashboardStateRunning], connections.StateLabel);
        Assert.Equal(SystemProxyStatus.Enabled, settings.ProxyStatus);
        Assert.Equal(loc[LocKeys.SettingsProxyEnabled], settings.ProxyStatusLabel);
        Assert.Equal(string.Empty, settings.ProxyStatusDetail);
        Assert.Equal(loc[LocKeys.SettingsProxyScopeNotice], settings.ProxyScopeNotice);
        Assert.True(settings.IsProxyEnabled);
        Assert.Equal(loc[LocKeys.SettingsProxyDisable], settings.ProxyActionLabel);
        Assert.Equal(1, capture.ApplyCount);

        await dashboard.StopAsync();

        Assert.True(dashboard.IsStopped);
        Assert.Equal(loc[LocKeys.DashboardStateStopped], dashboard.StateLabel);
        Assert.Equal(loc[LocKeys.DashboardStateHintStopped], dashboard.StateHint);
        Assert.False(dashboard.IsProtected);
        Assert.Equal(1, capture.RestoreCount);
        Assert.Equal(SystemProxyStatus.Armed, settings.ProxyStatus);
        Assert.Equal(loc[LocKeys.SettingsProxyArmed], settings.ProxyStatusLabel);
        Assert.Equal(loc[LocKeys.SettingsProxyArmedDetail], settings.ProxyStatusDetail);
        Assert.True(settings.IsProxyEnabled);
        Assert.False(settings.IsProxyBusy);
        Assert.True(settings.CanDisableProxy);
        Assert.False(settings.CanEnableProxy);

        await settings.ToggleProxyAsync();
        Assert.Equal(0, legacyProxy.EnableCalls);
        Assert.Equal(0, legacyProxy.DisableCalls);
        Assert.Equal(SystemProxyStatus.Disabled, settings.ProxyStatus);
        Assert.Equal(loc[LocKeys.SettingsProxyDisabled], settings.ProxyStatusLabel);
        Assert.False(settings.IsProxyEnabled);
        Assert.True(settings.CanEnableProxy);
        Assert.True(dashboard.IsStopped);
    }

    [Fact]
    public async Task CoordinatorUi_ApplyFailure_IsErrorInBothPages_AndDisableClearsArmedPreference()
    {
        using var temp = new TempDirectory();
        var loc = TestData.Loc(LocalizationService.English);
        var host = new PresentationFakeEngineHost();
        var capture = new PresentationFakeCapture
        {
            SupportedRoles = SystemProxyEndpointRole.Http | SystemProxyEndpointRole.Https,
            ApplyHandler = (_, _, _) => Task.FromResult(
                SystemProxyCaptureResult.Fail(SystemProxyCaptureFailure.ApplyFailed, "settings denied")),
        };
        var legacyProxy = new FakeProxyService();
        var profiles = new FakeActiveProfile();
        profiles.Set(TestData.Profile(name: "Node"));
        string cliPath = CreateFakeCli(temp);
        var coordinator = new ClientSessionCoordinator(
            MakeOptions(host, temp, cliPath),
            capture,
            ClientCaptureMode.SystemProxy);
        await using var service = new ClientSessionCoordinatorService(coordinator);
        using var dashboard = new DashboardViewModel(service, loc, profiles);
        using var settings = new SettingsViewModel(loc, new InMemoryPreferences(), legacyProxy, service, AppInfo.Unknown);
        await settings.InitializeAsync();

        Task start = dashboard.StartAsync();
        PresentationFakeEngineProcess process = await host.NextProcessAsync();
        process.EmitReady("127.0.0.1:43133");
        await start;

        Assert.True(dashboard.IsError);
        Assert.Equal(loc[LocKeys.DashboardStateError], dashboard.StateLabel);
        Assert.False(dashboard.IsProtected);
        Assert.False(dashboard.IsConnected);
        Assert.False(dashboard.IsRunning);
        Assert.False(dashboard.IsDegraded);
        Assert.True(dashboard.HasSessionError);
        Assert.Contains("Could not apply the system proxy", dashboard.SessionErrorText, StringComparison.Ordinal);
        Assert.Contains("settings denied", dashboard.SessionErrorText, StringComparison.Ordinal);
        Assert.True(dashboard.StartCommand.CanExecute(null));
        Assert.True(dashboard.StopCommand.CanExecute(null));

        Assert.Equal(SystemProxyStatus.Error, settings.ProxyStatus);
        Assert.Equal(loc[LocKeys.SettingsProxyError], settings.ProxyStatusLabel);
        Assert.True(settings.HasProxyErrorDetail);
        Assert.Equal(settings.ProxyErrorDetail, settings.ProxyStatusDetail);
        Assert.Contains("settings denied", settings.ProxyErrorDetail, StringComparison.Ordinal);
        Assert.Contains("Could not apply the system proxy", settings.ProxyErrorDetail, StringComparison.Ordinal);
        Assert.True(settings.CanDisableProxy);
        Assert.False(settings.CanEnableProxy);
        Assert.Equal(loc[LocKeys.SettingsProxyDisable], settings.ProxyActionLabel);
        Assert.True(settings.ProxyStatus is not SystemProxyStatus.Enabled);
        Assert.Equal(1, capture.ApplyCount);
        Assert.True(capture.RestoreCount >= 1);
        Assert.True(process.StopCallCount >= 1);
        Assert.Equal(0, legacyProxy.EnableCalls);
        Assert.Equal(0, legacyProxy.DisableCalls);

        await settings.ToggleProxyAsync();

        Assert.Equal(0, legacyProxy.EnableCalls);
        Assert.Equal(0, legacyProxy.DisableCalls);
        Assert.Equal(SystemProxyStatus.Disabled, settings.ProxyStatus);
        Assert.Equal(loc[LocKeys.SettingsProxyDisabled], settings.ProxyStatusLabel);
        Assert.False(settings.IsProxyEnabled);
        Assert.True(settings.CanEnableProxy);
        Assert.False(settings.HasProxyErrorDetail);
        Assert.Equal(string.Empty, settings.ProxyErrorDetail);
        Assert.True(dashboard.IsError);
        Assert.False(dashboard.IsProtected);
    }

    private static string CreateFakeCli(TempDirectory temp)
    {
        string path = System.IO.Path.Combine(temp.Path, "fake-cli.dll");
        File.WriteAllText(path, "fake engine placeholder");
        return path;
    }

    private static ClientSessionOptions MakeOptions(
        PresentationFakeEngineHost host,
        TempDirectory temp,
        string cliPath) => new()
        {
            EngineHost = host,
            CliPath = cliPath,
            TempDirectoryRoot = System.IO.Path.Combine(temp.Path, "sessions"),
            ReadyTimeout = TimeSpan.FromSeconds(5),
            HealthTimeout = TimeSpan.FromHours(1),
            StopTimeout = TimeSpan.FromMilliseconds(600),
            PasswordProvider = static _ => "presentation-test-provider-password",
        };

    private static async Task WaitUntilAsync(Func<bool> condition, string because, int timeoutMs = 5000)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(stopwatch.ElapsedMilliseconds <= timeoutMs, because);
            await Task.Delay(10);
        }
    }
}

internal sealed class PresentationFakeEngineHost : IClientEngineHost
{
    private readonly Channel<PresentationFakeEngineProcess> _processes = Channel.CreateUnbounded<PresentationFakeEngineProcess>();

    public Task<IClientEngineProcess> StartAsync(ClientEngineStartInfo startInfo, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var process = new PresentationFakeEngineProcess();
        _processes.Writer.TryWrite(process);
        return Task.FromResult<IClientEngineProcess>(process);
    }

    public async Task<PresentationFakeEngineProcess> NextProcessAsync(int timeoutMs = 5000)
    {
        using var timeout = new CancellationTokenSource(timeoutMs);
        return await _processes.Reader.ReadAsync(timeout.Token);
    }
}

internal sealed class PresentationFakeEngineProcess : IClientEngineProcess
{
    private readonly Channel<string> _stdout = Channel.CreateUnbounded<string>();
    private readonly Channel<string> _stderr = Channel.CreateUnbounded<string>();
    private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _stopCalls;
    private int _disposeCalls;

    public bool HasExited => _exited.Task.IsCompleted;

    public int? ExitCode => _exited.Task.IsCompletedSuccessfully ? _exited.Task.Result : null;

    public int StopCallCount => Volatile.Read(ref _stopCalls);

    public int DisposeCallCount => Volatile.Read(ref _disposeCalls);

    public Task<int> WaitForExitAsync(CancellationToken cancellationToken = default) =>
        _exited.Task.WaitAsync(cancellationToken);

    public async IAsyncEnumerable<string> ReadStandardOutputLinesAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (string line in _stdout.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return line;
        }
    }

    public async IAsyncEnumerable<string> ReadStandardErrorLinesAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (string line in _stderr.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return line;
        }
    }

    public Task StopAsync(TimeSpan gracePeriod, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _stopCalls);
        Exit(0);
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref _disposeCalls);
        Exit(0);
        return ValueTask.CompletedTask;
    }

    public void EmitReady(string listen = "127.0.0.1:43130") =>
        _stdout.Writer.TryWrite($$"""{"v":1,"event":"ready","command":"socks5","listen":"{{listen}}","server":"127.0.0.1:443"}""");

    public void EmitStats(long active = 0, long total = 0, long up = 0, long down = 0, long timestampMs = 0) =>
        _stdout.Writer.TryWrite($$"""{"v":1,"event":"stats","timestampMs":{{timestampMs}},"activeConnections":{{active}},"totalConnections":{{total}},"bytesUp":{{up}},"bytesDown":{{down}}}""");

    public void Exit(int exitCode)
    {
        if (_exited.TrySetResult(exitCode))
        {
            _stdout.Writer.TryComplete();
            _stderr.Writer.TryComplete();
        }
    }
}

internal sealed class PresentationFakeCapture : ISystemProxyCapture
{
    private readonly object _sync = new();
    private readonly List<string> _operations = [];
    private int _applyCount;
    private int _restoreCount;
    private int _recoverCount;

    public bool IsSupported { get; set; } = true;

    public SystemProxyEndpointRole SupportedRoles { get; set; } = SystemProxyEndpointRole.Http | SystemProxyEndpointRole.Https;

    public Func<string, int, CancellationToken, Task<SystemProxyCaptureResult>>? ApplyHandler { get; set; }

    public int ApplyCount => Volatile.Read(ref _applyCount);

    public int RestoreCount => Volatile.Read(ref _restoreCount);

    public int RecoverCount => Volatile.Read(ref _recoverCount);

    public IReadOnlyList<string> Operations
    {
        get
        {
            lock (_sync)
            {
                return [.. _operations];
            }
        }
    }

    public async Task<SystemProxyCaptureResult> ApplyAsync(string host, int port, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _applyCount);
        lock (_sync)
        {
            _operations.Add("apply");
        }

        return ApplyHandler is null
            ? SystemProxyCaptureResult.Success
            : await ApplyHandler(host, port, cancellationToken);
    }

    public Task<SystemProxyCaptureResult> RestoreAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _restoreCount);
        lock (_sync)
        {
            _operations.Add("restore");
        }

        return Task.FromResult(SystemProxyCaptureResult.Success);
    }

    public Task<SystemProxyCaptureResult> RecoverAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _recoverCount);
        lock (_sync)
        {
            _operations.Add("recover");
        }

        return Task.FromResult(SystemProxyCaptureResult.Success);
    }
}
