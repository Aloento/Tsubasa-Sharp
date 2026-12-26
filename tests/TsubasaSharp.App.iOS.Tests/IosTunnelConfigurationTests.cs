using System.Text.Json.Nodes;
using TsubasaSharp.App.Avalonia.Platforms.iOS;
using TsubasaSharp.Carrier;
using TsubasaSharp.Client.Core;
using Xunit;

namespace TsubasaSharp.App.iOS.Tests;

public sealed class IosTunnelConfigurationTests
{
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

    private static IosTunnelConfiguration CreateConfiguration(ClientProfile? profile = null, string profileId = "profile-1") =>
        IosTunnelSessionMapping.CreateConfiguration(profile ?? CreateProfile(), profileId);

    private static JsonObject CreateJsonObject()
    {
        string json = CreateConfiguration().ToJson();
        return (JsonObject)JsonNode.Parse(json)!;
    }

    private static string Serialize(JsonObject value) => value.ToJsonString();

    [Fact]
    public void ToJson_RoundTripsEveryField()
    {
        IosTunnelConfiguration original = CreateConfiguration();

        Assert.True(IosTunnelConfiguration.TryParse(original.ToJson(), out IosTunnelConfiguration? parsed, out string? error), error);
        Assert.NotNull(parsed);
        Assert.Equal(original.SchemaVersion, parsed.SchemaVersion);
        Assert.Equal(original.ProfileId, parsed.ProfileId);
        Assert.Equal(original.ProfileName, parsed.ProfileName);
        Assert.Equal(original.ServerHost, parsed.ServerHost);
        Assert.Equal(original.ServerPort, parsed.ServerPort);
        Assert.Equal(original.FecGeneration, parsed.FecGeneration);
        Assert.Equal(original.FecRepairs, parsed.FecRepairs);
        Assert.Equal(original.Harq, parsed.Harq);
        Assert.Equal(original.Reorder, parsed.Reorder);
        Assert.Equal(original.ObfsPrefix, parsed.ObfsPrefix);
        Assert.Equal(original.Carrier, parsed.Carrier);
        Assert.Equal(original.UpstreamStreams, parsed.UpstreamStreams);
        Assert.Equal(original.LookName, parsed.LookName);
        Assert.Equal(original.TunAddr, parsed.TunAddr);
        Assert.Equal(original.Ipv6Enabled, parsed.Ipv6Enabled);
        Assert.Equal(original.Mtu, parsed.Mtu);
        Assert.Null(error);
    }

    [Fact]
    public void ToJson_CarriesNoSecretOrPasswordEnvironmentVariable()
    {
        string json = CreateConfiguration().ToJson();

        Assert.DoesNotContain("PSK", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("TSUBASA_PASSWORD", json, StringComparison.Ordinal);
    }

    [Fact]
    public void CreateConfiguration_CopiesTheProfileAndUsesLayer3Defaults()
    {
        ClientProfile profile = CreateProfile();

        IosTunnelConfiguration configuration = CreateConfiguration(profile, "profile-7");

        Assert.Equal(IosTunnelConstants.ConfigurationSchemaVersion, configuration.SchemaVersion);
        Assert.Equal("profile-7", configuration.ProfileId);
        Assert.Equal(profile.Name, configuration.ProfileName);
        Assert.Equal(profile.ServerHost, configuration.ServerHost);
        Assert.Equal(profile.ServerPort, configuration.ServerPort);
        Assert.Equal(profile.FecGeneration, configuration.FecGeneration);
        Assert.Equal(profile.FecRepairs, configuration.FecRepairs);
        Assert.Equal(profile.Harq, configuration.Harq);
        Assert.Equal(profile.Reorder, configuration.Reorder);
        Assert.Equal((int)ObfsPrefix.Tls, configuration.ObfsPrefix);
        Assert.Equal(IosTunnelConstants.DefaultTunAddr, configuration.TunAddr);
        Assert.True(configuration.Ipv6Enabled);
        Assert.Equal(1380, configuration.Mtu);
        Assert.True(configuration.Validate(out string? error), error);
    }

    [Fact]
    public void CreateConfiguration_CopiesCarrierAndLookName()
    {
        ClientProfile profile = CreateProfile() with
        {
            ObfsPrefix = ObfsPrefix.Off,
            Carrier = CarrierSelectionMode.Udp,
            UpstreamStreams = false,
            LookName = "www.example.test",
        };

        IosTunnelConfiguration configuration = CreateConfiguration(profile, "carrier-profile");

        Assert.Equal((int)CarrierSelectionMode.Udp, configuration.Carrier);
        Assert.False(configuration.UpstreamStreams);
        Assert.Equal("www.example.test", configuration.LookName);
        Assert.True(IosTunnelConfiguration.TryParse(configuration.ToJson(), out IosTunnelConfiguration? parsed, out string? error), error);
        Assert.NotNull(parsed);
        Assert.Equal(configuration.Carrier, parsed.Carrier);
        Assert.Equal(configuration.UpstreamStreams, parsed.UpstreamStreams);
        Assert.Equal(configuration.LookName, parsed.LookName);

        ClientProfile restored = IosTunnelSessionMapping.CreateDisplayProfile(parsed);
        Assert.Equal(CarrierSelectionMode.Udp, restored.Carrier);
        Assert.False(restored.UpstreamStreams);
        Assert.Equal("www.example.test", restored.LookName);
    }

    [Fact]
    public void CreateConfiguration_UpstreamStreamsFailsValidationForRawIpTransport()
    {
        ClientProfile profile = CreateProfile() with { UpstreamStreams = true };

        IosTunnelConfiguration configuration = CreateConfiguration(profile);

        Assert.False(configuration.Validate(out string? error));
        Assert.Contains("upstream proxy streams", error);
        Assert.False(IosTunnelConfiguration.TryParse(configuration.ToJson(), out _, out _));
    }

    [Fact]
    public void TryParse_LegacyConfigurationDefaultsToAutoCarrierWithoutStreamsOrLook()
    {
        JsonObject value = CreateJsonObject();
        value.Remove("carrier");
        value.Remove("upstreamStreams");
        value.Remove("lookName");

        Assert.True(IosTunnelConfiguration.TryParse(Serialize(value), out IosTunnelConfiguration? parsed, out string? error), error);
        Assert.NotNull(parsed);
        Assert.Equal((int)CarrierSelectionMode.Auto, parsed.Carrier);
        Assert.False(parsed.UpstreamStreams);
        Assert.Null(parsed.LookName);
        ClientProfile restored = IosTunnelSessionMapping.CreateDisplayProfile(parsed);
        Assert.Equal(CarrierSelectionMode.Auto, restored.Carrier);
        Assert.False(restored.UpstreamStreams);
        Assert.Null(restored.LookName);
    }

    [Fact]
    public void TryParse_RejectsInvalidMobileRelayOptions()
    {
        (string Name, Action<JsonObject> Mutate)[] cases =
        [
            ("carrier out of range", json => json["carrier"] = 3),
            ("carrier wrong type", json => json["carrier"] = "2"),
            ("carrier fake-tcp unsupported", json => json["carrier"] = 1),
            ("streams wrong type", json => json["upstreamStreams"] = "true"),
            ("look wrong type", json => { json["obfsPrefix"] = 0; json["lookName"] = 5; }),
            ("look empty", json => { json["obfsPrefix"] = 0; json["lookName"] = ""; }),
            ("look ip literal", json => { json["obfsPrefix"] = 0; json["lookName"] = "127.0.0.1"; }),
            ("look invalid host", json => { json["obfsPrefix"] = 0; json["lookName"] = "bad name"; }),
            ("look with obfs", json => json["lookName"] = "www.example.test"),
        ];
        foreach ((string name, Action<JsonObject> mutate) in cases)
        {
            JsonObject value = CreateJsonObject();
            mutate(value);

            Assert.False(IosTunnelConfiguration.TryParse(Serialize(value), out IosTunnelConfiguration? parsed, out string? error), name);
            Assert.Null(parsed);
            Assert.False(string.IsNullOrWhiteSpace(error), name);
        }
    }

    [Fact]
    public void CreateConfiguration_ExplicitFakeTcpFailsValidationInsteadOfBecomingAuto()
    {
        ClientProfile profile = CreateProfile() with { ObfsPrefix = ObfsPrefix.Off, Carrier = CarrierSelectionMode.FakeTcp };

        IosTunnelConfiguration configuration = CreateConfiguration(profile);

        Assert.Equal((int)CarrierSelectionMode.FakeTcp, configuration.Carrier);
        Assert.False(configuration.Validate(out string? error));
        Assert.Contains("fake-TCP", error);
        Assert.False(IosTunnelConfiguration.TryParse(configuration.ToJson(), out _, out _));
    }

    [Theory]
    [InlineData(ObfsPrefix.Off, 0)]
    [InlineData(ObfsPrefix.Tls, 1)]
    [InlineData(ObfsPrefix.Random, 2)]
    public void CreateConfiguration_MapsEveryObfsPrefix(ObfsPrefix prefix, int expected)
    {
        ClientProfile profile = CreateProfile() with { ObfsPrefix = prefix };

        IosTunnelConfiguration configuration = CreateConfiguration(profile);

        Assert.Equal(expected, configuration.ObfsPrefix);
        Assert.True(IosTunnelConfiguration.TryParse(configuration.ToJson(), out _, out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json")]
    public void TryParse_RejectsMissingOrMalformedJson(string json)
    {
        Assert.False(IosTunnelConfiguration.TryParse(json, out IosTunnelConfiguration? configuration, out string? error));
        Assert.Null(configuration);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void TryParse_RejectsANullText()
    {
        Assert.False(IosTunnelConfiguration.TryParse(null, out IosTunnelConfiguration? configuration, out string? error));
        Assert.Null(configuration);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void TryParse_RejectsANonObjectDocument()
    {
        Assert.False(IosTunnelConfiguration.TryParse("[1,2,3]", out _, out _));
    }

    [Fact]
    public void TryParse_IgnoresUnknownMembersForForwardCompatibility()
    {
        JsonObject value = CreateJsonObject();
        value["futureField"] = "ignored";
        value["futureObject"] = new JsonObject { ["a"] = 1 };

        Assert.True(IosTunnelConfiguration.TryParse(Serialize(value), out IosTunnelConfiguration? parsed, out string? error), error);
        Assert.NotNull(parsed);
        Assert.Equal("profile-1", parsed.ProfileId);
    }

    [Fact]
    public void TryParse_RejectsAnotherSchemaVersion()
    {
        JsonObject value = CreateJsonObject();
        value["schemaVersion"] = 1;

        Assert.False(IosTunnelConfiguration.TryParse(Serialize(value), out _, out _));
    }

    [Theory]
    [InlineData("schemaVersion")]
    [InlineData("profileId")]
    [InlineData("profileName")]
    [InlineData("serverHost")]
    [InlineData("serverPort")]
    [InlineData("fecGeneration")]
    [InlineData("fecRepairs")]
    [InlineData("harq")]
    [InlineData("reorder")]
    [InlineData("obfsPrefix")]
    [InlineData("tunAddr")]
    [InlineData("ipv6Enabled")]
    [InlineData("mtu")]
    public void TryParse_RejectsAMissingRequiredMember(string member)
    {
        JsonObject value = CreateJsonObject();
        Assert.True(value.Remove(member));

        Assert.False(IosTunnelConfiguration.TryParse(Serialize(value), out IosTunnelConfiguration? parsed, out string? error));
        Assert.Null(parsed);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void TryParse_RejectsWrongValueTypes()
    {
        JsonObject port = CreateJsonObject();
        port["serverPort"] = "8443";
        Assert.False(IosTunnelConfiguration.TryParse(Serialize(port), out _, out _));

        JsonObject harq = CreateJsonObject();
        harq["harq"] = "true";
        Assert.False(IosTunnelConfiguration.TryParse(Serialize(harq), out _, out _));

        JsonObject tunAddr = CreateJsonObject();
        tunAddr["tunAddr"] = 5;
        Assert.False(IosTunnelConfiguration.TryParse(Serialize(tunAddr), out _, out _));

        JsonObject ipv6 = CreateJsonObject();
        ipv6["ipv6Enabled"] = "true";
        Assert.False(IosTunnelConfiguration.TryParse(Serialize(ipv6), out _, out _));
    }

    [Theory]
    [InlineData("Profile-1")]
    [InlineData("-profile")]
    [InlineData("profile_1")]
    [InlineData("profile 1")]
    [InlineData("")]
    public void TryParse_RejectsInvalidProfileIds(string profileId)
    {
        JsonObject value = CreateJsonObject();
        value["profileId"] = profileId;

        Assert.False(IosTunnelConfiguration.TryParse(Serialize(value), out _, out _));
    }

    [Fact]
    public void TryParse_RejectsAnOversizedProfileId()
    {
        JsonObject value = CreateJsonObject();
        value["profileId"] = new string('a', 41);

        Assert.False(IosTunnelConfiguration.TryParse(Serialize(value), out _, out _));
    }

    [Theory]
    [InlineData(" Tokyo relay")]
    [InlineData("Tokyo\trelay")]
    [InlineData("")]
    public void TryParse_RejectsInvalidProfileNames(string name)
    {
        JsonObject value = CreateJsonObject();
        value["profileName"] = name;

        Assert.False(IosTunnelConfiguration.TryParse(Serialize(value), out _, out _));
    }

    [Theory]
    [InlineData(" relay.example.com")]
    [InlineData("relay example.com")]
    [InlineData("")]
    public void TryParse_RejectsInvalidServerHosts(string host)
    {
        JsonObject value = CreateJsonObject();
        value["serverHost"] = host;

        Assert.False(IosTunnelConfiguration.TryParse(Serialize(value), out _, out _));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    [InlineData(-1)]
    public void TryParse_RejectsInvalidServerPorts(int port)
    {
        JsonObject value = CreateJsonObject();
        value["serverPort"] = port;

        Assert.False(IosTunnelConfiguration.TryParse(Serialize(value), out _, out _));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(257)]
    public void TryParse_RejectsInvalidFecGeneration(int generation)
    {
        JsonObject value = CreateJsonObject();
        value["fecGeneration"] = generation;

        Assert.False(IosTunnelConfiguration.TryParse(Serialize(value), out _, out _));
    }

    [Theory]
    [InlineData(257)]
    [InlineData(-1)]
    public void TryParse_RejectsInvalidFecRepairs(int repairs)
    {
        JsonObject value = CreateJsonObject();
        value["fecRepairs"] = repairs;

        Assert.False(IosTunnelConfiguration.TryParse(Serialize(value), out _, out _));
    }

    [Fact]
    public void TryParse_RejectsHarqWithoutRepairs()
    {
        JsonObject value = CreateJsonObject();
        value["harq"] = true;
        value["fecRepairs"] = 0;

        Assert.False(IosTunnelConfiguration.TryParse(Serialize(value), out _, out _));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(3)]
    public void TryParse_RejectsUnknownObfsPrefixes(int prefix)
    {
        JsonObject value = CreateJsonObject();
        value["obfsPrefix"] = prefix;

        Assert.False(IosTunnelConfiguration.TryParse(Serialize(value), out _, out _));
    }

    [Fact]
    public void TryParse_RoundTripsIpv6DisabledAndAcceptsUnknownDnsMembers()
    {
        JsonObject value = CreateJsonObject();
        value["ipv6Enabled"] = false;
        value["dnsServers"] = new JsonArray { "192.0.2.53" };
        Assert.True(IosTunnelConfiguration.TryParse(Serialize(value), out IosTunnelConfiguration? parsed, out string? error), error);
        Assert.NotNull(parsed);
        Assert.False(parsed.Ipv6Enabled);
    }

    [Theory]
    [InlineData("")]
    [InlineData("10.111.222.1")]
    [InlineData("10.111.222.1/33")]
    [InlineData("fd74:7375:6261::1/64")]
    [InlineData("10.111.222.1/30,not-an-address")]
    public void TryParse_RejectsInvalidTunAddresses(string tunAddr)
    {
        JsonObject value = CreateJsonObject();
        value["tunAddr"] = tunAddr;

        Assert.False(IosTunnelConfiguration.TryParse(Serialize(value), out _, out _));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    [InlineData(-1)]
    public void TryParse_RejectsMtuOutsideTheInterfaceRange(int mtu)
    {
        JsonObject value = CreateJsonObject();
        value["mtu"] = mtu;

        Assert.False(IosTunnelConfiguration.TryParse(Serialize(value), out _, out _));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1380)]
    [InlineData(65535)]
    public void TryParse_AcceptsTheMtuRangeBoundaries(int mtu)
    {
        JsonObject value = CreateJsonObject();
        value["mtu"] = mtu;

        Assert.True(IosTunnelConfiguration.TryParse(Serialize(value), out IosTunnelConfiguration? parsed, out string? error), error);
        Assert.Equal(mtu, parsed!.Mtu);
    }

    [Fact]
    public void TryParse_AcceptsTheSmallProfileIdAndMtuBoundaries()
    {
        JsonObject value = CreateJsonObject();
        value["profileId"] = "0";
        value["mtu"] = 1;
        value["fecRepairs"] = 0;
        value["harq"] = false;

        Assert.True(IosTunnelConfiguration.TryParse(Serialize(value), out IosTunnelConfiguration? parsed, out string? error), error);
        Assert.Equal("0", parsed!.ProfileId);
        Assert.Equal(1, parsed.Mtu);
    }

    [Fact]
    public void Validate_RejectsAnUnsupportedSchema()
    {
        IosTunnelConfiguration configuration = CreateConfiguration() with { SchemaVersion = 99 };

        Assert.False(configuration.Validate(out string? error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void Validate_RejectsAnInvalidTunAddress()
    {
        IosTunnelConfiguration configuration = CreateConfiguration() with { TunAddr = "10.111.222.1/30,fd74:7375:6261::1/129" };

        Assert.False(configuration.Validate(out _));
    }

    [Fact]
    public void CreateDisplayProfile_RoundTripsTheConfigurationAndValidates()
    {
        ClientProfile original = CreateProfile();
        IosTunnelConfiguration configuration = CreateConfiguration(original, "profile-1");

        ClientProfile display = IosTunnelSessionMapping.CreateDisplayProfile(configuration);

        display.Validate();
        Assert.Equal(original.Name, display.Name);
        Assert.Equal(original.ServerHost, display.ServerHost);
        Assert.Equal(original.ServerPort, display.ServerPort);
        Assert.Equal(original.FecGeneration, display.FecGeneration);
        Assert.Equal(original.FecRepairs, display.FecRepairs);
        Assert.Equal(original.Harq, display.Harq);
        Assert.Equal(original.Reorder, display.Reorder);
        Assert.Equal(original.ObfsPrefix, display.ObfsPrefix);
        Assert.Equal("TSUBASA_PASSWORD", display.PasswordEnvironmentVariable);
    }
}
