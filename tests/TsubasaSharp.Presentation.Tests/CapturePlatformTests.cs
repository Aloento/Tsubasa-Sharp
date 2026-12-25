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

    private static void AssertTunDefault(OSPlatform os)
    {
        CapturePreferences preferences = CapturePreferences.DefaultForPlatform(os);
        Assert.Equal(ClientCaptureMode.Tun, preferences.Mode);
        Assert.True(CapturePreferences.IsModeSupported(ClientCaptureMode.Tun, os));
    }

    [Fact]
    public void MacOsFreshDefault_IsSystemProxyNotTun()
    {
        CapturePreferences preferences = CapturePreferences.DefaultForPlatform(OSPlatform.OSX);
        Assert.Equal(ClientCaptureMode.SystemProxy, preferences.Mode);
        Assert.False(CapturePreferences.IsModeSupported(ClientCaptureMode.Tun, OSPlatform.OSX));
        Assert.True(CapturePreferences.IsModeSupported(ClientCaptureMode.SystemProxy, OSPlatform.OSX));
        Assert.True(CapturePreferences.IsModeSupported(ClientCaptureMode.None, OSPlatform.OSX));
    }

    [Fact]
    public void StoredTunChoice_IsCoercedToSystemProxyOnMacOsWithoutLosingOtherOptions()
    {
        var stored = new CapturePreferences
        {
            Mode = ClientCaptureMode.Tun,
            UseManagedNetstack = true,
            EnableIpv6 = true,
            RulesPath = "  /opt/rules.json  ",
            DnsServers = " 1.1.1.1; 9.9.9.9 ",
        };

        CapturePreferences mac = stored.NormalizeForPlatform(OSPlatform.OSX);
        CapturePreferences linux = stored.NormalizeForPlatform(OSPlatform.Linux);

        Assert.Equal(ClientCaptureMode.SystemProxy, mac.Mode);
        Assert.True(mac.UseManagedNetstack);
        Assert.True(mac.EnableIpv6);
        Assert.Equal("/opt/rules.json", mac.RulesPath);
        Assert.Equal("1.1.1.1,9.9.9.9", mac.DnsServers);
        Assert.Equal(ClientCaptureMode.Tun, linux.Mode);
    }

    [Fact]
    public void LinuxDnsBackend_IsPlatformNormalized_WithoutLosingOtherAdvancedOptions()
    {
        var stored = new CapturePreferences
        {
            Mode = ClientCaptureMode.Tun,
            UseManagedNetstack = true,
            DnsTransport = TunDnsTransport.Dot,
            DotHost = " dns.google ",
            DotPort = 8853,
            DnsBootstrap = " 8.8.8.8 ",
            DnsServerName = " dns.google ",
            RelayIp = " 198.51.100.7 ",
            Mtu = 1360,
            InterfaceName = " tsubasa7 ",
            SystemDnsServers = " 10.111.222.2 ",
            LinuxDnsBackend = TunLinuxDnsBackend.Resolvconf,
        };
        CapturePreferences linux = stored.NormalizeForPlatform(OSPlatform.Linux);
        CapturePreferences windows = stored.NormalizeForPlatform(OSPlatform.Windows);
        Assert.Equal(TunLinuxDnsBackend.Resolvconf, linux.LinuxDnsBackend);
        Assert.Equal(TunLinuxDnsBackend.Resolvectl, windows.LinuxDnsBackend);
        foreach (CapturePreferences normalized in new[] { linux, windows })
        {
            Assert.True(normalized.UseManagedNetstack);
            Assert.Equal(TunDnsTransport.Dot, normalized.DnsTransport);
            Assert.Equal("dns.google", normalized.DotHost);
            Assert.Equal(8853, normalized.DotPort);
            Assert.Equal("8.8.8.8", normalized.DnsBootstrap);
            Assert.Equal("dns.google", normalized.DnsServerName);
            Assert.Equal("198.51.100.7", normalized.RelayIp);
            Assert.Equal(1360, normalized.Mtu);
            Assert.Equal("tsubasa7", normalized.InterfaceName);
            Assert.Equal("10.111.222.2", normalized.SystemDnsServers);
        }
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
    public async Task MacOs_CoercesStoredTun_RejectsTunSelection_AndStillAllowsSupportedModes()
    {
        var stored = new CapturePreferences { Mode = ClientCaptureMode.Tun, UseManagedNetstack = true, RulesPath = "  /tmp/rules.txt  " };
        var (service, store, proxy) = Create(OSPlatform.OSX, stored);
        await using var running = service;

        Assert.False(service.IsTunSupported);
        Assert.True(service.IsSystemProxySupported);
        Assert.Equal(ClientCaptureMode.SystemProxy, service.Preferences.Mode);
        Assert.True(service.Preferences.UseManagedNetstack);
        Assert.Equal("/tmp/rules.txt", service.Preferences.RulesPath);
        Assert.Equal(ClientCaptureMode.SystemProxy, service.Snapshot.CaptureMode);
        Assert.Equal(0, store.Saves);

        using var settings = new SettingsViewModel(LocalizationService.Shared, new InMemoryPreferences(), null, service, AppInfo.Unknown);
        Assert.False(settings.IsTunAvailable);
        Assert.True(settings.IsCaptureSystemProxy);
        Assert.False(settings.IsCaptureTun);
        Assert.False(settings.SelectTunCommand.CanExecute(null));
        Assert.False(await settings.SelectCaptureModeAsync(ClientCaptureMode.Tun));
        Assert.Equal(0, store.Saves);
        Assert.Empty(proxy.Calls);

        Assert.False((await service.SetCaptureModeAsync(ClientCaptureMode.Tun)).Succeeded);
        Assert.False((await service.UpdateCapturePreferencesAsync(stored)).Succeeded);
        Assert.Equal(0, store.Saves);

        Assert.True(await settings.SelectCaptureModeAsync(ClientCaptureMode.None));
        Assert.Equal(ClientCaptureMode.None, service.Preferences.Mode);
        Assert.Equal(ClientCaptureMode.None, store.Current.Mode);
        Assert.Equal(1, store.Saves);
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
}
