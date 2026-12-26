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
        Assert.Equal(original.DnsServers, parsed.DnsServers);
        Assert.Equal(original.Mtu, parsed.Mtu);
        Assert.Null(error);
    }

    [Fact]
    public void ToJson_CarriesNoSecretOrPasswordEnvironmentVariable()
    {
        string json = CreateConfiguration().ToJson();

        Assert.DoesNotContain("password", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("TSUBASA_PASSWORD", json, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CreateConfiguration_CopiesTheProfileAndUsesTheAndroidDefaults()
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
        Assert.Equal(
            new[] { "1.1.1.1", "9.9.9.9", "2606:4700:4700::1111", "2620:fe::fe" },
            configuration.DnsServers);
        Assert.Equal(1400, configuration.Mtu);
        Assert.True(configuration.Validate(out string? error), error);
    }

    [Fact]
    public void CreateConfiguration_CopiesCarrierUpstreamStreamsAndLookName()
    {
        ClientProfile profile = CreateProfile() with
        {
            ObfsPrefix = ObfsPrefix.Off,
            Carrier = CarrierSelectionMode.Udp,
            UpstreamStreams = true,
            LookName = "www.example.test",
        };

        IosTunnelConfiguration configuration = CreateConfiguration(profile, "carrier-profile");

        Assert.Equal((int)CarrierSelectionMode.Udp, configuration.Carrier);
        Assert.True(configuration.UpstreamStreams);
        Assert.Equal("www.example.test", configuration.LookName);
        Assert.True(IosTunnelConfiguration.TryParse(configuration.ToJson(), out IosTunnelConfiguration? parsed, out string? error), error);
        Assert.NotNull(parsed);
        Assert.Equal(configuration.Carrier, parsed.Carrier);
        Assert.Equal(configuration.UpstreamStreams, parsed.UpstreamStreams);
        Assert.Equal(configuration.LookName, parsed.LookName);

        ClientProfile restored = IosTunnelSessionMapping.CreateDisplayProfile(parsed);
        Assert.Equal(CarrierSelectionMode.Udp, restored.Carrier);
        Assert.True(restored.UpstreamStreams);
        Assert.Equal("www.example.test", restored.LookName);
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
        value["schemaVersion"] = 2;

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
    [InlineData("dnsServers")]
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

        JsonObject dnsString = CreateJsonObject();
        dnsString["dnsServers"] = "1.1.1.1";
        Assert.False(IosTunnelConfiguration.TryParse(Serialize(dnsString), out _, out _));

        JsonObject dnsEntry = CreateJsonObject();
        dnsEntry["dnsServers"] = new JsonArray { "1.1.1.1", 9 };
        Assert.False(IosTunnelConfiguration.TryParse(Serialize(dnsEntry), out _, out _));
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
    public void TryParse_RejectsEmptyOrOversizedDnsLists()
    {
        JsonObject empty = CreateJsonObject();
        empty["dnsServers"] = new JsonArray();
        Assert.False(IosTunnelConfiguration.TryParse(Serialize(empty), out _, out _));

        JsonObject tooMany = CreateJsonObject();
        tooMany["dnsServers"] = new JsonArray { "1.1.1.1", "1.0.0.1", "9.9.9.9", "8.8.8.8", "8.8.4.4" };
        Assert.False(IosTunnelConfiguration.TryParse(Serialize(tooMany), out _, out _));
    }

    [Theory]
    [InlineData("dns.example.com")]
    [InlineData("")]
    [InlineData("::ffff:1.1.1.1")]
    [InlineData("fe80::1%1")]
    public void TryParse_RejectsInvalidDnsServers(string server)
    {
        JsonObject value = CreateJsonObject();
        value["dnsServers"] = new JsonArray { server };

        Assert.False(IosTunnelConfiguration.TryParse(Serialize(value), out _, out _));
    }

    [Theory]
    [InlineData("2001:4860:4860::8888")]
    [InlineData("2606:4700:4700::1111")]
    [InlineData("2620:fe::fe")]
    public void TryParse_AcceptsIpv6DnsServers(string server)
    {
        JsonObject value = CreateJsonObject();
        value["dnsServers"] = new JsonArray { "1.1.1.1", server };

        Assert.True(IosTunnelConfiguration.TryParse(Serialize(value), out IosTunnelConfiguration? parsed, out string? error), error);
        Assert.NotNull(parsed);
        Assert.Equal(new[] { "1.1.1.1", server }, parsed.DnsServers);
    }

    [Theory]
    [InlineData(1279)]
    [InlineData(1501)]
    public void TryParse_RejectsMtuOutsideTheTunnelRange(int mtu)
    {
        JsonObject value = CreateJsonObject();
        value["mtu"] = mtu;

        Assert.False(IosTunnelConfiguration.TryParse(Serialize(value), out _, out _));
    }

    [Theory]
    [InlineData(1280)]
    [InlineData(1500)]
    public void TryParse_AcceptsTheMtuRangeBoundaries(int mtu)
    {
        JsonObject value = CreateJsonObject();
        value["mtu"] = mtu;

        Assert.True(IosTunnelConfiguration.TryParse(Serialize(value), out IosTunnelConfiguration? parsed, out string? error), error);
        Assert.Equal(mtu, parsed!.Mtu);
    }

    [Fact]
    public void TryParse_AcceptsTheSmallProfileIdAndDnsBoundaries()
    {
        JsonObject value = CreateJsonObject();
        value["profileId"] = "0";
        value["dnsServers"] = new JsonArray { "1.1.1.1", "1.0.0.1", "9.9.9.9", "8.8.8.8" };
        value["fecRepairs"] = 0;
        value["harq"] = false;

        Assert.True(IosTunnelConfiguration.TryParse(Serialize(value), out IosTunnelConfiguration? parsed, out string? error), error);
        Assert.Equal("0", parsed!.ProfileId);
        Assert.Equal(4, parsed.DnsServers.Length);
    }

    [Fact]
    public void Validate_RejectsAnUnsupportedSchema()
    {
        IosTunnelConfiguration configuration = CreateConfiguration() with { SchemaVersion = 99 };

        Assert.False(configuration.Validate(out string? error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void Validate_RejectsANullDnsArray()
    {
        IosTunnelConfiguration configuration = CreateConfiguration() with { DnsServers = null! };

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
