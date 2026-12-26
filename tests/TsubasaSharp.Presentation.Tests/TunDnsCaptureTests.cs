using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Presentation.Localization;
using Xunit;

namespace TsubasaSharp.Presentation.Tests;

public sealed class CaptureDnsPreferencesTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    private FileCapturePreferencesStore Store => new(Path.Combine(_dir.Path, "capture.json"));

    [Fact]
    public void OldVersion1Document_LoadsAsPlainUdp()
    {
        string json = "{\"version\":1,\"mode\":\"tun\",\"useManagedNetstack\":false,\"enableIpv6\":true,\"rulesPath\":\"/rules.json\",\"dnsServers\":\"1.1.1.1\"}";
        CapturePreferences? loaded = CapturePreferencesJson.TryDeserialize(json);
        Assert.NotNull(loaded);
        Assert.Equal(CaptureDnsProtocol.Udp, loaded.DnsProtocol);
        Assert.Equal("1.1.1.1", loaded.DnsServers);
        Assert.Equal(string.Empty, loaded.DohUrl);
        Assert.Equal(string.Empty, loaded.DotHost);
        Assert.Equal(string.Empty, loaded.DnsBootstrap);
        Assert.Equal(string.Empty, loaded.DnsServerName);

        File.WriteAllText(Store.FilePath, json);
        CapturePreferences fromStore = Store.Load();
        Assert.Equal(CaptureDnsProtocol.Udp, fromStore.DnsProtocol);
        Assert.Equal("1.1.1.1", fromStore.DnsServers);
        Assert.True(fromStore.EnableIpv6);
    }

    [Fact]
    public void Serialize_StaysVersion1_AndRoundTripsDohWithDormantDotDraft()
    {
        var preferences = new CapturePreferences
        {
            DnsProtocol = CaptureDnsProtocol.Doh,
            DohUrl = "  https://dns.example/dns-query  ",
            DotHost = "  dot-draft.example  ",
            DnsBootstrap = " 1.1.1.1 ; 1.0.0.1 ",
            DnsServerName = "  cloudflare-dns.com  ",
            DnsServers = "9.9.9.9 2620:fe::fe",
        };

        string json = CapturePreferencesJson.Serialize(preferences);
        using JsonDocument document = JsonDocument.Parse(json);
        Assert.Equal(1, document.RootElement.GetProperty("version").GetInt32());
        Assert.Equal("doh", document.RootElement.GetProperty("dnsProtocol").GetString());
        Assert.Equal("dot-draft.example", document.RootElement.GetProperty("dotHost").GetString());

        CapturePreferences? loaded = CapturePreferencesJson.TryDeserialize(json);
        Assert.NotNull(loaded);
        Assert.Equal(CaptureDnsProtocol.Doh, loaded.DnsProtocol);
        Assert.Equal("https://dns.example/dns-query", loaded.DohUrl);
        Assert.Equal("dot-draft.example", loaded.DotHost);
        Assert.Equal("1.1.1.1,1.0.0.1", loaded.DnsBootstrap);
        Assert.Equal("cloudflare-dns.com", loaded.DnsServerName);
        Assert.Equal("9.9.9.9,2620:fe::fe", loaded.DnsServers);
    }

    [Fact]
    public void Serialize_RoundTripsDotWithDormantDohDraft()
    {
        var preferences = new CapturePreferences
        {
            DnsProtocol = CaptureDnsProtocol.Dot,
            DotHost = " one.one.one.one ",
            DohUrl = " http://draft.invalid/dns-query ",
            DnsBootstrap = "1.1.1.1, 1.0.0.1",
            DnsServerName = "one.one.one.one",
        };

        string json = CapturePreferencesJson.Serialize(preferences);
        Assert.Contains("\"dnsProtocol\":\"dot\"", json);
        CapturePreferences? loaded = CapturePreferencesJson.TryDeserialize(json);
        Assert.NotNull(loaded);
        Assert.Equal(CaptureDnsProtocol.Dot, loaded.DnsProtocol);
        Assert.Equal("one.one.one.one", loaded.DotHost);
        Assert.Equal("http://draft.invalid/dns-query", loaded.DohUrl);
        Assert.Equal("1.1.1.1,1.0.0.1", loaded.DnsBootstrap);
        Assert.Equal("one.one.one.one", loaded.DnsServerName);
    }

    [Theory]
    [InlineData("{\"version\":1,\"mode\":\"tun\",\"dnsProtocol\":\"quic\"}")]
    [InlineData("{\"version\":1,\"mode\":\"tun\",\"dnsProtocol\":2}")]
    [InlineData("{\"version\":1,\"mode\":\"tun\",\"dohUrl\":42}")]
    [InlineData("{\"version\":1,\"mode\":\"tun\",\"dnsBootstrap\":false}")]
    [InlineData("{\"version\":1,\"mode\":\"tun\",\"dnsProtocol\":\"doh\",\"dohUrl\":\"http://dns.example/dns-query\"}")]
    [InlineData("{\"version\":1,\"mode\":\"tun\",\"dnsProtocol\":\"doh\"}")]
    [InlineData("{\"version\":1,\"mode\":\"tun\",\"dnsProtocol\":\"dot\"}")]
    [InlineData("{\"version\":1,\"mode\":\"tun\",\"dnsProtocol\":\"doh\",\"dohUrl\":\"https://dns.example/dns-query\",\"dnsBootstrap\":\"1.1.1.1,2.2.2.2,3.3.3.3,4.4.4.4,5.5.5.5,6.6.6.6,7.7.7.7,8.8.8.8,9.9.9.9\"}")]
    [InlineData("{\"version\":1,\"mode\":\"tun\",\"dnsProtocol\":\"dot\",\"dotHost\":\"one.one.one.one:853\"}")]
    public void TryDeserialize_MalformedOrInvalidActiveEncryptedValues_ReturnsNull(string json)
    {
        Assert.Null(CapturePreferencesJson.TryDeserialize(json));
    }

    [Fact]
    public void Normalize_TrimsAndNormalizesDohFields_AndValidatesActiveProtocol()
    {
        var preferences = new CapturePreferences
        {
            DnsProtocol = CaptureDnsProtocol.Doh,
            DohUrl = "  https://cloudflare-dns.com/dns-query  ",
            DotHost = "  invalid dormant host:853  ",
            DnsBootstrap = " 1.1.1.1 ;\n 1.0.0.1 ",
            DnsServerName = "  cloudflare-dns.com  ",
            RulesPath = "  /etc/rules.json  ",
            DnsServers = " 9.9.9.9 ; 2620:fe::fe ",
        };

        CapturePreferences normalized = preferences.Normalize();
        Assert.Equal("https://cloudflare-dns.com/dns-query", normalized.DohUrl);
        Assert.Equal("invalid dormant host:853", normalized.DotHost);
        Assert.Equal("1.1.1.1,1.0.0.1", normalized.DnsBootstrap);
        Assert.Equal("cloudflare-dns.com", normalized.DnsServerName);
        Assert.Equal("/etc/rules.json", normalized.RulesPath);
        Assert.Equal("9.9.9.9,2620:fe::fe", normalized.DnsServers);
    }

    [Fact]
    public void Normalize_UdpIgnoresInvalidDormantEncryptedFields_ButPreservesThemAsDrafts()
    {
        var preferences = new CapturePreferences
        {
            DnsProtocol = CaptureDnsProtocol.Udp,
            DohUrl = " http://not a valid url ",
            DotHost = " https://bad host:853/path ",
            DnsBootstrap = " 1.1.1.1 ; not-an-ip ",
            DnsServerName = " bad server name:853 ",
            DnsServers = " 1.1.1.1 ",
        };

        CapturePreferences normalized = preferences.Normalize();
        Assert.Equal("http://not a valid url", normalized.DohUrl);
        Assert.Equal("https://bad host:853/path", normalized.DotHost);
        Assert.Equal("1.1.1.1,not-an-ip", normalized.DnsBootstrap);
        Assert.Equal("bad server name:853", normalized.DnsServerName);
        Assert.Equal("1.1.1.1", normalized.DnsServers);
    }

    [Fact]
    public void Normalize_DotIgnoresInvalidDohDraft()
    {
        var preferences = new CapturePreferences
        {
            DnsProtocol = CaptureDnsProtocol.Dot,
            DotHost = "  one.one.one.one  ",
            DohUrl = "  http://draft.invalid  ",
        };

        CapturePreferences normalized = preferences.Normalize();
        Assert.Equal("one.one.one.one", normalized.DotHost);
        Assert.Equal("http://draft.invalid", normalized.DohUrl);
    }

    [Fact]
    public void Normalize_InvalidDnsProtocolEnum_Throws()
    {
        var preferences = new CapturePreferences { DnsProtocol = (CaptureDnsProtocol)99 };
        Assert.Throws<ArgumentException>(() => preferences.Normalize());
    }

    [Theory]
    [InlineData("https://cloudflare-dns.com/dns-query")]
    [InlineData("https://1.1.1.1/dns-query")]
    [InlineData("https://dns.example:8443/dns-query?x=1")]
    public void Doh_AcceptsAbsoluteHttpsWithoutUserInfoOrFragment(string url)
    {
        var normalized = new CapturePreferences { DnsProtocol = CaptureDnsProtocol.Doh, DohUrl = url }.Normalize();
        Assert.Equal(url, normalized.DohUrl);
    }

    [Theory]
    [InlineData("")]
    [InlineData("@")]
    [InlineData("dns.example/dns-query")]
    [InlineData("http://dns.example/dns-query")]
    [InlineData("https://user:secret@dns.example/dns-query")]
    [InlineData("https://dns.example/dns-query#fragment")]
    [InlineData("https:///dns-query")]
    [InlineData("https://[2606:4700:4700::1111]/dns-query")]
    public void Doh_RejectsInvalidUrls(string url)
    {
        var preferences = new CapturePreferences { DnsProtocol = CaptureDnsProtocol.Doh, DohUrl = url };
        ArgumentException error = Assert.Throws<ArgumentException>(() => preferences.Normalize());
        Assert.Equal("DohUrl", error.ParamName);
    }

    [Fact]
    public void Doh_RejectsUrlLongerThanBound()
    {
        var preferences = new CapturePreferences
        {
            DnsProtocol = CaptureDnsProtocol.Doh,
            DohUrl = "https://dns.example/" + new string('a', CapturePreferences.MaximumDohUrlLength),
        };
        Assert.Throws<ArgumentException>(() => preferences.Normalize());
    }

    [Theory]
    [InlineData("one.one.one.one")]
    [InlineData("dns.google")]
    [InlineData("1.1.1.1")]
    [InlineData("localhost")]
    [InlineData("xn--bcher-kva.example")]
    public void Dot_AcceptsHostnameOrIpv4(string host)
    {
        var normalized = new CapturePreferences { DnsProtocol = CaptureDnsProtocol.Dot, DotHost = host }.Normalize();
        Assert.Equal(host, normalized.DotHost);
    }

    [Theory]
    [InlineData("")]
    [InlineData("https://one.one.one.one")]
    [InlineData("one.one.one.one:853")]
    [InlineData("1.1.1.1:853")]
    [InlineData("one.one.one.one/dns-query")]
    [InlineData("bad_host")]
    [InlineData("bad host")]
    [InlineData("2001:4860:4860::8888")]
    [InlineData("999.999.999.999")]
    public void Dot_RejectsSchemePortIpv6AndInvalidHost(string host)
    {
        var preferences = new CapturePreferences { DnsProtocol = CaptureDnsProtocol.Dot, DotHost = host };
        ArgumentException error = Assert.Throws<ArgumentException>(() => preferences.Normalize());
        Assert.Equal("DotHost", error.ParamName);
    }

    [Fact]
    public void Dot_RejectsHostLongerThanBound()
    {
        var preferences = new CapturePreferences
        {
            DnsProtocol = CaptureDnsProtocol.Dot,
            DotHost = new string('a', 64) + ".example",
        };
        Assert.Throws<ArgumentException>(() => preferences.Normalize());
    }

    [Theory]
    [InlineData(CaptureDnsProtocol.Doh)]
    [InlineData(CaptureDnsProtocol.Dot)]
    public void EncryptedModes_AcceptOneThroughEightIpv4BootstrapAddresses(CaptureDnsProtocol protocol)
    {
        var preferences = new CapturePreferences
        {
            DnsProtocol = protocol,
            DohUrl = "https://dns.example/dns-query",
            DotHost = "dns.example",
            DnsBootstrap = " 1.1.1.1 ; 1.0.0.1 ; 2.2.2.2 ; 3.3.3.3 ; 4.4.4.4 ; 5.5.5.5 ; 6.6.6.6 ; 7.7.7.7 ",
        };

        CapturePreferences normalized = preferences.Normalize();
        Assert.Equal("1.1.1.1,1.0.0.1,2.2.2.2,3.3.3.3,4.4.4.4,5.5.5.5,6.6.6.6,7.7.7.7", normalized.DnsBootstrap);
    }

    [Theory]
    [InlineData(CaptureDnsProtocol.Doh)]
    [InlineData(CaptureDnsProtocol.Dot)]
    public void EncryptedModes_RejectInvalidBootstrap(CaptureDnsProtocol protocol)
    {
        string[] invalid =
        [
            "1.1.1.1,2.2.2.2,3.3.3.3,4.4.4.4,5.5.5.5,6.6.6.6,7.7.7.7,8.8.8.8,9.9.9.9",
            "2001:4860:4860::8888",
            "dns.example",
            "1.1.1.1,not-an-ip",
        ];
        foreach (string bootstrap in invalid)
        {
            var preferences = new CapturePreferences
            {
                DnsProtocol = protocol,
                DohUrl = "https://dns.example/dns-query",
                DotHost = "dns.example",
                DnsBootstrap = bootstrap,
            };
            ArgumentException error = Assert.Throws<ArgumentException>(() => preferences.Normalize());
            Assert.Equal("DnsBootstrap", error.ParamName);
        }
    }

    [Theory]
    [InlineData(CaptureDnsProtocol.Doh)]
    [InlineData(CaptureDnsProtocol.Dot)]
    public void EncryptedModes_ValidateOptionalServerName(CaptureDnsProtocol protocol)
    {
        CapturePreferences Valid(string name) => new()
        {
            DnsProtocol = protocol,
            DohUrl = "https://dns.example/dns-query",
            DotHost = "dns.example",
            DnsServerName = name,
        };

        Assert.Equal("cloudflare-dns.com", Valid("  cloudflare-dns.com ").Normalize().DnsServerName);
        foreach (string invalid in new[] { "cloudflare-dns.com:443", "https://cloudflare-dns.com", "1.1.1.1", "bad_host", "bad host" })
        {
            ArgumentException error = Assert.Throws<ArgumentException>(() => Valid(invalid).Normalize());
            Assert.Equal("DnsServerName", error.ParamName);
        }
    }

    [Fact]
    public void Store_Save_RejectsInvalidActiveEncryptedSettings_WithoutTouchingExistingFile()
    {
        var store = Store;
        CapturePreferences original = new CapturePreferences { DnsProtocol = CaptureDnsProtocol.Udp, DnsServers = "1.1.1.1" };
        store.Save(original);
        string before = File.ReadAllText(store.FilePath);

        var invalidDoh = original with { DnsProtocol = CaptureDnsProtocol.Doh, DohUrl = "http://insecure.example/dns-query" };
        Assert.Throws<ArgumentException>(() => store.Save(invalidDoh));
        Assert.Equal(before, File.ReadAllText(store.FilePath));

        var invalidDot = original with { DnsProtocol = CaptureDnsProtocol.Dot, DotHost = "one.one.one.one:853" };
        Assert.Throws<ArgumentException>(() => store.Save(invalidDot));
        Assert.Equal(before, File.ReadAllText(store.FilePath));
        Assert.Equal(original, store.Load());
    }

    private sealed class ProxyControlStub : ISystemProxySessionControl
    {
        public bool IsSystemProxySupported => false;
        public Task<ClientCaptureControlResult> SetSystemProxyEnabledAsync(bool enabled, CancellationToken ct = default) =>
            Task.FromResult(new ClientCaptureControlResult(true, ClientCaptureState.Inactive, null, SystemProxyCaptureFailure.None));
    }

    [Fact]
    public async Task CaptureService_UpdatePreferences_RejectsInvalidEncryptedDns_WithoutChangingStateOrStore()
    {
        var store = Store;
        CapturePreferences original = new CapturePreferences { DnsProtocol = CaptureDnsProtocol.Udp, DnsServers = "1.1.1.1" };
        store.Save(original);
        await using var service = new CaptureModeSessionService(new FakeSession(), new ProxyControlStub(), new FakeSession(), store, platform: OSPlatform.Windows);

        ClientCaptureControlResult result = await service.UpdateCapturePreferencesAsync(original with
        {
            DnsProtocol = CaptureDnsProtocol.Doh,
            DohUrl = "http://insecure.example/dns-query",
            DnsBootstrap = "1.1.1.1",
        });

        Assert.False(result.Succeeded);
        Assert.Contains("DoH URL", result.ErrorMessage);
        Assert.Equal(original, service.Preferences);
        Assert.Equal(original, store.Load());
    }

    [Fact]
    public async Task CaptureService_UpdatePreferences_PersistsNormalizedEncryptedDns_AndReloadsInNewInstance()
    {
        var store = Store;
        store.Save(new CapturePreferences { DnsProtocol = CaptureDnsProtocol.Udp });
        await using var service = new CaptureModeSessionService(new FakeSession(), new ProxyControlStub(), new FakeSession(), store, platform: OSPlatform.Windows);

        var requested = service.Preferences with
        {
            DnsProtocol = CaptureDnsProtocol.Doh,
            DohUrl = "  https://dns.example/dns-query  ",
            DnsBootstrap = "1.1.1.1; 1.0.0.1",
            DnsServerName = "  dns.example  ",
            DnsServers = "9.9.9.9",
        };
        ClientCaptureControlResult saved = await service.UpdateCapturePreferencesAsync(requested);
        Assert.True(saved.Succeeded);
        Assert.Equal(CaptureDnsProtocol.Doh, service.Preferences.DnsProtocol);
        Assert.Equal("https://dns.example/dns-query", service.Preferences.DohUrl);
        Assert.Equal("1.1.1.1,1.0.0.1", service.Preferences.DnsBootstrap);
        Assert.Equal("dns.example", service.Preferences.DnsServerName);
        Assert.Equal("9.9.9.9", service.Preferences.DnsServers);

        CapturePreferences loaded = store.Load();
        Assert.Equal(CaptureDnsProtocol.Doh, loaded.DnsProtocol);
        Assert.Equal("https://dns.example/dns-query", loaded.DohUrl);
        Assert.Equal("1.1.1.1,1.0.0.1", loaded.DnsBootstrap);
        Assert.Equal("dns.example", loaded.DnsServerName);
        await using var restarted = new CaptureModeSessionService(new FakeSession(), new ProxyControlStub(), new FakeSession(), store, platform: OSPlatform.Windows);
        Assert.Equal(loaded, restarted.Preferences);
    }
}

public sealed class CaptureDnsArgumentsTests
{
    private static ClientCliExecutable Cli() => new() { FileName = "/bin/tsubasa-sharp", LeadingArguments = Array.Empty<string>(), ResolvedPath = "/bin/tsubasa-sharp" };

    [Fact]
    public void Udp_KeepsExistingDnsEmission_AndIgnoresAllEncryptedDrafts()
    {
        var preferences = new CapturePreferences
        {
            CreateWintunAdapter = false,
            DnsProtocol = CaptureDnsProtocol.Udp,
            DnsServers = " 1.1.1.1 ; 9.9.9.9 ",
            DohUrl = "http://draft.invalid",
            DotHost = "https://draft.invalid:853",
            DnsBootstrap = "not-an-ip",
            DnsServerName = "not a server name",
        };

        IReadOnlyList<string> args = DesktopTunSessionService.BuildArguments(Cli(), "/tmp/profile.json", preferences);
        Assert.Equal(new[] { "tun", "--profile", "/tmp/profile.json", "--control", "--stop-on-stdin-eof", "--netstack", "gvisor", "--dns", "1.1.1.1,9.9.9.9" }, args);
        Assert.DoesNotContain("--dns-protocol", args);
        Assert.DoesNotContain("--doh-url", args);
        Assert.DoesNotContain("--dot-host", args);
        Assert.DoesNotContain("--dns-bootstrap", args);
        Assert.DoesNotContain("--dns-server-name", args);
    }

    [Fact]
    public void Udp_WithoutDnsServers_DoesNotEmitDnsFlags()
    {
        var preferences = new CapturePreferences
        {
            CreateWintunAdapter = false,
            DnsProtocol = CaptureDnsProtocol.Udp,
            DnsServers = "  ",
            DnsBootstrap = "1.1.1.1",
            DnsServerName = "dns.example",
            DohUrl = "https://dns.example/dns-query",
            DotHost = "dns.example",
        };

        IReadOnlyList<string> args = DesktopTunSessionService.BuildArguments(Cli(), "/tmp/profile.json", preferences);
        Assert.Equal(new[] { "tun", "--profile", "/tmp/profile.json", "--control", "--stop-on-stdin-eof", "--netstack", "gvisor" }, args);
    }

    [Fact]
    public void Doh_EmitsOnlyDohFlags_WithOptionalBootstrapAndServerNameInDeterministicOrder()
    {
        var preferences = new CapturePreferences
        {
            CreateWintunAdapter = false,
            DnsProtocol = CaptureDnsProtocol.Doh,
            DohUrl = "  https://cloudflare-dns.com/dns-query  ",
            DotHost = "draft.example",
            DnsBootstrap = " 1.1.1.1 ; 1.0.0.1 ",
            DnsServerName = " cloudflare-dns.com ",
            DnsServers = "9.9.9.9",
            EnableIpv6 = true,
            RulesPath = " /etc/rules.json ",
        };

        IReadOnlyList<string> args = DesktopTunSessionService.BuildArguments(Cli(), "/tmp/profile.json", preferences);
        Assert.Equal(new[]
        {
            "tun", "--profile", "/tmp/profile.json", "--control", "--stop-on-stdin-eof", "--netstack", "gvisor", "--ipv6", "--rules", "/etc/rules.json",
            "--dns-protocol", "doh", "--doh-url", "https://cloudflare-dns.com/dns-query",
            "--dns-bootstrap", "1.1.1.1,1.0.0.1", "--dns-server-name", "cloudflare-dns.com",
        }, args);
        Assert.Equal(args, DesktopTunSessionService.BuildArguments(Cli(), "/tmp/profile.json", preferences));
        Assert.DoesNotContain("--dns", args);
        Assert.DoesNotContain("--dot-host", args);
        Assert.DoesNotContain("--dot-port", args);
        Assert.DoesNotContain("draft.example", args);
        Assert.DoesNotContain("9.9.9.9", args);
    }

    [Fact]
    public void Doh_Minimal_OmitsOptionalFlags()
    {
        var preferences = new CapturePreferences { DnsProtocol = CaptureDnsProtocol.Doh, DohUrl = "https://dns.example/dns-query", CreateWintunAdapter = false };
        IReadOnlyList<string> args = DesktopTunSessionService.BuildArguments(Cli(), "/tmp/profile.json", preferences);
        Assert.Equal(new[] { "tun", "--profile", "/tmp/profile.json", "--control", "--stop-on-stdin-eof", "--netstack", "gvisor", "--dns-protocol", "doh", "--doh-url", "https://dns.example/dns-query" }, args);
    }

    [Fact]
    public void Dot_EmitsOnlyDotFlags_WithOptionalBootstrapAndServerNameInDeterministicOrder()
    {
        var preferences = new CapturePreferences
        {
            CreateWintunAdapter = false,
            DnsProtocol = CaptureDnsProtocol.Dot,
            DotHost = "  one.one.one.one  ",
            DohUrl = "https://draft.example/dns-query",
            DnsBootstrap = "1.1.1.1, 1.0.0.1",
            DnsServerName = "cloudflare-dns.com",
            DnsServers = "9.9.9.9",
            RulesPath = "/etc/rules.json",
        };

        IReadOnlyList<string> args = DesktopTunSessionService.BuildArguments(Cli(), "/tmp/profile.json", preferences);
        Assert.Equal(new[]
        {
            "tun", "--profile", "/tmp/profile.json", "--control", "--stop-on-stdin-eof", "--netstack", "gvisor", "--rules", "/etc/rules.json",
            "--dns-protocol", "dot", "--dot-host", "one.one.one.one",
            "--dns-bootstrap", "1.1.1.1,1.0.0.1", "--dns-server-name", "cloudflare-dns.com",
        }, args);
        Assert.Equal(args, DesktopTunSessionService.BuildArguments(Cli(), "/tmp/profile.json", preferences));
        Assert.DoesNotContain("--dns", args);
        Assert.DoesNotContain("--doh-url", args);
        Assert.DoesNotContain("https://draft.example/dns-query", args);
        Assert.DoesNotContain("9.9.9.9", args);
    }

    [Fact]
    public void Dot_Minimal_OmitsOptionalFlags()
    {
        var preferences = new CapturePreferences { DnsProtocol = CaptureDnsProtocol.Dot, DotHost = "1.1.1.1", CreateWintunAdapter = false };
        IReadOnlyList<string> args = DesktopTunSessionService.BuildArguments(Cli(), "/tmp/profile.json", preferences);
        Assert.Equal(new[] { "tun", "--profile", "/tmp/profile.json", "--control", "--stop-on-stdin-eof", "--netstack", "gvisor", "--dns-protocol", "dot", "--dot-host", "1.1.1.1" }, args);
    }

    [Fact]
    public void BuildArguments_InvalidActiveEncryptedSettings_ThrowsInsteadOfFallingBackToDns()
    {
        var preferences = new CapturePreferences { DnsProtocol = CaptureDnsProtocol.Doh, DohUrl = "http://insecure.example/dns-query" };
        Assert.Throws<ArgumentException>(() => DesktopTunSessionService.BuildArguments(Cli(), "/tmp/profile.json", preferences));
        var dot = new CapturePreferences { DnsProtocol = CaptureDnsProtocol.Dot, DotHost = "one.one.one.one:853" };
        Assert.Throws<ArgumentException>(() => DesktopTunSessionService.BuildArguments(Cli(), "/tmp/profile.json", dot));
    }
}

public sealed class CaptureDnsSettingsTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    public void Dispose() => _dir.Dispose();

    private sealed class ProxyControlStub : ISystemProxySessionControl
    {
        public bool IsSystemProxySupported => false;
        public Task<ClientCaptureControlResult> SetSystemProxyEnabledAsync(bool enabled, CancellationToken ct = default) =>
            Task.FromResult(new ClientCaptureControlResult(true, ClientCaptureState.Inactive, null, SystemProxyCaptureFailure.None));
    }

    private CaptureModeSessionService CreateService(FileCapturePreferencesStore store, IClientSessionService? tun = null) =>
        new(new FakeSession(), new ProxyControlStub(), tun ?? new FakeSession(), store, platform: OSPlatform.Windows);

    [Fact]
    public async Task Settings_LoadsEncryptedPrefs_AndProtocolLabelsFollowLanguage()
    {
        var store = new FileCapturePreferencesStore(Path.Combine(_dir.Path, "capture.json"));
        store.Save(new CapturePreferences
        {
            DnsProtocol = CaptureDnsProtocol.Doh,
            DohUrl = " https://dns.example/dns-query ",
            DotHost = " dormant.example ",
            DnsBootstrap = "1.1.1.1; 1.0.0.1",
            DnsServerName = "dns.example",
            DnsServers = "9.9.9.9",
        });
        await using var service = CreateService(store);
        var loc = TestData.Loc("zh-Hans");
        using var settings = new SettingsViewModel(loc, new InMemoryPreferences(), null, service, AppInfo.Unknown);

        Assert.Equal(CaptureDnsProtocol.Doh, settings.DnsProtocol);
        Assert.Equal(CaptureDnsProtocol.Doh, settings.SelectedDnsProtocol);
        Assert.Equal(CaptureDnsProtocol.Doh, settings.SelectedDnsProtocolOption.Protocol);
        Assert.Equal("https://dns.example/dns-query", settings.DohUrl);
        Assert.Equal("dormant.example", settings.DotHost);
        Assert.Equal("1.1.1.1,1.0.0.1", settings.DnsBootstrap);
        Assert.Equal("dns.example", settings.DnsServerName);
        Assert.Equal("9.9.9.9", settings.DnsServers);
        Assert.True(settings.IsDnsProtocolDoh);
        Assert.False(settings.IsDnsProtocolUdp);
        Assert.False(settings.IsDnsProtocolDot);
        Assert.False(settings.ShowDnsServers);
        Assert.True(settings.ShowDohUrl);
        Assert.False(settings.ShowDotHost);
        Assert.True(settings.ShowEncryptedDnsOptions);
        Assert.Equal(4, settings.DnsProtocolOptions.Count);
        Assert.Equal(CaptureDnsProtocol.Udp, settings.DnsProtocolOptions[0].Protocol);
        Assert.Equal(LocalizationCatalog.ChineseSimplified[LocKeys.SettingsCaptureDnsProtocolUdp], settings.DnsProtocolOptions[0].Label);
        Assert.Equal(LocalizationCatalog.ChineseSimplified[LocKeys.SettingsCaptureDnsProtocolDoh], settings.SelectedDnsProtocolOption.Label);
        Assert.Equal(LocalizationCatalog.ChineseSimplified[LocKeys.SettingsCaptureDnsProtocolDot], settings.DnsProtocolOptions[2].Label);
        Assert.Equal(CaptureDnsProtocol.Tcp, settings.DnsProtocolOptions[3].Protocol);
        Assert.Equal(LocalizationCatalog.ChineseSimplified[LocKeys.SettingsCaptureDnsTransportTcp], settings.DnsProtocolOptions[3].Label);

        loc.SetLanguage("en-US");
        Assert.Equal(LocalizationCatalog.English[LocKeys.SettingsCaptureDnsProtocolUdp], settings.DnsProtocolOptions[0].Label);
        Assert.Equal(LocalizationCatalog.English[LocKeys.SettingsCaptureDnsProtocolDoh], settings.SelectedDnsProtocolOption.Label);
        Assert.Equal(LocalizationCatalog.English[LocKeys.SettingsCaptureDnsProtocolDot], settings.DnsProtocolOptions[2].Label);
        Assert.Equal(LocalizationCatalog.English[LocKeys.SettingsCaptureDnsTransportTcp], settings.DnsProtocolOptions[3].Label);
    }

    [Fact]
    public async Task Settings_ProtocolSwitching_TogglesVisibilityDirtyFlagAndNotifies()
    {
        var store = new FileCapturePreferencesStore(Path.Combine(_dir.Path, "capture.json"));
        await using var service = CreateService(store);
        var loc = TestData.Loc("zh-Hans");
        using var settings = new SettingsViewModel(loc, new InMemoryPreferences(), null, service, AppInfo.Unknown);
        var changed = new List<string?>();
        settings.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        Assert.True(settings.IsDnsProtocolUdp);
        Assert.True(settings.ShowDnsServers);
        Assert.False(settings.IsDnsProtocolDoh);
        Assert.False(settings.IsDnsProtocolDot);
        Assert.False(settings.ShowEncryptedDnsOptions);

        settings.SelectedDnsProtocolOption = settings.DnsProtocolOptions.Single(o => o.Protocol == CaptureDnsProtocol.Doh);
        Assert.Equal(CaptureDnsProtocol.Doh, settings.DnsProtocol);
        Assert.Equal(CaptureDnsProtocol.Doh, settings.SelectedDnsProtocol);
        Assert.Equal(settings.DnsProtocolOptions[1], settings.SelectedDnsProtocolOption);
        Assert.False(settings.ShowDnsServers);
        Assert.True(settings.ShowDohUrl);
        Assert.False(settings.ShowDotHost);
        Assert.True(settings.ShowEncryptedDnsOptions);
        Assert.False(settings.CaptureSaved);
        Assert.Contains(nameof(SettingsViewModel.DnsProtocol), changed);
        Assert.Contains(nameof(SettingsViewModel.SelectedDnsProtocolOption), changed);
        Assert.Contains(nameof(SettingsViewModel.IsDnsProtocolDoh), changed);
        Assert.Contains(nameof(SettingsViewModel.ShowDnsServers), changed);
        Assert.Contains(nameof(SettingsViewModel.CaptureSaved), changed);

        changed.Clear();
        settings.DnsProtocol = CaptureDnsProtocol.Dot;
        Assert.True(settings.IsDnsProtocolDot);
        Assert.True(settings.ShowDotHost);
        Assert.False(settings.ShowDohUrl);
        Assert.True(settings.ShowEncryptedDnsOptions);
        Assert.Contains(nameof(SettingsViewModel.IsDnsProtocolDot), changed);

        settings.SelectedDnsProtocol = CaptureDnsProtocol.Udp;
        Assert.True(settings.IsDnsProtocolUdp);
        Assert.True(settings.ShowDnsServers);
        Assert.False(settings.ShowEncryptedDnsOptions);
        Assert.Equal(CaptureDnsProtocol.Udp, settings.SelectedDnsProtocolOption.Protocol);

        settings.DnsProtocol = (CaptureDnsProtocol)99;
        Assert.Equal(CaptureDnsProtocol.Udp, settings.DnsProtocol);
    }

    [Fact]
    public async Task Settings_FieldsMarkDirty_AndSavePersistsNormalizedDohAndDot()
    {
        var store = new FileCapturePreferencesStore(Path.Combine(_dir.Path, "capture.json"));
        await using var service = CreateService(store);
        var loc = TestData.Loc("zh-Hans");
        using var settings = new SettingsViewModel(loc, new InMemoryPreferences(), null, service, AppInfo.Unknown);
        settings.CreateWintunAdapter = false;

        settings.DnsProtocol = CaptureDnsProtocol.Doh;
        settings.DohUrl = "  https://dns.example/dns-query  ";
        settings.DnsBootstrap = " 1.1.1.1 ; 1.0.0.1 ";
        settings.DnsServerName = "  dns.example  ";
        settings.DnsServers = " 9.9.9.9 ";
        settings.DotHost = "  https://draft.invalid  ";
        Assert.False(settings.CaptureSaved);
        Assert.True(await settings.SaveCaptureOptionsAsync());
        Assert.True(settings.CaptureSaved);
        Assert.False(settings.HasCaptureError);
        Assert.Equal("https://dns.example/dns-query", settings.DohUrl);
        Assert.Equal("1.1.1.1,1.0.0.1", settings.DnsBootstrap);
        Assert.Equal("dns.example", settings.DnsServerName);
        Assert.Equal("9.9.9.9", settings.DnsServers);
        Assert.Equal("https://draft.invalid", settings.DotHost);

        CapturePreferences savedDoh = store.Load();
        Assert.Equal(CaptureDnsProtocol.Doh, savedDoh.DnsProtocol);
        Assert.Equal("https://dns.example/dns-query", savedDoh.DohUrl);
        Assert.Equal("1.1.1.1,1.0.0.1", savedDoh.DnsBootstrap);
        Assert.Equal("dns.example", savedDoh.DnsServerName);
        Assert.Equal("9.9.9.9", savedDoh.DnsServers);
        Assert.Equal("https://draft.invalid", savedDoh.DotHost);
        Assert.Equal(CaptureDnsProtocol.Doh, service.Preferences.DnsProtocol);

        IReadOnlyList<string> dohArgs = DesktopTunSessionService.BuildArguments(Cli(), "/tmp/profile.json", savedDoh);
        Assert.Contains("doh", dohArgs);
        Assert.Contains("--doh-url", dohArgs);
        Assert.Contains("https://dns.example/dns-query", dohArgs);
        Assert.DoesNotContain("--dns", dohArgs);
        Assert.DoesNotContain("--dot-host", dohArgs);
        Assert.DoesNotContain("https://draft.invalid", dohArgs);
        Assert.DoesNotContain("9.9.9.9", dohArgs);

        settings.DohUrl += "x";
        Assert.False(settings.CaptureSaved);
        settings.DnsProtocol = CaptureDnsProtocol.Dot;
        settings.DotHost = "  one.one.one.one  ";
        settings.DohUrl = "http://dormant.invalid";
        settings.DnsBootstrap = "";
        settings.DnsServerName = "";
        Assert.True(await settings.SaveCaptureOptionsAsync());
        Assert.True(settings.CaptureSaved);
        Assert.False(settings.HasCaptureError);
        CapturePreferences savedDot = store.Load();
        Assert.Equal(CaptureDnsProtocol.Dot, savedDot.DnsProtocol);
        Assert.Equal("one.one.one.one", savedDot.DotHost);
        Assert.Equal("http://dormant.invalid", savedDot.DohUrl);
        IReadOnlyList<string> dotArgs = DesktopTunSessionService.BuildArguments(Cli(), "/tmp/profile.json", savedDot);
        Assert.Equal(new[] { "tun", "--profile", "/tmp/profile.json", "--control", "--stop-on-stdin-eof", "--netstack", "gvisor", "--dns-protocol", "dot", "--dot-host", "one.one.one.one" }, dotArgs);
        Assert.DoesNotContain("--doh-url", dotArgs);
        Assert.DoesNotContain("--dns", dotArgs);
    }

    [Fact]
    public async Task Settings_InvalidEncryptedDns_ShowsLocalizedError_AndDoesNotChangeStoreOrService()
    {
        var store = new FileCapturePreferencesStore(Path.Combine(_dir.Path, "capture.json"));
        CapturePreferences original = new CapturePreferences { DnsProtocol = CaptureDnsProtocol.Doh, DohUrl = "https://dns.example/dns-query" };
        store.Save(original);
        await using var service = CreateService(store);
        var loc = TestData.Loc("zh-Hans");
        using var settings = new SettingsViewModel(loc, new InMemoryPreferences(), null, service, AppInfo.Unknown);

        settings.DohUrl = "http://insecure.example/dns-query";
        Assert.False(await settings.SaveCaptureOptionsAsync());
        Assert.False(settings.CaptureSaved);
        Assert.True(settings.HasCaptureError);
        Assert.Equal(LocalizationCatalog.ChineseSimplified[LocKeys.SettingsCaptureDnsInvalid], settings.CaptureErrorText);
        Assert.Equal(original, store.Load());
        Assert.Equal(original, service.Preferences);

        loc.SetLanguage("en-US");
        settings.DohUrl = "https://dns.example/dns-query";
        settings.DnsBootstrap = "1.1.1.1, 2001:db8::1";
        Assert.False(await settings.SaveCaptureOptionsAsync());
        Assert.Equal(LocalizationCatalog.English[LocKeys.SettingsCaptureDnsInvalid], settings.CaptureErrorText);
        Assert.Equal(original, store.Load());

        settings.DnsProtocol = CaptureDnsProtocol.Dot;
        settings.DohUrl = "https://dns.example/dns-query";
        settings.DnsBootstrap = "";
        settings.DotHost = "one.one.one.one:853";
        Assert.False(await settings.SaveCaptureOptionsAsync());
        Assert.Equal(LocalizationCatalog.English[LocKeys.SettingsCaptureDnsInvalid], settings.CaptureErrorText);
        Assert.Equal(original, store.Load());
    }

    [Fact]
    public async Task Settings_CaptureOptionsDisabledWhileLive_SaveRejectedWithoutStoreChange()
    {
        var store = new FileCapturePreferencesStore(Path.Combine(_dir.Path, "capture.json"));
        CapturePreferences original = new CapturePreferences { DnsProtocol = CaptureDnsProtocol.Doh, DohUrl = "https://dns.example/dns-query" };
        store.Save(original);
        var tun = new FakeSession();
        tun.OnStart = (_, _) =>
        {
            ClientSessionSnapshot running = FakeSession.MakeSnapshot(1, ClientConnectionState.Connected, ClientProfile.Basic, null, null, null, 1, 1, 1, 1, DateTimeOffset.UnixEpoch) with
            {
                Lifecycle = ClientLifecycleState.Running,
                CaptureMode = ClientCaptureMode.Tun,
                CaptureState = ClientCaptureState.Active,
                CaptureRoles = SystemProxyEndpointRole.All,
                Health = ClientSessionHealth.Healthy,
                HealthEvidenceAt = DateTimeOffset.UnixEpoch,
            };
            tun.SetSnapshot(running);
            return Task.FromResult(running);
        };
        await using var service = CreateService(store, tun);
        var loc = TestData.Loc("zh-Hans");
        using var settings = new SettingsViewModel(loc, new InMemoryPreferences(), null, service, AppInfo.Unknown);
        Assert.True(settings.CanChangeCaptureOptions);
        ClientSessionSnapshot started = await service.StartAsync(ClientProfile.Basic);
        Assert.Equal(ClientConnectionState.Connected, started.State);

        Assert.False(settings.CanChangeCaptureOptions);
        Assert.False(settings.SaveCaptureOptionsCommand.CanExecute(null));
        settings.DohUrl = "https://other.example/dns-query";
        Assert.False(await settings.SaveCaptureOptionsAsync());
        Assert.False(settings.CaptureSaved);
        Assert.Equal(original, store.Load());
        Assert.Equal(original, service.Preferences);
    }

    private static ClientCliExecutable Cli() => new() { FileName = "/bin/tsubasa-sharp", LeadingArguments = Array.Empty<string>(), ResolvedPath = "/bin/tsubasa-sharp" };
}

public sealed class CaptureDnsDesktopStartTests : IDisposable
{
    private readonly TempDirectory _dir = new();
    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task Start_InvalidEncryptedDns_FailsWithoutLaunchingOrFallingBackToPlaintext()
    {
        string cli = Path.Combine(_dir.Path, OperatingSystem.IsWindows() ? "tsubasa-sharp.exe" : "tsubasa-sharp");
        File.WriteAllText(cli, "stub");
        var host = new RecordingEngineHost();
        var options = new DesktopTunSessionOptions
        {
            SessionOptions = new ClientSessionOptions { CliPath = cli, PasswordProvider = _ => "test-password" },
            EngineHost = host,
            IsElevated = () => true,
            PreferencesProvider = () => new CapturePreferences { DnsProtocol = CaptureDnsProtocol.Doh, DohUrl = "http://insecure.example/dns-query" },
            TempDirectoryRoot = Path.Combine(_dir.Path, "tun-temp"),
        };
        await using var service = new DesktopTunSessionService(options);
        ClientSessionSnapshot snapshot = await service.StartAsync(ClientProfile.Basic);

        Assert.Equal(ClientConnectionState.Error, snapshot.State);
        Assert.Equal(ClientCaptureState.Failed, snapshot.CaptureState);
        Assert.Contains("Invalid TUN preferences", snapshot.ErrorMessage);
        Assert.DoesNotContain("--dns", snapshot.ErrorMessage);
        Assert.Empty(host.Starts);
    }
}
