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
        bool enableL3Vpn = true,
        string? ruleText = null,
        bool directTcp = false,
        bool useTransportFactory = true,
        bool allowLegacyStream = false,
        bool includeRelayFactory = true,
        L3VpnIpv6Mode ipv6Mode = L3VpnIpv6Mode.Auto,
        string l3Ipv6Address = "fd44::2",
        int l3Ipv6Prefix = 64,
        bool includeV6Bypass = false,
        bool enableIpv6 = true,
        bool requireL3Vpn = true)
    {
        return new TunnelHostOptions
        {
            EnableL3Vpn = enableL3Vpn,
            RequireL3Vpn = enableL3Vpn && requireL3Vpn,
            EnableFakeIp = enableFakeIp,
            TunnelAddress = IPAddress.Parse("10.44.0.2"),
            Ipv6TunnelAddress = IPAddress.Parse("fd44::2"),
            EnableIpv6 = enableIpv6,
            L3VpnIpv6Mode = ipv6Mode,
            L3VpnIpv6Address = IPAddress.Parse(l3Ipv6Address),
            L3VpnIpv6PrefixLength = l3Ipv6Prefix,
            AllowLegacyL3VpnStream = allowLegacyStream,
            Mtu = 1280,
            DnsServers = [IPAddress.Parse("192.0.2.53")],
            RelayBypassAddresses = includeV6Bypass
                ? [IPAddress.Parse("192.0.2.10"), IPAddress.Parse("2001:db8::10")]
                : [IPAddress.Parse("192.0.2.10")],
            RelayClientFactory = includeRelayFactory
                ? static _ => ValueTask.FromException<RelayStreamClient>(new InvalidOperationException("not used"))
                : null,
            L3VpnTransportFactory = useTransportFactory
                ? static _ => ValueTask.FromException<L3VpnDatagramSessionTransport?>(new InvalidOperationException("not used"))
                : null,
            RuleText = ruleText,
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
        Assert.Equal(L3VpnIpv6Mode.Auto, composed.L3Vpn.Client.Ipv6Mode);
        Assert.Null(composed.L3VpnConnection);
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
    public void L3VpnOptions_RejectFakeIpAndLegacyRoutingSettings()
    {
        using var folder = new TempFolder();
        AssertL3Rejected(Create(folder, enableFakeIp: true), "EnableFakeIp");
        AssertL3Rejected(Create(folder, ruleText: "RULE MATCH,DIRECT"), "flow routing rules");
        AssertL3Rejected(Create(folder, directTcp: true), "flow transports");
    }

    [Fact]
    public void LegacyOptions_StillRequireARuleSource()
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

    [Fact]
    public void L3VpnAutoMode_AcceptsLegacyFallbackPipelineConfiguration()
    {
        using var folder = new TempFolder();
        TunnelHostOptions auto = Create(folder, requireL3Vpn: false, enableFakeIp: true, enableIpv6: false, ruleText: "RULE MATCH,REJECT");
        auto.Validate();
        Assert.Throws<ArgumentException>(() => Create(folder, requireL3Vpn: false, enableFakeIp: true, enableIpv6: false).Validate());
    }

    [Fact]
    public void L3VpnOptions_RequireDatagramTransport_UnlessLegacyStreamExplicitlyEnabled()
    {
        using var folder = new TempFolder();
        AssertL3Rejected(Create(folder, useTransportFactory: false), "L3VpnTransportFactory");

        Create(folder, useTransportFactory: false, allowLegacyStream: true).Validate();

        AssertL3Rejected(Create(folder, useTransportFactory: false, allowLegacyStream: true, includeRelayFactory: false), "AllowLegacyL3VpnStream=true and RelayClientFactory");
    }

    [Fact]
    public void L3VpnOptions_ValidateIpv6ModeIdentity_AndIgnoreLegacyEnableIpv6GateForBypass()
    {
        using var folder = new TempFolder();
        Create(folder, enableIpv6: false, ipv6Mode: L3VpnIpv6Mode.Disabled, includeV6Bypass: true).Validate();

        AssertL3Rejected(Create(folder, l3Ipv6Address: "192.0.2.9"), "Ipv6");
        Assert.Throws<ArgumentOutOfRangeException>(() => Create(folder, l3Ipv6Prefix: 0).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => Create(folder, ipv6Mode: (L3VpnIpv6Mode)99).Validate());
    }

    private static void AssertL3Rejected(TunnelHostOptions options, string expected)
    {
        ArgumentException ex = Assert.Throws<ArgumentException>(() => options.Validate());
        Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
    }
}
