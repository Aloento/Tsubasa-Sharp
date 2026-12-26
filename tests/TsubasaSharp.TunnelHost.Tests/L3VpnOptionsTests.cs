using System.Net;
using TsubasaSharp.Client.Net;
using TsubasaSharp.Client.Relay;
using TsubasaSharp.L3Vpn;
using TsubasaSharp.Tun.Runtime;
using TsubasaSharp.TunnelHost;
using Xunit;

namespace TsubasaSharp.TunnelHost.Tests;

public sealed class L3VpnOptionsTests
{
    private static TunnelHostOptions Create(
        TempFolder folder,
        bool enableFakeIp = false,
        TunNetstack netstack = TunNetstack.Managed,
        bool enableL3Vpn = true,
        string? ruleText = null,
        string? gvisorHelperPath = null,
        bool directTcp = false)
    {
        return new TunnelHostOptions
        {
            EnableL3Vpn = enableL3Vpn,
            EnableFakeIp = enableFakeIp,
            Netstack = netstack,
            TunnelAddress = IPAddress.Parse("10.44.0.2"),
            Ipv6TunnelAddress = IPAddress.Parse("fd44::2"),
            EnableIpv6 = true,
            Mtu = 1280,
            DnsServers = [IPAddress.Parse("192.0.2.53")],
            RelayBypassAddresses = [IPAddress.Parse("192.0.2.10")],
            RelayClientFactory = static _ => ValueTask.FromException<RelayStreamClient>(new InvalidOperationException("not used")),
            RuleText = ruleText,
            GvisorHelperPath = gvisorHelperPath,
            DirectTcpConnector = directTcp ? new ProtectedDirectTcpConnector() : null,
            Platform = new FakeTunnelPlatform(folder.JournalPath),
            JournalPath = folder.JournalPath,
        };
    }

    [Fact]
    public void L3VpnOptions_AcceptManagedRawPacketConfiguration_AndComposeL3Only()
    {
        using var folder = new TempFolder();
        TunnelHostOptions options = Create(folder);
        options.Validate();

        var device = new FakeTunDevice();
        TunDataPlaneOptions composed = TunnelDataPlaneComposer.CreateOptions(options, device);
        Assert.NotNull(composed.L3Vpn);
        Assert.Equal(IPAddress.Parse("10.44.0.2"), composed.L3Vpn!.Client.IPv4Address);
        Assert.Equal(IPAddress.Parse("fd44::2"), composed.L3Vpn.Client.IPv6Address);
        Assert.Equal(1280, composed.L3Vpn.Client.Mtu);
        Assert.Equal(L3VpnProtocol.MaxPacketBytes, composed.L3Vpn.MaxPacketBytes);
        Assert.Null(composed.GvisorNetstack);
        Assert.Null(composed.RuleEngine);
        Assert.Null(composed.DnsResolver);
        Assert.Null(composed.DnsInterceptor);
        Assert.Null(composed.ProxyUdpTransport);
        Assert.Null(composed.DirectUdpTransport);
        Assert.False(composed.EnableDirectTcp);
        Assert.False(composed.EnableDirectUdpTransport);
        Assert.Same(options.RelayClientFactory, composed.RelayClientFactory);
    }

    [Fact]
    public void L3VpnOptions_RejectFakeIpAndLegacyRoutingOrGvisorSettings()
    {
        using var folder = new TempFolder();
        AssertL3Rejected(Create(folder, enableFakeIp: true), "EnableFakeIp");
        AssertL3Rejected(Create(folder, netstack: TunNetstack.Gvisor), "Netstack=Managed");
        AssertL3Rejected(Create(folder, ruleText: "RULE MATCH,DIRECT"), "flow routing rules");
        AssertL3Rejected(Create(folder, gvisorHelperPath: Path.Combine(folder.Root, "gvisor-helper")), "GvisorHelperPath");
        AssertL3Rejected(Create(folder, directTcp: true), "flow transports");
    }

    [Fact]
    public void LegacyOptions_StillRequireARuleSource_AndFailClosedWithGvisorHelper()
    {
        using var folder = new TempFolder();
        var noRules = new TunnelHostOptions
        {
            DnsServers = [IPAddress.Parse("192.0.2.53")],
            RelayBypassAddresses = [IPAddress.Parse("192.0.2.10")],
            Platform = new FakeTunnelPlatform(folder.JournalPath),
            JournalPath = folder.JournalPath,
        };
        ArgumentException missingRules = Assert.Throws<ArgumentException>(() => noRules.Validate());
        Assert.Contains("Either Router, RuleEngine or RuleText is required", missingRules.Message);
    }

    private static void AssertL3Rejected(TunnelHostOptions options, string expected)
    {
        ArgumentException ex = Assert.Throws<ArgumentException>(() => options.Validate());
        Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
    }
}
