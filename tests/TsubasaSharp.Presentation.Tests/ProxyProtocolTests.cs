using System.Runtime.InteropServices;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation.Localization;
using Xunit;

namespace TsubasaSharp.Presentation.Tests;

public sealed class ProxyProtocolPreferencesTests
{
    [Fact]
    public void FreshDesktopDefaults_KeepMixedListener()
    {
        foreach (OSPlatform platform in new[] { OSPlatform.Windows, OSPlatform.Linux, OSPlatform.OSX })
            Assert.Equal(ClientProxyProtocol.Mixed, CapturePreferences.DefaultForPlatform(platform).ProxyProtocol);
    }

    [Fact]
    public void VersionOneDocumentWithoutProtocol_DefaultsToMixed()
    {
        CapturePreferences? legacy = CapturePreferencesJson.TryDeserialize("{\"version\":1,\"mode\":\"none\"}");
        Assert.NotNull(legacy);
        Assert.Equal(ClientProxyProtocol.Mixed, legacy!.ProxyProtocol);
    }

    [Theory]
    [InlineData(ClientProxyProtocol.Mixed, "mixed")]
    [InlineData(ClientProxyProtocol.HttpOnly, "http")]
    [InlineData(ClientProxyProtocol.Socks5Only, "socks5")]
    public void ProtocolTokens_RoundTrip(ClientProxyProtocol protocol, string token)
    {
        var saved = new CapturePreferences { Mode = ClientCaptureMode.None, ProxyProtocol = protocol, Mtu = 1380 };
        string json = CapturePreferencesJson.Serialize(saved);
        Assert.Contains("\"proxyProtocol\":\"" + token + "\"", json);
        CapturePreferences? loaded = CapturePreferencesJson.TryDeserialize(json);
        Assert.NotNull(loaded);
        Assert.Equal(protocol, loaded!.ProxyProtocol);
        Assert.Equal(1380, loaded.Mtu);
    }

    [Theory]
    [InlineData("\"ftp\"")]
    [InlineData("\"\"")]
    [InlineData("1")]
    [InlineData("true")]
    [InlineData("null")]
    public void UnknownOrWrongTypedStoredProtocol_IsInvalid(string jsonValue)
    {
        string json = "{\"version\":1,\"mode\":\"none\",\"proxyProtocol\":" + jsonValue + "}";
        Assert.Null(CapturePreferencesJson.TryDeserialize(json));
    }

    [Fact]
    public void SocksOnlySystemProxy_IsAlwaysInvalid()
    {
        var invalid = new CapturePreferences { Mode = ClientCaptureMode.SystemProxy, ProxyProtocol = ClientProxyProtocol.Socks5Only };
        Assert.Throws<ArgumentException>(() => invalid.Normalize());
        Assert.Throws<ArgumentException>(() => invalid.NormalizeForPlatform(OSPlatform.Windows));
        Assert.Throws<ArgumentException>(() => invalid.NormalizeForPlatform(OSPlatform.Linux));
        Assert.Null(CapturePreferencesJson.TryDeserialize("{\"version\":1,\"mode\":\"systemProxy\",\"proxyProtocol\":\"socks5\"}"));
    }

    [Fact]
    public void HttpOnlySystemProxy_IsWindowsOnly()
    {
        var httpSystem = new CapturePreferences { Mode = ClientCaptureMode.SystemProxy, ProxyProtocol = ClientProxyProtocol.HttpOnly };
        Assert.Equal(ClientProxyProtocol.HttpOnly, httpSystem.NormalizeForPlatform(OSPlatform.Windows).ProxyProtocol);
        Assert.Throws<ArgumentException>(() => httpSystem.NormalizeForPlatform(OSPlatform.Linux));
        Assert.Throws<ArgumentException>(() => httpSystem.NormalizeForPlatform(OSPlatform.OSX));
        Assert.Throws<ArgumentException>(() => httpSystem.NormalizeForPlatform(OSPlatform.Create("OTHER")));
    }

    [Fact]
    public void ProtocolCapabilityMatrix_ReflectsModeAndPlatform()
    {
        foreach (OSPlatform platform in new[] { OSPlatform.Windows, OSPlatform.Linux, OSPlatform.OSX })
        {
            foreach (ClientProxyProtocol protocol in Enum.GetValues<ClientProxyProtocol>())
            {
                Assert.True(CapturePreferences.IsProxyProtocolSupported(protocol, ClientCaptureMode.None, platform));
                Assert.True(CapturePreferences.IsProxyProtocolSupported(protocol, ClientCaptureMode.Tun, platform));
            }
            Assert.True(CapturePreferences.IsProxyProtocolSupported(ClientProxyProtocol.Mixed, ClientCaptureMode.SystemProxy, platform));
        }
        Assert.True(CapturePreferences.IsProxyProtocolSupported(ClientProxyProtocol.HttpOnly, ClientCaptureMode.SystemProxy, OSPlatform.Windows));
        Assert.False(CapturePreferences.IsProxyProtocolSupported(ClientProxyProtocol.HttpOnly, ClientCaptureMode.SystemProxy, OSPlatform.Linux));
        Assert.False(CapturePreferences.IsProxyProtocolSupported(ClientProxyProtocol.HttpOnly, ClientCaptureMode.SystemProxy, OSPlatform.OSX));
        Assert.False(CapturePreferences.IsProxyProtocolSupported(ClientProxyProtocol.Socks5Only, ClientCaptureMode.SystemProxy, OSPlatform.Windows));
        Assert.False(CapturePreferences.IsProxyProtocolSupported((ClientProxyProtocol)999, ClientCaptureMode.None, OSPlatform.Windows));
    }
}

public sealed class ProxyProtocolCaptureServiceTests
{
    internal sealed class MemoryPrefs : ICapturePreferencesStore
    {
        public CapturePreferences Current { get; set; } = new();
        public CapturePreferencesLoadStatus Status { get; set; } = CapturePreferencesLoadStatus.Valid;
        public int Saves { get; private set; }
        public CapturePreferences Load() => Current;
        public CapturePreferencesLoadResult LoadWithStatus() => new(Current, Status);
        public void Save(CapturePreferences preferences)
        {
            Current = preferences.Normalize();
            Saves++;
        }
    }

    internal sealed class RoleProxyControl : ISystemProxySessionControl
    {
        public bool IsSystemProxySupported { get; set; } = true;
        public SystemProxyEndpointRole SupportedProxyRoles { get; set; } = SystemProxyEndpointRole.All;
        public List<bool> Calls { get; } = new();
        public Task<ClientCaptureControlResult> SetSystemProxyEnabledAsync(bool enabled, CancellationToken ct = default)
        {
            Calls.Add(enabled);
            return Task.FromResult(new ClientCaptureControlResult(true, ClientCaptureState.Inactive, null, SystemProxyCaptureFailure.None));
        }
    }

    [Fact]
    public async Task WindowsSystemCapture_AcceptsAndPersistsHttpOnly_RejectsSocksOnly()
    {
        var store = new MemoryPrefs { Current = new CapturePreferences { Mode = ClientCaptureMode.SystemProxy } };
        var proxy = new RoleProxyControl { SupportedProxyRoles = SystemProxyEndpointRole.Http | SystemProxyEndpointRole.Https };
        await using var service = new CaptureModeSessionService(new FakeSession(), proxy, new FakeSession(), store, platform: OSPlatform.Windows);

        Assert.False(service.HasInvalidStoredPreferences);
        Assert.True(service.IsProxyProtocolSupported(ClientProxyProtocol.Mixed, ClientCaptureMode.SystemProxy));
        Assert.True(service.IsProxyProtocolSupported(ClientProxyProtocol.HttpOnly, ClientCaptureMode.SystemProxy));
        Assert.False(service.IsProxyProtocolSupported(ClientProxyProtocol.Socks5Only, ClientCaptureMode.SystemProxy));
        Assert.True((await service.SetCaptureModeAsync(ClientCaptureMode.SystemProxy)).Succeeded);
        ClientCaptureControlResult update = await service.UpdateCapturePreferencesAsync(service.Preferences with { ProxyProtocol = ClientProxyProtocol.HttpOnly });
        Assert.True(update.Succeeded, update.ErrorMessage);
        Assert.Equal(ClientProxyProtocol.HttpOnly, store.Current.ProxyProtocol);
        Assert.Equal(ClientProxyProtocol.HttpOnly, service.Preferences.ProxyProtocol);
        int saves = store.Saves;

        ClientCaptureControlResult invalid = await service.UpdateCapturePreferencesAsync(service.Preferences with { ProxyProtocol = ClientProxyProtocol.Socks5Only });
        Assert.False(invalid.Succeeded);
        Assert.Contains("SOCKS5", invalid.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(saves, store.Saves);
        Assert.Equal(ClientProxyProtocol.HttpOnly, service.Preferences.ProxyProtocol);
    }

    [Fact]
    public async Task SocksOnlyBackend_KeepsMixedSystemCapture_ButDisablesHttpOnly()
    {
        var store = new MemoryPrefs { Current = new CapturePreferences { Mode = ClientCaptureMode.SystemProxy } };
        var proxy = new RoleProxyControl { SupportedProxyRoles = SystemProxyEndpointRole.Socks };
        await using var service = new CaptureModeSessionService(new FakeSession(), proxy, new FakeSession(), store, platform: OSPlatform.Windows);
        Assert.True(service.IsProxyProtocolSupported(ClientProxyProtocol.Mixed, ClientCaptureMode.SystemProxy));
        Assert.False(service.IsProxyProtocolSupported(ClientProxyProtocol.HttpOnly, ClientCaptureMode.SystemProxy));
        Assert.False(service.IsProxyProtocolSupported(ClientProxyProtocol.Socks5Only, ClientCaptureMode.SystemProxy));
        Assert.False((await service.UpdateCapturePreferencesAsync(service.Preferences with { ProxyProtocol = ClientProxyProtocol.HttpOnly })).Succeeded);
        Assert.Equal(ClientProxyProtocol.Mixed, store.Current.ProxyProtocol);
    }

    [Fact]
    public async Task Linux_LocalProtocolsWork_AndSystemSelectionFallsBackToMixed()
    {
        var store = new MemoryPrefs { Current = new CapturePreferences { Mode = ClientCaptureMode.None, ProxyProtocol = ClientProxyProtocol.HttpOnly } };
        var proxy = new RoleProxyControl { SupportedProxyRoles = SystemProxyEndpointRole.All };
        await using var service = new CaptureModeSessionService(new FakeSession(), proxy, new FakeSession(), store, platform: OSPlatform.Linux);

        Assert.True(service.IsProxyProtocolSupported(ClientProxyProtocol.HttpOnly, ClientCaptureMode.None));
        Assert.True(service.IsProxyProtocolSupported(ClientProxyProtocol.Socks5Only, ClientCaptureMode.None));
        Assert.False(service.IsProxyProtocolSupported(ClientProxyProtocol.HttpOnly, ClientCaptureMode.SystemProxy));
        Assert.False(service.IsProxyProtocolSupported(ClientProxyProtocol.Socks5Only, ClientCaptureMode.SystemProxy));
        Assert.True((await service.UpdateCapturePreferencesAsync(service.Preferences with { ProxyProtocol = ClientProxyProtocol.Socks5Only })).Succeeded);
        Assert.Equal(ClientProxyProtocol.Socks5Only, store.Current.ProxyProtocol);

        ClientCaptureControlResult switched = await service.SetCaptureModeAsync(ClientCaptureMode.SystemProxy);
        Assert.True(switched.Succeeded, switched.ErrorMessage);
        Assert.Equal(ClientCaptureMode.SystemProxy, store.Current.Mode);
        Assert.Equal(ClientProxyProtocol.Mixed, store.Current.ProxyProtocol);
        Assert.Equal(ClientProxyProtocol.Mixed, service.Preferences.ProxyProtocol);
        Assert.Equal(new[] { true }, proxy.Calls);
        int saves = store.Saves;

        ClientCaptureControlResult invalidHttp = await service.UpdateCapturePreferencesAsync(service.Preferences with { ProxyProtocol = ClientProxyProtocol.HttpOnly });
        Assert.False(invalidHttp.Succeeded);
        Assert.Contains("Windows", invalidHttp.ErrorMessage, StringComparison.Ordinal);
        ClientCaptureControlResult invalidSocks = await service.UpdateCapturePreferencesAsync(service.Preferences with { ProxyProtocol = ClientProxyProtocol.Socks5Only });
        Assert.False(invalidSocks.Succeeded);
        Assert.Contains("SOCKS5", invalidSocks.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(saves, store.Saves);
        Assert.Equal(ClientProxyProtocol.Mixed, service.Preferences.ProxyProtocol);
    }

    [Fact]
    public async Task LinuxStoredHttpOnlySystemCapture_IsInvalidAndFailsClosed()
    {
        var store = new MemoryPrefs { Current = new CapturePreferences { Mode = ClientCaptureMode.SystemProxy, ProxyProtocol = ClientProxyProtocol.HttpOnly } };
        var proxySession = new FakeSession();
        var tunSession = new FakeSession();
        await using var service = new CaptureModeSessionService(proxySession, new RoleProxyControl(), tunSession, store, platform: OSPlatform.Linux);

        Assert.True(service.HasInvalidStoredPreferences);
        ClientSessionSnapshot snapshot = await service.StartAsync(TestData.Profile());
        Assert.Equal(ClientConnectionState.Error, snapshot.State);
        Assert.Equal(CaptureModeSessionService.InvalidStoredPreferencesMessage, snapshot.ErrorMessage);
        Assert.Equal(0, proxySession.StartCalls);
        Assert.Equal(0, tunSession.StartCalls);
    }
}

public sealed class ProxyProtocolSettingsTests
{
    [Fact]
    public async Task FreshTun_HidesProtocolSelector_AndCannotChangeProtocol()
    {
        var store = new ProxyProtocolCaptureServiceTests.MemoryPrefs { Current = new CapturePreferences { Mode = ClientCaptureMode.Tun } };
        var proxy = new ProxyProtocolCaptureServiceTests.RoleProxyControl();
        await using var service = new CaptureModeSessionService(new FakeSession(), proxy, new FakeSession(), store, platform: OSPlatform.Windows);
        using var settings = new SettingsViewModel(TestData.Loc(LocalizationService.English), new InMemoryPreferences(), null, service, AppInfo.Unknown);

        Assert.False(settings.IsProxyProtocolSelectorVisible);
        Assert.False(settings.HasProxyProtocolUnavailableHint);
        Assert.False(settings.SelectMixedProxyProtocolCommand.CanExecute(null));
        Assert.False(settings.SelectHttpProxyProtocolCommand.CanExecute(null));
        Assert.False(settings.SelectSocks5ProxyProtocolCommand.CanExecute(null));
        Assert.False(await settings.SelectCaptureProtocolAsync(ClientProxyProtocol.Socks5Only));
        Assert.Equal(0, store.Saves);
    }

    [Fact]
    public async Task LocalProxy_OffersAllProtocols_AndPersistsWithoutChangingMode()
    {
        var store = new ProxyProtocolCaptureServiceTests.MemoryPrefs { Current = new CapturePreferences { Mode = ClientCaptureMode.None } };
        var proxy = new ProxyProtocolCaptureServiceTests.RoleProxyControl();
        await using var service = new CaptureModeSessionService(new FakeSession(), proxy, new FakeSession(), store, platform: OSPlatform.Windows);
        var loc = TestData.Loc(LocalizationService.English);
        using var settings = new SettingsViewModel(loc, new InMemoryPreferences(), null, service, AppInfo.Unknown);

        Assert.True(settings.IsProxyProtocolSelectorVisible);
        Assert.True(settings.IsProxyProtocolMixedSelected);
        Assert.True(settings.IsProxyProtocolMixedAvailable);
        Assert.True(settings.IsProxyProtocolHttpAvailable);
        Assert.True(settings.IsProxyProtocolSocks5Available);
        Assert.True(settings.SelectSocks5ProxyProtocolCommand.CanExecute(null));
        Assert.False(settings.HasProxyProtocolUnavailableHint);
        Assert.Equal(loc[LocKeys.SettingsCaptureProtocolMixedHint], settings.ProxyProtocolOptionHint);
        Assert.Equal(loc[LocKeys.SettingsCaptureProtocolSecurityHint], settings.ProxyProtocolSecurityHint);

        Assert.True(await settings.SelectCaptureProtocolAsync(ClientProxyProtocol.Socks5Only));
        Assert.Equal(ClientCaptureMode.None, store.Current.Mode);
        Assert.Equal(ClientProxyProtocol.Socks5Only, store.Current.ProxyProtocol);
        Assert.True(settings.IsProxyProtocolSocks5Selected);
        Assert.False(settings.IsProxyProtocolMixedSelected);
        Assert.Equal(loc[LocKeys.SettingsCaptureProtocolSocks5LocalHint], settings.ProxyProtocolOptionHint);
        Assert.Contains("password", settings.ProxyProtocolOptionHint, StringComparison.OrdinalIgnoreCase);

        Assert.True(await settings.SelectCaptureProtocolAsync(ClientProxyProtocol.HttpOnly));
        Assert.Equal(ClientProxyProtocol.HttpOnly, store.Current.ProxyProtocol);
        Assert.True(settings.IsProxyProtocolHttpSelected);
        Assert.Equal(loc[LocKeys.SettingsCaptureProtocolHttpLocalHint], settings.ProxyProtocolOptionHint);
        Assert.Equal(ClientCaptureMode.None, store.Current.Mode);
    }

    [Fact]
    public async Task LinuxSystemCapture_DisablesUnsupportedProtocols_WithExplanation()
    {
        var store = new ProxyProtocolCaptureServiceTests.MemoryPrefs { Current = new CapturePreferences { Mode = ClientCaptureMode.SystemProxy } };
        var proxy = new ProxyProtocolCaptureServiceTests.RoleProxyControl { SupportedProxyRoles = SystemProxyEndpointRole.All };
        await using var service = new CaptureModeSessionService(new FakeSession(), proxy, new FakeSession(), store, platform: OSPlatform.Linux);
        var loc = TestData.Loc(LocalizationService.English);
        using var settings = new SettingsViewModel(loc, new InMemoryPreferences(), null, service, AppInfo.Unknown);

        Assert.True(settings.IsProxyProtocolSelectorVisible);
        Assert.True(settings.IsProxyProtocolMixedSelected);
        Assert.True(settings.IsProxyProtocolMixedAvailable);
        Assert.False(settings.IsProxyProtocolHttpAvailable);
        Assert.False(settings.IsProxyProtocolSocks5Available);
        Assert.True(settings.SelectMixedProxyProtocolCommand.CanExecute(null));
        Assert.False(settings.SelectHttpProxyProtocolCommand.CanExecute(null));
        Assert.False(settings.SelectSocks5ProxyProtocolCommand.CanExecute(null));
        Assert.True(settings.HasProxyProtocolUnavailableHint);
        Assert.Equal(loc[LocKeys.SettingsCaptureProtocolHttpUnavailable], settings.ProxyProtocolUnavailableHint);
        int saves = store.Saves;

        Assert.False(await settings.SelectCaptureProtocolAsync(ClientProxyProtocol.HttpOnly));
        Assert.False(await settings.SelectCaptureProtocolAsync(ClientProxyProtocol.Socks5Only));
        Assert.Equal(saves, store.Saves);
        Assert.True(settings.IsProxyProtocolMixedSelected);
        Assert.Equal(ClientProxyProtocol.Mixed, store.Current.ProxyProtocol);
    }

    [Fact]
    public async Task WindowsSystemCapture_AllowsHttpOnly_DisablesSocks5_AndProtocolSurvivesModeSwitch()
    {
        var store = new ProxyProtocolCaptureServiceTests.MemoryPrefs { Current = new CapturePreferences { Mode = ClientCaptureMode.SystemProxy } };
        var proxy = new ProxyProtocolCaptureServiceTests.RoleProxyControl { SupportedProxyRoles = SystemProxyEndpointRole.Http | SystemProxyEndpointRole.Https };
        await using var service = new CaptureModeSessionService(new FakeSession(), proxy, new FakeSession(), store, platform: OSPlatform.Windows);
        var loc = TestData.Loc(LocalizationService.English);
        using var settings = new SettingsViewModel(loc, new InMemoryPreferences(), null, service, AppInfo.Unknown);

        Assert.True(settings.IsProxyProtocolSelectorVisible);
        Assert.True(settings.IsProxyProtocolMixedAvailable);
        Assert.True(settings.IsProxyProtocolHttpAvailable);
        Assert.False(settings.IsProxyProtocolSocks5Available);
        Assert.True(settings.SelectHttpProxyProtocolCommand.CanExecute(null));
        Assert.False(settings.SelectSocks5ProxyProtocolCommand.CanExecute(null));
        Assert.True(settings.HasProxyProtocolUnavailableHint);
        Assert.Equal(loc[LocKeys.SettingsCaptureProtocolSocks5Unavailable], settings.ProxyProtocolUnavailableHint);
        Assert.True(await settings.SelectCaptureProtocolAsync(ClientProxyProtocol.HttpOnly));
        Assert.Equal(ClientProxyProtocol.HttpOnly, store.Current.ProxyProtocol);
        Assert.Equal(loc[LocKeys.SettingsCaptureProtocolHttpSystemHint], settings.ProxyProtocolOptionHint);

        Assert.True(await settings.SelectCaptureModeAsync(ClientCaptureMode.Tun));
        Assert.False(settings.IsProxyProtocolSelectorVisible);
        Assert.False(settings.HasProxyProtocolUnavailableHint);
        Assert.Equal(ClientProxyProtocol.HttpOnly, store.Current.ProxyProtocol);
        Assert.True(await settings.SelectCaptureModeAsync(ClientCaptureMode.SystemProxy));
        Assert.True(settings.IsProxyProtocolHttpSelected);
        Assert.Equal(ClientProxyProtocol.HttpOnly, store.Current.ProxyProtocol);
    }
}
