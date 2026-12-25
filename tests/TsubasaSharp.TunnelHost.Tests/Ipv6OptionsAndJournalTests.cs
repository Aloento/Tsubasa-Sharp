using System.Net;
using Xunit;

namespace TsubasaSharp.TunnelHost.Tests;

public sealed class Ipv6OptionsAndJournalTests
{
    private static TunnelHostOptions CreateIpv6Options(
        FakeTunnelPlatform platform, TempFolder folder, bool enableIpv6 = true, bool enableFakeIp = false,
        IPAddress? ipv6TunnelAddress = null, int? ipv6PrefixLength = null,
        IPAddress[]? dns = null, IPAddress[]? relay = null)
    {
        return new TunnelHostOptions
        {
            DnsServers = dns ?? [TestOptions.DnsPrimary, IPAddress.Parse("2001:db8::53")],
            RelayBypassAddresses = relay ?? [TestOptions.RelayAddress, IPAddress.Parse("2001:db8:1::10")],
            EnableIpv6 = enableIpv6,
            EnableFakeIp = enableFakeIp,
            Ipv6TunnelAddress = ipv6TunnelAddress ?? IPAddress.Parse("fd00:111:222::1"),
            Ipv6PrefixLength = ipv6PrefixLength ?? TunnelHostOptions.DefaultIpv6PrefixLength,
            RuleText = TestOptions.RejectAllRules,
            Platform = platform,
            JournalPath = folder.JournalPath,
        };
    }

    [Fact]
    public void Ipv6_options_build_a_dual_stack_platform_request()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        TunnelHostOptions options = CreateIpv6Options(platform, folder);

        options.Validate();
        TunnelPlatformRequest request = options.CreatePlatformRequest();

        Assert.True(request.EnableIpv6);
        Assert.Equal("fd00:111:222::1", request.Ipv6TunnelAddress?.ToString());
        Assert.Equal(126, request.Ipv6PrefixLength);
        Assert.Equal(new[] { "192.0.2.53", "2001:db8::53" }, request.DnsServers.Select(static a => a.ToString()).ToArray());
        Assert.Equal(4, request.BypassAddresses.Count);
        Assert.Contains(request.BypassAddresses, static a => a.ToString() == "203.0.113.10");
        Assert.Contains(request.BypassAddresses, static a => a.ToString() == "2001:db8:1::10");
        Assert.Equal("fd00:111:222::2", TunnelHostOptions.GetTunnelPeerAddress(IPAddress.Parse("fd00:111:222::1"), 126)?.ToString());
    }

    [Fact]
    public void Ipv6_requires_enable_and_rejects_fake_ip()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath);

        TunnelHostOptions fakeIp = CreateIpv6Options(platform, folder, enableFakeIp: true);
        ArgumentException fakeIpError = Assert.Throws<ArgumentException>(fakeIp.Validate);
        Assert.Equal("EnableFakeIp", fakeIpError.ParamName);
        Assert.Contains("EnableFakeIp", fakeIpError.Message);

        TunnelHostOptions v6Disabled = CreateIpv6Options(platform, folder, enableIpv6: false);
        ArgumentException disabledError = Assert.Throws<ArgumentException>(v6Disabled.Validate);
        Assert.Equal("EnableIpv6", disabledError.ParamName);
    }

    [Theory]
    [InlineData("192.0.2.1")]
    [InlineData("::")]
    [InlineData("::1")]
    [InlineData("fe80::1")]
    [InlineData("fec0::1")]
    [InlineData("ff02::1")]
    [InlineData("::ffff:192.0.2.20")]
    public void Invalid_ipv6_tunnel_address_is_rejected(string address)
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        TunnelHostOptions options = CreateIpv6Options(platform, folder, ipv6TunnelAddress: IPAddress.Parse(address));

        Assert.Throws<ArgumentException>("Ipv6TunnelAddress", options.Validate);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(128)]
    [InlineData(-1)]
    public void Invalid_ipv6_prefix_length_is_rejected(int prefixLength)
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        TunnelHostOptions options = CreateIpv6Options(platform, folder, ipv6PrefixLength: prefixLength);

        Assert.Throws<ArgumentOutOfRangeException>("Ipv6PrefixLength", options.Validate);
    }

    [Fact]
    public void Ipv6_tunnel_address_cannot_also_be_dns_or_bypass()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        IPAddress tunnel = IPAddress.Parse("fd00:111:222::1");

        TunnelHostOptions dnsCollision = CreateIpv6Options(platform, folder, dns: [tunnel]);
        Assert.Throws<ArgumentException>("Ipv6TunnelAddress", dnsCollision.Validate);
        TunnelHostOptions relayCollision = CreateIpv6Options(platform, folder, relay: [tunnel]);
        Assert.Throws<ArgumentException>("Ipv6TunnelAddress", relayCollision.Validate);
    }

    [Fact]
    public void Journal_version_2_roundtrips_an_ipv6_request()
    {
        using var folder = new TempFolder();
        var store = new TunnelJournalStore(folder.JournalPath);
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        TunnelHostOptions options = CreateIpv6Options(platform, folder);
        store.Write(TestOptions.CreateStaleJournal(options, platform.Id));

        string raw = File.ReadAllText(store.FilePath);
        Assert.Contains("\"version\":2", raw);
        Assert.Contains("\"enableIpv6\":true", raw);
        Assert.Contains("\"ipv6TunnelAddress\":\"fd00:111:222::1\"", raw);
        Assert.Contains("\"ipv6PrefixLength\":126", raw);
        Assert.Contains("\"2001:db8::53\"", raw);
        Assert.Contains("\"2001:db8:1::10\"", raw);

        TunnelJournal loaded = Assert.IsType<TunnelJournal>(store.Read());
        Assert.True(loaded.Request.EnableIpv6);
        Assert.Equal("fd00:111:222::1", loaded.Request.Ipv6TunnelAddress?.ToString());
        Assert.Equal(126, loaded.Request.Ipv6PrefixLength);
        Assert.Equal(new[] { "192.0.2.53", "2001:db8::53" }, loaded.Request.DnsServers.Select(static a => a.ToString()).ToArray());
        Assert.Equal(4, loaded.Request.BypassAddresses.Count);
        Assert.Contains(loaded.Request.BypassAddresses, static a => a.ToString() == "2001:db8:1::10");
    }

    [Fact]
    public void Journal_version_1_is_read_as_ipv4_only_and_rewritten_as_version_2()
    {
        using var folder = new TempFolder();
        var store = new TunnelJournalStore(folder.JournalPath);
        const string v1 = """
            {
              "schema": "tsubasa.tunnel-host.journal",
              "version": 1,
              "createdAtUtc": "2025-01-02T03:04:05+00:00",
              "platformSnapshot": {
                "platformId": "fake-platform",
                "interfaceName": "tsubasa0",
                "originalState": { "marker": "v1" }
              },
              "request": {
                "interfaceName": "tsubasa0",
                "tunnelAddress": "10.111.222.1",
                "prefixLength": 30,
                "mtu": 1400,
                "dnsServers": ["192.0.2.53"],
                "bypassAddresses": ["192.0.2.53", "203.0.113.10"]
              }
            }
            """;
        File.WriteAllText(folder.JournalPath, v1);

        TunnelJournal loaded = Assert.IsType<TunnelJournal>(store.Read());
        Assert.False(loaded.Request.EnableIpv6);
        Assert.Null(loaded.Request.Ipv6TunnelAddress);
        Assert.Equal(0, loaded.Request.Ipv6PrefixLength);
        Assert.Equal("10.111.222.1", loaded.Request.TunnelAddress.ToString());
        Assert.Equal(new[] { "192.0.2.53" }, loaded.Request.DnsServers.Select(static a => a.ToString()).ToArray());
        Assert.Equal(new[] { "192.0.2.53", "203.0.113.10" }, loaded.Request.BypassAddresses.Select(static a => a.ToString()).ToArray());
        Assert.Equal("v1", loaded.PlatformSnapshot.OriginalState.GetProperty("marker").GetString());

        store.Write(loaded);
        string rewritten = File.ReadAllText(store.FilePath);
        Assert.Contains("\"version\":2", rewritten);
        Assert.Contains("\"enableIpv6\":false", rewritten);
        Assert.DoesNotContain("\"ipv6TunnelAddress\"", rewritten);
        TunnelJournal reloaded = Assert.IsType<TunnelJournal>(store.Read());
        Assert.False(reloaded.Request.EnableIpv6);
        Assert.Null(reloaded.Request.Ipv6TunnelAddress);
    }

    [Fact]
    public void Journal_version_1_must_not_carry_ipv6_fields()
    {
        using var folder = new TempFolder();
        var store = new TunnelJournalStore(folder.JournalPath);
        const string v1WithIpv6 = """
            {
              "schema": "tsubasa.tunnel-host.journal",
              "version": 1,
              "createdAtUtc": "2025-01-02T03:04:05+00:00",
              "platformSnapshot": {
                "platformId": "fake-platform",
                "interfaceName": "tsubasa0",
                "originalState": { "marker": "v1" }
              },
              "request": {
                "interfaceName": "tsubasa0",
                "tunnelAddress": "10.111.222.1",
                "prefixLength": 30,
                "enableIpv6": true,
                "ipv6TunnelAddress": "fd00:111:222::1",
                "ipv6PrefixLength": 126,
                "mtu": 1400,
                "dnsServers": ["192.0.2.53"],
                "bypassAddresses": ["192.0.2.53"]
              }
            }
            """;
        File.WriteAllText(folder.JournalPath, v1WithIpv6);

        TunnelHostException error = Assert.Throws<TunnelHostException>(() => store.Read());
        Assert.Equal(TunnelHostErrorCode.JournalCorrupt, error.Code);
        Assert.Contains("version 1", error.Message);
    }
}
