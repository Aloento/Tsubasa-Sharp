namespace TsubasaSharp.Share.Tests;

public sealed class SharePresetTests
{
    private const string TestPassphrase = "preset-test-password-0123456789abcdef";

    [Fact]
    public void Recommended_RoundTripsUriAndSecretFreeExport()
    {
        ShareProfile share = SharePresets.Create(ClientPreset.Recommended, "VPN.Example.com", 443, TestPassphrase);

        Assert.Equal("vpn.example.com", share.ServerHost);
        Assert.Equal("recommended-v1", share.Name);
        Assert.Equal(ObfsPrefix.Tls, share.ObfsPrefix);
        Assert.Equal(CarrierSelectionMode.Auto, share.Carrier);
        Assert.Equal(16, share.FecGeneration);
        Assert.Equal(0, share.FecRepairs);
        Assert.False(share.Harq);
        Assert.False(share.Reorder);
        Assert.False(share.UpstreamStreams);
        Assert.Null(share.LookName);
        Assert.Equal(ShareProfile.DefaultPasswordEnvironmentVariable, share.PasswordEnvironmentVariable);

        string uri = ShareUriCodec.Encode(share);
        ShareImportResult imported = ShareImport.ImportText(uri);
        Assert.True(imported.Success, imported.Message);
        Assert.Equal(share, imported.Profile);
        Assert.Equal(ClientPresets.Create(ClientPreset.Recommended, "vpn.example.com", 443), imported.Profile!.ToClientProfile());

        string json = ShareExport.ToJson(share);
        Assert.True(ShareExport.TryVerifyJson(json, out ShareExportError error), error.ToString());
        Assert.DoesNotContain(TestPassphrase, json, StringComparison.Ordinal);
        Assert.True(ShareExport.TryReadJson(json, out ShareExportProfile? exported, out error), error.ToString());
        Assert.NotNull(exported);
        Assert.Equal(ObfsPrefix.Tls, exported!.ObfsPrefix);
        Assert.Equal(CarrierSelectionMode.Auto, exported.Carrier);
        Assert.Null(exported.LookName);
        Assert.Equal(16, exported.FecGeneration);
        Assert.Equal(0, exported.FecRepairs);
        string text = ShareExport.ToText(share);
        Assert.DoesNotContain(TestPassphrase, text, StringComparison.Ordinal);
        Assert.Contains("ObfsPrefix: tls", text, StringComparison.Ordinal);
        Assert.Contains("Carrier: auto", text, StringComparison.Ordinal);
        Assert.Contains("LookName: none", text, StringComparison.Ordinal);
    }

    [Fact]
    public void RecommendedLook_UsesLookInsteadOfObfs_AndPreservesItAcrossSharing()
    {
        ShareProfile share = SharePresets.Create(ClientPreset.Recommended, "vpn.example.com", 443, TestPassphrase, name: "look-node", lookName: "edge.example.com");

        Assert.Equal("look-node", share.Name);
        Assert.Equal(ObfsPrefix.Off, share.ObfsPrefix);
        Assert.Equal(CarrierSelectionMode.Auto, share.Carrier);
        Assert.Equal("edge.example.com", share.LookName);

        ShareImportResult imported = ShareImport.ImportText(ShareUriCodec.Encode(share));
        Assert.True(imported.Success, imported.Message);
        Assert.Equal(share, imported.Profile);
        Assert.Equal("edge.example.com", imported.Profile!.ToClientProfile().LookName);
        Assert.Equal(ObfsPrefix.Off, imported.Profile.ToClientProfile().ObfsPrefix);

        string json = ShareExport.ToJson(share);
        Assert.DoesNotContain(TestPassphrase, json, StringComparison.Ordinal);
        Assert.True(ShareExport.TryReadJson(json, out ShareExportProfile? exported, out ShareExportError error), error.ToString());
        Assert.Equal("edge.example.com", exported!.LookName);
        Assert.Equal(ObfsPrefix.Off, exported.ObfsPrefix);
        Assert.Equal(CarrierSelectionMode.Auto, exported.Carrier);
    }

    [Fact]
    public void UpstreamCompatible_MatchesBaseline_AndRejectsLook()
    {
        ShareProfile baseline = SharePresets.Create(ClientPreset.UpstreamCompatible, "127.0.0.1", 443, TestPassphrase);

        Assert.Equal("basic-v1", baseline.Name);
        Assert.Equal(ObfsPrefix.Off, baseline.ObfsPrefix);
        Assert.Equal(CarrierSelectionMode.Auto, baseline.Carrier);
        Assert.Null(baseline.LookName);
        Assert.Equal(16, baseline.FecGeneration);
        Assert.Equal(0, baseline.FecRepairs);
        Assert.False(baseline.Harq);
        Assert.False(baseline.Reorder);
        Assert.Equal(ClientPresets.Create(ClientPreset.UpstreamCompatible, "127.0.0.1", 443), baseline.ToClientProfile());
        Assert.Equal(baseline, ShareUriCodec.Decode(ShareUriCodec.Encode(baseline)));

        ClientProfileValidationException lookError = Assert.Throws<ClientProfileValidationException>(() =>
            SharePresets.Create(ClientPreset.UpstreamCompatible, "127.0.0.1", 443, TestPassphrase, lookName: "edge.example.com"));
        Assert.Equal(nameof(ClientProfile.LookName), lookError.Field);
        ClientProfileValidationException carrierError = Assert.Throws<ClientProfileValidationException>(() =>
            SharePresets.Create(ClientPreset.Recommended, "127.0.0.1", 443, TestPassphrase, carrier: CarrierSelectionMode.FakeTcp, lookName: "edge.example.com"));
        Assert.Equal(nameof(ClientProfile.Carrier), carrierError.Field);
        Assert.Throws<ShareUriException>(() => SharePresets.Create(ClientPreset.Recommended, "127.0.0.1", 443, "short"));
        Assert.Throws<ShareUriException>(() => SharePresets.Create(ClientPreset.Recommended, "bad host", 443, TestPassphrase));
    }
}
