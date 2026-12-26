using System.Runtime.InteropServices;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation.Localization;
using Xunit;

namespace TsubasaSharp.Presentation.Tests;

public sealed class CapturePlatformTests
{
    [Fact]
    public void TunDefault_IsRetainedOnWindows() => AssertTunDefault(OSPlatform.Windows);

    [Fact]
    public void TunDefault_IsRetainedOnLinux() => AssertTunDefault(OSPlatform.Linux);

    [Fact]
    public void TunDefault_IsRetainedOnMacOs() => AssertTunDefault(OSPlatform.OSX);

    private static void AssertTunDefault(OSPlatform os)
    {
        CapturePreferences preferences = CapturePreferences.DefaultForPlatform(os);
        Assert.Equal(ClientCaptureMode.Tun, preferences.Mode);
        Assert.True(CapturePreferences.IsModeSupported(ClientCaptureMode.Tun, os));
    }

    [Fact]
    public void MacOsFreshDefault_IsTun()
    {
        CapturePreferences preferences = CapturePreferences.DefaultForPlatform(OSPlatform.OSX);
        Assert.Equal(ClientCaptureMode.Tun, preferences.Mode);
        Assert.True(CapturePreferences.IsModeSupported(ClientCaptureMode.Tun, OSPlatform.OSX));
        Assert.True(CapturePreferences.IsModeSupported(ClientCaptureMode.SystemProxy, OSPlatform.OSX));
        Assert.True(CapturePreferences.IsModeSupported(ClientCaptureMode.None, OSPlatform.OSX));
    }

    [Fact]
    public void StoredTunChoice_IsRetainedOnMacOsWithoutLosingOtherOptions()
    {
        var stored = new CapturePreferences
        {
            Mode = ClientCaptureMode.Tun,
            CreateWintunAdapter = true,
            Mtu = 1380,
            InterfaceName = "utun7",
            WintunDllPath = "  /opt/wintun.dll  ",
        };

        CapturePreferences mac = stored.NormalizeForPlatform(OSPlatform.OSX);
        CapturePreferences linux = stored.NormalizeForPlatform(OSPlatform.Linux);

        Assert.Equal(ClientCaptureMode.Tun, mac.Mode);
        Assert.Equal(1380, mac.Mtu);
        Assert.Equal("utun7", mac.InterfaceName);
        Assert.Equal("/opt/wintun.dll", mac.WintunDllPath);
        Assert.False(mac.CreateWintunAdapter);
        Assert.Equal(ClientCaptureMode.Tun, linux.Mode);
        Assert.Equal(1380, linux.Mtu);
        Assert.False(linux.CreateWintunAdapter);
    }

    [Fact]
    public void UnknownDesktop_DefaultsToSystemProxyAndRejectsInvalidEnum()
    {
        OSPlatform other = OSPlatform.Create("OTHER");
        Assert.Equal(ClientCaptureMode.SystemProxy, CapturePreferences.DefaultForPlatform(other).Mode);
        Assert.False(CapturePreferences.IsModeSupported((ClientCaptureMode)999, other));
        Assert.Throws<ArgumentException>(() => new CapturePreferences { Mode = (ClientCaptureMode)999 }.NormalizeForPlatform(other));
    }

    [Fact]
    public void MacOsInterfaceNames_MigrateLegacyDefault_AndFollowCanonicalUtunRules()
    {
        Assert.Equal("utun", new CapturePreferences { InterfaceName = "tsubasa0" }.NormalizeForPlatform(OSPlatform.OSX).InterfaceName);
        Assert.Equal("tsubasa0", new CapturePreferences { InterfaceName = "tsubasa0" }.NormalizeForPlatform(OSPlatform.Linux).InterfaceName);
        foreach (string valid in new[] { "utun", "auto", "utun0", "utun12", "utun65534" })
            Assert.Equal(valid, new CapturePreferences { InterfaceName = valid }.NormalizeForPlatform(OSPlatform.OSX).InterfaceName);
        foreach (string invalid in new[] { "eth0", "tun0", "utun01", "utun65535", "utun1x", "utun-1" })
        {
            var bad = new CapturePreferences { InterfaceName = invalid };
            Assert.Throws<ArgumentException>(() => bad.NormalizeForPlatform(OSPlatform.OSX));
        }
    }

    [Fact]
    public void Default_MatchesCurrentPlatformCapability()
    {
        Assert.Equal(
            CapturePreferences.DefaultForPlatform(CapturePreferences.CurrentPlatform).Mode,
            CapturePreferences.Default.Mode);
    }
}

public sealed class CapturePlatformServiceTests
{
    private sealed class FixedStore : ICapturePreferencesStore
    {
        public CapturePreferences Current { get; set; } = new();
        public int Saves { get; private set; }
        public CapturePreferences Load() => Current;
        public void Save(CapturePreferences preferences)
        {
            Current = preferences.Normalize();
            Saves++;
        }
    }

    private sealed class ProxyControl : ISystemProxySessionControl
    {
        public bool IsSystemProxySupported => true;
        public List<bool> Calls { get; } = new();
        public Task<ClientCaptureControlResult> SetSystemProxyEnabledAsync(bool enabled, CancellationToken ct = default)
        {
            Calls.Add(enabled);
            return Task.FromResult(new ClientCaptureControlResult(true, ClientCaptureState.Inactive, null, SystemProxyCaptureFailure.None));
        }
    }

    private static (CaptureModeSessionService Service, FixedStore Store, ProxyControl Proxy) Create(OSPlatform platform, CapturePreferences stored)
    {
        var store = new FixedStore { Current = stored };
        var proxy = new ProxyControl();
        var service = new CaptureModeSessionService(new FakeSession(), proxy, new FakeSession(), store, platform: platform);
        return (service, store, proxy);
    }

    [Fact]
    public async Task MacOs_KeepsStoredTun_AndStillAllowsSupportedModes()
    {
        var stored = new CapturePreferences { Mode = ClientCaptureMode.Tun, Mtu = 1380, InterfaceName = "utun7" };
        var (service, store, proxy) = Create(OSPlatform.OSX, stored);
        await using var running = service;

        Assert.True(service.IsTunSupported);
        Assert.True(service.IsSystemProxySupported);
        Assert.Equal(ClientCaptureMode.Tun, service.Preferences.Mode);
        Assert.Equal(1380, service.Preferences.Mtu);
        Assert.Equal("utun7", service.Preferences.InterfaceName);
        Assert.Equal(ClientCaptureMode.Tun, service.Snapshot.CaptureMode);
        Assert.Equal(0, store.Saves);

        using var settings = new SettingsViewModel(LocalizationService.Shared, new InMemoryPreferences(), null, service, AppInfo.Unknown);
        Assert.True(settings.IsTunAvailable);
        Assert.False(settings.IsCaptureSystemProxy);
        Assert.True(settings.IsCaptureTun);
        Assert.True(settings.SelectTunCommand.CanExecute(null));
        Assert.True(await settings.SelectCaptureModeAsync(ClientCaptureMode.Tun));
        Assert.Equal(1, store.Saves);
        Assert.Equal(ClientCaptureMode.Tun, store.Current.Mode);

        Assert.True((await service.UpdateCapturePreferencesAsync(stored)).Succeeded);
        Assert.Equal(2, store.Saves);

        Assert.True(await settings.SelectCaptureModeAsync(ClientCaptureMode.None));
        Assert.Equal(ClientCaptureMode.None, service.Preferences.Mode);
        Assert.Equal(ClientCaptureMode.None, store.Current.Mode);
        Assert.Equal(3, store.Saves);
    }

    [Fact]
    public async Task Windows_KeepsTunDefaultAndSupportsTunModeSelection()
    {
        var (service, store, proxy) = Create(OSPlatform.Windows, new CapturePreferences { Mode = ClientCaptureMode.Tun });
        await using var running = service;

        Assert.True(service.IsTunSupported);
        Assert.Equal(ClientCaptureMode.Tun, service.Preferences.Mode);
        Assert.Equal(ClientCaptureMode.Tun, service.Snapshot.CaptureMode);

        Assert.True((await service.SetCaptureModeAsync(ClientCaptureMode.SystemProxy)).Succeeded);
        Assert.Equal(ClientCaptureMode.SystemProxy, store.Current.Mode);
        Assert.Equal([true], proxy.Calls);
        Assert.True((await service.SetCaptureModeAsync(ClientCaptureMode.Tun)).Succeeded);
        Assert.Equal(ClientCaptureMode.Tun, service.Preferences.Mode);
        Assert.Equal([true, false], proxy.Calls);
    }

    [Fact]
    public async Task MacOs_UpdateMapsLegacyInterface_ReturnsFailureForInvalid_AndUiShowsPersistedName()
    {
        var stored = new CapturePreferences { Mode = ClientCaptureMode.Tun, InterfaceName = "utun" };
        var (service, store, _) = Create(OSPlatform.OSX, stored);
        await using var running = service;
        using var settings = new SettingsViewModel(LocalizationService.Shared, new InMemoryPreferences(), null, service, AppInfo.Unknown);

        settings.InterfaceName = "tsubasa0";
        Assert.True(await settings.SaveCaptureOptionsAsync());
        Assert.Equal("utun", settings.InterfaceName);
        Assert.Equal("utun", store.Current.InterfaceName);

        int saves = store.Saves;
        settings.InterfaceName = "tun0";
        Assert.False(await settings.SaveCaptureOptionsAsync());
        Assert.Equal(saves, store.Saves);
        Assert.True(settings.HasCaptureError);
        Assert.Equal("tun0", settings.InterfaceName);
        Assert.Equal("utun", service.Preferences.InterfaceName);

        ClientCaptureControlResult direct = await service.UpdateCapturePreferencesAsync(stored with { InterfaceName = "tun0" });
        Assert.False(direct.Succeeded);
        Assert.Contains("utun", direct.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(saves, store.Saves);
    }
}
