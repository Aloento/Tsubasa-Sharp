using System.Net;
using System.Net.Sockets;
using TsubasaSharp.Client.Core.Tunneling;

namespace TsubasaSharp.Client.Core.Tests;

public sealed class TunnelInterfacePlannerTests
{
    private const string DualStackAddress = "10.9.0.2/24,fd09::2/64";

    private static TunnelInterfaceRequest Request(string tunAddr = DualStackAddress) => new() { TunAddr = tunAddr };

    [Fact]
    public void ParseTunAddr_ReadsIpv4AndOptionalIpv6WithoutNormalizingHostAddresses()
    {
        TunnelLocalAddresses addresses = TunnelLocalAddresses.Parse("fd09::2/64, 10.9.0.2/24");

        Assert.Equal(IPAddress.Parse("10.9.0.2"), addresses.Ipv4.Address);
        Assert.Equal(24, addresses.Ipv4.PrefixLength);
        Assert.NotNull(addresses.Ipv6);
        Assert.Equal(IPAddress.Parse("fd09::2"), addresses.Ipv6!.Value.Address);
        Assert.Equal(64, addresses.Ipv6.Value.PrefixLength);
        Assert.Equal(2, addresses.All.Count);
    }

    [Fact]
    public void ParseTunAddr_AllowsIpv4OnlyAndTheDefaultMtuStays1380()
    {
        TunnelLocalAddresses addresses = TunnelLocalAddresses.Parse("10.9.0.2/24");
        TunnelInterfacePlan plan = TunnelInterfacePlanner.Create(Request("10.9.0.2/24"));

        Assert.Null(addresses.Ipv6);
        Assert.Equal(1380, TunnelInterfacePlanner.DefaultMtu);
        Assert.Equal(1380, plan.Mtu);
        Assert.False(plan.Ipv6Enabled);
        Assert.True(plan.Ipv6BlockedLocally);
        Assert.Null(plan.Ipv6Address);
    }

    [Theory]
    [InlineData("10.9.0.2")]
    [InlineData("fd09::2/64")]
    [InlineData("10.9.0.2/24,10.9.0.3/24")]
    [InlineData("10.9.0.2/24,fd09::2/64,fd09::3/64")]
    [InlineData("10.9.0.2/33")]
    [InlineData("10.9.0.2/24,fd09::2/129")]
    [InlineData("10.9.0.2/-1")]
    [InlineData("10.9.0.2/24,")]
    [InlineData("not-an-address/24")]
    public void ParseTunAddr_RejectsMalformedOrDuplicateFamilies(string input)
    {
        Assert.Throws<FormatException>(() => TunnelLocalAddresses.Parse(input));
    }

    [Fact]
    public void ParseTunAddr_RejectsEmptyInput()
    {
        Assert.Throws<ArgumentException>(() => TunnelLocalAddresses.Parse(""));
    }

    [Fact]
    public void Create_DualStackFullTunnelPlanUsesLocalRoutesOnly()
    {
        TunnelInterfacePlan plan = TunnelInterfacePlanner.Create(Request());

        Assert.True(plan.Ipv6Enabled);
        Assert.False(plan.Ipv6BlockedLocally);
        Assert.Null(plan.Ipv6BlockAddress);
        Assert.Equal(IPAddress.Parse("10.9.0.2"), plan.Ipv4Address.Address);
        Assert.Equal(24, plan.Ipv4Address.PrefixLength);
        Assert.Equal(IPAddress.Parse("fd09::2"), plan.Ipv6Address!.Value.Address);
        Assert.Equal(64, plan.Ipv6Address.Value.PrefixLength);
        Assert.Contains(TunnelCidr.Parse("0.0.0.0/0"), plan.IncludedRoutes);
        Assert.Contains(TunnelCidr.Parse("::/1"), plan.IncludedRoutes);
        Assert.Contains(TunnelCidr.Parse("8000::/1"), plan.IncludedRoutes);
        Assert.Contains(TunnelCidr.Parse("10.9.0.0/24"), plan.IncludedRoutes);
        Assert.Contains(TunnelCidr.Parse("fd09::/64"), plan.IncludedRoutes);
        Assert.Contains(TunnelCidr.Parse("10.9.0.2/32"), plan.InnerAddresses);
        Assert.Contains(TunnelCidr.Parse("fd09::2/128"), plan.InnerAddresses);
        Assert.Empty(plan.ExcludedRoutes);
        Assert.Empty(plan.DnsServers);
    }

    [Fact]
    public void Create_LocalIpv6DisabledUsesDropAddressAndOnlyV4Dns()
    {
        var request = Request() with
        {
            Ipv6Enabled = false,
            DnsServers = new[] { IPAddress.Parse("10.9.0.53"), IPAddress.Parse("fd09::53") },
        };

        TunnelInterfacePlan plan = TunnelInterfacePlanner.Create(request);

        Assert.False(plan.Ipv6Enabled);
        Assert.True(plan.Ipv6BlockedLocally);
        Assert.Null(plan.Ipv6Address);
        Assert.Equal(new TunnelIpAssignment(TunnelInterfacePlanner.Ipv6BlockAddress, 64), plan.Ipv6BlockAddress);
        Assert.Contains(TunnelCidr.Parse("0.0.0.0/0"), plan.IncludedRoutes);
        Assert.DoesNotContain(TunnelCidr.Parse("fd09::/64"), plan.IncludedRoutes);
        Assert.DoesNotContain(TunnelCidr.Parse("::/0"), plan.IncludedRoutes);
        Assert.DoesNotContain(plan.IncludedRoutes, route => route.AddressFamily == AddressFamily.InterNetworkV6 && route == TunnelCidr.Parse("fd09::/64"));
        Assert.Contains(TunnelCidr.Parse("::/1"), plan.IncludedRoutes);
        Assert.Contains(TunnelCidr.Parse("8000::/1"), plan.IncludedRoutes);
        Assert.Equal(new[] { IPAddress.Parse("10.9.0.53") }, plan.DnsServers);
        Assert.Equal(new[] { TunnelCidr.Parse("10.9.0.2/32") }, plan.InnerAddresses);
    }

    [Fact]
    public void Create_EnabledWithoutConfiguredIpv6AddressFailsClosedLocally()
    {
        TunnelInterfacePlan plan = TunnelInterfacePlanner.Create(Request("10.9.0.2/24"));

        Assert.False(plan.Ipv6Enabled);
        Assert.True(plan.Ipv6BlockedLocally);
        Assert.NotNull(plan.Ipv6BlockAddress);
        Assert.Null(plan.Ipv6Address);
        Assert.Contains(TunnelCidr.Parse("::/1"), plan.IncludedRoutes);
        Assert.Contains(TunnelCidr.Parse("8000::/1"), plan.IncludedRoutes);
    }

    [Fact]
    public void Create_ExplicitRoutesReplaceDefaultsAndIncludeConnectedSubnets()
    {
        var request = Request() with
        {
            Routes = new[]
            {
                TunnelCidr.Create(IPAddress.Parse("10.1.2.3"), 16),
                TunnelCidr.Parse("2001:db8::/32"),
            },
        };

        TunnelInterfacePlan plan = TunnelInterfacePlanner.Create(request);

        Assert.Contains(TunnelCidr.Parse("10.1.0.0/16"), plan.IncludedRoutes);
        Assert.Contains(TunnelCidr.Parse("2001:db8::/32"), plan.IncludedRoutes);
        Assert.Contains(TunnelCidr.Parse("10.9.0.0/24"), plan.IncludedRoutes);
        Assert.Contains(TunnelCidr.Parse("fd09::/64"), plan.IncludedRoutes);
        Assert.DoesNotContain(TunnelCidr.Parse("0.0.0.0/0"), plan.IncludedRoutes);
        Assert.DoesNotContain(TunnelCidr.Parse("::/1"), plan.IncludedRoutes);
        Assert.DoesNotContain(TunnelCidr.Parse("8000::/1"), plan.IncludedRoutes);
    }

    [Fact]
    public void Create_ExplicitIpv4OnlyRoutesBlockOtherIpv6WhenIpv6IsEnabled()
    {
        var request = Request() with { Routes = new[] { TunnelCidr.Parse("10.1.0.0/16") } };

        TunnelInterfacePlan plan = TunnelInterfacePlanner.Create(request);

        Assert.True(plan.Ipv6Enabled);
        Assert.Contains(TunnelCidr.Parse("::/1"), plan.IncludedRoutes);
        Assert.Contains(TunnelCidr.Parse("8000::/1"), plan.IncludedRoutes);
        Assert.Contains(TunnelCidr.Parse("fd09::/64"), plan.IncludedRoutes);
        Assert.DoesNotContain(TunnelCidr.Parse("0.0.0.0/0"), plan.IncludedRoutes);
    }

    [Fact]
    public void Create_ExcludedRoutesAndServerAddressesNormalizeAndDeduplicate()
    {
        var request = Request() with
        {
            ExcludedRoutes = new[]
            {
                TunnelCidr.Create(IPAddress.Parse("192.168.1.5"), 24),
                TunnelCidr.Parse("2001:db8:1::1/48"),
            },
            ServerAddresses = new[]
            {
                IPAddress.Parse("192.168.1.5"),
                IPAddress.Parse("192.168.1.5"),
                IPAddress.Parse("2001:db8:1::9"),
            },
        };

        TunnelInterfacePlan plan = TunnelInterfacePlanner.Create(request);

        Assert.Equal(4, plan.ExcludedRoutes.Count);
        Assert.Contains(TunnelCidr.Parse("192.168.1.0/24"), plan.ExcludedRoutes);
        Assert.Contains(TunnelCidr.Parse("2001:db8:1::/48"), plan.ExcludedRoutes);
        Assert.Contains(TunnelCidr.Parse("192.168.1.5/32"), plan.ExcludedRoutes);
        Assert.Contains(TunnelCidr.Parse("2001:db8:1::9/128"), plan.ExcludedRoutes);
    }

    [Fact]
    public void Create_DisabledIpv6StillKeepsServerHostExclusionsAndDropRoutes()
    {
        var request = Request() with
        {
            Ipv6Enabled = false,
            Routes = new[] { TunnelCidr.Parse("10.1.0.0/16") },
            ServerAddresses = new[] { IPAddress.Parse("2001:db8::10") },
        };

        TunnelInterfacePlan plan = TunnelInterfacePlanner.Create(request);

        Assert.Contains(TunnelCidr.Parse("::/1"), plan.IncludedRoutes);
        Assert.Contains(TunnelCidr.Parse("8000::/1"), plan.IncludedRoutes);
        Assert.DoesNotContain(TunnelCidr.Parse("fd09::/64"), plan.IncludedRoutes);
        Assert.DoesNotContain(TunnelCidr.Parse("0.0.0.0/0"), plan.IncludedRoutes);
        Assert.Contains(TunnelCidr.Parse("2001:db8::10/128"), plan.ExcludedRoutes);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    public void Create_RejectsOutOfRangeMtu(int mtu)
    {
        TunnelInterfaceRequest request = Request() with { TunMtu = mtu };
        Assert.Throws<ArgumentOutOfRangeException>(() => TunnelInterfacePlanner.Create(request));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1380)]
    [InlineData(65535)]
    public void Create_AcceptsMtuRange(int mtu)
    {
        TunnelInterfacePlan plan = TunnelInterfacePlanner.Create(Request() with { TunMtu = mtu });
        Assert.Equal(mtu, plan.Mtu);
    }

    [Fact]
    public void TunnelCidr_ParsesAndNormalizesHostBits()
    {
        TunnelCidr v4 = TunnelCidr.Parse("10.1.2.3/16");
        TunnelCidr v6 = TunnelCidr.Parse("2001:db8:1234::5/48");

        Assert.Equal(IPAddress.Parse("10.1.0.0"), v4.Address);
        Assert.Equal(16, v4.PrefixLength);
        Assert.Equal(IPAddress.Parse("2001:db8:1234::"), v6.Address);
        Assert.Equal(48, v6.PrefixLength);
        Assert.True(v4.Contains(IPAddress.Parse("10.1.200.3")));
        Assert.False(v4.Contains(IPAddress.Parse("10.2.0.1")));
        Assert.False(v4.Contains(IPAddress.Parse("fd09::1")));
        Assert.Equal("10.1.0.0/16", v4.ToString());
        Assert.False(TunnelCidr.TryParse("10.1.0.0/33", out _));
        Assert.False(TunnelCidr.TryParse("not-a-prefix", out _));
    }

    [Fact]
    public void ToClientStatus_MapsLocalInterfaceCountersAndIpv6Policy()
    {
        TunnelInterfacePlan plan = TunnelInterfacePlanner.Create(Request());
        var counters = new TunnelPacketCounters(
            PacketsToTunnel: 7,
            PacketsFromTunnel: 8,
            BytesToTunnel: 700,
            BytesFromTunnel: 900,
            LocalDrops: 3);

        ClientTunnelStatus status = plan.ToClientStatus(counters, active: true);

        Assert.Equal("10.9.0.2", status.Ipv4Address);
        Assert.Equal(24, status.Ipv4PrefixLength);
        Assert.Equal("fd09::2", status.Ipv6Address);
        Assert.Equal(64, status.Ipv6PrefixLength);
        Assert.True(status.Ipv6Enabled);
        Assert.True(status.Ipv6Active);
        Assert.False(status.Ipv6BlockedLocally);
        Assert.Equal(1380, status.Mtu);
        Assert.Equal(7, status.PacketsToTunnel);
        Assert.Equal(8, status.PacketsFromTunnel);
        Assert.Equal(700, status.BytesToTunnel);
        Assert.Equal(900, status.BytesFromTunnel);
        Assert.Equal(3, status.LocalDrops);
        Assert.True(status.Active);
    }

    [Fact]
    public void ToClientStatus_DisabledIpv6ReportsNoAddressAndZeroPrefix()
    {
        TunnelInterfacePlan plan = TunnelInterfacePlanner.Create(Request() with { Ipv6Enabled = false });

        ClientTunnelStatus status = plan.ToClientStatus(default, active: false);

        Assert.False(status.Ipv6Enabled);
        Assert.False(status.Ipv6Active);
        Assert.True(status.Ipv6BlockedLocally);
        Assert.Null(status.Ipv6Address);
        Assert.Equal(0, status.Ipv6PrefixLength);
        Assert.False(status.Active);
    }

    [Fact]
    public void ToClientStatus_RejectsNegativeCounters()
    {
        TunnelInterfacePlan plan = TunnelInterfacePlanner.Create(Request());
        Assert.Throws<ArgumentOutOfRangeException>(() => plan.ToClientStatus(new TunnelPacketCounters(LocalDrops: -1), active: true));
    }
}
