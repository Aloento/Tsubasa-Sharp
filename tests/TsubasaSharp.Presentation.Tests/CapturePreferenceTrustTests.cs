using System.Runtime.InteropServices;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation.Localization;
using Xunit;

namespace TsubasaSharp.Presentation.Tests;

public sealed class CapturePreferenceTrustTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    public void Dispose() => _dir.Dispose();

    private FileCapturePreferencesStore Store => new(Path.Combine(_dir.Path, "capture.json"));

    private sealed class NoProxyControl : ISystemProxySessionControl
    {
        public bool IsSystemProxySupported => false;
        public Task<ClientCaptureControlResult> SetSystemProxyEnabledAsync(bool enabled, CancellationToken ct = default) =>
            Task.FromResult(new ClientCaptureControlResult(true, ClientCaptureState.Inactive, null, SystemProxyCaptureFailure.None));
    }

    private static CaptureModeSessionService CreateService(FileCapturePreferencesStore store, FakeSession tun, FakeSession? proxy = null) =>
        new(proxy ?? new FakeSession(), new NoProxyControl(), tun, store, platform: OSPlatform.Windows);

    [Fact]
    public void LoadWithStatus_DistinguishesMissingValidAndInvalidDocuments()
    {
        FileCapturePreferencesStore store = Store;
        CapturePreferencesLoadResult missing = store.LoadWithStatus();
        Assert.Equal(CapturePreferencesLoadStatus.Missing, missing.Status);
        Assert.Equal(CapturePreferences.Default, missing.Preferences);
        Assert.Equal(missing.Preferences, store.Load());

        var encrypted = new CapturePreferences
        {
            DnsProtocol = CaptureDnsProtocol.Doh,
            DohUrl = "https://dns.example/dns-query",
            DnsBootstrap = "1.1.1.1",
        };
        store.Save(encrypted);
        CapturePreferencesLoadResult valid = store.LoadWithStatus();
        Assert.Equal(CapturePreferencesLoadStatus.Valid, valid.Status);
        Assert.Equal(encrypted, valid.Preferences);
        Assert.Equal(encrypted, store.Load());
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("{\"version\":2,\"mode\":\"tun\"}")]
    [InlineData("{\"version\":1,\"mode\":\"future\"}")]
    [InlineData("{\"version\":1,\"mode\":\"tun\",\"dnsProtocol\":\"quic\"}")]
    [InlineData("{\"version\":1,\"mode\":\"tun\",\"dnsProtocol\":\"doh\",\"dohUrl\":\"http://dns.example/dns-query\"}")]
    [InlineData("{\"version\":1,\"mode\":\"tun\",\"dnsProtocol\":\"doh\",\"dohUrl\":\"https://dns.example/dns-query\",\"dnsBootstrap\":42}")]
    [InlineData("{\"version\":1,\"mode\":\"tun\",\"dnsProtocol\":\"dot\",\"dotHost\":\"one.one.one.one:853\"}")]
    public void ExistingUnusableDocument_IsInvalidNotAFreshDefault(string json)
    {
        FileCapturePreferencesStore store = Store;
        File.WriteAllText(store.FilePath, json);

        CapturePreferencesLoadResult result = store.LoadWithStatus();

        Assert.Equal(CapturePreferencesLoadStatus.Invalid, result.Status);
        Assert.Equal(CapturePreferences.Default, result.Preferences);
        Assert.Equal(result.Preferences, store.Load());
    }

    [Theory]
    [InlineData("{\"version\":1,\"mode\":\"tun\",\"createWintunAdapter\":false,\"useManagedNetstack\":false,\"netstack\":\"gvisor\",\"enableIpv6\":true}", true)]
    [InlineData("{\"version\":1,\"mode\":\"tun\",\"useManagedNetstack\":\"true\",\"netstack\":\"managed\"}", false)]
    public void LegacyNetstackFields_AreIgnoredAndDoNotBrickPersistedCapturePreferences(string stored, bool enableIpv6)
    {
        FileCapturePreferencesStore store = Store;
        File.WriteAllText(store.FilePath, stored);

        CapturePreferencesLoadResult result = store.LoadWithStatus();

        Assert.Equal(CapturePreferencesLoadStatus.Valid, result.Status);
        Assert.Equal(ClientCaptureMode.Tun, result.Preferences.Mode);
        Assert.Equal(enableIpv6, result.Preferences.EnableIpv6);
        string serialized = CapturePreferencesJson.Serialize(result.Preferences);
        Assert.DoesNotContain("useManagedNetstack", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("netstack", serialized, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DirectoryAtPreferencePath_IsInvalidNotMissing()
    {
        FileCapturePreferencesStore store = Store;
        Directory.CreateDirectory(store.FilePath);

        CapturePreferencesLoadResult result = store.LoadWithStatus();

        Assert.Equal(CapturePreferencesLoadStatus.Invalid, result.Status);
        Assert.Equal(CapturePreferences.Default, result.Preferences);
    }

    [Fact]
    public void ExistingOversizedDocument_IsInvalid()
    {
        FileCapturePreferencesStore store = Store;
        File.WriteAllText(store.FilePath, new string(' ', FileCapturePreferencesStore.MaximumBytes + 1));

        CapturePreferencesLoadResult result = store.LoadWithStatus();

        Assert.Equal(CapturePreferencesLoadStatus.Invalid, result.Status);
        Assert.Equal(CapturePreferences.Default, result.Preferences);
    }

    [Theory]
    [InlineData("{\"version\":1,\"mode\":\"tun\",\"dnsProtocol\":\"doh\",\"dohUrl\":\"http://insecure.example/dns-query\"}")]
    [InlineData("{\"version\":1,\"mode\":\"tun\",\"dnsProtocol\":\"quic\"}")]
    [InlineData("{\"version\":1,\"mode\":\"tun\",\"dnsProtocol\":\"dot\",\"dotHost\":\"bad host:853\"}")]
    [InlineData("{\"version\":1,\"mode\":\"tun\",\"dnsProtocol\":\"doh\",\"dohUrl\":\"https://dns.example/dns-query\",\"dnsBootstrap\":42}")]
    [InlineData("{\"version\":1,\"mode\":\"tun\",\"dnsProtocol\":\"doh\",\"dohUrl\":\"https://dns.example/dns-query\",\"dnsBootstrap\":\"1.1.1.1,not-an-ip\"}")]
    [InlineData("{\"version\":1,\"mode\":\"tun\"")]
    public async Task Start_InvalidPersistedDns_FailsClosedWithoutLaunchingEitherBackend(string stored)
    {
        FileCapturePreferencesStore store = Store;
        File.WriteAllText(store.FilePath, stored);
        var tun = new FakeSession();
        var proxy = new FakeSession();
        await using CaptureModeSessionService service = CreateService(store, tun, proxy);
        Assert.True(service.HasInvalidStoredPreferences);
        Assert.Equal(CapturePreferences.Default.Mode, service.Preferences.Mode);
        var loc = TestData.Loc("zh-Hans");
        using var settings = new SettingsViewModel(loc, new InMemoryPreferences(), null, service, AppInfo.Unknown);
        Assert.True(settings.HasInvalidStoredCapturePreferences);
        Assert.False(settings.NeedsElevation);
        Assert.False(settings.CanRequestElevation);
        Assert.False(string.IsNullOrWhiteSpace(loc[LocKeys.SettingsCaptureStoredInvalid]));
        Assert.False(string.IsNullOrWhiteSpace(LocalizationCatalog.English[LocKeys.SettingsCaptureStoredInvalid]));

        ClientSessionSnapshot snapshot = await service.StartAsync(ClientProfile.Basic);

        Assert.Equal(ClientConnectionState.Error, snapshot.State);
        Assert.Equal(ClientLifecycleState.Error, snapshot.Lifecycle);
        Assert.Equal(ClientCaptureMode.Tun, snapshot.CaptureMode);
        Assert.Equal(ClientCaptureState.Failed, snapshot.CaptureState);
        Assert.Equal(CaptureModeSessionService.InvalidStoredPreferencesMessage, snapshot.ErrorMessage);
        Assert.Equal(CaptureModeSessionService.InvalidStoredPreferencesMessage, snapshot.CaptureError);
        Assert.Equal(0, tun.StartCalls);
        Assert.Equal(0, proxy.StartCalls);
        Assert.Empty(snapshot.ConnectionRows);
        Assert.True(service.HasInvalidStoredPreferences);

        ClientSessionSnapshot restarted = await service.RestartAsync(ClientProfile.Basic);
        Assert.Equal(ClientConnectionState.Error, restarted.State);
        Assert.Equal(CaptureModeSessionService.InvalidStoredPreferencesMessage, restarted.ErrorMessage);
        Assert.Equal(0, tun.StartCalls);
        Assert.Equal(0, tun.RestartCalls);
        Assert.Equal(0, proxy.StartCalls);
    }

    [Fact]
    public async Task SettingsSave_ReplacesInvalidFileClearsWarningAndAllowsTunStart()
    {
        FileCapturePreferencesStore store = Store;
        File.WriteAllText(store.FilePath, "{\"version\":1,\"mode\":\"tun\",\"dnsProtocol\":\"doh\",\"dohUrl\":\"http://insecure.example/dns-query\"}");
        var tun = new FakeSession();
        await using CaptureModeSessionService service = CreateService(store, tun);
        using var settings = new SettingsViewModel(TestData.Loc("zh-Hans"), new InMemoryPreferences(), null, service, AppInfo.Unknown);
        Assert.True(service.HasInvalidStoredPreferences);
        Assert.True(settings.HasInvalidStoredCapturePreferences);

        settings.DnsProtocol = CaptureDnsProtocol.Doh;
        settings.DohUrl = "https://dns.example/dns-query";
        settings.DnsBootstrap = "1.1.1.1";
        Assert.True(await settings.SaveCaptureOptionsAsync());

        Assert.True(settings.CaptureSaved);
        Assert.False(settings.HasCaptureError);
        Assert.False(settings.HasInvalidStoredCapturePreferences);
        Assert.False(service.HasInvalidStoredPreferences);
        CapturePreferencesLoadResult persisted = store.LoadWithStatus();
        Assert.Equal(CapturePreferencesLoadStatus.Valid, persisted.Status);
        Assert.Equal(CaptureDnsProtocol.Doh, persisted.Preferences.DnsProtocol);
        Assert.Equal("https://dns.example/dns-query", persisted.Preferences.DohUrl);
        Assert.Equal("1.1.1.1", persisted.Preferences.DnsBootstrap);

        ClientSessionSnapshot snapshot = await service.StartAsync(ClientProfile.Basic);
        Assert.Equal(ClientConnectionState.Connected, snapshot.State);
        Assert.Equal(1, tun.StartCalls);
    }

    [Fact]
    public async Task SelectingAnotherCaptureMode_ReplacesInvalidFileAndClearsWarning()
    {
        FileCapturePreferencesStore store = Store;
        File.WriteAllText(store.FilePath, "not-json");
        var tun = new FakeSession();
        var proxy = new FakeSession();
        await using CaptureModeSessionService service = CreateService(store, tun, proxy);
        using var settings = new SettingsViewModel(TestData.Loc("en-US"), new InMemoryPreferences(), null, service, AppInfo.Unknown);
        Assert.True(settings.HasInvalidStoredCapturePreferences);

        Assert.True(await settings.SelectCaptureModeAsync(ClientCaptureMode.None));

        Assert.False(settings.HasInvalidStoredCapturePreferences);
        CapturePreferencesLoadResult persisted = store.LoadWithStatus();
        Assert.Equal(CapturePreferencesLoadStatus.Valid, persisted.Status);
        Assert.Equal(ClientCaptureMode.None, persisted.Preferences.Mode);
        ClientSessionSnapshot snapshot = await service.StartAsync(ClientProfile.Basic);
        Assert.Equal(ClientConnectionState.Connected, snapshot.State);
        Assert.Equal(0, tun.StartCalls);
        Assert.Equal(1, proxy.StartCalls);
    }

    [Theory]
    [InlineData("{\"version\":1,\"mode\":\"systemProxy\",\"enableIpv6\":1}")]
    [InlineData("{\"version\":1,\"mode\":\"systemProxy\",\"createWintunAdapter\":null}")]
    [InlineData("{\"version\":1,\"mode\":\"systemProxy\",\"rulesPath\":123}")]
    [InlineData("{\"version\":1,\"mode\":\"systemProxy\",\"ruleManifestPath\":false}")]
    [InlineData("{\"version\":1,\"mode\":\"systemProxy\",\"dnsServers\":[\"1.1.1.1\"]}")]
    [InlineData("{\"version\":1,\"mode\":\"systemProxy\",\"dnsProtocol\":3}")]
    [InlineData("{\"version\":1,\"mode\":\"systemProxy\",\"dotPort\":\"853\"}")]
    [InlineData("{\"version\":1,\"mode\":\"systemProxy\",\"dotPort\":853.5}")]
    [InlineData("{\"version\":1,\"mode\":\"systemProxy\",\"relayIp\":203001234}")]
    [InlineData("{\"version\":1,\"mode\":\"systemProxy\",\"mtu\":\"1400\"}")]
    [InlineData("{\"version\":1,\"mode\":\"systemProxy\",\"mtu\":1400.5}")]
    [InlineData("{\"version\":1,\"mode\":\"systemProxy\",\"interfaceName\":true}")]
    [InlineData("{\"version\":1,\"mode\":\"systemProxy\",\"systemDnsServers\":5}")]
    [InlineData("{\"version\":1,\"mode\":\"systemProxy\",\"linuxDnsBackend\":false}")]
    [InlineData("{\"version\":1,\"mode\":\"systemProxy\",\"journalPath\":[]}")]
    [InlineData("{\"version\":1,\"mode\":\"systemProxy\",\"wintunDllPath\":{}}")]
    [InlineData("{\"version\":1,\"mode\":\"systemProxy\",\"dnsProtocol\":\"doh\",\"dohUrl\":false}")]
    [InlineData("{\"version\":1,\"mode\":\"systemProxy\",\"dnsProtocol\":\"dot\",\"dotHost\":[]}")]
    [InlineData("{\"version\":1,\"mode\":\"systemProxy\",\"dohUrl\":5}")]
    [InlineData("{\"version\":1,\"mode\":\"systemProxy\",\"dotHost\":5}")]
    [InlineData("{\"version\":1,\"mode\":\"systemProxy\",\"dnsBootstrap\":true}")]
    [InlineData("{\"version\":1,\"mode\":\"systemProxy\",\"dnsServerName\":9}")]
    public async Task WrongTypedKnownField_IsInvalidAndFailsClosedWithoutLaunching(string stored)
    {
        FileCapturePreferencesStore store = Store;
        File.WriteAllText(store.FilePath, stored);

        CapturePreferencesLoadResult result = store.LoadWithStatus();

        Assert.Equal(CapturePreferencesLoadStatus.Invalid, result.Status);
        Assert.Equal(CapturePreferences.Default, result.Preferences);
        Assert.Null(CapturePreferencesJson.TryDeserialize(stored));

        var tun = new FakeSession();
        var proxy = new FakeSession();
        await using CaptureModeSessionService service = CreateService(store, tun, proxy);
        Assert.True(service.HasInvalidStoredPreferences);
        ClientSessionSnapshot snapshot = await service.StartAsync(ClientProfile.Basic);
        Assert.Equal(ClientConnectionState.Error, snapshot.State);
        Assert.Equal(CaptureModeSessionService.InvalidStoredPreferencesMessage, snapshot.ErrorMessage);
        Assert.Equal(0, tun.StartCalls);
        Assert.Equal(0, proxy.StartCalls);
    }

    [Fact]
    public void MissingLegacyFields_StillUseDefaults_AndExplicitNullDotPortIsAccepted()
    {
        const string stored = "{\"version\":1,\"mode\":\"tun\",\"dotPort\":null}";
        Assert.NotNull(CapturePreferencesJson.TryDeserialize(stored));
        CapturePreferences roundTrip = CapturePreferencesJson.TryDeserialize(CapturePreferencesJson.Serialize(CapturePreferences.Default))!;
        Assert.Equal(CapturePreferences.Default, roundTrip);
    }
}
