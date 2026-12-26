using TsubasaSharp.Carrier;

namespace TsubasaSharp.Client.Core.Tests;

public sealed class ClientPresetTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Recommended_IsOutOfBoxReady_AndRoundTripsThroughProfileStore()
    {
        ClientProfile profile = ClientPresets.Create(ClientPreset.Recommended, "vpn.example.com", 443);

        Assert.Equal("recommended-v1", profile.Name);
        Assert.Equal("TSUBASA_PASSWORD", profile.PasswordEnvironmentVariable);
        Assert.Equal(ObfsPrefix.Tls, profile.ObfsPrefix);
        Assert.Equal(CarrierSelectionMode.Auto, profile.Carrier);
        Assert.Equal(16, profile.FecGeneration);
        Assert.Equal(0, profile.FecRepairs);
        Assert.False(profile.Harq);
        Assert.False(profile.Reorder);
        Assert.Null(profile.LookName);
        Assert.False(profile.UpstreamStreams);
        Assert.Equal(ClientPreset.Recommended, ClientPresets.DefaultPreset);
        Assert.Equal("recommended", ClientPresets.ToId(ClientPreset.Recommended));

        var store = new ProfileStore(_temp.File("profiles", "recommended.json"));
        store.Save(profile);
        Assert.Equal(profile, store.Load());
    }

    [Fact]
    public void Recommended_LookReplacesOuterObfuscation_AndStaysUdpOnly()
    {
        ClientProfile look = ClientPresets.Create(ClientPreset.Recommended, "vpn.example.com", 443, lookName: "edge.example.com");

        Assert.Equal(ObfsPrefix.Off, look.ObfsPrefix);
        Assert.Equal(CarrierSelectionMode.Auto, look.Carrier);
        Assert.Equal("edge.example.com", look.LookName);
        Assert.Equal(16, look.FecGeneration);
        Assert.Equal(0, look.FecRepairs);
        look.Validate();

        ClientProfile udp = ClientPresets.Create(ClientPreset.Recommended, "vpn.example.com", 443, carrier: CarrierSelectionMode.Udp, lookName: "edge.example.com");
        Assert.Equal(CarrierSelectionMode.Udp, udp.Carrier);
        Assert.Equal(ObfsPrefix.Off, udp.ObfsPrefix);

        ClientProfileValidationException carrierError = Assert.Throws<ClientProfileValidationException>(() =>
            ClientPresets.Create(ClientPreset.Recommended, "vpn.example.com", 443, carrier: CarrierSelectionMode.FakeTcp, lookName: "edge.example.com"));
        Assert.Equal(nameof(ClientProfile.Carrier), carrierError.Field);

        ClientProfileValidationException ipError = Assert.Throws<ClientProfileValidationException>(() =>
            ClientPresets.Create(ClientPreset.Recommended, "vpn.example.com", 443, lookName: "192.0.2.7"));
        Assert.Equal(nameof(ClientProfile.LookName), ipError.Field);

        ClientProfile fakeTcp = ClientPresets.Create(ClientPreset.Recommended, "vpn.example.com", 443, carrier: CarrierSelectionMode.FakeTcp);
        Assert.Equal(CarrierSelectionMode.FakeTcp, fakeTcp.Carrier);
        Assert.Equal(ObfsPrefix.Tls, fakeTcp.ObfsPrefix);
        Assert.Null(fakeTcp.LookName);
    }

    [Fact]
    public void UpstreamCompatible_IsExplicitBaseline_AndRejectsLook()
    {
        ClientProfile baseline = ClientPresets.Create(ClientPreset.UpstreamCompatible, "127.0.0.1", 443);

        Assert.Equal(ClientProfile.Basic, baseline);
        Assert.Equal(ObfsPrefix.Off, baseline.ObfsPrefix);
        Assert.Null(baseline.LookName);
        Assert.Equal(CarrierSelectionMode.Auto, baseline.Carrier);

        ClientProfileValidationException lookError = Assert.Throws<ClientProfileValidationException>(() =>
            ClientPresets.Create(ClientPreset.UpstreamCompatible, "127.0.0.1", 443, lookName: "edge.example.com"));
        Assert.Equal(nameof(ClientProfile.LookName), lookError.Field);

        ClientProfile explicitUdp = ClientPresets.Create(ClientPreset.UpstreamCompatible, "127.0.0.1", 443, carrier: CarrierSelectionMode.Udp);
        Assert.Equal(CarrierSelectionMode.Udp, explicitUdp.Carrier);
        Assert.Equal(ObfsPrefix.Off, explicitUdp.ObfsPrefix);

        ClientProfileValidationException nameError = Assert.Throws<ClientProfileValidationException>(() =>
            ClientPresets.Create(ClientPreset.UpstreamCompatible, "127.0.0.1", 443, name: " bad "));
        Assert.Equal(nameof(ClientProfile.Name), nameError.Field);
    }

    [Fact]
    public void PresetIdsAndSettings_ValidateInputs()
    {
        Assert.True(ClientPresets.TryParse("recommended", out ClientPreset parsed));
        Assert.Equal(ClientPreset.Recommended, parsed);
        Assert.True(ClientPresets.TryParse(" RECOMMENDED ", out parsed));
        Assert.Equal(ClientPreset.Recommended, parsed);
        Assert.True(ClientPresets.TryParse("upstream-compatible", out parsed));
        Assert.Equal(ClientPreset.UpstreamCompatible, parsed);
        Assert.True(ClientPresets.TryParse("basic", out parsed));
        Assert.Equal(ClientPreset.UpstreamCompatible, parsed);
        Assert.True(ClientPresets.TryParse("Basic", out parsed));
        Assert.Equal(ClientPreset.UpstreamCompatible, parsed);
        Assert.False(ClientPresets.TryParse("legacy", out _));
        Assert.False(ClientPresets.TryParse(null, out _));

        Assert.Equal("recommended", ClientPresets.ToId(ClientPreset.Recommended));
        Assert.Equal("upstream-compatible", ClientPresets.ToId(ClientPreset.UpstreamCompatible));
        Assert.Equal("recommended-v1", ClientPresets.DefaultProfileName(ClientPreset.Recommended));
        Assert.Equal("basic-v1", ClientPresets.DefaultProfileName(ClientPreset.UpstreamCompatible));

        ClientPresetSettings settings = ClientPresets.Resolve(ClientPreset.Recommended);
        Assert.Equal(ObfsPrefix.Tls, settings.ObfsPrefix);
        Assert.Equal(CarrierSelectionMode.Auto, settings.Carrier);
        Assert.Null(settings.LookName);
        Assert.Throws<ArgumentOutOfRangeException>(() => ClientPresets.ToId((ClientPreset)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => ClientPresets.Resolve((ClientPreset)99));
        ClientProfileValidationException carrierError = Assert.Throws<ClientProfileValidationException>(() =>
            ClientPresets.Resolve(ClientPreset.Recommended, (CarrierSelectionMode)99));
        Assert.Equal(nameof(ClientProfile.Carrier), carrierError.Field);
        ClientProfileValidationException lookError = Assert.Throws<ClientProfileValidationException>(() =>
            ClientPresets.Resolve(ClientPreset.Recommended, lookName: ""));
        Assert.Equal(nameof(ClientProfile.LookName), lookError.Field);
        ClientProfileValidationException envError = Assert.Throws<ClientProfileValidationException>(() =>
            ClientPresets.Create(ClientPreset.Recommended, "127.0.0.1", 443, passwordEnvironmentVariable: "lowercase"));
        Assert.Equal(nameof(ClientProfile.PasswordEnvironmentVariable), envError.Field);
        ClientProfileValidationException portError = Assert.Throws<ClientProfileValidationException>(() =>
            ClientPresets.Create(ClientPreset.Recommended, "127.0.0.1", 0));
        Assert.Equal(nameof(ClientProfile.ServerPort), portError.Field);
    }
}
