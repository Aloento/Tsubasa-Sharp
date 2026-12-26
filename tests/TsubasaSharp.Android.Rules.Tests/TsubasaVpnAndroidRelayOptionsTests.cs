using TsubasaSharp.App.Avalonia.Platforms.Android;
using TsubasaSharp.Carrier;
using TsubasaSharp.Client.Core;
using Xunit;

namespace TsubasaSharp.Android.Rules.Tests;

public sealed class TsubasaVpnAndroidRelayOptionsTests
{
    private static ClientProfile CreateProfile() => new()
    {
        Name = "android relay",
        ServerHost = "127.0.0.1",
        ServerPort = 42000,
        PasswordEnvironmentVariable = "TSUBASA_PASSWORD",
        ObfsPrefix = ObfsPrefix.Off,
        FecGeneration = 16,
        FecRepairs = 0,
        Harq = false,
        Reorder = false,
    };

    [Fact]
    public void Create_ForwardsUpstreamStreamsAndLookName()
    {
        ClientProfile profile = CreateProfile() with
        {
            Carrier = CarrierSelectionMode.Udp,
            UpstreamStreams = true,
            LookName = "www.example.test",
        };

        var options = TsubasaVpnAndroidRelayOptions.Create(profile);

        Assert.Equal(CarrierSelectionMode.Udp, options.Carrier);
        Assert.True(options.UseUpstreamStreams);
        Assert.Equal("www.example.test", options.LookName);
    }

    [Fact]
    public void Create_DefaultsMatchLegacyProfileAndAutoStaysOnUdpShim()
    {
        var options = TsubasaVpnAndroidRelayOptions.Create(CreateProfile());

        Assert.Equal(CarrierSelectionMode.Udp, options.Carrier);
        Assert.False(options.UseUpstreamStreams);
        Assert.Null(options.LookName);
    }

    [Fact]
    public void Create_ExplicitFakeTcpFailsInsteadOfUsingAuto()
    {
        ClientProfile profile = CreateProfile() with { Carrier = CarrierSelectionMode.FakeTcp };

        TsubasaVpnConfigurationException exception = Assert.Throws<TsubasaVpnConfigurationException>(() => TsubasaVpnAndroidRelayOptions.Create(profile));

        Assert.Contains("fake-TCP", exception.Message);
    }
}
