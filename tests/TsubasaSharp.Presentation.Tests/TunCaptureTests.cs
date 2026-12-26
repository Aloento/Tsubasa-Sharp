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
    public void MissingFile_DefaultsToTun()
    {
        CapturePreferences loaded = Store.Load();
        Assert.Equal(ClientCaptureMode.Tun, loaded.Mode);
        Assert.Equal(OperatingSystem.IsWindows(), loaded.CreateWintunAdapter);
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
            CreateWintunAdapter = true,
            UseManagedNetstack = true,
            EnableIpv6 = true,
            RulesPath = " /etc/tsubasa/rules.json ",
            DnsServers = " 1.1.1.1; 1.0.0.1 "
        };
        Store.Save(saved);

        CapturePreferences loaded = new FileCapturePreferencesStore(Path.Combine(_dir.Path, "capture.json")).Load();
        Assert.Equal(ClientCaptureMode.SystemProxy, loaded.Mode);
        Assert.True(loaded.CreateWintunAdapter);
        Assert.True(loaded.UseManagedNetstack);
        Assert.True(loaded.EnableIpv6);
        Assert.Equal("/etc/tsubasa/rules.json", loaded.RulesPath);
        Assert.Equal("1.1.1.1,1.0.0.1", loaded.DnsServers);
        Assert.Contains("\"createWintunAdapter\":true", CapturePreferencesJson.Serialize(saved));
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

        CapturePreferences? disabled = CapturePreferencesJson.TryDeserialize("{\"version\":1,\"mode\":\"tun\",\"createWintunAdapter\":false,\"useManagedNetstack\":true}");
        Assert.NotNull(disabled);
        Assert.False(disabled!.CreateWintunAdapter);
        Assert.True(disabled.UseManagedNetstack);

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
    public void NormalizeDns_HandlesSeparatorsAndBlankInput()
    {
        Assert.Equal(string.Empty, CapturePreferences.NormalizeDns(null));
        Assert.Equal(string.Empty, CapturePreferences.NormalizeDns("  ; , "));
        Assert.Equal("1.1.1.1,9.9.9.9,2606:4700:4700::1111", CapturePreferences.NormalizeDns(" 1.1.1.1 ;9.9.9.9\n2606:4700:4700::1111 "));
    }

    [Fact]
    public void MissingFile_LoadsCommandDefaultsForAdvancedOptions()
    {
        CapturePreferences loaded = Store.Load();
        Assert.Equal(TunDnsTransport.Udp, loaded.DnsTransport);
        Assert.Equal(string.Empty, loaded.DohUrl);
        Assert.Equal(string.Empty, loaded.DotHost);
        Assert.Null(loaded.DotPort);
        Assert.Equal(string.Empty, loaded.DnsBootstrap);
        Assert.Equal(string.Empty, loaded.DnsServerName);
        Assert.Equal(string.Empty, loaded.RelayIp);
        Assert.Equal(1400, loaded.Mtu);
        Assert.Equal(TunOptionValidation.DefaultInterfaceNameFor(CapturePreferences.CurrentPlatform), loaded.InterfaceName);
        Assert.Equal(string.Empty, loaded.SystemDnsServers);
        Assert.Equal(TunLinuxDnsBackend.Resolvectl, loaded.LinuxDnsBackend);
        Assert.Equal(string.Empty, loaded.JournalPath);
        Assert.Equal(OperatingSystem.IsWindows(), loaded.CreateWintunAdapter);
        Assert.Equal(string.Empty, loaded.WintunDllPath);
        Assert.Equal(string.Empty, loaded.RuleManifestPath);
    }

    [Fact]
    public void Save_RoundTripsAdvancedTunOptions()
    {
        var saved = new CapturePreferences
        {
            Mode = ClientCaptureMode.Tun,
            RuleManifestPath = " /etc/tsubasa/manifest.json ",
            DnsTransport = TunDnsTransport.Dot,
            DnsServers = " 9.9.9.9 ; 1.1.1.1 ",
            DohUrl = " https://dns.example/dns-query ",
            DotHost = " dns.example ",
            DotPort = 8853,
            DnsBootstrap = " 1.1.1.1 ; 1.0.0.1 ",
            DnsServerName = " tls.dns.example ",
            RelayIp = " 198.51.100.7 ",
            Mtu = 1360,
            InterfaceName = " tsubasa7 ",
            SystemDnsServers = " 10.111.222.2 ",
            LinuxDnsBackend = TunLinuxDnsBackend.Resolvconf,
            JournalPath = " /var/lib/tsubasa/journal.json ",
            CreateWintunAdapter = true,
            WintunDllPath = " /opt/wintun/wintun.dll ",
        };
        Store.Save(saved);

        string json = File.ReadAllText(Store.FilePath);
        Assert.Contains("\"version\":1", json);
        Assert.Contains("\"dnsProtocol\":\"dot\"", json);
        Assert.Contains("\"linuxDnsBackend\":\"resolvconf\"", json);
        Assert.Contains("\"mtu\":1360", json);

        CapturePreferences loaded = new FileCapturePreferencesStore(Path.Combine(_dir.Path, "capture.json")).Load();
        Assert.Equal(ClientCaptureMode.Tun, loaded.Mode);
        Assert.Equal("/etc/tsubasa/manifest.json", loaded.RuleManifestPath);
        Assert.Equal(TunDnsTransport.Dot, loaded.DnsTransport);
        Assert.Equal("9.9.9.9,1.1.1.1", loaded.DnsServers);
        Assert.Equal("https://dns.example/dns-query", loaded.DohUrl);
        Assert.Equal("dns.example", loaded.DotHost);
        Assert.Equal(8853, loaded.DotPort);
        Assert.Equal("1.1.1.1,1.0.0.1", loaded.DnsBootstrap);
        Assert.Equal("tls.dns.example", loaded.DnsServerName);
        Assert.Equal("198.51.100.7", loaded.RelayIp);
        Assert.Equal(1360, loaded.Mtu);
        Assert.Equal("tsubasa7", loaded.InterfaceName);
        Assert.Equal("10.111.222.2", loaded.SystemDnsServers);
        Assert.Equal(TunLinuxDnsBackend.Resolvconf, loaded.LinuxDnsBackend);
        Assert.Equal("/var/lib/tsubasa/journal.json", loaded.JournalPath);
        Assert.True(loaded.CreateWintunAdapter);
        Assert.Equal("/opt/wintun/wintun.dll", loaded.WintunDllPath);
    }

    [Fact]
    public void Save_RoundTripsDohWithUnsetDotPort()
    {
        Store.Save(new CapturePreferences { DnsTransport = TunDnsTransport.Doh, DohUrl = "https://dns.example/dns-query" });
        CapturePreferences loaded = Store.Load();
        Assert.Equal(TunDnsTransport.Doh, loaded.DnsTransport);
        Assert.Equal("https://dns.example/dns-query", loaded.DohUrl);
        Assert.Null(loaded.DotPort);
        Assert.Contains("\"dotPort\":null", File.ReadAllText(Store.FilePath));
    }

    [Fact]
    public void LegacyVersionOneDocument_WithoutAdvancedFields_LoadsCommandDefaults()
    {
        File.WriteAllText(Store.FilePath, "{\"version\":1,\"mode\":\"tun\",\"useManagedNetstack\":true,\"enableIpv6\":true,\"rulesPath\":\"/etc/rules.json\",\"dnsServers\":\"1.1.1.1\"}");
        CapturePreferences loaded = Store.Load();
        Assert.Equal(ClientCaptureMode.Tun, loaded.Mode);
        Assert.True(loaded.UseManagedNetstack);
        Assert.True(loaded.EnableIpv6);
        Assert.Equal("/etc/rules.json", loaded.RulesPath);
        Assert.Equal("1.1.1.1", loaded.DnsServers);
        Assert.Equal(TunDnsTransport.Udp, loaded.DnsTransport);
        Assert.Equal(string.Empty, loaded.DohUrl);
        Assert.Equal(string.Empty, loaded.DotHost);
        Assert.Null(loaded.DotPort);
        Assert.Equal(string.Empty, loaded.DnsBootstrap);
        Assert.Equal(string.Empty, loaded.DnsServerName);
        Assert.Equal(string.Empty, loaded.RelayIp);
        Assert.Equal(1400, loaded.Mtu);
        Assert.Equal(TunOptionValidation.DefaultInterfaceNameFor(CapturePreferences.CurrentPlatform), loaded.InterfaceName);
        Assert.Equal(string.Empty, loaded.SystemDnsServers);
        Assert.Equal(TunLinuxDnsBackend.Resolvectl, loaded.LinuxDnsBackend);
        Assert.Equal(string.Empty, loaded.JournalPath);
        Assert.Equal(OperatingSystem.IsWindows(), loaded.CreateWintunAdapter);
        Assert.Equal(string.Empty, loaded.WintunDllPath);
        Assert.Equal(string.Empty, loaded.RuleManifestPath);
    }

    [Theory]
    [InlineData("\"mtu\":575")]
    [InlineData("\"mtu\":65536")]
    [InlineData("\"interfaceName\":\"bad name\"")]
    [InlineData("\"interfaceName\":\"abcdefghijklmnop\"")]
    [InlineData("\"relayIp\":\"relay.example\"")]
    [InlineData("\"relayIp\":\"2606:4700:4700::1111\"")]
    [InlineData("\"dnsTransport\":\"doh\",\"dohUrl\":\"http://dns.example/dns-query\"")]
    [InlineData("\"dnsTransport\":\"doh\",\"dohUrl\":\"https://user:pass@dns.example/dns-query\"")]
    [InlineData("\"dnsTransport\":\"doh\",\"dohUrl\":\"https://dns.example/dns-query#frag\"")]
    [InlineData("\"dnsTransport\":\"doh\"")]
    [InlineData("\"dnsTransport\":\"doh\",\"dohUrl\":\"https://dns.example/dns-query\",\"dnsBootstrap\":\"1.1.1.1,bad\"")]
    [InlineData("\"dnsTransport\":\"doh\",\"dohUrl\":\"https://dns.example/dns-query\",\"dnsBootstrap\":\"1.1.1.1,1.0.0.1,8.8.8.8,8.8.4.4,9.9.9.9,9.9.9.10,208.67.222.222,208.67.220.220,4.2.2.1\"")]
    [InlineData("\"dnsTransport\":\"doh\",\"dohUrl\":\"https://dns.example/dns-query\",\"dnsServerName\":\"1.1.1.1\"")]
    [InlineData("\"dnsTransport\":\"doh\",\"dohUrl\":\"https://dns.example/dns-query\",\"dnsServerName\":\"dns.example:853\"")]
    [InlineData("\"dnsTransport\":\"dot\"")]
    [InlineData("\"dnsTransport\":\"dot\",\"dotHost\":\"dns.example\",\"dotPort\":0")]
    [InlineData("\"dnsTransport\":\"dot\",\"dotHost\":\"dns.example\",\"dotPort\":65536")]
    [InlineData("\"dnsTransport\":\"dot\",\"dotHost\":\"2606:4700:4700::1111\"")]
    [InlineData("\"dnsTransport\":\"dot\",\"dotHost\":\"dns.example:853\"")]
    [InlineData("\"dnsTransport\":\"dot\",\"dotHost\":\"[2606:4700:4700::1111]\"")]
    [InlineData("\"linuxDnsBackend\":\"nftables\"")]
    [InlineData("\"systemDnsServers\":\"10.111.222.2,10.111.222.2,10.111.222.2,10.111.222.2,10.111.222.2\"")]
    [InlineData("\"systemDnsServers\":\"2606:4700:4700::1111\"")]
    [InlineData("\"dnsTransport\":\"dns-over-http\"")]
    public void InvalidStoredAdvancedOptions_LoadAsDefaults(string fields)
    {
        File.WriteAllText(Store.FilePath, "{\"version\":1,\"mode\":\"tun\",\"rulesPath\":\"/etc/rules.json\"," + fields + "}");
        Assert.Equal(CapturePreferences.Default, Store.Load());
    }

    [Fact]
    public void Normalize_RejectsInvalidMtuInterfaceAndRelay()
    {
        Assert.Equal(576, new CapturePreferences { Mtu = 576 }.Normalize().Mtu);
        Assert.Equal(65535, new CapturePreferences { Mtu = 65535 }.Normalize().Mtu);
        foreach (int mtu in new[] { 0, 575, 65536, -1 })
            Assert.Throws<ArgumentException>(() => new CapturePreferences { Mtu = mtu }.Normalize());

        Assert.Equal(TunOptionValidation.DefaultInterfaceNameFor(CapturePreferences.CurrentPlatform), new CapturePreferences().Normalize().InterfaceName);
        Assert.Equal("6_a.b-c", new CapturePreferences { InterfaceName = " 6_a.b-c " }.Normalize().InterfaceName);
        foreach (string name in new[] { "", "  ", "-tsubasa", ".tsubasa", "a b", "以太网0", "abcdefghijklmnop", "tab\tname" })
            Assert.Throws<ArgumentException>(() => new CapturePreferences { InterfaceName = name }.Normalize());

        Assert.Equal("198.51.100.7", new CapturePreferences { RelayIp = " 198.51.100.7 " }.Normalize().RelayIp);
        Assert.Equal(string.Empty, new CapturePreferences { RelayIp = "   " }.Normalize().RelayIp);
        foreach (string relay in new[] { "relay.example", "2606:4700:4700::1111", "198.51.100.7:443", "999.1.1.1" })
            Assert.Throws<ArgumentException>(() => new CapturePreferences { RelayIp = relay }.Normalize());
    }

    [Fact]
    public void Normalize_ValidatesDohEndpointAndEncryptedDnsLists()
    {
        CapturePreferences valid = new CapturePreferences
        {
            DnsTransport = TunDnsTransport.Doh,
            DohUrl = " https://dns.example/dns-query ",
            DnsBootstrap = " 1.1.1.1 ; 1.1.1.1 ; 1.0.0.1 ",
            DnsServerName = " tls.dns.example ",
        }.Normalize();
        Assert.Equal("https://dns.example/dns-query", valid.DohUrl);
        Assert.Equal("1.1.1.1,1.0.0.1", valid.DnsBootstrap);
        Assert.Equal("tls.dns.example", valid.DnsServerName);
        Assert.Equal(string.Empty, new CapturePreferences().Normalize().DnsBootstrap);
        Assert.Equal(string.Empty, new CapturePreferences { DnsTransport = TunDnsTransport.Doh, DohUrl = "https://dns.example/dns-query" }.Normalize().DnsServerName);

        foreach (string url in new[] { "", "dns.example/dns-query", "http://dns.example/dns-query", "https://user@dns.example/dns-query", "https://dns.example/dns-query#fragment", "https:///dns-query" })
            Assert.Throws<ArgumentException>(() => new CapturePreferences { DnsTransport = TunDnsTransport.Doh, DohUrl = url }.Normalize());
        foreach (string list in new[] { "dns.example", "1.1.1.1,1.0.0.1,8.8.8.8,8.8.4.4,9.9.9.9,9.9.9.10,208.67.222.222,208.67.220.220,4.2.2.1" })
            Assert.Throws<ArgumentException>(() => new CapturePreferences { DnsTransport = TunDnsTransport.Doh, DohUrl = "https://dns.example/dns-query", DnsBootstrap = list }.Normalize());
        foreach (string name in new[] { "1.1.1.1", "dns.example:853", "-dns.example", "dns.example.", "dns..example", "dns example" })
            Assert.Throws<ArgumentException>(() => new CapturePreferences { DnsTransport = TunDnsTransport.Doh, DohUrl = "https://dns.example/dns-query", DnsServerName = name }.Normalize());

        Assert.Equal("10.111.222.2,10.111.222.3", new CapturePreferences { SystemDnsServers = " 10.111.222.2 ; 10.111.222.3 " }.Normalize().SystemDnsServers);
        foreach (string list in new[] { "dns.example", "2606:4700:4700::1111", "10.111.222.2,10.111.222.2,10.111.222.2,10.111.222.2,10.111.222.2" })
            Assert.Throws<ArgumentException>(() => new CapturePreferences { SystemDnsServers = list }.Normalize());
    }

    [Fact]
    public void Normalize_ValidatesDotHostAndPort()
    {
        CapturePreferences valid = new CapturePreferences { DnsTransport = TunDnsTransport.Dot, DotHost = " dns.google ", DotPort = 8853 }.Normalize();
        Assert.Equal("dns.google", valid.DotHost);
        Assert.Equal(8853, valid.DotPort);
        Assert.Null(new CapturePreferences { DnsTransport = TunDnsTransport.Dot, DotHost = "8.8.8.8" }.Normalize().DotPort);
        foreach (string host in new[] { "", "   ", "dns.google:853", "[8.8.8.8]", "2606:4700:4700::1111", "bad host", "-dns.google" })
            Assert.Throws<ArgumentException>(() => new CapturePreferences { DnsTransport = TunDnsTransport.Dot, DotHost = host }.Normalize());
        foreach (int port in new[] { 0, -1, 65536 })
            Assert.Throws<ArgumentException>(() => new CapturePreferences { DnsTransport = TunDnsTransport.Dot, DotHost = "dns.google", DotPort = port }.Normalize());
        Assert.Equal(1, new CapturePreferences { DnsTransport = TunDnsTransport.Dot, DotHost = "dns.google", DotPort = 1 }.Normalize().DotPort);
        Assert.Equal(65535, new CapturePreferences { DnsTransport = TunDnsTransport.Dot, DotHost = "dns.google", DotPort = 65535 }.Normalize().DotPort);
    }

    [Fact]
    public void Normalize_TrimsPathsAndRejectsNulCharacters()
    {
        CapturePreferences normalized = new CapturePreferences
        {
            RulesPath = " /etc/rules.json ",
            RuleManifestPath = " /etc/manifest.json ",
            JournalPath = " /var/lib/journal.json ",
            WintunDllPath = " C:/Apps/wintun.dll ",
        }.Normalize();
        Assert.Equal("/etc/rules.json", normalized.RulesPath);
        Assert.Equal("/etc/manifest.json", normalized.RuleManifestPath);
        Assert.Equal("/var/lib/journal.json", normalized.JournalPath);
        Assert.Equal("C:/Apps/wintun.dll", normalized.WintunDllPath);
        Assert.Equal(string.Empty, new CapturePreferences { JournalPath = "   ", WintunDllPath = "  " }.Normalize().JournalPath);
        foreach (CapturePreferences invalid in new[]
        {
            new CapturePreferences { RuleManifestPath = "bad\0path" },
            new CapturePreferences { JournalPath = "bad\0path" },
            new CapturePreferences { WintunDllPath = "bad\0path" },
        })
        {
            Assert.Throws<ArgumentException>(() => invalid.Normalize());
        }
    }

    [Fact]
    public void Normalize_ValidatesPlainDnsServersLikeTunCommand()
    {
        CapturePreferences normalized = new CapturePreferences { DnsServers = " 1.1.1.1 ; 9.9.9.9 1.1.1.1 " }.Normalize();
        Assert.Equal("1.1.1.1,9.9.9.9", normalized.DnsServers);
        Assert.Equal("1.1.1.1,9.9.9.9", new CapturePreferences { DnsTransport = TunDnsTransport.Tcp, DnsServers = " 1.1.1.1 ;9.9.9.9 " }.Normalize().DnsServers);
        foreach (string list in new[] { "dns.example", "2606:4700:4700::1111", "1.1.1.1:53", "1.1.1.1,1.0.0.1,8.8.8.8,8.8.4.4,9.9.9.9" })
        {
            Assert.Throws<ArgumentException>(() => new CapturePreferences { DnsServers = list }.Normalize());
            Assert.Throws<ArgumentException>(() => new CapturePreferences { DnsTransport = TunDnsTransport.Tcp, DnsServers = list }.Normalize());
        }

        // DoH/DoT ignore the plain DNS list, so its dormant draft keeps lenient normalization.
        CapturePreferences dormant = new CapturePreferences
        {
            DnsTransport = TunDnsTransport.Doh,
            DohUrl = "https://dns.example/dns-query",
            DnsServers = " 9.9.9.9 ; 2606:4700:4700::1111 ",
        }.Normalize();
        Assert.Equal("9.9.9.9,2606:4700:4700::1111", dormant.DnsServers);
    }

    [Fact]
    public void DefaultInterfaceName_IsPlatformAware()
    {
        Assert.Equal("tsubasa0", TunOptionValidation.DefaultInterfaceNameFor(OSPlatform.Windows));
        Assert.Equal("tsubasa0", TunOptionValidation.DefaultInterfaceNameFor(OSPlatform.Linux));
        Assert.Equal("utun", TunOptionValidation.DefaultInterfaceNameFor(OSPlatform.OSX));
        Assert.Equal("tsubasa0", CapturePreferences.DefaultForPlatform(OSPlatform.Windows).InterfaceName);
        Assert.Equal("tsubasa0", CapturePreferences.DefaultForPlatform(OSPlatform.Linux).InterfaceName);
        Assert.Equal("utun", CapturePreferences.DefaultForPlatform(OSPlatform.OSX).InterfaceName);
        Assert.Equal(TunOptionValidation.DefaultInterfaceNameFor(CapturePreferences.CurrentPlatform), new CapturePreferences().InterfaceName);
        Assert.Equal(TunOptionValidation.DefaultInterfaceNameFor(CapturePreferences.CurrentPlatform), CapturePreferences.Default.InterfaceName);
        CapturePreferences? legacy = CapturePreferencesJson.TryDeserialize("{\"version\":1,\"mode\":\"tun\"}");
        Assert.NotNull(legacy);
        Assert.Equal(TunOptionValidation.DefaultInterfaceNameFor(CapturePreferences.CurrentPlatform), legacy!.InterfaceName);
    }

    [Fact]
    public void Normalize_KeepsAndIgnoresDraftsForInactiveDnsTransports()
    {
        CapturePreferences normalized = new CapturePreferences
        {
            DnsTransport = TunDnsTransport.Udp,
            DohUrl = "not-a-url yet",
            DotHost = "dns.example:853",
            DnsBootstrap = "not-an-address",
            DnsServerName = "dns.example:853",
        }.Normalize();
        Assert.Equal("not-a-url yet", normalized.DohUrl);
        Assert.Equal("dns.example:853", normalized.DotHost);
        Assert.Equal("not-an-address", normalized.DnsBootstrap);
        Assert.Equal("dns.example:853", normalized.DnsServerName);
        Assert.Throws<ArgumentException>(() => (normalized with { DnsTransport = TunDnsTransport.Doh }).Normalize());
        Assert.Throws<ArgumentException>(() => (normalized with { DnsTransport = TunDnsTransport.Dot }).Normalize());
    }

    [Fact]
    public void Normalize_RejectsUndefinedTransportEnums()
    {
        Assert.Throws<ArgumentException>(() => new CapturePreferences { DnsTransport = (TunDnsTransport)99 }.Normalize());
        Assert.Throws<ArgumentException>(() => new CapturePreferences { LinuxDnsBackend = (TunLinuxDnsBackend)99 }.Normalize());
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
            DnsServers = "1.1.1.1; 9.9.9.9",
        };
        next = next with { CreateWintunAdapter = true };
        ClientCaptureControlResult saved = await service.UpdateCapturePreferencesAsync(next);
        Assert.True(saved.Succeeded);
        CapturePreferences loaded = store.Load();
        Assert.Equal(OperatingSystem.IsWindows(), loaded.CreateWintunAdapter);
        Assert.Equal("1.1.1.1,9.9.9.9", loaded.DnsServers);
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

        Assert.Equal(service.Preferences.CreateWintunAdapter, settings.CreateWintunAdapter);
        Assert.Equal(OperatingSystem.IsWindows(), settings.IsWintunAdapterOptionAvailable);
        settings.CreateWintunAdapter = false;
        settings.UseManagedNetstack = true;
        settings.EnableIpv6 = true;
        settings.RulesPath = "  /tmp/rules.json  ";
        settings.DnsServers = " 9.9.9.9 ; 1.0.0.1 ";
        Assert.True(await settings.SaveCaptureOptionsAsync());
        Assert.True(settings.CaptureSaved);
        Assert.False(settings.HasCaptureError);
        CapturePreferences saved = store.Load();
        Assert.False(saved.CreateWintunAdapter);
        Assert.True(saved.UseManagedNetstack);
        Assert.True(saved.EnableIpv6);
        Assert.Equal("/tmp/rules.json", saved.RulesPath);
        Assert.Equal("9.9.9.9,1.0.0.1", saved.DnsServers);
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

    [Fact]
    public async Task StoredResolvconf_OnNonLinux_IsResetWhileOtherAdvancedOptionsSurvive()
    {
        var store = new FileCapturePreferencesStore(Path.Combine(_dir.Path, "capture.json"));
        store.Save(new CapturePreferences
        {
            DnsTransport = TunDnsTransport.Doh,
            DohUrl = "https://dns.example/dns-query",
            DnsServerName = "tls.dns.example",
            Mtu = 1380,
            LinuxDnsBackend = TunLinuxDnsBackend.Resolvconf,
        });
        var service = new CaptureModeSessionService(new FakeSession(), new ProxyControl(), new FakeSession(), store, new Elevation(), platform: OSPlatform.Windows);
        Assert.Equal(TunLinuxDnsBackend.Resolvectl, service.Preferences.LinuxDnsBackend);
        Assert.Equal(TunDnsTransport.Doh, service.Preferences.DnsTransport);
        Assert.Equal("https://dns.example/dns-query", service.Preferences.DohUrl);
        Assert.Equal("tls.dns.example", service.Preferences.DnsServerName);
        Assert.Equal(1380, service.Preferences.Mtu);
        await service.DisposeAsync();
    }

    [Fact]
    public async Task UpdateCapturePreferences_NonLinuxPlatform_RejectsResolvconf()
    {
        var store = new FileCapturePreferencesStore(Path.Combine(_dir.Path, "capture.json"));
        var service = new CaptureModeSessionService(new FakeSession(), new ProxyControl(), new FakeSession(), store, new Elevation(), platform: OSPlatform.Windows);
        ClientCaptureControlResult rejected = await service.UpdateCapturePreferencesAsync(
            service.Preferences with { LinuxDnsBackend = TunLinuxDnsBackend.Resolvconf, Mtu = 1300 });
        Assert.False(rejected.Succeeded);
        Assert.Contains("only supported on Linux", rejected.ErrorMessage);
        Assert.Equal(1400, service.Preferences.Mtu);
        Assert.Equal(TunLinuxDnsBackend.Resolvectl, service.Preferences.LinuxDnsBackend);
        Assert.False(File.Exists(store.FilePath));

        ClientCaptureControlResult accepted = await service.UpdateCapturePreferencesAsync(service.Preferences with { Mtu = 1300 });
        Assert.True(accepted.Succeeded);
        Assert.Equal(1300, store.Load().Mtu);
        await service.DisposeAsync();
    }

    [Fact]
    public async Task Settings_LoadsSavesAndReloadsAdvancedOptionsAcrossRestart()
    {
        var (service, _, _, _, _, store) = Create();
        using (var settings = new SettingsViewModel(LocalizationService.Shared, new InMemoryPreferences(), null, service, AppInfo.Unknown))
        {
            Assert.Equal(CaptureDnsProtocol.Udp, settings.DnsProtocol);
            Assert.Equal("1400", settings.MtuText);
            Assert.Equal(TunOptionValidation.DefaultInterfaceNameFor(CapturePreferences.CurrentPlatform), settings.InterfaceName);
            Assert.Equal(string.Empty, settings.DotPortText);
            Assert.False(settings.IsDnsProtocolDoh);
            Assert.False(settings.IsDnsProtocolDot);
            Assert.False(settings.ShowEncryptedDnsOptions);

            settings.SelectedDnsProtocolOption = settings.DnsProtocolOptions.Single(o => o.Protocol == CaptureDnsProtocol.Dot);
            Assert.True(settings.IsDnsProtocolDot);
            Assert.False(settings.IsDnsProtocolDoh);
            Assert.True(settings.ShowEncryptedDnsOptions);

            settings.DotHost = "  dns.google  ";
            settings.DotPortText = " 8853 ";
            settings.DnsBootstrap = " 8.8.8.8 ; 8.8.4.4 ";
            settings.DnsServerName = " dns.google ";
            settings.RelayIp = " 198.51.100.7 ";
            settings.MtuText = " 1360 ";
            settings.InterfaceName = " tsubasa7 ";
            settings.SystemDnsServers = " 10.111.222.2 ";
            settings.RuleManifestPath = " /etc/tsubasa/manifest.json ";
            settings.JournalPath = " /var/lib/tsubasa/journal.json ";
            settings.WintunDllPath = " /opt/wintun/wintun.dll ";
            settings.CreateWintunAdapter = true;
            settings.UseResolvconfBackend = true;
            settings.UseManagedNetstack = true;

            Assert.True(await settings.SaveCaptureOptionsAsync());
            Assert.True(settings.CaptureSaved);
            Assert.False(settings.HasCaptureError);
        }

        CapturePreferences saved = store.Load();
        Assert.Equal(ClientCaptureMode.Tun, saved.Mode);
        Assert.True(saved.UseManagedNetstack);
        Assert.Equal(TunDnsTransport.Dot, saved.DnsTransport);
        Assert.Equal("dns.google", saved.DotHost);
        Assert.Equal(8853, saved.DotPort);
        Assert.Equal("8.8.8.8,8.8.4.4", saved.DnsBootstrap);
        Assert.Equal("dns.google", saved.DnsServerName);
        Assert.Equal("198.51.100.7", saved.RelayIp);
        Assert.Equal(1360, saved.Mtu);
        Assert.Equal("tsubasa7", saved.InterfaceName);
        Assert.Equal("10.111.222.2", saved.SystemDnsServers);
        Assert.Equal("/etc/tsubasa/manifest.json", saved.RuleManifestPath);
        Assert.Equal("/var/lib/tsubasa/journal.json", saved.JournalPath);
        Assert.Equal("/opt/wintun/wintun.dll", saved.WintunDllPath);
        Assert.Equal(OperatingSystem.IsWindows(), saved.CreateWintunAdapter);
        Assert.Equal(OperatingSystem.IsLinux() ? TunLinuxDnsBackend.Resolvconf : TunLinuxDnsBackend.Resolvectl, saved.LinuxDnsBackend);

        var restarted = new CaptureModeSessionService(new FakeSession(), new ProxyControl(), new FakeSession(), store, new Elevation());
        using var reloaded = new SettingsViewModel(LocalizationService.Shared, new InMemoryPreferences(), null, restarted, AppInfo.Unknown);
        Assert.Equal(CaptureDnsProtocol.Dot, reloaded.DnsProtocol);
        Assert.True(reloaded.IsDnsProtocolDot);
        Assert.Equal("dns.google", reloaded.DotHost);
        Assert.Equal("8853", reloaded.DotPortText);
        Assert.Equal("8.8.8.8,8.8.4.4", reloaded.DnsBootstrap);
        Assert.Equal("dns.google", reloaded.DnsServerName);
        Assert.Equal("198.51.100.7", reloaded.RelayIp);
        Assert.Equal("1360", reloaded.MtuText);
        Assert.Equal("tsubasa7", reloaded.InterfaceName);
        Assert.Equal("10.111.222.2", reloaded.SystemDnsServers);
        Assert.Equal("/etc/tsubasa/manifest.json", reloaded.RuleManifestPath);
        Assert.Equal("/var/lib/tsubasa/journal.json", reloaded.JournalPath);
        Assert.Equal("/opt/wintun/wintun.dll", reloaded.WintunDllPath);
        Assert.Equal(OperatingSystem.IsWindows(), reloaded.CreateWintunAdapter);
        Assert.True(reloaded.UseManagedNetstack);
        Assert.Equal(OperatingSystem.IsLinux(), reloaded.UseResolvconfBackend);
        await service.DisposeAsync();
        await restarted.DisposeAsync();
    }

    [Fact]
    public async Task Settings_SavesDohOptions_AndKeepsDotFieldsOutOfArguments()
    {
        var (service, _, _, _, _, store) = Create();
        using var settings = new SettingsViewModel(LocalizationService.Shared, new InMemoryPreferences(), null, service, AppInfo.Unknown);
        settings.SelectedDnsProtocolOption = settings.DnsProtocolOptions.Single(o => o.Protocol == CaptureDnsProtocol.Doh);
        Assert.True(settings.IsDnsProtocolDoh);
        Assert.False(settings.IsDnsProtocolDot);
        settings.DohUrl = " https://dns.example/dns-query ";
        settings.DnsBootstrap = " 1.1.1.1 ";
        settings.DnsServerName = " tls.dns.example ";
        settings.DnsServers = " 9.9.9.9 ";
        settings.DotHost = " draft-dot.example ";
        settings.DotPortText = "not-a-port";
        Assert.True(await settings.SaveCaptureOptionsAsync());
        CapturePreferences saved = store.Load();
        Assert.Equal(TunDnsTransport.Doh, saved.DnsTransport);
        Assert.Equal("https://dns.example/dns-query", saved.DohUrl);
        Assert.Equal("1.1.1.1", saved.DnsBootstrap);
        Assert.Equal("tls.dns.example", saved.DnsServerName);
        Assert.Equal("9.9.9.9", saved.DnsServers);
        Assert.Equal("draft-dot.example", saved.DotHost);
        Assert.Null(saved.DotPort);

        var cli = new ClientCliExecutable { FileName = "/bin/tsubasa-sharp", LeadingArguments = Array.Empty<string>(), ResolvedPath = "/bin/tsubasa-sharp" };
        IReadOnlyList<string> args = DesktopTunSessionService.BuildArguments(cli, "/tmp/profile.json", service.Preferences);
        Assert.Equal("doh", args[args.ToList().IndexOf("--dns-protocol") + 1]);
        Assert.Equal("https://dns.example/dns-query", args[args.ToList().IndexOf("--doh-url") + 1]);
        Assert.DoesNotContain("--dns", args);
        Assert.DoesNotContain("--dot-host", args);
        Assert.DoesNotContain("--dot-port", args);
        await service.DisposeAsync();
    }

    [Fact]
    public async Task Settings_RejectsInvalidAdvancedOptionsWithoutPersisting()
    {
        var (service, _, _, _, _, store) = Create();
        using var settings = new SettingsViewModel(LocalizationService.Shared, new InMemoryPreferences(), null, service, AppInfo.Unknown);

        settings.MtuText = "80";
        Assert.False(await settings.SaveCaptureOptionsAsync());
        Assert.True(settings.HasCaptureError);
        Assert.Contains("MTU", settings.CaptureErrorText);
        Assert.False(settings.CaptureSaved);
        Assert.False(File.Exists(store.FilePath));

        settings.MtuText = "1400";
        settings.InterfaceName = "bad interface name";
        Assert.False(await settings.SaveCaptureOptionsAsync());
        Assert.Contains("Interface name", settings.CaptureErrorText);
        Assert.False(File.Exists(store.FilePath));

        settings.InterfaceName = "tsubasa0";
        settings.RelayIp = "relay.example";
        Assert.False(await settings.SaveCaptureOptionsAsync());
        Assert.Contains("Relay IP", settings.CaptureErrorText);
        settings.RelayIp = string.Empty;

        settings.SelectedDnsProtocolOption = settings.DnsProtocolOptions.Single(o => o.Protocol == CaptureDnsProtocol.Doh);
        Assert.False(await settings.SaveCaptureOptionsAsync());
        Assert.Equal(LocalizationCatalog.ChineseSimplified[LocKeys.SettingsCaptureDnsInvalid], settings.CaptureErrorText);
        settings.DohUrl = "https://dns.example/dns-query";
        settings.DnsServerName = "dns.example:853";
        Assert.False(await settings.SaveCaptureOptionsAsync());
        Assert.Equal(LocalizationCatalog.ChineseSimplified[LocKeys.SettingsCaptureDnsInvalid], settings.CaptureErrorText);
        settings.DnsServerName = string.Empty;

        settings.SelectedDnsProtocolOption = settings.DnsProtocolOptions.Single(o => o.Protocol == CaptureDnsProtocol.Dot);
        settings.DotHost = "dns.google";
        settings.DotPortText = "70000";
        Assert.False(await settings.SaveCaptureOptionsAsync());
        Assert.Contains("DoT port", settings.CaptureErrorText);
        settings.DotPortText = string.Empty;

        settings.SelectedDnsProtocolOption = settings.DnsProtocolOptions.Single(o => o.Protocol == CaptureDnsProtocol.Udp);
        settings.DnsServers = "1.1.1.1; 2606:4700:4700::1111";
        Assert.False(await settings.SaveCaptureOptionsAsync());
        Assert.Contains("DNS servers", settings.CaptureErrorText);
        settings.DnsServers = " 1.1.1.1 ; 9.9.9.9 ";
        settings.SystemDnsServers = "not-an-ip";
        Assert.False(await settings.SaveCaptureOptionsAsync());
        Assert.Contains("System DNS", settings.CaptureErrorText);
        settings.SystemDnsServers = string.Empty;

        Assert.True(await settings.SaveCaptureOptionsAsync());
        Assert.True(settings.CaptureSaved);
        Assert.False(settings.HasCaptureError);
        CapturePreferences saved = store.Load();
        Assert.Equal(TunDnsTransport.Udp, saved.DnsTransport);
        Assert.Equal("https://dns.example/dns-query", saved.DohUrl);
        Assert.Equal(1400, saved.Mtu);
        Assert.Equal("tsubasa0", saved.InterfaceName);
        Assert.Equal("1.1.1.1,9.9.9.9", saved.DnsServers);
        Assert.Equal(string.Empty, saved.RelayIp);
        await service.DisposeAsync();
    }

    [Fact]
    public async Task Settings_InactiveDraftDoesNotBlockSaveUntilTransportIsSelected()
    {
        var (service, _, _, _, _, store) = Create();
        using var settings = new SettingsViewModel(LocalizationService.Shared, new InMemoryPreferences(), null, service, AppInfo.Unknown);
        settings.SelectedDnsProtocolOption = settings.DnsProtocolOptions.Single(o => o.Protocol == CaptureDnsProtocol.Doh);
        Assert.False(await settings.SaveCaptureOptionsAsync());
        Assert.True(settings.HasCaptureError);

        settings.SelectedDnsProtocolOption = settings.DnsProtocolOptions.Single(o => o.Protocol == CaptureDnsProtocol.Udp);
        Assert.True(await settings.SaveCaptureOptionsAsync());
        Assert.False(settings.HasCaptureError);
        Assert.Equal(TunDnsTransport.Udp, store.Load().DnsTransport);

        settings.SelectedDnsProtocolOption = settings.DnsProtocolOptions.Single(o => o.Protocol == CaptureDnsProtocol.Doh);
        Assert.False(await settings.SaveCaptureOptionsAsync());
        Assert.True(settings.HasCaptureError);
        settings.DohUrl = "https://dns.example/dns-query";
        Assert.True(await settings.SaveCaptureOptionsAsync());
        Assert.Equal(TunDnsTransport.Doh, store.Load().DnsTransport);
        await service.DisposeAsync();
    }

    [Fact]
    public void Settings_DnsProtocolOptions_AreLocalizedAndRefreshedOnLanguageChange()
    {
        var loc = new LocalizationService();
        loc.SetLanguage("zh-Hans");
        using var settings = new SettingsViewModel(loc, new InMemoryPreferences(), null, new FakeSession(), AppInfo.Unknown);
        Assert.Equal(4, settings.DnsProtocolOptions.Count);
        Assert.Equal(LocalizationCatalog.ChineseSimplified[LocKeys.SettingsCaptureDnsProtocolUdp], settings.DnsProtocolOptions[0].Label);
        Assert.Equal(LocalizationCatalog.ChineseSimplified[LocKeys.SettingsCaptureDnsProtocolDoh], settings.DnsProtocolOptions[1].Label);
        Assert.Equal(LocalizationCatalog.ChineseSimplified[LocKeys.SettingsCaptureDnsTransportTcp], settings.DnsProtocolOptions[3].Label);
        loc.SetLanguage("en-US");
        Assert.Equal(LocalizationCatalog.English[LocKeys.SettingsCaptureDnsProtocolUdp], settings.DnsProtocolOptions[0].Label);
        Assert.Equal(LocalizationCatalog.English[LocKeys.SettingsCaptureDnsProtocolDoh], settings.DnsProtocolOptions[1].Label);
        Assert.Equal(LocalizationCatalog.English[LocKeys.SettingsCaptureDnsTransportTcp], settings.DnsProtocolOptions[3].Label);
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

    private static string[] TunArguments(CapturePreferences preferences) =>
        DesktopTunSessionService.BuildArguments(TestCli, "/tmp/profile.json", preferences, OSPlatform.Linux).ToArray();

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
        var prefs = new CapturePreferences { EnableIpv6 = true, RulesPath = " /etc/rules.json ", DnsServers = "1.1.1.1; 9.9.9.9" };
        IReadOnlyList<string> args = DesktopTunSessionService.BuildArguments(cli, "/tmp/profile.json", prefs, OSPlatform.Windows);
        Assert.Equal(new[] { "tun", "--profile", "/tmp/profile.json", "--control", "--stop-on-stdin-eof", "--netstack", "gvisor", "--create-adapter", "--ipv6", "--rules", "/etc/rules.json", "--dns", "1.1.1.1,9.9.9.9" }, args);

        IReadOnlyList<string> windowsMinimal = DesktopTunSessionService.BuildArguments(cli, "/tmp/profile.json", new CapturePreferences { CreateWintunAdapter = true }, OSPlatform.Windows);
        Assert.Equal(new[] { "tun", "--profile", "/tmp/profile.json", "--control", "--stop-on-stdin-eof", "--netstack", "gvisor", "--create-adapter" }, windowsMinimal);
        Assert.DoesNotContain("--ipv6", windowsMinimal);

        IReadOnlyList<string> existingAdapter = DesktopTunSessionService.BuildArguments(cli, "/tmp/profile.json", new CapturePreferences { CreateWintunAdapter = false }, OSPlatform.Windows);
        Assert.Equal(new[] { "tun", "--profile", "/tmp/profile.json", "--control", "--stop-on-stdin-eof", "--netstack", "gvisor" }, existingAdapter);

        IReadOnlyList<string> linux = DesktopTunSessionService.BuildArguments(cli, "/tmp/profile.json", new CapturePreferences { CreateWintunAdapter = true }, OSPlatform.Linux);
        Assert.Equal(new[] { "tun", "--profile", "/tmp/profile.json", "--control", "--stop-on-stdin-eof", "--netstack", "gvisor" }, linux);

        IReadOnlyList<string> defaultArgs = DesktopTunSessionService.BuildArguments(cli, "/tmp/profile.json", CapturePreferences.Default);
        Assert.Equal(OperatingSystem.IsWindows(), defaultArgs.Contains("--create-adapter"));
        Assert.DoesNotContain("--ipv6", defaultArgs);

        IReadOnlyList<string> managed = DesktopTunSessionService.BuildArguments(cli, "/tmp/profile.json", new CapturePreferences { UseManagedNetstack = true }, OSPlatform.Windows);
        Assert.Contains("managed", managed);
        Assert.DoesNotContain("gvisor", managed);
        Assert.Contains("--create-adapter", managed);
    }

    [Fact]
    public async Task Start_ForwardsAdapterCreationOption_IndependentlyOfNetstack()
    {
        var (service, host) = Create(preferences: new CapturePreferences { CreateWintunAdapter = true });
        await service.StartAsync(Profile);
        await EmitReadyAsync(host);
        ClientEngineStartInfo start = host.LastStart!;
        Assert.Equal(OperatingSystem.IsWindows(), start.Arguments.Contains("--create-adapter"));
        Assert.Contains("gvisor", start.Arguments);
        Assert.DoesNotContain("managed", start.Arguments);
        await service.StopAsync();
        await service.DisposeAsync();

        var (existingService, existingHost) = Create(preferences: new CapturePreferences { CreateWintunAdapter = false });
        await existingService.StartAsync(Profile);
        await EmitReadyAsync(existingHost);
        Assert.DoesNotContain("--create-adapter", existingHost.LastStart!.Arguments);
        await existingService.StopAsync();
        await existingService.DisposeAsync();
    }

    [Fact]
    public async Task Start_ManagedNetstack_StillRequestsAdapterCreationOnWindows()
    {
        var (service, host) = Create(preferences: new CapturePreferences { UseManagedNetstack = true, CreateWintunAdapter = true });
        await service.StartAsync(Profile);
        await EmitReadyAsync(host);
        ClientEngineStartInfo start = host.LastStart!;
        Assert.Contains("managed", start.Arguments);
        Assert.DoesNotContain("gvisor", start.Arguments);
        Assert.Equal(OperatingSystem.IsWindows(), start.Arguments.Contains("--create-adapter"));
        await service.StopAsync();
        await service.DisposeAsync();
    }

    [Fact]
    public void BuildArguments_TcpDns_ForwardsPlainDnsAndProtocol()
    {
        string[] args = TunArguments(new CapturePreferences { DnsTransport = TunDnsTransport.Tcp, DnsServers = " 1.1.1.1 ; 9.9.9.9 " });
        Assert.Equal(new[] { "tun", "--profile", "/tmp/profile.json", "--control", "--stop-on-stdin-eof", "--netstack", "gvisor", "--dns", "1.1.1.1,9.9.9.9", "--dns-protocol", "tcp" }, args);
    }

    [Fact]
    public void BuildArguments_Doh_ForwardsEndpointBootstrapAndServerName_WithoutPlainDns()
    {
        string[] args = TunArguments(new CapturePreferences
        {
            DnsTransport = TunDnsTransport.Doh,
            DohUrl = "https://dns.example/dns-query",
            DotHost = "stale-dot.example",
            DotPort = 8853,
            DnsServers = "9.9.9.9",
            DnsBootstrap = " 1.1.1.1 ; 1.0.0.1 ",
            DnsServerName = " tls.dns.example ",
        });
        Assert.Equal(new[]
        {
            "tun", "--profile", "/tmp/profile.json", "--control", "--stop-on-stdin-eof", "--netstack", "gvisor",
            "--dns-protocol", "doh", "--doh-url", "https://dns.example/dns-query",
            "--dns-bootstrap", "1.1.1.1,1.0.0.1", "--dns-server-name", "tls.dns.example",
        }, args);
        Assert.DoesNotContain("--dns", args);
        Assert.DoesNotContain("--dot-host", args);
        Assert.DoesNotContain("--dot-port", args);
    }

    [Fact]
    public void BuildArguments_Dot_ForwardsHostOptionalPortAndEncryptedDnsFields()
    {
        string[] withPort = TunArguments(new CapturePreferences
        {
            DnsTransport = TunDnsTransport.Dot,
            DotHost = " 8.8.8.8 ",
            DotPort = 8853,
            DohUrl = "https://stale.example/dns-query",
            DnsServers = "9.9.9.9",
            DnsBootstrap = " 8.8.8.8 ; 8.8.4.4 ",
            DnsServerName = " dns.google ",
        });
        Assert.Equal(new[]
        {
            "tun", "--profile", "/tmp/profile.json", "--control", "--stop-on-stdin-eof", "--netstack", "gvisor",
            "--dns-protocol", "dot", "--dot-host", "8.8.8.8", "--dot-port", "8853",
            "--dns-bootstrap", "8.8.8.8,8.8.4.4", "--dns-server-name", "dns.google",
        }, withPort);
        Assert.DoesNotContain("--doh-url", withPort);
        Assert.DoesNotContain("--dns", withPort);

        string[] defaultPort = TunArguments(new CapturePreferences { DnsTransport = TunDnsTransport.Dot, DotHost = "dns.google" });
        Assert.Equal(new[] { "tun", "--profile", "/tmp/profile.json", "--control", "--stop-on-stdin-eof", "--netstack", "gvisor", "--dns-protocol", "dot", "--dot-host", "dns.google" }, defaultPort);
    }

    [Fact]
    public void BuildArguments_ForwardsAdvancedTunnelOptions_AndOmitsExplicitDefaults()
    {
        var prefs = new CapturePreferences
        {
            RuleManifestPath = " /etc/tsubasa/manifest.json ",
            RelayIp = " 198.51.100.7 ",
            Mtu = 1380,
            InterfaceName = " tsubasa7 ",
            SystemDnsServers = " 10.111.222.2 ",
            LinuxDnsBackend = TunLinuxDnsBackend.Resolvconf,
            JournalPath = " /var/lib/tsubasa/journal.json ",
        };
        Assert.Equal(new[]
        {
            "tun", "--profile", "/tmp/profile.json", "--control", "--stop-on-stdin-eof", "--netstack", "gvisor",
            "--rule-manifest", "/etc/tsubasa/manifest.json", "--relay-ip", "198.51.100.7",
            "--mtu", "1380", "--interface", "tsubasa7", "--system-dns", "10.111.222.2",
            "--linux-dns-backend", "resolvconf", "--journal", "/var/lib/tsubasa/journal.json",
        }, TunArguments(prefs));

        Assert.Equal(
            new[] { "tun", "--profile", "/tmp/profile.json", "--control", "--stop-on-stdin-eof", "--netstack", "gvisor" },
            TunArguments(new CapturePreferences { Mtu = 1400, InterfaceName = "tsubasa0", LinuxDnsBackend = TunLinuxDnsBackend.Resolvectl }));
    }

    [Fact]
    public void BuildArguments_ManagedNetstack_WithEncryptedDns_ComposesFlags()
    {
        string[] args = TunArguments(new CapturePreferences
        {
            UseManagedNetstack = true,
            EnableIpv6 = true,
            DnsTransport = TunDnsTransport.Doh,
            DohUrl = "https://dns.example/dns-query",
        });
        Assert.Equal(new[]
        {
            "tun", "--profile", "/tmp/profile.json", "--control", "--stop-on-stdin-eof", "--netstack", "managed", "--ipv6",
            "--dns-protocol", "doh", "--doh-url", "https://dns.example/dns-query",
        }, args);
    }

    [Fact]
    public void BuildArguments_RejectsInvalidPreferences()
    {
        ClientCliExecutable cli = TestCli;
        Assert.Throws<ArgumentException>(() => DesktopTunSessionService.BuildArguments(cli, "/tmp/profile.json", new CapturePreferences { Mtu = 100 }));
        Assert.Throws<ArgumentException>(() => DesktopTunSessionService.BuildArguments(cli, "/tmp/profile.json", new CapturePreferences { DnsTransport = TunDnsTransport.Doh }));
        Assert.Throws<ArgumentException>(() => DesktopTunSessionService.BuildArguments(cli, "/tmp/profile.json", new CapturePreferences { DnsTransport = TunDnsTransport.Dot }));
        Assert.Throws<ArgumentException>(() => DesktopTunSessionService.BuildArguments(cli, "/tmp/profile.json", new CapturePreferences { InterfaceName = "bad name" }));
    }

    [Fact]
    public void BuildArguments_MacOS_MigratesLegacyDefault_AndRejectsNonUtunNames()
    {
        ClientCliExecutable cli = TestCli;
        string[] macDefault = DesktopTunSessionService.BuildArguments(cli, "/tmp/profile.json", new CapturePreferences { InterfaceName = "utun" }, OSPlatform.OSX).ToArray();
        Assert.Equal(new[] { "tun", "--profile", "/tmp/profile.json", "--control", "--stop-on-stdin-eof", "--netstack", "gvisor" }, macDefault);

        string[] platformDefault = DesktopTunSessionService.BuildArguments(cli, "/tmp/profile.json", CapturePreferences.DefaultForPlatform(OSPlatform.OSX), OSPlatform.OSX).ToArray();
        Assert.DoesNotContain("--interface", platformDefault);

        string[] legacyDefault = DesktopTunSessionService.BuildArguments(cli, "/tmp/profile.json", new CapturePreferences { InterfaceName = "tsubasa0" }, OSPlatform.OSX).ToArray();
        Assert.DoesNotContain("--interface", legacyDefault);
        string[] explicitUnit = DesktopTunSessionService.BuildArguments(cli, "/tmp/profile.json", new CapturePreferences { InterfaceName = "utun7" }, OSPlatform.OSX).ToArray();
        Assert.Equal("utun7", explicitUnit[explicitUnit.ToList().IndexOf("--interface") + 1]);
        foreach (string invalid in new[] { "eth0", "tun0", "utun01", "utun65535", "utun1x", "utun-1" })
        {
            Assert.Throws<ArgumentException>(() => DesktopTunSessionService.BuildArguments(
                cli, "/tmp/profile.json", new CapturePreferences { InterfaceName = invalid }, OSPlatform.OSX));
        }

        string[] linuxDefault = DesktopTunSessionService.BuildArguments(cli, "/tmp/profile.json", CapturePreferences.DefaultForPlatform(OSPlatform.Linux), OSPlatform.Linux).ToArray();
        Assert.DoesNotContain("--interface", linuxDefault);
        string[] linuxUtun = DesktopTunSessionService.BuildArguments(cli, "/tmp/profile.json", new CapturePreferences { InterfaceName = "utun" }, OSPlatform.Linux).ToArray();
        Assert.Equal("utun", linuxUtun[linuxUtun.ToList().IndexOf("--interface") + 1]);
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
            DnsServers = "9.9.9.9; 1.0.0.1",
        };
        var (service, host) = Create(preferences: prefs);
        await service.StartAsync(Profile);
        await EmitReadyAsync(host);
        ClientEngineStartInfo start = host.LastStart!;
        Assert.Contains("--ipv6", start.Arguments);
        Assert.Contains("managed", start.Arguments);
        Assert.Equal("/etc/tsubasa/rules.json", start.Arguments[start.Arguments.ToList().IndexOf("--rules") + 1]);
        Assert.Equal("9.9.9.9,1.0.0.1", start.Arguments[start.Arguments.ToList().IndexOf("--dns") + 1]);
        await service.StopAsync();
        await service.DisposeAsync();
    }

    [Fact]
    public async Task Start_ForwardsAdvancedTunOptionsToHelper()
    {
        var prefs = new CapturePreferences
        {
            DnsTransport = TunDnsTransport.Doh,
            DohUrl = "https://dns.example/dns-query",
            DnsBootstrap = "1.1.1.1",
            DnsServerName = "tls.dns.example",
            DnsServers = "9.9.9.9",
            RelayIp = "198.51.100.7",
            Mtu = 1380,
            InterfaceName = "tsubasa7",
            SystemDnsServers = "10.111.222.2",
            RuleManifestPath = "/etc/tsubasa/manifest.json",
            JournalPath = "/var/lib/tsubasa/journal.json",
            CreateWintunAdapter = true,
            WintunDllPath = "C:/Apps/wintun.dll",
        };
        var (service, host) = Create(preferences: prefs);
        await service.StartAsync(Profile);
        await EmitReadyAsync(host);
        ClientEngineStartInfo start = host.LastStart!;
        Assert.Equal("https://dns.example/dns-query", start.Arguments[start.Arguments.ToList().IndexOf("--doh-url") + 1]);
        Assert.DoesNotContain("--dns", start.Arguments);
        Assert.Equal("1.1.1.1", start.Arguments[start.Arguments.ToList().IndexOf("--dns-bootstrap") + 1]);
        Assert.Equal("tls.dns.example", start.Arguments[start.Arguments.ToList().IndexOf("--dns-server-name") + 1]);
        Assert.Equal("/etc/tsubasa/manifest.json", start.Arguments[start.Arguments.ToList().IndexOf("--rule-manifest") + 1]);
        Assert.Equal("1380", start.Arguments[start.Arguments.ToList().IndexOf("--mtu") + 1]);
        Assert.Equal("tsubasa7", start.Arguments[start.Arguments.ToList().IndexOf("--interface") + 1]);
        if (OperatingSystem.IsWindows())
        {
            Assert.Contains("--create-adapter", start.Arguments);
            Assert.Equal("C:/Apps/wintun.dll", start.Arguments[start.Arguments.ToList().IndexOf("--wintun-dll") + 1]);
        }
        else
        {
            // The saved Windows options remain drafts on other hosts and are never passed to the CLI.
            Assert.DoesNotContain("--create-adapter", start.Arguments);
            Assert.DoesNotContain("--wintun-dll", start.Arguments);
        }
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
