using System.Runtime.CompilerServices;
using System.Threading.Channels;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation.Localization;
using Xunit;

namespace TsubasaSharp.Presentation.Tests;

public sealed class CapturePreferencesTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    public void Dispose() => _dir.Dispose();

    private FileCapturePreferencesStore Store => new(Path.Combine(_dir.Path, "capture.json"));

    [Fact]
    public void MissingFile_DefaultsToTun()
    {
        CapturePreferences loaded = Store.Load();
        Assert.Equal(ClientCaptureMode.Tun, loaded.Mode);
        Assert.False(loaded.UseManagedNetstack);
        Assert.False(loaded.EnableIpv6);
        Assert.Equal(string.Empty, loaded.RulesPath);
        Assert.Equal(string.Empty, loaded.DnsServers);
    }

    [Fact]
    public void Save_RoundTripsThroughFreshStoreInstance()
    {
        var saved = new CapturePreferences
        {
            Mode = ClientCaptureMode.SystemProxy,
            UseManagedNetstack = true,
            EnableIpv6 = true,
            RulesPath = " /etc/tsubasa/rules.json ",
            DnsServers = " 1.1.1.1; 2606:4700:4700::1111 "
        };
        Store.Save(saved);

        CapturePreferences loaded = new FileCapturePreferencesStore(Path.Combine(_dir.Path, "capture.json")).Load();
        Assert.Equal(ClientCaptureMode.SystemProxy, loaded.Mode);
        Assert.True(loaded.UseManagedNetstack);
        Assert.True(loaded.EnableIpv6);
        Assert.Equal("/etc/tsubasa/rules.json", loaded.RulesPath);
        Assert.Equal("1.1.1.1,2606:4700:4700::1111", loaded.DnsServers);
    }

    [Theory]
    [InlineData(ClientCaptureMode.None, "none")]
    [InlineData(ClientCaptureMode.SystemProxy, "systemProxy")]
    [InlineData(ClientCaptureMode.Tun, "tun")]
    public void ModeTokens_RoundTrip(ClientCaptureMode mode, string token)
    {
        Store.Save(new CapturePreferences { Mode = mode });
        string json = File.ReadAllText(Store.FilePath);
        Assert.Contains("\"mode\":\"" + token + "\"", json);
        Assert.Equal(mode, Store.Load().Mode);
    }

    [Fact]
    public void CorruptOrOversizedOrUnknownVersion_FallsBackToTunDefault()
    {
        File.WriteAllText(Store.FilePath, "{ not json");
        Assert.Equal(ClientCaptureMode.Tun, Store.Load().Mode);

        File.WriteAllText(Store.FilePath, "{\"version\":1,\"mode\":\"observe\"}");
        Assert.Equal(ClientCaptureMode.Tun, Store.Load().Mode);

        File.WriteAllText(Store.FilePath, "{\"version\":2,\"mode\":\"none\"}");
        Assert.Equal(ClientCaptureMode.Tun, Store.Load().Mode);

        File.WriteAllText(Store.FilePath, new string('x', FileCapturePreferencesStore.MaximumBytes + 1));
        Assert.Equal(ClientCaptureMode.Tun, Store.Load().Mode);
    }

    [Fact]
    public void NormalizeDns_HandlesSeparatorsAndBlankInput()
    {
        Assert.Equal(string.Empty, CapturePreferences.NormalizeDns(null));
        Assert.Equal(string.Empty, CapturePreferences.NormalizeDns("  ; , "));
        Assert.Equal("1.1.1.1,9.9.9.9,2606:4700:4700::1111", CapturePreferences.NormalizeDns(" 1.1.1.1 ;9.9.9.9\n2606:4700:4700::1111 "));
    }
}

public sealed class CaptureModeSessionServiceTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    public void Dispose() => _dir.Dispose();

    private sealed class ProxyControl : ISystemProxySessionControl
    {
        public bool IsSystemProxySupported { get; set; } = true;
        public List<bool> Calls { get; } = new();
        public Task<ClientCaptureControlResult> SetSystemProxyEnabledAsync(bool enabled, CancellationToken ct = default)
        {
            Calls.Add(enabled);
            return Task.FromResult(new ClientCaptureControlResult(true, ClientCaptureState.Inactive, null, SystemProxyCaptureFailure.None));
        }
    }

    private sealed class Elevation : ICaptureElevationService
    {
        public bool IsElevated { get; set; }
        public Func<Task<ElevationRequestResult>>? OnRequest;
        public int Requests;
        public Task<ElevationRequestResult> RequestElevationAsync(CancellationToken ct = default)
        {
            Requests++;
            return OnRequest?.Invoke() ?? Task.FromResult(ElevationRequestResult.Failed("elevation denied by test"));
        }
    }

    private (CaptureModeSessionService Service, FakeSession Proxy, FakeSession Tun, ProxyControl Control, Elevation Elevation, FileCapturePreferencesStore Store) Create(
        bool tunElevated = false)
    {
        var store = new FileCapturePreferencesStore(Path.Combine(_dir.Path, "capture.json"));
        var proxy = new FakeSession();
        var tun = new FakeSession();
        var control = new ProxyControl();
        var elevation = new Elevation { IsElevated = tunElevated };
        var service = new CaptureModeSessionService(proxy, control, tun, store, elevation);
        return (service, proxy, tun, control, elevation, store);
    }

    private static ClientSessionSnapshot TunRunning(long revision) =>
        FakeSession.MakeSnapshot(revision, ClientConnectionState.Connected, ClientProfile.Basic, null, null, null, 1, 3, 40, 60, DateTimeOffset.UtcNow) with
        {
            Lifecycle = ClientLifecycleState.Running,
            CaptureMode = ClientCaptureMode.Tun,
            CaptureState = ClientCaptureState.Active,
            CaptureRoles = SystemProxyEndpointRole.All,
            Health = ClientSessionHealth.Healthy,
            HealthEvidenceAt = DateTimeOffset.UtcNow,
        };

    [Fact]
    public void FreshInstall_DefaultsToTun_AndIdleSnapshotIsNotProtected()
    {
        var (service, proxy, tun, control, elevation, _) = Create();
        Assert.Equal(ClientCaptureMode.Tun, service.Preferences.Mode);
        Assert.Equal(ClientCaptureMode.Tun, service.Snapshot.CaptureMode);
        Assert.Equal(ClientConnectionState.Disconnected, service.Snapshot.State);
        Assert.False(service.Snapshot.IsProtected);
        Assert.False(service.IsElevated);
        Assert.Empty(control.Calls);
        Assert.False(proxy.Snapshot.IsProtected);
    }

    [Fact]
    public async Task Start_UsesTunBackend_AndElevationNoticeComesFromService()
    {
        var (service, proxy, tun, control, elevation, _) = Create();
        tun.OnStart = (_, _) => Task.FromResult(TunRunning(5));
        ClientSessionSnapshot snapshot = await service.StartAsync(ClientProfile.Basic);
        Assert.Equal(1, tun.StartCalls);
        Assert.Equal(0, proxy.StartCalls);
        Assert.Empty(control.Calls);
        Assert.Equal(ClientCaptureMode.Tun, snapshot.CaptureMode);
        Assert.True(snapshot.IsProtected);
        Assert.True(elevation.IsElevated == service.IsElevated);
        await service.DisposeAsync();
    }

    [Fact]
    public async Task SetCaptureMode_PersistsAcrossRestart_AndArmsCoordinatorProxy()
    {
        var (service, _, _, control, _, store) = Create();
        ClientCaptureControlResult result = await service.SetCaptureModeAsync(ClientCaptureMode.SystemProxy);
        Assert.True(result.Succeeded);
        Assert.Equal(new[] { true }, control.Calls);
        Assert.Equal(ClientCaptureMode.SystemProxy, service.Preferences.Mode);
        Assert.Equal(ClientCaptureMode.SystemProxy, service.Snapshot.CaptureMode);

        // A new service instance simulates an application restart: the selection must survive.
        var restarted = new CaptureModeSessionService(new FakeSession(), new ProxyControl(), new FakeSession(), store, new Elevation());
        Assert.Equal(ClientCaptureMode.SystemProxy, restarted.Preferences.Mode);
        Assert.Equal(ClientCaptureMode.SystemProxy, restarted.Snapshot.CaptureMode);
        await service.DisposeAsync();
        await restarted.DisposeAsync();
    }

    [Fact]
    public async Task SetCaptureMode_None_PersistsAndDisarmsProxy()
    {
        var (service, _, _, control, _, store) = Create();
        await service.SetCaptureModeAsync(ClientCaptureMode.SystemProxy);
        ClientCaptureControlResult result = await service.SetCaptureModeAsync(ClientCaptureMode.None);
        Assert.True(result.Succeeded);
        Assert.Equal(new[] { true, false }, control.Calls);
        Assert.Equal(ClientCaptureMode.None, store.Load().Mode);
        Assert.Equal(ClientCaptureMode.None, service.Snapshot.CaptureMode);
        await service.DisposeAsync();
    }

    [Fact]
    public async Task SetCaptureMode_WhileLive_IsRejectedWithoutChangingPreference()
    {
        var (service, _, tun, control, _, store) = Create();
        tun.OnStart = (_, _) =>
        {
            ClientSessionSnapshot snapshot = TunRunning(9);
            tun.SetSnapshot(snapshot);
            return Task.FromResult(snapshot);
        };
        await service.StartAsync(ClientProfile.Basic);
        ClientCaptureControlResult result = await service.SetCaptureModeAsync(ClientCaptureMode.SystemProxy);
        Assert.False(result.Succeeded);
        Assert.Contains("Stop the current connection", result.ErrorMessage);
        Assert.Empty(control.Calls);
        Assert.Equal(ClientCaptureMode.Tun, store.Load().Mode);
        await service.DisposeAsync();
    }

    [Fact]
    public async Task UpdateCapturePreferences_PersistsTunOptions_AndIsRejectedWhileLive()
    {
        var (service, _, tun, _, _, store) = Create();
        var next = service.Preferences with
        {
            UseManagedNetstack = false,
            EnableIpv6 = true,
            RulesPath = " /tmp/rules.json ",
            DnsServers = "1.1.1.1; 2606:4700:4700::1111",
        };
        ClientCaptureControlResult saved = await service.UpdateCapturePreferencesAsync(next);
        Assert.True(saved.Succeeded);
        CapturePreferences loaded = store.Load();
        Assert.Equal("1.1.1.1,2606:4700:4700::1111", loaded.DnsServers);
        Assert.Equal("/tmp/rules.json", loaded.RulesPath);
        Assert.True(loaded.EnableIpv6);

        tun.OnStart = (_, _) =>
        {
            ClientSessionSnapshot snapshot = TunRunning(2);
            tun.SetSnapshot(snapshot);
            return Task.FromResult(snapshot);
        };
        await service.StartAsync(ClientProfile.Basic);
        ClientCaptureControlResult rejected = await service.UpdateCapturePreferencesAsync(service.Preferences with { EnableIpv6 = false });
        Assert.False(rejected.Succeeded);
        Assert.Contains("Stop the current connection", rejected.ErrorMessage);
        Assert.True(store.Load().EnableIpv6);
        await service.DisposeAsync();
    }

    [Fact]
    public async Task SetCaptureMode_WithoutProxySupport_ReportsUnsupported()
    {
        var (service, _, _, control, _, store) = Create();
        control.IsSystemProxySupported = false;
        ClientCaptureControlResult result = await service.SetCaptureModeAsync(ClientCaptureMode.SystemProxy);
        Assert.False(result.Succeeded);
        Assert.Equal(SystemProxyCaptureFailure.Unsupported, result.Failure);
        Assert.Equal(ClientCaptureMode.Tun, store.Load().Mode);
        await service.DisposeAsync();
    }

    [Fact]
    public async Task RequestElevation_FailureIsMapped()
    {
        var (service, _, _, _, elevation, _) = Create();
        ElevationRequestResult result = await service.RequestElevationAsync();
        Assert.False(result.Succeeded);
        Assert.Contains("denied", result.ErrorMessage);
        Assert.Equal(1, elevation.Requests);
        elevation.OnRequest = () => Task.FromResult(ElevationRequestResult.Success);
        Assert.True((await service.RequestElevationAsync()).Succeeded);
        await service.DisposeAsync();
    }

    [Fact]
    public async Task RequestElevation_InvokesHandoffCallbackOnlyAfterAnElevatedChildSignalled()
    {
        var store = new FileCapturePreferencesStore(Path.Combine(_dir.Path, "capture.json"));
        var elevation = new Elevation();
        int handoffs = 0;
        var service = new CaptureModeSessionService(new FakeSession(), new ProxyControl(), new FakeSession(), store, elevation,
            onElevationHandoffCompleted: () => handoffs++);

        Assert.False((await service.RequestElevationAsync()).Succeeded);
        Assert.Equal(0, handoffs);

        elevation.OnRequest = () => Task.FromResult(ElevationRequestResult.Success);
        Assert.True((await service.RequestElevationAsync()).Succeeded);
        Assert.Equal(1, handoffs);

        elevation.IsElevated = true;
        Assert.True((await service.RequestElevationAsync()).Succeeded);
        Assert.Equal(1, handoffs);
        await service.DisposeAsync();
    }

    [Fact]
    public async Task RequestElevation_ConcurrentControllersShareOnePromptAndOneHandoff()
    {
        var store = new FileCapturePreferencesStore(Path.Combine(_dir.Path, "capture.json"));
        var elevation = new Elevation();
        int handoffs = 0;
        var service = new CaptureModeSessionService(new FakeSession(), new ProxyControl(), new FakeSession(), store, elevation,
            onElevationHandoffCompleted: () => handoffs++);
        var prompt = new TaskCompletionSource<ElevationRequestResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        elevation.OnRequest = () => prompt.Task;

        Task<ElevationRequestResult> first = service.RequestElevationAsync();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        ElevationRequestResult cancelledWait = await service.RequestElevationAsync(cancelled.Token);
        Task<ElevationRequestResult> second = service.RequestElevationAsync();

        Assert.Equal(1, elevation.Requests);
        Assert.False(cancelledWait.Succeeded);
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        Assert.Equal(0, handoffs);
        prompt.SetResult(ElevationRequestResult.Success);
        Assert.True((await first).Succeeded);
        Assert.True((await second).Succeeded);
        Assert.Equal(1, handoffs);

        // Once the shared call settles, a later request is a new prompt.
        elevation.OnRequest = () => Task.FromResult(ElevationRequestResult.Success);
        Assert.True((await service.RequestElevationAsync()).Succeeded);
        Assert.Equal(2, elevation.Requests);
        Assert.Equal(2, handoffs);
        await service.DisposeAsync();
    }

    [Fact]
    public async Task Settings_ShowsTunDefault_AndSavesModeAndOptions()
    {
        var (service, _, _, control, elevation, store) = Create();
        using var settings = new SettingsViewModel(LocalizationService.Shared, new InMemoryPreferences(), null, service, AppInfo.Unknown);
        Assert.True(settings.HasCaptureControl);
        Assert.True(settings.IsCaptureTun);
        Assert.True(settings.IsCaptureTunSelected);
        Assert.False(settings.IsCaptureSystemProxy);
        Assert.True(settings.NeedsElevation);
        Assert.True(settings.SelectTunCommand.CanExecute(null));

        Assert.True(await settings.SelectCaptureModeAsync(ClientCaptureMode.SystemProxy));
        Assert.True(settings.IsCaptureSystemProxy);
        Assert.False(settings.IsCaptureTun);
        Assert.Equal(ClientCaptureMode.SystemProxy, store.Load().Mode);
        Assert.Equal(new[] { true }, control.Calls);

        Assert.True(await settings.SelectCaptureModeAsync(ClientCaptureMode.Tun));
        Assert.True(settings.IsCaptureTun);
        Assert.Equal(new[] { true, false }, control.Calls);

        settings.UseManagedNetstack = true;
        settings.EnableIpv6 = true;
        settings.RulesPath = "  /tmp/rules.json  ";
        settings.DnsServers = " 9.9.9.9 ; 2606:4700:4700::1111 ";
        Assert.True(await settings.SaveCaptureOptionsAsync());
        Assert.True(settings.CaptureSaved);
        Assert.False(settings.HasCaptureError);
        CapturePreferences saved = store.Load();
        Assert.True(saved.UseManagedNetstack);
        Assert.True(saved.EnableIpv6);
        Assert.Equal("/tmp/rules.json", saved.RulesPath);
        Assert.Equal("9.9.9.9,2606:4700:4700::1111", saved.DnsServers);
        await service.DisposeAsync();
    }

    [Fact]
    public async Task Settings_SurfacesElevationFailure()
    {
        var (service, _, _, _, elevation, _) = Create();
        using var settings = new SettingsViewModel(LocalizationService.Shared, new InMemoryPreferences(), null, service, AppInfo.Unknown);
        Assert.True(settings.NeedsElevation);
        Assert.True(settings.ElevationCommand.CanExecute(null));
        Assert.False(await settings.RequestElevationAsync());
        Assert.True(settings.HasElevationError);
        Assert.Contains("denied", settings.ElevationErrorText);
        elevation.IsElevated = true;
        elevation.OnRequest = () => Task.FromResult(ElevationRequestResult.Success);
        Assert.True(await settings.RequestElevationAsync());
        Assert.False(settings.HasElevationError);
        await service.DisposeAsync();
    }

    [Fact]
    public async Task Settings_IsElevatedTun_ShowsNoElevationNotice()
    {
        var (service, _, _, _, _, _) = Create(tunElevated: true);
        using var settings = new SettingsViewModel(LocalizationService.Shared, new InMemoryPreferences(), null, service, AppInfo.Unknown);
        Assert.True(settings.IsElevated);
        Assert.False(settings.NeedsElevation);
        Assert.False(settings.ElevationCommand.CanExecute(null));
        await service.DisposeAsync();
    }

    [Fact]
    public async Task Dashboard_OffersElevation_WhenTunSelectedAndNotElevated()
    {
        var (service, _, _, _, elevation, _) = Create();
        using var dashboard = new DashboardViewModel(service, LocalizationService.Shared, new FakeActiveProfile());
        Assert.True(dashboard.NeedsElevation);
        Assert.True(dashboard.RequestElevationCommand.CanExecute(null));
        Assert.False(dashboard.HasElevationError);

        await dashboard.RequestElevationAsync();
        Assert.True(dashboard.HasElevationError);
        Assert.Contains("denied", dashboard.ElevationErrorText);

        elevation.OnRequest = () => Task.FromResult(ElevationRequestResult.Success);
        await dashboard.RequestElevationAsync();
        Assert.False(dashboard.HasElevationError);
        Assert.Equal(string.Empty, dashboard.ElevationErrorText);

        elevation.IsElevated = true;
        Assert.False(dashboard.NeedsElevation);
        Assert.False(dashboard.RequestElevationCommand.CanExecute(null));
        await service.DisposeAsync();
    }

    [Fact]
    public async Task IdleSnapshotAfterModeSwitch_AdvancesServiceOwnedRevision()
    {
        var (service, _, tun, _, _, _) = Create();
        tun.OnStart = (_, _) =>
        {
            ClientSessionSnapshot snapshot = TunRunning(41);
            tun.SetSnapshot(snapshot);
            return Task.FromResult(snapshot);
        };
        await service.StartAsync(ClientProfile.Basic);
        tun.SetSnapshot(FakeSession.MakeSnapshot(50, ClientConnectionState.Disconnected));
        long beforeSwitch = service.Snapshot.Revision;
        ClientCaptureControlResult result = await service.SetCaptureModeAsync(ClientCaptureMode.SystemProxy);
        Assert.True(result.Succeeded);
        Assert.Equal(ClientCaptureMode.SystemProxy, service.Snapshot.CaptureMode);
        // Revisions belong to this service, not to either backend's independent stream.
        Assert.True(service.Snapshot.Revision > beforeSwitch);
        await service.DisposeAsync();
    }
}

public sealed class ProfilePersistenceAcrossRestartTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task MultipleProfilesAndActiveSelection_SurviveNewCatalogInstance()
    {
        string profilesDirectory = Path.Combine(_dir.Path, "profiles");
        var first = new ProfileCatalogService(new ClientProfileCatalog(profilesDirectory));
        await first.SaveAsync("alpha", ClientProfile.Basic with { Name = "Alpha" });
        await first.SaveAsync("beta", ClientProfile.Basic with { Name = "Beta" });
        await first.SaveAsync("gamma", ClientProfile.Basic with { Name = "Gamma" });
        await first.SetActiveIdAsync("beta");

        // A fresh catalog service over the same directory simulates a GUI restart.
        var restarted = new ProfileCatalogService(new ClientProfileCatalog(profilesDirectory));
        ClientProfileCatalogSnapshot snapshot = await restarted.LoadAsync();
        Assert.Equal(3, snapshot.ValidEntries.Count);
        Assert.Equal(new[] { "Alpha", "Beta", "Gamma" }, snapshot.ValidEntries.Select(e => e.Profile!.Name).OrderBy(n => n, StringComparer.Ordinal));
        Assert.Equal("beta", snapshot.ActiveId);
        ClientProfileActiveState active = await restarted.GetActiveAsync();
        Assert.True(active.IsActive);
        Assert.Equal("Beta", active.Profile!.Name);
    }
}

internal sealed class ScriptedEngineProcess : IClientEngineProcess
{
    private readonly Channel<string> _output = Channel.CreateUnbounded<string>();
    private readonly Channel<string> _error = Channel.CreateUnbounded<string>();
    private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool HasExited => _exit.Task.IsCompleted;
    public int? ExitCode => _exit.Task.IsCompletedSuccessfully ? _exit.Task.Result : null;
    public int StopCalls;
    public TimeSpan LastGrace;
    public Func<ScriptedEngineProcess, TimeSpan, Task>? OnStop;

    public void Emit(string line) => _output.Writer.TryWrite(line);
    public void EmitError(string line) => _error.Writer.TryWrite(line);

    public void Exit(int code)
    {
        _output.Writer.TryComplete();
        _error.Writer.TryComplete();
        _exit.TrySetResult(code);
    }

    public async IAsyncEnumerable<string> ReadStandardOutputLinesAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (true)
        {
            string? line;
            try
            {
                if (!await _output.Reader.WaitToReadAsync(cancellationToken)) break;
                if (!_output.Reader.TryRead(out line)) continue;
            }
            catch (OperationCanceledException) { break; }
            yield return line;
        }
    }

    public async IAsyncEnumerable<string> ReadStandardErrorLinesAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (true)
        {
            string? line;
            try
            {
                if (!await _error.Reader.WaitToReadAsync(cancellationToken)) break;
                if (!_error.Reader.TryRead(out line)) continue;
            }
            catch (OperationCanceledException) { break; }
            yield return line;
        }
    }

    public Task<int> WaitForExitAsync(CancellationToken cancellationToken = default) => _exit.Task.WaitAsync(cancellationToken);

    public Task StopAsync(TimeSpan gracePeriod, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref StopCalls);
        LastGrace = gracePeriod;
        if (OnStop is not null) return OnStop(this, gracePeriod);
        Exit(0);
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class RecordingEngineHost : IClientEngineHost
{
    public readonly List<ClientEngineStartInfo> Starts = new();
    public ScriptedEngineProcess? Process;
    public ClientEngineStartInfo? LastStart => Starts.Count == 0 ? null : Starts[^1];
    public Action<ScriptedEngineProcess>? OnProcessCreated;

    public Task<IClientEngineProcess> StartAsync(ClientEngineStartInfo startInfo, CancellationToken cancellationToken = default)
    {
        lock (Starts)
        {
            Starts.Add(startInfo);
            Process = new ScriptedEngineProcess();
            OnProcessCreated?.Invoke(Process);
            return Task.FromResult<IClientEngineProcess>(Process);
        }
    }
}

public sealed class DesktopTunSessionServiceTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    public void Dispose() => _dir.Dispose();

    private string FakeCliPath
    {
        get
        {
            string path = Path.Combine(_dir.Path, OperatingSystem.IsWindows() ? "tsubasa-sharp.exe" : "tsubasa-sharp");
            File.WriteAllText(path, "stub");
            return path;
        }
    }

    private (DesktopTunSessionService Service, RecordingEngineHost Host) Create(
        Func<bool>? isElevated = null,
        CapturePreferences? preferences = null,
        TimeSpan? readyTimeout = null)
    {
        var host = new RecordingEngineHost();
        CapturePreferences prefs = preferences ?? CapturePreferences.Default;
        var options = new DesktopTunSessionOptions
        {
            SessionOptions = new ClientSessionOptions
            {
                CliPath = FakeCliPath,
                PasswordProvider = _ => "test-secret-password",
            },
            EngineHost = host,
            IsElevated = isElevated ?? (() => true),
            PreferencesProvider = () => prefs,
            ReadyTimeout = readyTimeout ?? TimeSpan.FromSeconds(5),
            HealthTimeout = TimeSpan.FromSeconds(30),
            StopGrace = TimeSpan.FromSeconds(1),
            TempDirectoryRoot = Path.Combine(_dir.Path, "tun-temp"),
        };
        return (new DesktopTunSessionService(options), host);
    }

    private static readonly ClientProfile Profile = ClientProfile.Basic with { Name = "tun-test" };

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(15);
        }
        Assert.True(condition(), "Timed out waiting for: " + what);
    }

    private static async Task EmitReadyAsync(RecordingEngineHost host)
    {
        await WaitUntilAsync(() => host.Process is not null, "engine process launch");
        host.Process!.Emit("{\"v\":1,\"event\":\"ready\",\"command\":\"tun\",\"interface\":\"tsubasa0\",\"netstack\":\"gvisor\",\"ipv6\":false,\"server\":\"127.0.0.1:443\"}");
    }

    [Fact]
    public void BuildArguments_UsesGvisorByDefault_AndForwardsIpv6RulesAndDns()
    {
        var cli = new ClientCliExecutable { FileName = "/bin/tsubasa-sharp", LeadingArguments = Array.Empty<string>(), ResolvedPath = "/bin/tsubasa-sharp" };
        var prefs = new CapturePreferences { EnableIpv6 = true, RulesPath = " /etc/rules.json ", DnsServers = "1.1.1.1; 2606:4700:4700::1111" };
        IReadOnlyList<string> args = DesktopTunSessionService.BuildArguments(cli, "/tmp/profile.json", prefs);
        Assert.Equal(new[] { "tun", "--profile", "/tmp/profile.json", "--control", "--netstack", "gvisor", "--ipv6", "--rules", "/etc/rules.json", "--dns", "1.1.1.1,2606:4700:4700::1111" }, args);

        IReadOnlyList<string> minimal = DesktopTunSessionService.BuildArguments(cli, "/tmp/profile.json", CapturePreferences.Default);
        Assert.Equal(new[] { "tun", "--profile", "/tmp/profile.json", "--control", "--netstack", "gvisor" }, minimal);
        Assert.DoesNotContain("--ipv6", minimal);

        IReadOnlyList<string> managed = DesktopTunSessionService.BuildArguments(cli, "/tmp/profile.json", new CapturePreferences { UseManagedNetstack = true });
        Assert.Contains("managed", managed);
        Assert.DoesNotContain("gvisor", managed);
    }

    [Fact]
    public async Task Start_NotElevated_FailsInformatively_WithoutLaunchingProcess()
    {
        var (service, host) = Create(isElevated: () => false);
        ClientSessionSnapshot snapshot = await service.StartAsync(Profile);
        Assert.Equal(ClientConnectionState.Error, snapshot.State);
        Assert.Equal(ClientLifecycleState.Error, snapshot.Lifecycle);
        Assert.Equal(ClientCaptureState.Failed, snapshot.CaptureState);
        Assert.Equal(ClientCaptureMode.Tun, snapshot.CaptureMode);
        Assert.Equal(TunElevationMessages.Required, snapshot.ErrorMessage);
        Assert.False(snapshot.IsProtected);
        Assert.Empty(host.Starts);
        await service.DisposeAsync();
    }

    [Fact]
    public async Task Start_LaunchesTunControlHelper_WithPasswordOnlyInEnvironment_AndBecomesProtected()
    {
        var (service, host) = Create();
        ClientSessionSnapshot initial = await service.StartAsync(Profile);
        Assert.Equal(ClientConnectionState.Connecting, initial.State);
        Assert.Equal(ClientCaptureState.Applying, initial.CaptureState);
        Assert.False(initial.IsProtected);
        await EmitReadyAsync(host);
        await WaitUntilAsync(() => service.Snapshot.CaptureState == ClientCaptureState.Active, "ready event mapping");
        ClientSessionSnapshot running = service.Snapshot;
        Assert.Equal(ClientConnectionState.Connected, running.State);
        Assert.Equal(ClientLifecycleState.Running, running.Lifecycle);
        Assert.Equal(ClientCaptureMode.Tun, running.CaptureMode);
        Assert.Equal(SystemProxyEndpointRole.All, running.CaptureRoles);
        Assert.Equal(ClientSessionHealth.Healthy, running.Health);
        Assert.True(running.IsProtected);
        Assert.Equal(SystemProxyEndpointRole.All, running.CaptureRoles);

        ClientEngineStartInfo start = host.LastStart!;
        Assert.Equal(Path.GetFullPath(FakeCliPath), Path.GetFullPath(start.FileName));
        Assert.Equal("tun", start.Arguments[0]);
        Assert.Equal("--profile", start.Arguments[1]);
        Assert.Equal(start.ProfilePath, start.Arguments[2]);
        Assert.Contains("--control", start.Arguments);
        Assert.Equal(new[] { "--netstack", "gvisor" }, start.Arguments.SkipWhile(a => a != "--netstack").Take(2).ToArray());
        string passwordVariable = start.PasswordEnvironmentVariable;
        Assert.False(string.IsNullOrWhiteSpace(passwordVariable));
        Assert.Equal("test-secret-password", start.PasswordValue);
        Assert.DoesNotContain(start.Arguments, a => a.Contains("test-secret-password", StringComparison.Ordinal));
        Assert.True(File.Exists(start.ProfilePath));
        Assert.StartsWith(Path.Combine(_dir.Path, "tun-temp"), start.ProfilePath);

        host.Process!.Emit("{\"v\":1,\"event\":\"stats\",\"timestampMs\":1,\"activeConnections\":2,\"totalConnections\":7,\"bytesUp\":1024,\"bytesDown\":2048}");
        await WaitUntilAsync(() => service.Snapshot.Lifecycle == ClientLifecycleState.Running && service.Snapshot.BytesDown == 2048, "stats mapping");
        ClientSessionSnapshot stats = service.Snapshot;
        Assert.Equal(2, stats.ActiveConnections);
        Assert.Equal(7, stats.TotalConnections);
        Assert.Equal(1024, stats.BytesUp);
        Assert.Equal(2048, stats.BytesDown);
        Assert.True(stats.IsProtected);

        ClientSessionSnapshot stopped = await service.StopAsync();
        Assert.Equal(ClientConnectionState.Disconnected, stopped.State);
        Assert.Equal(ClientLifecycleState.Stopped, stopped.Lifecycle);
        Assert.Equal(ClientCaptureState.Inactive, stopped.CaptureState);
        Assert.Equal(ClientCaptureMode.Tun, stopped.CaptureMode);
        Assert.False(stopped.IsProtected);
        Assert.True(host.Process.StopCalls >= 1);
        Assert.Equal(TimeSpan.FromSeconds(1), host.Process.LastGrace);
        await WaitUntilAsync(() => !Directory.Exists(Path.GetDirectoryName(start.ProfilePath)), "temporary profile cleanup");
        await service.DisposeAsync();
    }

    [Fact]
    public async Task Start_ForwardsSavedTunOptionsToHelper()
    {
        var prefs = new CapturePreferences
        {
            EnableIpv6 = true,
            UseManagedNetstack = true,
            RulesPath = "/etc/tsubasa/rules.json",
            DnsServers = "9.9.9.9; 2620:fe::fe",
        };
        var (service, host) = Create(preferences: prefs);
        await service.StartAsync(Profile);
        await EmitReadyAsync(host);
        ClientEngineStartInfo start = host.LastStart!;
        Assert.Contains("--ipv6", start.Arguments);
        Assert.Contains("managed", start.Arguments);
        Assert.Equal("/etc/tsubasa/rules.json", start.Arguments[start.Arguments.ToList().IndexOf("--rules") + 1]);
        Assert.Equal("9.9.9.9,2620:fe::fe", start.Arguments[start.Arguments.ToList().IndexOf("--dns") + 1]);
        await service.StopAsync();
        await service.DisposeAsync();
    }

    [Fact]
    public async Task UnexpectedExit_ReportsExitCodeAndLastDiagnostic_AndCleansUp()
    {
        var (service, host) = Create();
        await service.StartAsync(Profile);
        await EmitReadyAsync(host);
        await WaitUntilAsync(() => service.Snapshot.IsProtected, "ready state");
        string profilePath = host.LastStart!.ProfilePath;
        host.Process!.EmitError("tun: device disappeared (password test-secret-password)");
        host.Process.Exit(7);
        await WaitUntilAsync(() => service.Snapshot.State == ClientConnectionState.Error, "unexpected exit mapping");
        ClientSessionSnapshot failed = service.Snapshot;
        Assert.Contains("exited unexpectedly", failed.ErrorMessage);
        Assert.Contains("7", failed.ErrorMessage);
        Assert.Contains("device disappeared", failed.ErrorMessage);
        Assert.DoesNotContain("test-secret-password", failed.ErrorMessage);
        Assert.Equal(ClientCaptureMode.Tun, failed.CaptureMode);
        Assert.False(failed.IsProtected);
        await WaitUntilAsync(() => !Directory.Exists(Path.GetDirectoryName(profilePath)), "temporary profile cleanup");
        await service.DisposeAsync();
    }

    [Fact]
    public async Task ReadyTimeout_FailsSessionAndStopsHelper()
    {
        var (service, host) = Create(readyTimeout: TimeSpan.FromMilliseconds(150));
        await service.StartAsync(Profile);
        await WaitUntilAsync(() => service.Snapshot.State == ClientConnectionState.Error, "ready timeout");
        ClientSessionSnapshot failed = service.Snapshot;
        Assert.Contains("Timed out", failed.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ClientCaptureState.Failed, failed.CaptureState);
        await WaitUntilAsync(() => host.Process is not null && host.Process.StopCalls >= 1, "helper termination after timeout");
        await service.DisposeAsync();
    }

    [Fact]
    public async Task ReadyTimeout_RetryIsRefusedUntilPreviousHelperExitsAndCleansUp()
    {
        var (service, host) = Create(readyTimeout: TimeSpan.FromMilliseconds(150));
        bool isFirstProcess = true;
        host.OnProcessCreated = process =>
        {
            if (!isFirstProcess) return;
            isFirstProcess = false;
            process.OnStop = (helper, _) =>
            {
                // Ignore the timeout's first stop signal; a later Stop still terminates the helper.
                if (helper.StopCalls >= 2) helper.Exit(0);
                return Task.CompletedTask;
            };
        };

        ClientSessionSnapshot connecting = await service.StartAsync(Profile);
        Assert.Equal(ClientConnectionState.Connecting, connecting.State);
        ScriptedEngineProcess old = host.Process!;
        await WaitUntilAsync(() => service.Snapshot.State == ClientConnectionState.Error, "ready timeout");
        Assert.Contains("Timed out", service.Snapshot.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        await WaitUntilAsync(() => old.StopCalls >= 1, "timeout stop attempt");
        Assert.False(old.HasExited);
        string? oldDirectory = Path.GetDirectoryName(host.Starts[0].ProfilePath);

        // The error state alone must not allow a replacement that overwrites the still-running helper.
        ClientSessionSnapshot refused = await service.StartAsync(Profile);
        Assert.Equal(ClientConnectionState.Error, refused.State);
        Assert.Contains("Timed out", refused.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Single(host.Starts);
        Assert.Same(old, host.Process);
        Assert.False(old.HasExited);

        ClientSessionSnapshot stopped = await service.StopAsync();
        Assert.True(old.HasExited);
        Assert.True(old.StopCalls >= 2);
        Assert.Equal(ClientConnectionState.Disconnected, stopped.State);
        await WaitUntilAsync(() => oldDirectory is null || !Directory.Exists(oldDirectory), "old helper cleanup");
        Assert.Single(host.Starts);

        // Once the old helper has exited and been cleaned up, a retry is accepted.
        ClientSessionSnapshot restarted = await service.StartAsync(Profile);
        Assert.Equal(2, host.Starts.Count);
        Assert.NotSame(old, host.Process);
        Assert.Equal(ClientConnectionState.Connecting, restarted.State);
        Assert.False(Directory.Exists(oldDirectory!));
        Assert.True(File.Exists(host.Starts[1].ProfilePath));

        await service.DisposeAsync();
        Assert.True(host.Process!.HasExited);
        await WaitUntilAsync(() => !Directory.Exists(Path.GetDirectoryName(host.Starts[1].ProfilePath)), "replacement helper cleanup");
    }

    [Fact]
    public async Task ReadyTimeout_DisposeAccountsForSlowHelperBeforeCompleting()
    {
        var (service, host) = Create(readyTimeout: TimeSpan.FromMilliseconds(150));
        var termination = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool isFirstProcess = true;
        host.OnProcessCreated = process =>
        {
            if (!isFirstProcess) return;
            isFirstProcess = false;
            process.OnStop = async (helper, _) =>
            {
                await termination.Task;
                helper.Exit(0);
            };
        };

        await service.StartAsync(Profile);
        ScriptedEngineProcess old = host.Process!;
        await WaitUntilAsync(() => service.Snapshot.State == ClientConnectionState.Error, "ready timeout");
        await WaitUntilAsync(() => old.StopCalls >= 1, "timeout stop attempt");
        Assert.False(old.HasExited);
        string? oldDirectory = Path.GetDirectoryName(host.Starts[0].ProfilePath);

        ClientSessionSnapshot refused = await service.StartAsync(Profile);
        Assert.Single(host.Starts);
        Assert.Same(old, host.Process);
        Assert.Contains("Timed out", refused.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        Task disposing = service.DisposeAsync().AsTask();
        await Task.Delay(100);
        Assert.False(disposing.IsCompleted);
        Assert.Single(host.Starts);

        termination.TrySetResult(true);
        await disposing.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(old.HasExited);
        Assert.True(old.StopCalls >= 2);
        await WaitUntilAsync(() => oldDirectory is null || !Directory.Exists(oldDirectory), "old helper cleanup after dispose");
        await Assert.ThrowsAsync<ObjectDisposedException>(() => service.StartAsync(Profile));
        Assert.Single(host.Starts);
    }
}
