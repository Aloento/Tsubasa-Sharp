using TsubasaSharp.SystemProxy;

namespace TsubasaSharp.SystemProxy.Tests;

public sealed class MacOsSystemProxyBackendTests
{
    private static readonly SystemProxyEndpoint Endpoint = SystemProxyEndpoint.Loopback(7890);

    private static (FakeNetworkSetup Fake, MacOsSystemProxyBackend Backend) CreateEmpty()
    {
        var fake = new FakeNetworkSetup();
        var backend = new MacOsSystemProxyBackend(fake);
        Assert.True(backend.IsSupported);
        return (fake, backend);
    }

    private static void SeedOriginals(FakeNetworkSetup fake)
    {
        fake.AddService(MacTestData.Service(
            "Wi-Fi",
            web: MacTestData.Proxy(true, "old.proxy.example.test", 3128),
            secureWeb: MacTestData.Proxy(false, "stale.proxy.example.test", 3129),
            socks: MacTestData.Proxy(true, "127.0.0.1", 1080),
            autoProxy: MacTestData.Auto(true, "http://pac.example.test/proxy.pac"),
            bypassDomains: ["localhost", "*.example.test"]));
        fake.AddService(MacTestData.Service(
            "USB 10/100/1000 LAN",
            web: MacTestData.Proxy(false, string.Empty, 0),
            secureWeb: MacTestData.Proxy(false, string.Empty, 0),
            socks: MacTestData.Proxy(false, string.Empty, 0),
            autoProxy: MacTestData.Auto(false),
            bypassDomains: []));
        fake.AddService(MacTestData.Service("Bluetooth PAN"), enabled: false);
    }

    private static void AssertProxyEquals(MacOsProxyEndpointSettings expected, MacOsProxyEndpointSettings actual)
    {
        Assert.Equal(expected.Enabled, actual.Enabled);
        Assert.Equal(expected.Server, actual.Server);
        Assert.Equal(expected.Port, actual.Port);
    }

    private static void AssertServiceEquals(MacOsServiceProxySettings expected, MacOsServiceProxySettings actual)
    {
        Assert.Equal(expected.ServiceName, actual.ServiceName);
        AssertProxyEquals(expected.Web, actual.Web);
        AssertProxyEquals(expected.SecureWeb, actual.SecureWeb);
        AssertProxyEquals(expected.Socks, actual.Socks);
        Assert.Equal(expected.AutoProxy, actual.AutoProxy);
        Assert.Equal(expected.BypassDomains, actual.BypassDomains);
    }

    [Fact]
    public void Constructor_ProbesListAllNetworkServices_AndReportsSupported()
    {
        var fake = new FakeNetworkSetup("Wi-Fi");
        var backend = new MacOsSystemProxyBackend(fake);

        Assert.True(backend.IsSupported);
        Assert.Equal(MacOsSystemProxyBackend.BackendName, backend.Name);
        var call = Assert.Single(fake.Calls);
        Assert.Equal(MacOsSystemProxyBackend.NetworkSetupExecutable, call.FileName);
        Assert.Equal(["-listallnetworkservices"], call.Arguments);
    }

    [Fact]
    public void Constructor_ProbeFailure_IsUnsupported_AndOperationsThrowUnsupported()
    {
        var fake = new FakeNetworkSetup("Wi-Fi") { ProbeSucceeds = false };
        var backend = new MacOsSystemProxyBackend(fake);
        Assert.False(backend.IsSupported);

        fake.Calls.Clear();
        var ledger = ProxyTestData.MacLedger([MacTestData.Service("Wi-Fi")]);
        var capture = Assert.Throws<SystemProxyException>(() => backend.CaptureOriginal());
        var compare = Assert.Throws<SystemProxyException>(() => backend.CompareWithLedger(ledger));
        var apply = Assert.Throws<SystemProxyException>(() => backend.Apply(Endpoint));
        var restore = Assert.Throws<SystemProxyException>(() => backend.Restore(ledger.Original));
        foreach (var ex in new[] { capture, compare, apply, restore })
        {
            Assert.Equal(SystemProxyErrorCode.Unsupported, ex.Code);
            Assert.Contains("networksetup is not available", ex.Message);
        }

        Assert.Empty(fake.Calls);
    }

    [Fact]
    public void Constructor_MissingNetworksetup_IsUnsupported()
    {
        var runner = new FakeProcessRunner((_, _) => throw new FileNotFoundException("networksetup not found"));
        var backend = new MacOsSystemProxyBackend(runner);

        Assert.False(backend.IsSupported);
    }

    [Fact]
    public void CaptureOriginal_CapturesEveryEnabledServiceInOrder_AndSkipsDisabledServices()
    {
        var (fake, backend) = CreateEmpty();
        SeedOriginals(fake);
        fake.Calls.Clear();

        var captured = backend.CaptureOriginal().MacOs!;

        Assert.Equal(["Wi-Fi", "USB 10/100/1000 LAN"], captured.Services.Select(service => service.ServiceName));
        AssertServiceEquals(fake["Wi-Fi"], captured.Services[0]);
        AssertServiceEquals(fake["USB 10/100/1000 LAN"], captured.Services[1]);

        string[] readCommands = ["-getwebproxy", "-getsecurewebproxy", "-getsocksfirewallproxy", "-getautoproxyurl", "-getproxybypassdomains"];
        Assert.Equal(1 + (2 * readCommands.Length), fake.Calls.Count);
        Assert.All(fake.Calls, call => Assert.Equal(MacOsSystemProxyBackend.NetworkSetupExecutable, call.FileName));
        Assert.Equal("-listallnetworkservices", fake.Calls[0].Arguments[0]);
        Assert.Equal(readCommands, fake.Calls.Skip(1).Take(5).Select(call => call.Arguments[0]));
        Assert.All(fake.Calls.Skip(1).Take(5), call => Assert.Equal("Wi-Fi", call.Arguments[1]));
        Assert.Equal(readCommands, fake.Calls.Skip(6).Take(5).Select(call => call.Arguments[0]));
        Assert.All(fake.Calls.Skip(6).Take(5), call => Assert.Equal("USB 10/100/1000 LAN", call.Arguments[1]));
        Assert.DoesNotContain(fake.Calls, call => call.Arguments.Contains("Bluetooth PAN"));
    }

    [Fact]
    public void CaptureOriginal_NoEnabledServices_IsSettingsUnavailable()
    {
        var (_, backend) = CreateEmpty();

        var ex = Assert.Throws<SystemProxyException>(() => backend.CaptureOriginal());

        Assert.Equal(SystemProxyErrorCode.SettingsUnavailable, ex.Code);
        Assert.Contains("no enabled network services", ex.Message);
    }

    [Fact]
    public void DefaultBypassDomains_ContainsLoopbackPrivateRangesAndLocal()
    {
        Assert.Equal(
            ["localhost", "127.0.0.1", "::1", "*.local", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "169.254.0.0/16"],
            MacOsSystemProxyBackend.DefaultBypassDomains);
    }

    [Fact]
    public void Apply_ConfiguresEveryEnabledService_DisablesPac_AndLeavesDisabledServicesUntouched()
    {
        var (fake, backend) = CreateEmpty();
        SeedOriginals(fake);
        var disabledBefore = fake["Bluetooth PAN"];
        fake.Calls.Clear();

        backend.Apply(Endpoint);

        foreach (var serviceName in new[] { "Wi-Fi", "USB 10/100/1000 LAN" })
        {
            var state = fake[serviceName];
            Assert.Equal(MacTestData.Proxy(true, "127.0.0.1", 7890), state.Web);
            Assert.Equal(MacTestData.Proxy(true, "127.0.0.1", 7890), state.SecureWeb);
            Assert.Equal(MacTestData.Proxy(true, "127.0.0.1", 7890), state.Socks);
            Assert.False(state.AutoProxy.Enabled);
            Assert.Equal(MacOsSystemProxyBackend.DefaultBypassDomains, state.BypassDomains);
        }

        AssertServiceEquals(disabledBefore, fake["Bluetooth PAN"]);
        Assert.Equal(1 + (2 * 8), fake.Calls.Count);
        Assert.Equal("-listallnetworkservices", fake.Calls[0].Arguments[0]);
        string[] applyCommands =
        [
            "-setautoproxystate",
            "-setwebproxy",
            "-setsecurewebproxy",
            "-setsocksfirewallproxy",
            "-setwebproxystate",
            "-setsecurewebproxystate",
            "-setsocksfirewallproxystate",
            "-setproxybypassdomains",
        ];
        Assert.Equal(applyCommands, fake.Calls.Skip(1).Take(8).Select(call => call.Arguments[0]));
        Assert.All(fake.Calls.Skip(1).Take(8), call => Assert.Equal("Wi-Fi", call.Arguments[1]));
        Assert.Equal(applyCommands, fake.Calls.Skip(9).Take(8).Select(call => call.Arguments[0]));
        Assert.All(fake.Calls.Skip(9).Take(8), call => Assert.Equal("USB 10/100/1000 LAN", call.Arguments[1]));
        Assert.Equal(["-setautoproxystate", "Wi-Fi", "off"], fake.Calls[1].Arguments);
        Assert.Equal(["-setwebproxy", "Wi-Fi", "127.0.0.1", "7890"], fake.Calls[2].Arguments);
        Assert.Equal(["-setsecurewebproxy", "Wi-Fi", "127.0.0.1", "7890"], fake.Calls[3].Arguments);
        Assert.Equal(["-setsocksfirewallproxy", "Wi-Fi", "127.0.0.1", "7890"], fake.Calls[4].Arguments);
        Assert.Equal(["-setwebproxystate", "Wi-Fi", "on"], fake.Calls[5].Arguments);
        Assert.Equal(["-setsecurewebproxystate", "Wi-Fi", "on"], fake.Calls[6].Arguments);
        Assert.Equal(["-setsocksfirewallproxystate", "Wi-Fi", "on"], fake.Calls[7].Arguments);
        Assert.Equal(
            new[] { "-setproxybypassdomains", "Wi-Fi" }.Concat(MacOsSystemProxyBackend.DefaultBypassDomains),
            fake.Calls[8].Arguments);
        Assert.DoesNotContain(fake.Calls, call => call.Arguments.Contains("Bluetooth PAN"));
    }

    [Fact]
    public void Apply_NoEnabledServices_IsApplyFailed()
    {
        var (_, backend) = CreateEmpty();

        var ex = Assert.Throws<SystemProxyException>(() => backend.Apply(Endpoint));

        Assert.Equal(SystemProxyErrorCode.ApplyFailed, ex.Code);
        Assert.Contains("no enabled network services", ex.Message);
    }

    [Fact]
    public void Apply_UsesEndpointHostVerbatim_AndCompareRecognisesIt()
    {
        var (fake, backend) = CreateEmpty();
        SeedOriginals(fake);
        var endpoint = new SystemProxyEndpoint("proxy.example.test", 8080);
        var original = backend.CaptureOriginal();
        var ledger = ProxyTestData.MacLedger(original.MacOs!.Services, endpoint);

        backend.Apply(endpoint);

        foreach (var serviceName in new[] { "Wi-Fi", "USB 10/100/1000 LAN" })
        {
            Assert.Equal(MacTestData.Proxy(true, "proxy.example.test", 8080), fake[serviceName].Web);
            Assert.Equal(MacTestData.Proxy(true, "proxy.example.test", 8080), fake[serviceName].SecureWeb);
            Assert.Equal(MacTestData.Proxy(true, "proxy.example.test", 8080), fake[serviceName].Socks);
        }

        Assert.Equal(SystemProxySettingsMatch.Applied, backend.CompareWithLedger(ledger));
    }

    [Fact]
    public void Apply_Compare_Restore_RoundTripsOriginalSettingsAndCommands()
    {
        var (fake, backend) = CreateEmpty();
        SeedOriginals(fake);
        var original = backend.CaptureOriginal();
        var ledger = ProxyTestData.MacLedger(original.MacOs!.Services, Endpoint);
        Assert.Equal(SystemProxySettingsMatch.Original, backend.CompareWithLedger(ledger));

        backend.Apply(Endpoint);
        Assert.Equal(SystemProxySettingsMatch.Applied, backend.CompareWithLedger(ledger));

        fake.Calls.Clear();
        backend.Restore(original);
        var restoreCommands = fake.Calls.Select(call => call.Joined).ToArray();

        Assert.Equal(SystemProxySettingsMatch.Original, backend.CompareWithLedger(ledger));
        string[] expectedCommands =
        [
            "networksetup -setwebproxy Wi-Fi old.proxy.example.test 3128",
            "networksetup -setwebproxystate Wi-Fi on",
            "networksetup -setsecurewebproxy Wi-Fi stale.proxy.example.test 3129",
            "networksetup -setsecurewebproxystate Wi-Fi off",
            "networksetup -setsocksfirewallproxy Wi-Fi 127.0.0.1 1080",
            "networksetup -setsocksfirewallproxystate Wi-Fi on",
            "networksetup -setproxybypassdomains Wi-Fi localhost *.example.test",
            "networksetup -setautoproxyurl Wi-Fi http://pac.example.test/proxy.pac",
            "networksetup -setautoproxystate Wi-Fi on",
            "networksetup -setwebproxystate USB 10/100/1000 LAN off",
            "networksetup -setsecurewebproxystate USB 10/100/1000 LAN off",
            "networksetup -setsocksfirewallproxystate USB 10/100/1000 LAN off",
            "networksetup -setproxybypassdomains USB 10/100/1000 LAN Empty",
            "networksetup -setautoproxystate USB 10/100/1000 LAN off",
        ];
        Assert.Equal(expectedCommands, restoreCommands);
        // A disabled proxy keeps its captured server and port without being enabled.
        Assert.False(fake["Wi-Fi"].SecureWeb.Enabled);
        Assert.Equal("stale.proxy.example.test", fake["Wi-Fi"].SecureWeb.Server);
        Assert.Equal(3129, fake["Wi-Fi"].SecureWeb.Port);
        AssertServiceEquals(original.MacOs!.Services[0], fake["Wi-Fi"]);
        // The USB service originally had empty disabled proxies. networksetup cannot clear their server
        // without enabling them, so the enabled flags return to off while the applied endpoint stays behind.
        var usb = fake["USB 10/100/1000 LAN"];
        Assert.Equal(MacTestData.Proxy(false, "127.0.0.1", 7890), usb.Web);
        Assert.Equal(MacTestData.Proxy(false, "127.0.0.1", 7890), usb.SecureWeb);
        Assert.Equal(MacTestData.Proxy(false, "127.0.0.1", 7890), usb.Socks);
        Assert.Equal(MacTestData.Auto(false), usb.AutoProxy);
        Assert.Empty(usb.BypassDomains);
        Assert.True(SystemProxySettingsComparer.MacOsEquals(original.MacOs!, backend.CaptureOriginal().MacOs!));
    }

    [Fact]
    public void CompareWithLedger_DetectsUserChangesAfterApply()
    {
        var (fake, backend) = CreateEmpty();
        SeedOriginals(fake);
        var original = backend.CaptureOriginal();
        var ledger = ProxyTestData.MacLedger(original.MacOs!.Services, Endpoint);
        backend.Apply(Endpoint);
        Assert.Equal(SystemProxySettingsMatch.Applied, backend.CompareWithLedger(ledger));

        fake.Update("Wi-Fi", state => state with { BypassDomains = ["localhost"] });
        Assert.Equal(SystemProxySettingsMatch.Modified, backend.CompareWithLedger(ledger));
        backend.Apply(Endpoint);
        Assert.Equal(SystemProxySettingsMatch.Applied, backend.CompareWithLedger(ledger));

        fake.Update("Wi-Fi", state => state with { Web = state.Web with { Port = 7891 } });
        Assert.Equal(SystemProxySettingsMatch.Modified, backend.CompareWithLedger(ledger));
        backend.Apply(Endpoint);
        Assert.Equal(SystemProxySettingsMatch.Applied, backend.CompareWithLedger(ledger));

        fake.Update("Wi-Fi", state => state with { AutoProxy = state.AutoProxy with { Enabled = true } });
        Assert.Equal(SystemProxySettingsMatch.Modified, backend.CompareWithLedger(ledger));
        backend.Apply(Endpoint);
        Assert.Equal(SystemProxySettingsMatch.Applied, backend.CompareWithLedger(ledger));

        fake.Update("Wi-Fi", state => state with { Socks = state.Socks with { Server = "proxy.example.test" } });
        Assert.Equal(SystemProxySettingsMatch.Modified, backend.CompareWithLedger(ledger));
        backend.Apply(Endpoint);
        Assert.Equal(SystemProxySettingsMatch.Applied, backend.CompareWithLedger(ledger));

        fake.AddService(MacTestData.Service("Thunderbolt Bridge"));
        Assert.Equal(SystemProxySettingsMatch.Modified, backend.CompareWithLedger(ledger));
    }

    [Fact]
    public void CaptureOriginal_WhenNetworksetupFails_IsSettingsUnavailable()
    {
        var (fake, backend) = CreateEmpty();
        SeedOriginals(fake);
        fake.Intercept = command => command.Arguments[0] == "-getsecurewebproxy" && command.Arguments[1] == "Wi-Fi"
            ? new ProcessResult(1, string.Empty, "permission denied")
            : null;

        var ex = Assert.Throws<SystemProxyException>(() => backend.CaptureOriginal());

        Assert.Equal(SystemProxyErrorCode.SettingsUnavailable, ex.Code);
        Assert.Contains("read the secure web proxy", ex.Message);
        Assert.Contains("exit code 1", ex.Message);
        Assert.Contains("permission denied", ex.Message);
        Assert.Contains("Wi-Fi", ex.Message);
    }

    [Fact]
    public void CaptureOriginal_MalformedNetworksetupOutput_IsSettingsUnavailableWithFormatException()
    {
        var (fake, backend) = CreateEmpty();
        SeedOriginals(fake);
        fake.Intercept = command => command.Arguments[0] == "-getwebproxy"
            ? new ProcessResult(0, "not a proxy description\n", string.Empty)
            : null;

        var ex = Assert.Throws<SystemProxyException>(() => backend.CaptureOriginal());

        Assert.Equal(SystemProxyErrorCode.SettingsUnavailable, ex.Code);
        Assert.IsType<FormatException>(ex.InnerException);
    }

    [Fact]
    public void CaptureOriginal_WhenRunnerThrows_IsSettingsUnavailableWithInnerException()
    {
        var (fake, backend) = CreateEmpty();
        SeedOriginals(fake);
        fake.Intercept = command =>
        {
            if (command.Arguments[0] == "-getwebproxy")
            {
                throw new IOException("runner crashed");
            }

            return null;
        };

        var ex = Assert.Throws<SystemProxyException>(() => backend.CaptureOriginal());

        Assert.Equal(SystemProxyErrorCode.SettingsUnavailable, ex.Code);
        Assert.IsType<IOException>(ex.InnerException);
        Assert.Contains("runner crashed", ex.Message);
    }

    [Fact]
    public void CaptureOriginal_WhenListingServicesFails_IsSettingsUnavailable()
    {
        var (fake, backend) = CreateEmpty();
        SeedOriginals(fake);
        fake.Intercept = command => command.Arguments[0] == "-listallnetworkservices"
            ? new ProcessResult(1, string.Empty, "listing failed")
            : null;

        var ex = Assert.Throws<SystemProxyException>(() => backend.CaptureOriginal());

        Assert.Equal(SystemProxyErrorCode.SettingsUnavailable, ex.Code);
        Assert.Contains("listing failed", ex.Message);
    }

    [Fact]
    public void Apply_WhenSetterFails_IsApplyFailed_AndStopsIssuingCommands()
    {
        var (fake, backend) = CreateEmpty();
        SeedOriginals(fake);
        fake.Calls.Clear();
        fake.Intercept = command => command.Arguments[0] == "-setsecurewebproxy" && command.Arguments[1] == "Wi-Fi"
            ? new ProcessResult(1, string.Empty, "not authorized")
            : null;

        var ex = Assert.Throws<SystemProxyException>(() => backend.Apply(Endpoint));

        Assert.Equal(SystemProxyErrorCode.ApplyFailed, ex.Code);
        Assert.Contains("not authorized", ex.Message);
        Assert.Contains("Wi-Fi", ex.Message);
        Assert.Contains("secure web proxy", ex.Message);
        Assert.Equal("-setsecurewebproxy", fake.Calls[^1].Arguments[0]);
        Assert.Equal("Wi-Fi", fake.Calls[^1].Arguments[1]);
        Assert.DoesNotContain(fake.Calls, call => call.Arguments[0] == "-setwebproxystate");
        Assert.True(fake["Wi-Fi"].Web.Enabled);
        Assert.False(fake["Wi-Fi"].AutoProxy.Enabled);
    }

    [Fact]
    public void Apply_WhenRunnerThrows_IsApplyFailedWithInnerException()
    {
        var (fake, backend) = CreateEmpty();
        SeedOriginals(fake);
        fake.Intercept = command =>
        {
            if (command.Arguments[0] == "-setwebproxy")
            {
                throw new IOException("process start failed");
            }

            return null;
        };

        var ex = Assert.Throws<SystemProxyException>(() => backend.Apply(Endpoint));

        Assert.Equal(SystemProxyErrorCode.ApplyFailed, ex.Code);
        Assert.IsType<IOException>(ex.InnerException);
        Assert.Contains("process start failed", ex.Message);
    }

    [Fact]
    public void Apply_WhenListingServicesFails_IsApplyFailed()
    {
        var (fake, backend) = CreateEmpty();
        SeedOriginals(fake);
        fake.Intercept = command => command.Arguments[0] == "-listallnetworkservices"
            ? new ProcessResult(1, string.Empty, "listing failed")
            : null;

        var ex = Assert.Throws<SystemProxyException>(() => backend.Apply(Endpoint));

        Assert.Equal(SystemProxyErrorCode.ApplyFailed, ex.Code);
        Assert.Contains("listing failed", ex.Message);
    }

    [Fact]
    public void Restore_WhenSetterFails_IsRestoreFailed_AndCanBeRetried()
    {
        var (fake, backend) = CreateEmpty();
        SeedOriginals(fake);
        var original = backend.CaptureOriginal();
        var ledger = ProxyTestData.MacLedger(original.MacOs!.Services, Endpoint);
        backend.Apply(Endpoint);
        fake.Intercept = command => command.Arguments[0] == "-setwebproxy" && command.Arguments[1] == "Wi-Fi"
            ? new ProcessResult(1, string.Empty, "permission denied")
            : null;

        var ex = Assert.Throws<SystemProxyException>(() => backend.Restore(original));

        Assert.Equal(SystemProxyErrorCode.RestoreFailed, ex.Code);
        Assert.Contains("permission denied", ex.Message);
        Assert.Contains("restore", ex.Message);

        fake.Intercept = null;
        backend.Restore(original);

        Assert.Equal(SystemProxySettingsMatch.Original, backend.CompareWithLedger(ledger));
        AssertServiceEquals(original.MacOs!.Services[0], fake["Wi-Fi"]);
        Assert.True(SystemProxySettingsComparer.MacOsServiceEquals(original.MacOs!.Services[1], fake["USB 10/100/1000 LAN"]));
    }

    [Fact]
    public void WrongPlatformLedger_IsLedgerCorrupt_AndIssuesNoCommands()
    {
        var (fake, backend) = CreateEmpty();
        SeedOriginals(fake);
        fake.Calls.Clear();
        var windowsLedger = ProxyTestData.WindowsLedger();

        var compareEx = Assert.Throws<SystemProxyException>(() => backend.CompareWithLedger(windowsLedger));
        var restoreEx = Assert.Throws<SystemProxyException>(() => backend.Restore(windowsLedger.Original));

        Assert.Equal(SystemProxyErrorCode.LedgerCorrupt, compareEx.Code);
        Assert.Equal(SystemProxyErrorCode.LedgerCorrupt, restoreEx.Code);
        Assert.Empty(fake.Calls);
    }
}
