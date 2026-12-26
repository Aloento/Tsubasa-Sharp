using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
    public void MissingFile_DefaultsToTunAndL3Defaults()
    {
        CapturePreferences loaded = Store.Load();
        Assert.Equal(ClientCaptureMode.Tun, loaded.Mode);
        Assert.Equal(1400, loaded.Mtu);
        Assert.Equal(TunOptionValidation.DefaultInterfaceNameFor(CapturePreferences.CurrentPlatform), loaded.InterfaceName);
        Assert.Equal(string.Empty, loaded.WintunDllPath);
        Assert.Equal(OperatingSystem.IsWindows(), loaded.CreateWintunAdapter);
    }

    [Fact]
    public void Save_RoundTripsThroughFreshStoreInstance()
    {
        var saved = new CapturePreferences
        {
            Mode = ClientCaptureMode.SystemProxy,
            CreateWintunAdapter = OperatingSystem.IsWindows(),
            Mtu = 1380,
            InterfaceName = " tsubasa7 ",
            WintunDllPath = "  C:/Apps/wintun.dll  ",
        };
        Store.Save(saved);

        CapturePreferences loaded = new FileCapturePreferencesStore(Path.Combine(_dir.Path, "capture.json")).Load();
        Assert.Equal(ClientCaptureMode.SystemProxy, loaded.Mode);
        Assert.Equal(1380, loaded.Mtu);
        Assert.Equal("tsubasa7", loaded.InterfaceName);
        Assert.Equal("C:/Apps/wintun.dll", loaded.WintunDllPath);
        Assert.Equal(OperatingSystem.IsWindows(), loaded.CreateWintunAdapter);

        string json = File.ReadAllText(Store.FilePath);
        Assert.Contains("\"version\":1", json);
        Assert.Contains("\"interfaceName\":\"tsubasa7\"", json);
        Assert.Contains("\"wintunDllPath\":\"C:/Apps/wintun.dll\"", json);
        Assert.DoesNotContain("dns", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("netstack", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("rules", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ipv6", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CreateWintunAdapter_DefaultsOnWindowsOnly_AndCanBeDisabled()
    {
        Assert.True(CapturePreferences.DefaultForPlatform(OSPlatform.Windows).CreateWintunAdapter);
        Assert.False(CapturePreferences.DefaultForPlatform(OSPlatform.Linux).CreateWintunAdapter);
        Assert.False(CapturePreferences.DefaultForPlatform(OSPlatform.OSX).CreateWintunAdapter);
        Assert.True(CapturePreferences.DefaultForPlatform(OSPlatform.Windows).NormalizeForPlatform(OSPlatform.Windows).CreateWintunAdapter);
        Assert.False(CapturePreferences.DefaultForPlatform(OSPlatform.Windows).NormalizeForPlatform(OSPlatform.Linux).CreateWintunAdapter);
        Assert.False(CapturePreferences.DefaultForPlatform(OSPlatform.Windows).NormalizeForPlatform(OSPlatform.OSX).CreateWintunAdapter);
        Assert.Equal(ClientCaptureMode.Tun, CapturePreferences.DefaultForPlatform(OSPlatform.Windows).NormalizeForPlatform(OSPlatform.OSX).Mode);

        CapturePreferences? disabled = CapturePreferencesJson.TryDeserialize("{\"version\":1,\"mode\":\"tun\",\"createWintunAdapter\":false}");
        Assert.NotNull(disabled);
        Assert.False(disabled!.CreateWintunAdapter);

        CapturePreferences? legacy = CapturePreferencesJson.TryDeserialize("{\"version\":1,\"mode\":\"tun\"}");
        Assert.NotNull(legacy);
        Assert.Equal(OperatingSystem.IsWindows(), legacy!.CreateWintunAdapter);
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
    public void LegacyNormalTunFields_AreIgnoredWhileSurvivingOptionsAreKept()
    {
        const string json = "{\"version\":1,\"mode\":\"tun\",\"createWintunAdapter\":false,\"useManagedNetstack\":true,\"enableIpv6\":true,\"rulesPath\":\"/etc/rules.json\",\"ruleManifestPath\":\"/etc/manifest.json\",\"dnsProtocol\":\"doh\",\"dnsTransport\":\"dot\",\"dnsServers\":\"1.1.1.1\",\"dohUrl\":\"https://dns.example/dns-query\",\"dotHost\":\"dns.example\",\"dotPort\":853,\"dnsBootstrap\":\"1.1.1.1\",\"dnsServerName\":\"tls.dns.example\",\"relayIp\":\"198.51.100.7\",\"systemDnsServers\":\"10.111.222.2\",\"linuxDnsBackend\":\"resolvconf\",\"journalPath\":\"/var/lib/journal.json\",\"mtu\":1380,\"interfaceName\":\" tsubasa7 \",\"wintunDllPath\":\" C:/Apps/wintun.dll \"}";
        CapturePreferences? loaded = CapturePreferencesJson.TryDeserialize(json);
        Assert.NotNull(loaded);
        Assert.Equal(ClientCaptureMode.Tun, loaded!.Mode);
        Assert.False(loaded.CreateWintunAdapter);
        Assert.Equal(1380, loaded.Mtu);
        Assert.Equal("tsubasa7", loaded.InterfaceName);
        Assert.Equal("C:/Apps/wintun.dll", loaded.WintunDllPath);

        string reserialized = CapturePreferencesJson.Serialize(loaded);
        Assert.Contains("\"version\":1", reserialized);
        Assert.Contains("\"mtu\":1380", reserialized);
        Assert.Contains("\"interfaceName\":\"tsubasa7\"", reserialized);
        Assert.DoesNotContain("dns", reserialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("netstack", reserialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("rules", reserialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ipv6", reserialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("relay", reserialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("journal", reserialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("linux", reserialized, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LegacyNormalTunFields_WithInvalidOldTypes_DoNotInvalidateL3Preferences()
    {
        const string json = "{\"version\":1,\"mode\":\"tun\",\"mtu\":1380,\"interfaceName\":\"tsubasa7\",\"useManagedNetstack\":\"yes\",\"enableIpv6\":\"maybe\",\"dnsProtocol\":7,\"dotPort\":\"bad\",\"rulesPath\":42,\"relayIp\":false}";
        CapturePreferences? loaded = CapturePreferencesJson.TryDeserialize(json);
        Assert.NotNull(loaded);
        Assert.Equal(ClientCaptureMode.Tun, loaded!.Mode);
        Assert.Equal(1380, loaded.Mtu);
        Assert.Equal("tsubasa7", loaded.InterfaceName);
    }

    [Fact]
    public void MissingLegacyFields_LoadL3Defaults()
    {
        const string json = "{\"version\":1,\"mode\":\"tun\",\"useManagedNetstack\":false,\"enableIpv6\":false,\"dnsServers\":\"9.9.9.9\"}";
        CapturePreferences? loaded = CapturePreferencesJson.TryDeserialize(json);
        Assert.NotNull(loaded);
        Assert.Equal(1400, loaded!.Mtu);
        Assert.Equal(TunOptionValidation.DefaultInterfaceNameFor(CapturePreferences.CurrentPlatform), loaded.InterfaceName);
        Assert.Equal(string.Empty, loaded.WintunDllPath);
        Assert.Equal(CapturePreferences.DefaultForPlatform(CapturePreferences.CurrentPlatform).CreateWintunAdapter, loaded.CreateWintunAdapter);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("{\"mode\":\"tun\"}")]
    [InlineData("{\"version\":2,\"mode\":\"tun\"}")]
    [InlineData("{\"version\":\"1\",\"mode\":\"tun\"}")]
    [InlineData("{\"version\":1,\"mode\":\"observe\"}")]
    [InlineData("{\"version\":1,\"mode\":3}")]
    [InlineData("{\"version\":1,\"mode\":\"tun\",\"mtu\":\"1400\"}")]
    [InlineData("{\"version\":1,\"mode\":\"tun\",\"mtu\":575}")]
    [InlineData("{\"version\":1,\"mode\":\"tun\",\"mtu\":65536}")]
    [InlineData("{\"version\":1,\"mode\":\"tun\",\"mtu\":1400.5}")]
    [InlineData("{\"version\":1,\"mode\":\"tun\",\"createWintunAdapter\":\"true\"}")]
    [InlineData("{\"version\":1,\"mode\":\"tun\",\"interfaceName\":42}")]
    [InlineData("{\"version\":1,\"mode\":\"tun\",\"interfaceName\":\"bad name\"}")]
    [InlineData("{\"version\":1,\"mode\":\"tun\",\"interfaceName\":\"a234567890123456\"}")]
    [InlineData("{\"version\":1,\"mode\":\"tun\",\"wintunDllPath\":[]}")]
    [InlineData("{\"version\":1,\"mode\":\"tun\",\"wintunDllPath\":\"bad\\u0000path\"}")]
    public void TryDeserialize_MalformedOrInvalidKnownValues_ReturnsNull(string json)
    {
        Assert.Null(CapturePreferencesJson.TryDeserialize(json));
    }

    [Fact]
    public void TryDeserialize_AcceptsMtuBounds_AndTrimsSurvivingOptions()
    {
        CapturePreferences? low = CapturePreferencesJson.TryDeserialize("{\"version\":1,\"mode\":\"tun\",\"mtu\":576,\"interfaceName\":\" tsubasa0 \",\"wintunDllPath\":\"  \"}");
        Assert.NotNull(low);
        Assert.Equal(576, low!.Mtu);
        Assert.Equal("tsubasa0", low.InterfaceName);
        Assert.Equal(string.Empty, low.WintunDllPath);

        CapturePreferences? high = CapturePreferencesJson.TryDeserialize("{\"version\":1,\"mode\":\"none\",\"mtu\":65535}");
        Assert.NotNull(high);
        Assert.Equal(ClientCaptureMode.None, high!.Mode);
        Assert.Equal(65535, high.Mtu);
    }

    [Fact]
    public void Normalize_ValidatesMtuInterfaceAndWintunPath()
    {
        Assert.Equal(576, new CapturePreferences { Mtu = 576 }.Normalize().Mtu);
        Assert.Equal(65535, new CapturePreferences { Mtu = 65535 }.Normalize().Mtu);
        ArgumentException low = Assert.Throws<ArgumentException>(() => new CapturePreferences { Mtu = 575 }.Normalize());
        Assert.Contains("MTU", low.Message);
        Assert.Throws<ArgumentException>(() => new CapturePreferences { Mtu = 65536 }.Normalize());

        Assert.Equal("tsubasa0", new CapturePreferences { InterfaceName = "  tsubasa0  " }.Normalize().InterfaceName);
        Assert.Equal("eth0.100", new CapturePreferences { InterfaceName = "eth0.100" }.Normalize().InterfaceName);
        Assert.Equal("utun3", new CapturePreferences { InterfaceName = "utun3" }.Normalize().InterfaceName);
        Assert.Equal("a_b-c", new CapturePreferences { InterfaceName = "a_b-c" }.Normalize().InterfaceName);
        foreach (string invalid in new[] { "", "   ", "-leading", "_leading", ".leading", "has space", "a234567890123456", "tün" })
            Assert.Throws<ArgumentException>(() => new CapturePreferences { InterfaceName = invalid }.Normalize());
        Assert.Throws<ArgumentException>(() => new CapturePreferences { InterfaceName = null! }.Normalize());

        Assert.Equal("C:/wintun.dll", new CapturePreferences { WintunDllPath = "  C:/wintun.dll  " }.Normalize().WintunDllPath);
        Assert.Equal(string.Empty, new CapturePreferences { WintunDllPath = "   " }.Normalize().WintunDllPath);
        ArgumentException nul = Assert.Throws<ArgumentException>(() => new CapturePreferences { WintunDllPath = "bad\0path" }.Normalize());
        Assert.Contains("NUL", nul.Message);
    }

    [Fact]
    public void Normalize_RejectsUndefinedModeEnum()
    {
        Assert.Throws<ArgumentException>(() => new CapturePreferences { Mode = (ClientCaptureMode)99 }.Normalize());
    }

    [Fact]
    public void DefaultInterfaceName_IsPlatformAware()
    {
        Assert.Equal("tsubasa0", TunOptionValidation.DefaultInterfaceNameFor(OSPlatform.Windows));
        Assert.Equal("tsubasa0", TunOptionValidation.DefaultInterfaceNameFor(OSPlatform.Linux));
        Assert.Equal("utun", TunOptionValidation.DefaultInterfaceNameFor(OSPlatform.OSX));
        Assert.Equal("utun", CapturePreferences.DefaultForPlatform(OSPlatform.OSX).InterfaceName);
        Assert.Equal("tsubasa0", CapturePreferences.DefaultForPlatform(OSPlatform.Windows).InterfaceName);
        Assert.Equal(ClientCaptureMode.Tun, CapturePreferences.DefaultForPlatform(OSPlatform.OSX).Mode);
        Assert.Equal(ClientCaptureMode.SystemProxy, CapturePreferences.DefaultForPlatform(OSPlatform.Create("Other")).Mode);
    }

    [Fact]
    public void NormalizeForPlatform_MigratesMacDefaultInterfaceName_AndRejectsBadUnitNames()
    {
        Assert.Equal("utun", new CapturePreferences { InterfaceName = "tsubasa0" }.NormalizeForPlatform(OSPlatform.OSX).InterfaceName);
        Assert.Equal("utun3", new CapturePreferences { InterfaceName = "utun3" }.NormalizeForPlatform(OSPlatform.OSX).InterfaceName);
        Assert.Equal("auto", new CapturePreferences { InterfaceName = "auto" }.NormalizeForPlatform(OSPlatform.OSX).InterfaceName);
        Assert.Throws<ArgumentException>(() => new CapturePreferences { InterfaceName = "tsubasa7" }.NormalizeForPlatform(OSPlatform.OSX));
        Assert.Throws<ArgumentException>(() => new CapturePreferences { InterfaceName = "utun01" }.NormalizeForPlatform(OSPlatform.OSX));
        Assert.Throws<ArgumentException>(() => new CapturePreferences { InterfaceName = "utun65535" }.NormalizeForPlatform(OSPlatform.OSX));
    }

    [Fact]
    public void ParseMtu_TrimsAndValidatesWholeNumbers()
    {
        Assert.Equal(1400, TunOptionValidation.ParseMtu(" 1400 "));
        Assert.Equal(576, TunOptionValidation.ParseMtu("576"));
        Assert.Equal(65535, TunOptionValidation.ParseMtu("65535"));
        foreach (string invalid in new[] { "", "abc", "575", "65536", "-1400", "1400.0", "+1400" })
            Assert.Throws<ArgumentException>(() => TunOptionValidation.ParseMtu(invalid));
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
    public async Task UpdateCapturePreferences_PersistsL3TunOptions_AndIsRejectedWhileLive()
    {
        var (service, _, tun, _, _, store) = Create();
        CapturePreferences next = service.Preferences with
        {
            Mtu = 1380,
            InterfaceName = "tsubasa7",
            WintunDllPath = " C:/Apps/wintun.dll ",
            CreateWintunAdapter = true,
        };
        ClientCaptureControlResult saved = await service.UpdateCapturePreferencesAsync(next);
        Assert.True(saved.Succeeded);
        CapturePreferences loaded = store.Load();
        Assert.Equal(1380, loaded.Mtu);
        Assert.Equal("tsubasa7", loaded.InterfaceName);
        Assert.Equal("C:/Apps/wintun.dll", loaded.WintunDllPath);
        Assert.Equal(OperatingSystem.IsWindows(), loaded.CreateWintunAdapter);

        tun.OnStart = (_, _) =>
        {
            ClientSessionSnapshot snapshot = TunRunning(2);
            tun.SetSnapshot(snapshot);
            return Task.FromResult(snapshot);
        };
        await service.StartAsync(ClientProfile.Basic);
        ClientCaptureControlResult rejected = await service.UpdateCapturePreferencesAsync(service.Preferences with { Mtu = 1300 });
        Assert.False(rejected.Succeeded);
        Assert.Contains("Stop the current connection", rejected.ErrorMessage);
        Assert.Equal(1380, store.Load().Mtu);
        Assert.Equal(1380, service.Preferences.Mtu);
        await service.DisposeAsync();
    }

    [Fact]
    public async Task UpdateCapturePreferences_RejectsInvalidOptions_WithoutChangingStore()
    {
        var (service, _, _, _, _, store) = Create();
        Assert.True((await service.UpdateCapturePreferencesAsync(service.Preferences with { Mtu = 1380 })).Succeeded);

        ClientCaptureControlResult invalidMtu = await service.UpdateCapturePreferencesAsync(service.Preferences with { Mtu = 100 });
        Assert.False(invalidMtu.Succeeded);
        Assert.Contains("MTU", invalidMtu.ErrorMessage);
        Assert.Equal(1380, store.Load().Mtu);
        Assert.Equal(1380, service.Preferences.Mtu);

        ClientCaptureControlResult invalidName = await service.UpdateCapturePreferencesAsync(service.Preferences with { InterfaceName = "bad name" });
        Assert.False(invalidName.Succeeded);
        Assert.Contains("Interface name", invalidName.ErrorMessage);
        Assert.Equal(TunOptionValidation.DefaultInterfaceNameFor(CapturePreferences.CurrentPlatform), store.Load().InterfaceName);
        await service.DisposeAsync();
    }

    [Fact]
    public async Task CapturePreferences_OnNonWindowsPlatforms_ClearAdapterCreation_AndUsePlatformDefaults()
    {
        var store = new FileCapturePreferencesStore(Path.Combine(_dir.Path, "capture.json"));
        var control = new ProxyControl();
        var linux = new CaptureModeSessionService(new FakeSession(), control, new FakeSession(), store, new Elevation(), platform: OSPlatform.Linux);
        Assert.Equal(ClientCaptureMode.Tun, linux.Preferences.Mode);
        Assert.False(linux.Preferences.CreateWintunAdapter);
        ClientCaptureControlResult saved = await linux.UpdateCapturePreferencesAsync(linux.Preferences with { CreateWintunAdapter = true });
        Assert.True(saved.Succeeded);
        Assert.False(linux.Preferences.CreateWintunAdapter);
        Assert.False(store.Load().CreateWintunAdapter);
        await linux.DisposeAsync();

        var macStore = new FileCapturePreferencesStore(Path.Combine(_dir.Path, "mac-capture.json"));
        var mac = new CaptureModeSessionService(new FakeSession(), control, new FakeSession(), macStore, new Elevation(), platform: OSPlatform.OSX);
        Assert.Equal(ClientCaptureMode.Tun, mac.Preferences.Mode);
        Assert.False(mac.Preferences.CreateWintunAdapter);
        Assert.Equal("utun", mac.Preferences.InterfaceName);
        await mac.DisposeAsync();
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
    public async Task Settings_ShowsTunDefault_AndSavesL3Options()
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

        Assert.Equal(service.Preferences.CreateWintunAdapter, settings.CreateWintunAdapter);
        Assert.Equal(OperatingSystem.IsWindows(), settings.IsWintunAdapterOptionAvailable);
        settings.CreateWintunAdapter = false;
        settings.MtuText = " 1380 ";
        settings.InterfaceName = " tsubasa7 ";
        settings.WintunDllPath = " C:/Apps/wintun.dll ";
        Assert.True(await settings.SaveCaptureOptionsAsync());
        Assert.True(settings.CaptureSaved);
        Assert.False(settings.HasCaptureError);
        CapturePreferences saved = store.Load();
        Assert.False(saved.CreateWintunAdapter);
        Assert.Equal(1380, saved.Mtu);
        Assert.Equal("tsubasa7", saved.InterfaceName);
        Assert.Equal("C:/Apps/wintun.dll", saved.WintunDllPath);
        Assert.Equal("1380", settings.MtuText);
        Assert.Equal("tsubasa7", settings.InterfaceName);
        await service.DisposeAsync();
    }

    [Fact]
    public async Task Settings_SavesAdapterCreationForWindowsTun()
    {
        var (service, _, _, _, _, store) = Create();
        using var settings = new SettingsViewModel(LocalizationService.Shared, new InMemoryPreferences(), null, service, AppInfo.Unknown);
        settings.CreateWintunAdapter = true;
        Assert.True(await settings.SaveCaptureOptionsAsync());
        Assert.Equal(OperatingSystem.IsWindows(), store.Load().CreateWintunAdapter);
        Assert.Equal(OperatingSystem.IsWindows(), settings.CreateWintunAdapter);
        await service.DisposeAsync();
    }

    [Fact]
    public async Task Settings_SurfacesElevationFailure()
    {
        var (service, _, _, _, elevation, _) = Create();
        var loc = new LocalizationService();
        using var settings = new SettingsViewModel(loc, new InMemoryPreferences(), null, service, AppInfo.Unknown);
        Assert.True(settings.NeedsElevation);
        Assert.True(settings.ElevationCommand.CanExecute(null));
        Assert.False(await settings.RequestElevationAsync());
        Assert.True(settings.HasElevationError);
        Assert.Contains("denied", settings.ElevationErrorText);

        // A failed elevation result may have no platform detail. It must show the localized
        // failure title, never the "Restart as administrator" button caption as the error.
        elevation.OnRequest = () => Task.FromResult(ElevationRequestResult.Failed(string.Empty));
        Assert.False(await settings.RequestElevationAsync());
        Assert.True(settings.HasElevationError);
        Assert.Equal(loc[LocKeys.SettingsCaptureElevationErrorTitle], settings.ElevationErrorText);
        Assert.NotEqual(loc[LocKeys.SettingsCaptureElevationButton], settings.ElevationErrorText);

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
    public async Task Settings_TunStatus_ShowsNegotiatedIpv6AndMtu()
    {
        var store = new FileCapturePreferencesStore(Path.Combine(_dir.Path, "capture.json"));
        var tun = new FakeSession();
        var service = new CaptureModeSessionService(new FakeSession(), new ProxyControl(), tun, store, new Elevation { IsElevated = true });
        var loc = new LocalizationService();
        using var settings = new SettingsViewModel(loc, new InMemoryPreferences(), null, service, AppInfo.Unknown);
        Assert.False(settings.HasTunStatus);
        Assert.Equal(string.Empty, settings.TunStatusText);

        tun.TunStatus = new TunSessionStatus("tsubasa0", true, "auto", 1420);
        tun.RaiseChanged();
        Assert.True(settings.HasTunStatus);
        Assert.Equal(string.Format(loc[LocKeys.SettingsCaptureTunStatus], "tsubasa0", loc[LocKeys.SettingsCaptureTunIpv6Negotiated], 1420), settings.TunStatusText);

        tun.TunStatus = new TunSessionStatus("tsubasa0", false, "auto", 1380);
        tun.RaiseChanged();
        Assert.Equal(string.Format(loc[LocKeys.SettingsCaptureTunStatus], "tsubasa0", loc[LocKeys.SettingsCaptureTunIpv6NotOffered], 1380), settings.TunStatusText);

        tun.TunStatus = new TunSessionStatus("tsubasa0", false, "off", 1380);
        tun.RaiseChanged();
        Assert.Equal(string.Format(loc[LocKeys.SettingsCaptureTunStatus], "tsubasa0", loc[LocKeys.SettingsCaptureTunIpv6Disabled], 1380), settings.TunStatusText);

        tun.TunStatus = null;
        tun.RaiseChanged();
        Assert.False(settings.HasTunStatus);
        await service.DisposeAsync();
    }

    [Fact]
    public void Settings_L3OptionsAreCollapsedByDefault_AndToggleKeepsMode()
    {
        var (service, _, _, control, _, _) = Create();
        var loc = new LocalizationService();
        using var settings = new SettingsViewModel(loc, new InMemoryPreferences(), null, service, AppInfo.Unknown);
        Assert.True(settings.IsCaptureTun);
        Assert.False(settings.IsCaptureAdvancedOpen);
        Assert.Equal(loc[LocKeys.SettingsCaptureAdvancedShow], settings.CaptureAdvancedToggleLabel);

        settings.ToggleCaptureAdvanced();
        Assert.True(settings.IsCaptureAdvancedOpen);
        Assert.Equal(loc[LocKeys.SettingsCaptureAdvancedHide], settings.CaptureAdvancedToggleLabel);
        Assert.True(settings.IsCaptureTun);
        Assert.Empty(control.Calls);

        settings.ToggleCaptureAdvanced();
        Assert.False(settings.IsCaptureAdvancedOpen);
        Assert.Equal(loc[LocKeys.SettingsCaptureAdvancedShow], settings.CaptureAdvancedToggleLabel);
    }

    [Fact]
    public async Task Settings_LoadsSavesAndReloadsL3OptionsAcrossRestart()
    {
        var store = new FileCapturePreferencesStore(Path.Combine(_dir.Path, "capture.json"));
        store.Save(new CapturePreferences { Mtu = 1380, InterfaceName = "tsubasa7", WintunDllPath = " C:/Apps/wintun.dll " });
        var service = new CaptureModeSessionService(new FakeSession(), new ProxyControl(), new FakeSession(), store, new Elevation { IsElevated = true });
        using (var settings = new SettingsViewModel(new LocalizationService(), new InMemoryPreferences(), null, service, AppInfo.Unknown))
        {
            Assert.Equal("1380", settings.MtuText);
            Assert.Equal("tsubasa7", settings.InterfaceName);
            Assert.Equal("C:/Apps/wintun.dll", settings.WintunDllPath);
            Assert.Equal(OperatingSystem.IsWindows(), settings.CreateWintunAdapter);
            settings.MtuText = " 1300 ";
            settings.InterfaceName = " tsubasa9 ";
            settings.WintunDllPath = "  ";
            Assert.True(await settings.SaveCaptureOptionsAsync());
            Assert.True(settings.CaptureSaved);
            Assert.False(settings.HasCaptureError);
            Assert.Equal("1300", settings.MtuText);
            Assert.Equal("tsubasa9", settings.InterfaceName);
            Assert.Equal(string.Empty, settings.WintunDllPath);
        }
        await service.DisposeAsync();

        var restarted = new CaptureModeSessionService(new FakeSession(), new ProxyControl(), new FakeSession(), store, new Elevation());
        using var reloaded = new SettingsViewModel(new LocalizationService(), new InMemoryPreferences(), null, restarted, AppInfo.Unknown);
        Assert.Equal("1300", reloaded.MtuText);
        Assert.Equal("tsubasa9", reloaded.InterfaceName);
        Assert.Equal(string.Empty, reloaded.WintunDllPath);
        await restarted.DisposeAsync();
    }

    [Fact]
    public async Task Settings_RejectsInvalidL3OptionsWithoutPersisting()
    {
        var (service, _, _, _, _, store) = Create();
        var loc = new LocalizationService();
        using var settings = new SettingsViewModel(loc, new InMemoryPreferences(), null, service, AppInfo.Unknown);
        settings.MtuText = "575";
        Assert.False(await settings.SaveCaptureOptionsAsync());
        Assert.False(settings.CaptureSaved);
        Assert.True(settings.HasCaptureError);
        Assert.Contains("MTU", settings.CaptureErrorText);
        Assert.Equal(1400, store.Load().Mtu);

        settings.MtuText = "1400";
        settings.InterfaceName = "bad name";
        Assert.False(await settings.SaveCaptureOptionsAsync());
        Assert.True(settings.HasCaptureError);
        Assert.Contains("Interface name", settings.CaptureErrorText);
        Assert.Equal(TunOptionValidation.DefaultInterfaceNameFor(CapturePreferences.CurrentPlatform), store.Load().InterfaceName);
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
    public Func<ValueTask>? OnDisposeAsync;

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

    public ValueTask DisposeAsync() => OnDisposeAsync?.Invoke() ?? ValueTask.CompletedTask;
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

    private static readonly string[] RemovedNormalTunArguments =
    [
        "--netstack", "--ipv6", "--rules", "--rule-manifest", "--dns", "--dns-protocol", "--doh-url",
        "--dot-host", "--dot-port", "--dns-bootstrap", "--dns-server-name", "--relay-ip", "--journal",
        "--linux-dns-backend", "--system-dns",
    ];

    private string FakeCliPath
    {
        get
        {
            string path = Path.Combine(_dir.Path, OperatingSystem.IsWindows() ? "tsubasa-sharp.exe" : "tsubasa-sharp");
            File.WriteAllText(path, "stub");
            return path;
        }
    }

    private static ClientCliExecutable TestCli => new() { FileName = "/bin/tsubasa-sharp", LeadingArguments = Array.Empty<string>(), ResolvedPath = "/bin/tsubasa-sharp" };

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

    private const string ReadyEvent = "{\"v\":1,\"event\":\"ready\",\"command\":\"tun\",\"interface\":\"tsubasa0\",\"netstack\":\"managed\",\"ipv6\":true,\"ipv6Mode\":\"auto\",\"mtu\":1420,\"l3\":true,\"server\":\"127.0.0.1:443\"}";

    private static async Task EmitReadyAsync(RecordingEngineHost host)
    {
        await WaitUntilAsync(() => host.Process is not null, "engine process launch");
        host.Process!.Emit(ReadyEvent);
    }

    [Fact]
    public void BuildArguments_PlainTun_IsLayer3AndForwardsOnlyInterfaceOptions()
    {
        var cli = TestCli;
        IReadOnlyList<string> full = DesktopTunSessionService.BuildArguments(cli, "/tmp/profile.json",
            new CapturePreferences { Mtu = 1380, InterfaceName = "tsubasa7", CreateWintunAdapter = true, WintunDllPath = "C:/Apps/wintun.dll" }, OSPlatform.Windows);
        Assert.Equal(new[] { "tun", "--profile", "/tmp/profile.json", "--control", "--stop-on-stdin-eof", "--create-adapter", "--mtu", "1380", "--interface", "tsubasa7", "--wintun-dll", "C:/Apps/wintun.dll" }, full);
        foreach (string removed in RemovedNormalTunArguments) Assert.DoesNotContain(removed, full);

        IReadOnlyList<string> windowsMinimal = DesktopTunSessionService.BuildArguments(cli, "/tmp/profile.json", new CapturePreferences { CreateWintunAdapter = true }, OSPlatform.Windows);
        Assert.Equal(new[] { "tun", "--profile", "/tmp/profile.json", "--control", "--stop-on-stdin-eof", "--create-adapter" }, windowsMinimal);

        IReadOnlyList<string> existingAdapter = DesktopTunSessionService.BuildArguments(cli, "/tmp/profile.json", new CapturePreferences { CreateWintunAdapter = false }, OSPlatform.Windows);
        Assert.Equal(new[] { "tun", "--profile", "/tmp/profile.json", "--control", "--stop-on-stdin-eof" }, existingAdapter);

        IReadOnlyList<string> linux = DesktopTunSessionService.BuildArguments(cli, "/tmp/profile.json", new CapturePreferences { CreateWintunAdapter = true, WintunDllPath = "C:/wintun.dll" }, OSPlatform.Linux);
        Assert.Equal(new[] { "tun", "--profile", "/tmp/profile.json", "--control", "--stop-on-stdin-eof" }, linux);

        IReadOnlyList<string> defaults = DesktopTunSessionService.BuildArguments(cli, "/tmp/profile.json", CapturePreferences.Default, CapturePreferences.CurrentPlatform);
        Assert.Equal(OperatingSystem.IsWindows(), defaults.Contains("--create-adapter"));
        foreach (string removed in RemovedNormalTunArguments) Assert.DoesNotContain(removed, defaults);
    }

    [Fact]
    public void BuildArguments_IncludesLeadingArguments_AndNeverDisablesIpv6()
    {
        var cli = new ClientCliExecutable { FileName = "/bin/tsubasa-sharp", LeadingArguments = new[] { "--runtime", "net10.0" }, ResolvedPath = "/bin/tsubasa-sharp" };
        IReadOnlyList<string> args = DesktopTunSessionService.BuildArguments(cli, "/tmp/profile.json", CapturePreferences.DefaultForPlatform(OSPlatform.Linux), OSPlatform.Linux);
        Assert.Equal(new[] { "--runtime", "net10.0", "tun", "--profile", "/tmp/profile.json", "--control", "--stop-on-stdin-eof" }, args);
        Assert.DoesNotContain("--ipv6", args);
        Assert.DoesNotContain("off", args);
    }

    [Fact]
    public void BuildArguments_MacOS_MigratesLegacyDefault_AndRejectsNonUtunNames()
    {
        var cli = TestCli;
        IReadOnlyList<string> migrated = DesktopTunSessionService.BuildArguments(cli, "/tmp/profile.json", new CapturePreferences { InterfaceName = "tsubasa0" }, OSPlatform.OSX);
        Assert.DoesNotContain("--interface", migrated);

        IReadOnlyList<string> named = DesktopTunSessionService.BuildArguments(cli, "/tmp/profile.json", new CapturePreferences { InterfaceName = "utun3" }, OSPlatform.OSX);
        Assert.Equal("utun3", named[named.ToList().IndexOf("--interface") + 1]);

        Assert.Throws<ArgumentException>(() => DesktopTunSessionService.BuildArguments(cli, "/tmp/profile.json", new CapturePreferences { InterfaceName = "tsubasa7" }, OSPlatform.OSX));
    }

    [Fact]
    public void BuildArguments_RejectsInvalidPreferences()
    {
        Assert.Throws<ArgumentException>(() => DesktopTunSessionService.BuildArguments(TestCli, "/tmp/profile.json", new CapturePreferences { Mtu = 575 }, OSPlatform.Linux));
        Assert.Throws<ArgumentException>(() => DesktopTunSessionService.BuildArguments(TestCli, "/tmp/profile.json", new CapturePreferences { InterfaceName = "bad name" }, OSPlatform.Linux));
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

        TunSessionStatus? status = service.TunStatus;
        Assert.NotNull(status);
        Assert.Equal("tsubasa0", status!.InterfaceName);
        Assert.True(status.Ipv6Negotiated);
        Assert.Equal("auto", status.Ipv6Mode);
        Assert.Equal(1420, status.Mtu);

        ClientEngineStartInfo start = host.LastStart!;
        Assert.Equal(Path.GetFullPath(FakeCliPath), Path.GetFullPath(start.FileName));
        Assert.Equal("tun", start.Arguments[0]);
        Assert.Equal("--profile", start.Arguments[1]);
        Assert.Equal(start.ProfilePath, start.Arguments[2]);
        Assert.Contains("--control", start.Arguments);
        Assert.Contains("--stop-on-stdin-eof", start.Arguments);
        Assert.Equal(OperatingSystem.IsWindows(), start.Arguments.Contains("--create-adapter"));
        foreach (string removed in RemovedNormalTunArguments) Assert.DoesNotContain(removed, start.Arguments);
        string passwordVariable = start.PasswordEnvironmentVariable;
        Assert.False(string.IsNullOrWhiteSpace(passwordVariable));
        Assert.Equal("test-secret-password", start.PasswordValue);
        Assert.DoesNotContain(start.Arguments, a => a.Contains("test-secret-password", StringComparison.Ordinal));
        Assert.True(File.Exists(start.ProfilePath));
        Assert.StartsWith(Path.Combine(_dir.Path, "tun-temp"), start.ProfilePath);

        host.Process!.Emit("{\"v\":1,\"event\":\"stats\",\"timestampMs\":1,\"activeConnections\":0,\"totalConnections\":0,\"bytesUp\":1024,\"bytesDown\":2048,\"packetsUp\":4,\"packetsDown\":8,\"localDrops\":0}");
        await WaitUntilAsync(() => service.Snapshot.Lifecycle == ClientLifecycleState.Running && service.Snapshot.BytesDown == 2048, "stats mapping");
        ClientSessionSnapshot stats = service.Snapshot;
        Assert.Equal(0, stats.ActiveConnections);
        Assert.Equal(0, stats.TotalConnections);
        Assert.Equal(1024, stats.BytesUp);
        Assert.Equal(2048, stats.BytesDown);
        Assert.True(stats.IsProtected);

        ClientSessionSnapshot stopped = await service.StopAsync();
        Assert.Equal(ClientConnectionState.Disconnected, stopped.State);
        Assert.Equal(ClientLifecycleState.Stopped, stopped.Lifecycle);
        Assert.Equal(ClientCaptureState.Inactive, stopped.CaptureState);
        Assert.Equal(ClientCaptureMode.Tun, stopped.CaptureMode);
        Assert.False(stopped.IsProtected);
        Assert.Null(service.TunStatus);
        Assert.True(host.Process.StopCalls >= 1);
        Assert.Equal(TimeSpan.FromSeconds(1), host.Process.LastGrace);
        await WaitUntilAsync(() => !Directory.Exists(Path.GetDirectoryName(start.ProfilePath)), "temporary profile cleanup");
        await service.DisposeAsync();
    }

    [Fact]
    public async Task Start_ReportsNotOfferedIpv6AndDeniedMode()
    {
        var (service, host) = Create();
        await service.StartAsync(Profile);
        await WaitUntilAsync(() => host.Process is not null, "engine process launch");
        host.Process!.Emit("{\"v\":1,\"event\":\"ready\",\"command\":\"tun\",\"interface\":\"tsubasa0\",\"netstack\":\"managed\",\"ipv6\":false,\"ipv6Mode\":\"auto\",\"mtu\":1380,\"l3\":true,\"server\":\"127.0.0.1:443\"}");
        await WaitUntilAsync(() => service.Snapshot.State == ClientConnectionState.Connected, "ready event mapping");

        TunSessionStatus? status = service.TunStatus;
        Assert.NotNull(status);
        Assert.False(status!.Ipv6Negotiated);
        Assert.Equal("auto", status.Ipv6Mode);
        Assert.Equal(1380, status.Mtu);
        Assert.True(service.Snapshot.IsProtected);
        Assert.Contains(service.Logs, entry => entry.Message.Contains("not offered by the server", StringComparison.Ordinal));

        await service.StopAsync();
        Assert.Null(service.TunStatus);
        await service.DisposeAsync();
    }

    [Fact]
    public async Task Start_ReadyWithoutNegotiatedFields_UsesSafeDefaults()
    {
        var (service, host) = Create(preferences: new CapturePreferences());
        await service.StartAsync(Profile);
        await WaitUntilAsync(() => host.Process is not null, "engine process launch");
        host.Process!.Emit("{\"v\":1,\"event\":\"ready\",\"command\":\"tun\",\"server\":\"127.0.0.1:443\"}");
        await WaitUntilAsync(() => service.Snapshot.State == ClientConnectionState.Connected, "ready event mapping");

        TunSessionStatus? status = service.TunStatus;
        Assert.NotNull(status);
        Assert.Equal(TunOptionValidation.DefaultInterfaceNameFor(CapturePreferences.CurrentPlatform), status!.InterfaceName);
        Assert.False(status.Ipv6Negotiated);
        Assert.Equal("auto", status.Ipv6Mode);
        Assert.Equal(1400, status.Mtu);
        await service.StopAsync();
        await service.DisposeAsync();
    }

    [Fact]
    public async Task Start_ForwardsSavedL3TunOptionsToHelper()
    {
        var prefs = new CapturePreferences
        {
            Mtu = 1380,
            InterfaceName = "tsubasa7",
            CreateWintunAdapter = true,
            WintunDllPath = "C:/Apps/wintun.dll",
        };
        var (service, host) = Create(preferences: prefs);
        await service.StartAsync(Profile);
        await EmitReadyAsync(host);
        ClientEngineStartInfo start = host.LastStart!;
        Assert.Equal("1380", start.Arguments[start.Arguments.ToList().IndexOf("--mtu") + 1]);
        Assert.Equal("tsubasa7", start.Arguments[start.Arguments.ToList().IndexOf("--interface") + 1]);
        if (OperatingSystem.IsWindows())
        {
            Assert.Contains("--create-adapter", start.Arguments);
            Assert.Equal("C:/Apps/wintun.dll", start.Arguments[start.Arguments.ToList().IndexOf("--wintun-dll") + 1]);
        }
        else
        {
            // The saved Windows-only options are never passed to the CLI on other hosts.
            Assert.DoesNotContain("--create-adapter", start.Arguments);
            Assert.DoesNotContain("--wintun-dll", start.Arguments);
        }
        foreach (string removed in RemovedNormalTunArguments) Assert.DoesNotContain(removed, start.Arguments);
        Assert.DoesNotContain(start.Arguments, a => a.Contains("test-secret-password", StringComparison.Ordinal));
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
        Assert.Null(service.TunStatus);
        await WaitUntilAsync(() => !Directory.Exists(Path.GetDirectoryName(profilePath)), "temporary profile cleanup");
        await service.DisposeAsync();
    }

    [Fact]
    public async Task UnexpectedExit_SurfacesWintunDiagnosticFromCli()
    {
        var (service, host) = Create();
        await service.StartAsync(Profile);
        await EmitReadyAsync(host);
        await WaitUntilAsync(() => service.Snapshot.IsProtected, "ready state");
        host.Process!.EmitError("tsubasa-sharp: E_TUN_RUN_FAILED: DeviceOpenFailed: The TUN device could not be opened. Could not find 'wintun.dll' next to the application at 'C:\\app\\'.");
        host.Process.Exit(1);
        await WaitUntilAsync(() => service.Snapshot.State == ClientConnectionState.Error, "unexpected exit mapping");
        ClientSessionSnapshot failed = service.Snapshot;
        Assert.Contains("The TUN device could not be opened.", failed.ErrorMessage);
        Assert.Contains("DeviceOpenFailed", failed.ErrorMessage);
        Assert.Contains("Could not find 'wintun.dll'", failed.ErrorMessage);
        Assert.Equal(ClientCaptureState.Failed, failed.CaptureState);
        await service.DisposeAsync();
    }

    [Fact]
    public async Task Stop_DuringUnexpectedExitCleanup_DoesNotReplaceTerminalErrorWithStopping()
    {
        var (service, host) = Create();
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await service.StartAsync(Profile);
        await EmitReadyAsync(host);
        await WaitUntilAsync(() => service.Snapshot.IsProtected, "ready state");
        ScriptedEngineProcess process = host.Process!;
        process.OnDisposeAsync = () => new ValueTask(releaseCleanup.Task);
        process.Exit(7);
        await WaitUntilAsync(() => service.Snapshot.State == ClientConnectionState.Error, "unexpected exit mapping");

        // The exit monitor has published Error but is still cleaning up, so StopAsync can still
        // observe this run. Its optimistic Stopping state must not erase the terminal outcome.
        Task<ClientSessionSnapshot> stopping = service.StopAsync();
        await WaitUntilAsync(() => process.StopCalls >= 1, "stop request while exit cleanup is held");
        Assert.Equal(ClientConnectionState.Error, service.Snapshot.State);
        releaseCleanup.TrySetResult();
        ClientSessionSnapshot result = await stopping.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(ClientConnectionState.Error, result.State);
        Assert.Equal(ClientLifecycleState.Error, result.Lifecycle);
        Assert.Equal(ClientCaptureState.Failed, result.CaptureState);
        Assert.Contains("exited unexpectedly", result.ErrorMessage);
        Assert.DoesNotContain(service.Logs, entry => entry.Message.Contains("Stopping TUN engine", StringComparison.Ordinal));
        await service.DisposeAsync();
    }

    [Fact]
    public async Task Stop_WithNonzeroHelperExit_ReportsUnconfirmedRestoration_WithoutClaimingStopped()
    {
        var (service, host) = Create();
        await service.StartAsync(Profile);
        await EmitReadyAsync(host);
        await WaitUntilAsync(() => service.Snapshot.IsProtected, "ready state");
        ScriptedEngineProcess process = host.Process!;
        process.OnStop = (helper, _) =>
        {
            helper.EmitError("tun: restore failed (test-secret-password)");
            helper.Exit(5);
            return Task.CompletedTask;
        };

        ClientSessionSnapshot stopped = await service.StopAsync();

        Assert.Equal(ClientConnectionState.Error, stopped.State);
        Assert.Equal(ClientLifecycleState.Error, stopped.Lifecycle);
        Assert.Equal(ClientCaptureState.Failed, stopped.CaptureState);
        Assert.Equal(ClientCaptureMode.Tun, stopped.CaptureMode);
        Assert.False(stopped.IsProtected);
        Assert.Contains("exit code 5", stopped.ErrorMessage);
        Assert.Contains("may not have been restored", stopped.ErrorMessage);
        Assert.Contains("restore failed", stopped.ErrorMessage);
        Assert.DoesNotContain("test-secret-password", stopped.ErrorMessage);
        Assert.DoesNotContain(service.Logs, entry => entry.Message.Contains("OS routes and DNS are restored", StringComparison.Ordinal));
        Assert.Null(service.TunStatus);

        // A later Stop must not erase the unconfirmed restoration once the exit monitor has reaped the helper.
        ClientSessionSnapshot repeated = await service.StopAsync();
        Assert.Equal(ClientConnectionState.Error, repeated.State);
        Assert.Contains("may not have been restored", repeated.ErrorMessage);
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
