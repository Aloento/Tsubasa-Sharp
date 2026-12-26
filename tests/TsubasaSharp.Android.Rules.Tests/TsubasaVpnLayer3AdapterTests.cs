using System.Net;
using System.Net.Sockets;
using System.Text;
using TsubasaSharp.App.Avalonia.Platforms.Android;
using TsubasaSharp.Carrier;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Client.Core.Tunneling;
using Xunit;

namespace TsubasaSharp.Android.Rules.Tests;

public sealed class TsubasaVpnLayer3AdapterTests
{
    private static readonly IPAddress Relay = IPAddress.Parse("198.51.100.7");
    private static readonly byte[] Key = Enumerable.Range(0, 32).Select(static value => (byte)value).ToArray();

    private static TsubasaVpnOptions Options(bool ipv6 = true, int mtu = 1380) => new()
    {
        SessionName = "Tsubasa-Sharp",
        Ipv4Address = IPAddress.Parse(TsubasaVpnOptions.DefaultIpv4Address),
        Ipv4PrefixLength = TsubasaVpnOptions.DefaultIpv4PrefixLength,
        Ipv6Address = IPAddress.Parse(TsubasaVpnOptions.DefaultIpv6Address),
        Ipv6PrefixLength = TsubasaVpnOptions.DefaultIpv6PrefixLength,
        EnableIpv6 = ipv6,
        Mtu = mtu,
    };

    [Fact]
    public void Defaults_PlanDualStackRawIpTunnel()
    {
        TsubasaVpnOptions options = Options();
        options.Validate();
        TunnelInterfacePlan plan = TsubasaVpnTunnelPlanner.Create(options, [Relay]);

        Assert.True(plan.Ipv6Enabled);
        Assert.False(plan.Ipv6BlockedLocally);
        Assert.Equal(TsubasaVpnOptions.DefaultIpv4Address + "/30", plan.Ipv4Address.ToString());
        Assert.Equal(TsubasaVpnOptions.DefaultIpv6Address + "/64", plan.Ipv6Address.ToString());
        Assert.Null(plan.Ipv6BlockAddress);
        Assert.Equal(1380, plan.Mtu);
        Assert.Contains(TunnelCidr.Parse("0.0.0.0/0"), plan.IncludedRoutes);
        Assert.Contains(TunnelCidr.Parse("::/1"), plan.IncludedRoutes);
        Assert.Contains(TunnelCidr.Parse("8000::/1"), plan.IncludedRoutes);
        Assert.Contains(TunnelCidr.Parse("198.51.100.7/32"), plan.ExcludedRoutes);
        Assert.Empty(plan.DnsServers);
        Assert.Equal(new[] { "10.111.222.1/32", "fd74:7375:6261::1/128" }, plan.InnerAddresses.Select(static prefix => prefix.ToString()));
    }

    [Fact]
    public void DisabledIpv6_PlansOnlyLocalDropCaptureAndNoIpv6InnerAddress()
    {
        TsubasaVpnOptions options = Options(ipv6: false);
        TunnelInterfacePlan plan = TsubasaVpnTunnelPlanner.Create(options, [Relay]);

        Assert.False(plan.Ipv6Enabled);
        Assert.True(plan.Ipv6BlockedLocally);
        Assert.Null(plan.Ipv6Address);
        Assert.Equal("fd00::1/64", plan.Ipv6BlockAddress.ToString());
        Assert.Contains(TunnelCidr.Parse("::/1"), plan.IncludedRoutes);
        Assert.Contains(TunnelCidr.Parse("8000::/1"), plan.IncludedRoutes);
        Assert.Equal(new[] { "10.111.222.1/32" }, plan.InnerAddresses.Select(static prefix => prefix.ToString()));
        ClientTunnelStatus status = plan.ToClientStatus(default, active: true);
        Assert.False(status.Ipv6Enabled);
        Assert.True(status.Ipv6BlockedLocally);
        Assert.Null(status.Ipv6Address);
        Assert.Equal(0, status.Ipv6PrefixLength);
    }

    [Fact]
    public void ClientOptions_AreUdpOnlyWithHostPrefixesAndServerPort()
    {
        TunnelInterfacePlan plan = TsubasaVpnTunnelPlanner.Create(Options(), [Relay]);
        RawIpTunnelClientOptions client = TsubasaVpnTunnelPlanner.CreateClientOptions(plan, Relay, 8443, Key);

        Assert.Equal(RawIpTunnelTransport.Udp, client.Transport);
        Assert.Equal(1380, client.TunMtu);
        Assert.Equal(32, client.Psk.Length);
        Assert.Equal(new IPEndPoint(Relay, 8443), Assert.Single(client.Servers));
        Assert.Equal(plan.InnerAddresses, client.InnerAddresses);
        Assert.Throws<TsubasaVpnConfigurationException>(() => TsubasaVpnTunnelPlanner.CreateClientOptions(plan, Relay, 8443, Key.AsSpan(0, 16).ToArray()));
    }

    [Fact]
    public void Profile_RejectsUnsupportedCarriersAndUpstreamStreams()
    {
        TsubasaVpnTunnelPlanner.ValidateProfile(ClientProfile.Basic with { Carrier = CarrierSelectionMode.Udp });
        TsubasaVpnTunnelPlanner.ValidateProfile(ClientProfile.Basic with { Carrier = CarrierSelectionMode.Auto });
        Assert.Throws<TsubasaVpnConfigurationException>(() => TsubasaVpnTunnelPlanner.ValidateProfile(
            ClientProfile.Basic with { Carrier = CarrierSelectionMode.FakeTcp }));
        Assert.Throws<TsubasaVpnConfigurationException>(() => TsubasaVpnTunnelPlanner.ValidateProfile(
            ClientProfile.Basic with { UpstreamStreams = true }));
    }

    [Fact]
    public void PacketPolicy_DropsIpv6WhenLocallyDisabledAndRejectsNonIpPackets()
    {
        TunnelInterfacePlan enabled = TsubasaVpnTunnelPlanner.Create(Options(), [Relay]);
        TunnelInterfacePlan blocked = TsubasaVpnTunnelPlanner.Create(Options(ipv6: false), [Relay]);
        byte[] v4 = new byte[20];
        v4[0] = 0x45;
        byte[] v6 = new byte[40];
        v6[0] = 0x60;

        Assert.True(TsubasaVpnTunnelPlanner.ShouldForwardPacket(enabled, v4));
        Assert.True(TsubasaVpnTunnelPlanner.ShouldForwardPacket(enabled, v6));
        Assert.True(TsubasaVpnTunnelPlanner.ShouldForwardPacket(blocked, v4));
        Assert.False(TsubasaVpnTunnelPlanner.ShouldForwardPacket(blocked, v6));
        Assert.False(TsubasaVpnTunnelPlanner.ShouldForwardPacket(enabled, new byte[] { 0x50, 0, 0 }));
        Assert.False(TsubasaVpnTunnelPlanner.ShouldForwardPacket(enabled, v4.AsSpan(0, 19)));
        Assert.False(TsubasaVpnTunnelPlanner.ShouldForwardPacket(enabled, v6.AsSpan(0, 39)));
        Assert.False(TsubasaVpnTunnelPlanner.ShouldForwardPacket(enabled, ReadOnlySpan<byte>.Empty));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    [InlineData(-1)]
    public void Options_RejectMtuOutsideNeutralPlannerRange(int mtu)
    {
        TsubasaVpnOptions options = Options(mtu: mtu);
        Assert.Throws<TsubasaVpnConfigurationException>(options.Validate);
    }

    [Fact]
    public void Options_RejectInvalidPrefixAddressAndOverlappingPackageLists()
    {
        Assert.Throws<TsubasaVpnConfigurationException>(() => WithPrefix(Options(), 33).Validate());
        Assert.Throws<TsubasaVpnConfigurationException>(() => WithV6Prefix(Options(), 129).Validate());
        Assert.Throws<TsubasaVpnConfigurationException>(() => WithV4(Options(), IPAddress.Parse("224.0.0.1")).Validate());
        Assert.Throws<TsubasaVpnConfigurationException>(() =>
            new TsubasaVpnOptions { SessionName="T", Ipv4Address=IPAddress.Loopback, Ipv4PrefixLength=32, Mtu=1380 }.Validate());
        Assert.Throws<TsubasaVpnConfigurationException>(() =>
            new TsubasaVpnOptions { SessionName="T", Ipv4Address=IPAddress.Parse("10.0.0.1"), Ipv4PrefixLength=30, Mtu=1380,
                AllowedPackages=["com.example.one"], DisallowedPackages=["com.example.two"] }.Validate());
    }

    [Fact]
    public void SessionMapping_PropagatesTunnelStatusAndBytesOnlyWhileRunning()
    {
        TunnelInterfacePlan plan = TsubasaVpnTunnelPlanner.Create(Options(ipv6: false), [Relay]);
        var counters = new TunnelPacketCounters(7, 9, 700, 900, 2);
        ClientTunnelStatus tunnel = plan.ToClientStatus(counters, active: true);
        DateTimeOffset now = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var running = new TsubasaVpnStatus(TsubasaVpnState.Running, TsubasaVpnIssue.None, null) { TunnelStatus = tunnel };

        ClientSessionSnapshot snapshot = TsubasaVpnSessionMapping.Map(running, 4, ClientProfile.Basic, now, now);

        Assert.Same(tunnel, snapshot.TunnelStatus);
        Assert.Equal(700, snapshot.BytesUp);
        Assert.Equal(900, snapshot.BytesDown);
        Assert.True(snapshot.TunnelStatus!.Ipv6BlockedLocally);
        Assert.Equal("10.111.222.1", snapshot.TunnelStatus.Ipv4Address);
        Assert.Equal(2, snapshot.TunnelStatus.LocalDrops);

        var stopping = new TsubasaVpnStatus(TsubasaVpnState.Stopping, TsubasaVpnIssue.None, null) { TunnelStatus = tunnel };
        ClientSessionSnapshot stoppedSnapshot = TsubasaVpnSessionMapping.Map(stopping, 5, ClientProfile.Basic, now, null);
        Assert.Null(stoppedSnapshot.TunnelStatus);
        Assert.Equal(0, stoppedSnapshot.BytesUp);
        Assert.Equal(0, stoppedSnapshot.BytesDown);
    }

    private static TsubasaVpnOptions WithPrefix(TsubasaVpnOptions value, int prefix) => new()
    {
        SessionName = value.SessionName, Ipv4Address = value.Ipv4Address, Ipv4PrefixLength = prefix,
        Ipv6Address = value.Ipv6Address, Ipv6PrefixLength = value.Ipv6PrefixLength, EnableIpv6 = value.EnableIpv6, Mtu = value.Mtu,
    };

    private static TsubasaVpnOptions WithV6Prefix(TsubasaVpnOptions value, int prefix) => new()
    {
        SessionName = value.SessionName, Ipv4Address = value.Ipv4Address, Ipv4PrefixLength = value.Ipv4PrefixLength,
        Ipv6Address = value.Ipv6Address, Ipv6PrefixLength = prefix, EnableIpv6 = value.EnableIpv6, Mtu = value.Mtu,
    };

    private static TsubasaVpnOptions WithV4(TsubasaVpnOptions value, IPAddress address) => new()
    {
        SessionName = value.SessionName, Ipv4Address = address, Ipv4PrefixLength = value.Ipv4PrefixLength,
        Ipv6Address = value.Ipv6Address, Ipv6PrefixLength = value.Ipv6PrefixLength, EnableIpv6 = value.EnableIpv6, Mtu = value.Mtu,
    };
}
