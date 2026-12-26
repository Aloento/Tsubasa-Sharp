using System.Net;
using System.Text.Json;
using Xunit;

namespace TsubasaSharp.TunnelHost.Tests;

public sealed class BlockIpv6JournalTests
{
    private static TunnelPlatformRequest BlockRequest() => TestPlatformRequests.CreateIpv6() with
    {
        BlockIpv6 = true,
        DnsServers = [IPAddress.Parse("192.0.2.53")],
        BypassAddresses = [IPAddress.Parse("192.0.2.53"), IPAddress.Parse("203.0.113.10")],
    };

    [Fact]
    public void Journal_version_2_roundtrips_a_block_ipv6_request()
    {
        using var folder = new TempFolder();
        var store = new TunnelJournalStore(folder.JournalPath);
        var journal = new TunnelJournal
        {
            CreatedAtUtc = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero),
            Request = BlockRequest(),
            PlatformSnapshot = new TunnelPlatformSnapshot
            {
                PlatformId = "fake-platform",
                InterfaceName = "tsubasa0",
                OriginalState = JsonDocument.Parse("{\"marker\":\"block\"}").RootElement.Clone(),
            },
        };

        store.Write(journal);

        string raw = File.ReadAllText(store.FilePath);
        Assert.Contains("\"blockIpv6\":true", raw);
        Assert.Contains("\"enableIpv6\":true", raw);
        Assert.Contains("\"dnsServers\":[\"192.0.2.53\"]", raw);
        TunnelJournal loaded = Assert.IsType<TunnelJournal>(store.Read());
        Assert.True(loaded.Request.EnableIpv6);
        Assert.True(loaded.Request.BlockIpv6);
        Assert.Equal("fd00:111:222::1", loaded.Request.Ipv6TunnelAddress?.ToString());
        Assert.Equal(126, loaded.Request.Ipv6PrefixLength);
        Assert.Equal(new[] { "192.0.2.53" }, loaded.Request.DnsServers.Select(static a => a.ToString()).ToArray());
        Assert.Equal(new[] { "192.0.2.53", "203.0.113.10" }, loaded.Request.BypassAddresses.Select(static a => a.ToString()).ToArray());
    }

    [Fact]
    public void Tunnel_platform_validation_rejects_block_without_enable_ipv6()
    {
        TunnelPlatformRequest request = BlockRequest() with { EnableIpv6 = false };
        ArgumentException ex = Assert.Throws<ArgumentException>(() => TunnelHostValidation.ValidatePlatformRequest(request));
        Assert.Equal("request", ex.ParamName);
        Assert.Contains("BlockIpv6", ex.Message);
    }

    [Fact]
    public void Journal_version_1_rejects_a_block_ipv6_request()
    {
        using var folder = new TempFolder();
        var store = new TunnelJournalStore(folder.JournalPath);
        File.WriteAllText(store.FilePath, """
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
                "blockIpv6": true,
                "ipv6TunnelAddress": "fd00:111:222::1",
                "ipv6PrefixLength": 126,
                "mtu": 1400,
                "dnsServers": ["192.0.2.53"],
                "bypassAddresses": ["192.0.2.53"]
              }
            }
            """);

        TunnelHostException error = Assert.Throws<TunnelHostException>(() => store.Read());
        Assert.Equal(TunnelHostErrorCode.JournalCorrupt, error.Code);
        Assert.Contains("version 1", error.Message);
    }
}
