using TsubasaSharp.App.Avalonia.Platforms.iOS;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Client.Core.Tunneling;
using TsubasaSharp.Carrier;
using Xunit;

namespace TsubasaSharp.App.iOS.Tests;

public sealed class IosTunnelLayer3MappingTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    private static ClientProfile CreateProfile() => new()
    {
        Name = "Tokyo relay",
        ServerHost = "relay.example.com",
        ServerPort = 8443,
        PasswordEnvironmentVariable = "TSUBASA_PASSWORD",
        FecGeneration = 16,
        FecRepairs = 8,
        Harq = true,
        Reorder = true,
        ObfsPrefix = ObfsPrefix.Tls,
    };

    private static ClientTunnelStatus CreateStatus(bool ipv6Enabled = true, bool active = true) => new(
        "10.111.222.1",
        30,
        ipv6Enabled ? "fd74:7375:6261::1" : null,
        ipv6Enabled ? 64 : 0,
        ipv6Enabled,
        1380,
        11,
        7,
        2200,
        5600,
        3,
        active);

    [Fact]
    public void Map_ConnectedCarriesTheAdapterStatusAndItsByteCounters()
    {
        ClientTunnelStatus tunnel = CreateStatus();

        ClientSessionSnapshot snapshot = IosTunnelSessionMapping.Map(
            IosTunnelPhase.Connected, 4, CreateProfile(), Now, Now, tunnel: tunnel);

        Assert.Same(tunnel, snapshot.TunnelStatus);
        Assert.Equal(2200, snapshot.BytesUp);
        Assert.Equal(5600, snapshot.BytesDown);
        Assert.Equal(ClientCaptureMode.Tun, snapshot.CaptureMode);
        Assert.Null(snapshot.ProxyHost);
        Assert.Null(snapshot.ProxyPort);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void Map_NonRunningPhasesDoNotPublishStaleTunnelStatusOrBytes(int phaseValue)
    {
        ClientSessionSnapshot snapshot = IosTunnelSessionMapping.Map(
            (IosTunnelPhase)phaseValue, 4, CreateProfile(), Now, Now, tunnel: CreateStatus());

        Assert.Null(snapshot.TunnelStatus);
        Assert.Equal(0, snapshot.BytesUp);
        Assert.Equal(0, snapshot.BytesDown);
    }

    [Fact]
    public void CreateConfiguration_CarriesTheNeutralLocalInterfaceAndRejectsUnsupportedProfileFeatures()
    {
        IosTunnelConfiguration configuration = IosTunnelSessionMapping.CreateConfiguration(CreateProfile(), "profile-1");

        Assert.Equal("10.111.222.1/30,fd74:7375:6261::1/64", configuration.TunAddr);
        Assert.True(configuration.Ipv6Enabled);
        Assert.Equal(1380, configuration.Mtu);
        Assert.True(configuration.Validate(out string? error), error);

        IosTunnelConfiguration withoutIpv6 = configuration with { Ipv6Enabled = false };
        TunnelInterfacePlan v4Only = withoutIpv6.CreatePlan(Array.Empty<System.Net.IPAddress>());
        Assert.False(v4Only.Ipv6Enabled);
        Assert.True(v4Only.Ipv6BlockedLocally);

        IosTunnelConfiguration noStreams = configuration with { UpstreamStreams = true };
        Assert.False(noStreams.Validate(out _));
        IosTunnelConfiguration fakeTcp = configuration with { Carrier = 1 };
        Assert.False(fakeTcp.Validate(out _));
    }
}
