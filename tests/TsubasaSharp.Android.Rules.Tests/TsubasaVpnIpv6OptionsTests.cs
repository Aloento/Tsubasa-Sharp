using System.Net;
using TsubasaSharp.App.Avalonia.Platforms.Android;
using Xunit;

namespace TsubasaSharp.Android.Rules.Tests;

public sealed class TsubasaVpnIpv6OptionsTests
{
    private const string Group = "GROUP g type=manual nodes=relay selected=relay\n";

    private static TsubasaVpnOptions CreateOptions(Action<OptionsBuilder>? configure = null)
    {
        var builder = new OptionsBuilder();
        configure?.Invoke(builder);
        return builder.Build();
    }

    private sealed class OptionsBuilder
    {
        public bool EnableIpv6 { get; set; } = TsubasaVpnOptions.DefaultEnableIpv6;
        public IPAddress Ipv6Address { get; set; } = IPAddress.Parse(TsubasaVpnOptions.DefaultIpv6Address);
        public int Ipv6PrefixLength { get; set; } = TsubasaVpnOptions.DefaultIpv6PrefixLength;
        public IReadOnlyList<TsubasaVpnRoute> Ipv6Routes { get; set; } = TsubasaVpnOptions.DefaultIpv6Routes.Split(',').Select(ParseRoute).ToArray();
        public IReadOnlyList<IPAddress> DnsServers { get; set; } = TsubasaVpnOptions.DefaultDnsServers.Split(',').Select(IPAddress.Parse).ToArray();
        public string RoutingRules { get; set; } = TsubasaVpnOptions.DefaultRoutingRules;

        public TsubasaVpnOptions Build() => new()
        {
            SessionName = "Tsubasa-Sharp",
            Ipv4Address = IPAddress.Parse(TsubasaVpnOptions.DefaultIpv4Address),
            Ipv4PrefixLength = TsubasaVpnOptions.DefaultIpv4PrefixLength,
            Routes = [TsubasaVpnRoute.DefaultRoute],
            DnsServers = DnsServers,
            Mtu = TsubasaVpnOptions.DefaultMtu,
            BlockingIo = false,
            EnableIpv6 = EnableIpv6,
            Ipv6Address = Ipv6Address,
            Ipv6PrefixLength = Ipv6PrefixLength,
            Ipv6Routes = Ipv6Routes,
            RoutingRules = RoutingRules,
        };
    }

    private static TsubasaVpnRoute ParseRoute(string text)
    {
        Assert.True(TsubasaVpnRoute.TryParse(text, out TsubasaVpnRoute route, out string error), error);
        return route;
    }

    [Fact]
    public void Options_Defaults_ValidateWithIpv6EnabledAndDualStackDns()
    {
        TsubasaVpnOptions options = CreateOptions();

        Assert.True(options.EnableIpv6);
        Assert.Equal(TsubasaVpnOptions.DefaultIpv6Address, options.Ipv6Address.ToString());
        Assert.Equal(2, options.Ipv6Routes.Count);
        Assert.Contains(options.DnsServers, static address => address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
        Assert.Contains(options.DnsServers, static address => address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6);
        Assert.Contains("::/1", TsubasaVpnOptions.DefaultIpv6Routes, StringComparison.Ordinal);
        Assert.Contains("8000::/1", TsubasaVpnOptions.DefaultIpv6Routes, StringComparison.Ordinal);
        options.Validate();
    }

    [Fact]
    public void TunnelPeers_AreComputedForBothAddressFamilies()
    {
        TsubasaVpnOptions options = CreateOptions();

        Assert.True(options.TryGetTunnelPeerAddress(out IPAddress? ipv4Peer));
        Assert.Equal(IPAddress.Parse("10.111.222.2"), ipv4Peer);
        Assert.True(options.TryGetIpv6TunnelPeerAddress(out IPAddress? ipv6Peer));
        Assert.Equal(IPAddress.Parse("fd74:7375:6261::2"), ipv6Peer);

        TsubasaVpnOptions narrow = CreateOptions(builder =>
        {
            builder.Ipv6Address = IPAddress.Parse("fd00::1");
            builder.Ipv6PrefixLength = 126;
        });
        Assert.True(narrow.TryGetIpv6TunnelPeerAddress(out IPAddress? narrowPeer));
        Assert.Equal(IPAddress.Parse("fd00::2"), narrowPeer);

        TsubasaVpnOptions networkAddress = CreateOptions(builder =>
        {
            builder.Ipv6Address = IPAddress.Parse("fd00::");
            builder.Ipv6PrefixLength = 64;
        });
        Assert.False(networkAddress.TryGetIpv6TunnelPeerAddress(out _));

        TsubasaVpnOptions tooNarrow = CreateOptions(builder =>
        {
            builder.Ipv6Address = IPAddress.Parse("fd00::1");
            builder.Ipv6PrefixLength = 127;
        });
        Assert.False(tooNarrow.TryGetIpv6TunnelPeerAddress(out _));
    }

    [Fact]
    public void Route_TryParse_SupportsCanonicalIpv6NetworksAndPrefixContains()
    {
        Assert.True(TsubasaVpnRoute.TryParse("::/1", out TsubasaVpnRoute lower, out _));
        Assert.Equal(IPAddress.IPv6Any, lower.NetworkAddress);
        Assert.Equal(1, lower.PrefixLength);
        Assert.True(lower.Contains(IPAddress.Parse("2001:db8::1")));
        Assert.False(lower.Contains(IPAddress.Parse("8000::1")));
        Assert.False(lower.Contains(IPAddress.Parse("192.0.2.1")));

        Assert.True(TsubasaVpnRoute.TryParse("8000::/1", out TsubasaVpnRoute upper, out _));
        Assert.True(upper.Contains(IPAddress.Parse("ffff::1")));
        Assert.False(upper.Contains(IPAddress.Parse("2001:db8::1")));

        Assert.True(TsubasaVpnRoute.TryParse("fd74:7375:6261::/64", out TsubasaVpnRoute ula, out _));
        Assert.True(ula.Contains(IPAddress.Parse("fd74:7375:6261::2")));
        Assert.False(ula.Contains(IPAddress.Parse("fd74:7375:6262::2")));

        Assert.False(TsubasaVpnRoute.TryParse("fd74:7375:6261::1/64", out _, out string hostBitsError));
        Assert.Contains("host bits", hostBitsError, StringComparison.Ordinal);
        Assert.False(TsubasaVpnRoute.TryParse("2001:db8::/129", out _, out _));
        Assert.False(TsubasaVpnRoute.TryParse("fe80::1/64", out _, out _));
        Assert.False(TsubasaVpnRoute.TryParse("not-a-cidr", out _, out _));
    }

    [Fact]
    public void Options_Validate_AcceptsIpv6LiteralDnsAndRejectsUnusableValues()
    {
        TsubasaVpnOptions configured = CreateOptions(builder =>
        {
            builder.DnsServers = [IPAddress.Parse("1.1.1.1"), IPAddress.Parse("2606:4700:4700::1111")];
            builder.Ipv6Routes = [ParseRoute("2001:db8::/32")];
        });
        configured.Validate();

        TsubasaVpnOptions invalidAddress = CreateOptions(builder => builder.Ipv6Address = IPAddress.Parse("fe80::1"));
        Assert.Contains("IPv6 address", Assert.Throws<TsubasaVpnConfigurationException>(invalidAddress.Validate).Message, StringComparison.Ordinal);

        TsubasaVpnOptions invalidRoute = CreateOptions(builder => builder.Ipv6Routes = [new TsubasaVpnRoute(IPAddress.Parse("fd00::1"), 64)]);
        Assert.Contains("canonical IPv6 network", Assert.Throws<TsubasaVpnConfigurationException>(invalidRoute.Validate).Message, StringComparison.Ordinal);

        TsubasaVpnOptions invalidDns = CreateOptions(builder => builder.DnsServers = [IPAddress.Parse("::1")]);
        Assert.Contains("DNS server", Assert.Throws<TsubasaVpnConfigurationException>(invalidDns.Validate).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RealAddressFlowGuard_RefusesDomainProxyBeforeRejectMatchOnly()
    {
        TsubasaVpnRoutingPlan conflicting = TsubasaVpnRoutingRules.Compile(Group +
            "RULE DOMAIN,only.test,PROXY(g)\nRULE MATCH,REJECT");
        TsubasaVpnConfigurationException guard = Assert.Throws<TsubasaVpnConfigurationException>(
            () => TsubasaVpnRoutingRules.ValidateRealAddressFlows(conflicting));
        Assert.Contains("MATCH,PROXY", guard.Message, StringComparison.Ordinal);
        Assert.Contains("EnableIpv6=false", guard.Message, StringComparison.Ordinal);

        TsubasaVpnOptions dualStackConflict = CreateOptions(builder =>
            builder.RoutingRules = Group + "RULE DOMAIN,only.test,PROXY(g)\nRULE MATCH,REJECT");
        Assert.Contains("EnableIpv6=false", Assert.Throws<TsubasaVpnConfigurationException>(dualStackConflict.Validate).Message, StringComparison.Ordinal);

        TsubasaVpnOptions legacyIpv4 = CreateOptions(builder =>
        {
            builder.EnableIpv6 = false;
            builder.RoutingRules = Group + "RULE DOMAIN,only.test,PROXY(g)\nRULE MATCH,REJECT";
        });
        legacyIpv4.Validate();

        TsubasaVpnRoutingPlan rejectOnly = TsubasaVpnRoutingRules.Compile(Group +
            "RULE DOMAIN-SUFFIX,blocked.test,REJECT\nRULE MATCH,REJECT");
        TsubasaVpnRoutingRules.ValidateRealAddressFlows(rejectOnly);

        TsubasaVpnRoutingPlan proxyMatch = TsubasaVpnRoutingRules.Compile(Group +
            "RULE DOMAIN,only.test,PROXY(g)\nRULE MATCH,PROXY(g)");
        TsubasaVpnRoutingRules.ValidateRealAddressFlows(proxyMatch);
    }
}