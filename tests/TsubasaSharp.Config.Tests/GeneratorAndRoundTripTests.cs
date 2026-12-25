using System.Text;
using TsubasaSharp.Config;
using Xunit;

namespace TsubasaSharp.Config.Tests;

public sealed class GeneratorAndRoundTripTests
{
    private static string SamplePath => Path.Combine(AppContext.BaseDirectory, "samples", "default.json");

    [Fact]
    public void SampleFile_IsExactGeneratedOutput_AndLoadsRoundTrip()
    {
        SetupConfig expected = SetupConfigExamples.CreateDefaultQuicDefaults();
        string generated = SetupConfigJson.Serialize(expected) + "\n";
        string sample = File.ReadAllText(SamplePath);
        string normalizedSample = sample.Replace("\r\n", "\n");

        Assert.Equal(generated, normalizedSample);

        ConfigLoadResult loaded = SetupConfigLoader.Load(sample);
        Assert.True(loaded.IsValid);
        Assert.Equal(expected, loaded.Config);
    }

    [Fact]
    public void GenerateValidateSerializeRoundTrip_IsStableAndDeterministic()
    {
        SetupConfig first = SetupConfigExamples.CreateDefaultQuicDefaults();
        SetupConfig second = SetupConfigExamples.CreateDefaultQuicDefaults();
        string json1 = SetupConfigJson.Serialize(first);
        string json2 = SetupConfigJson.Serialize(second);

        Assert.Equal(first, second);
        Assert.Equal(json1, json2);
        Assert.Equal(Encoding.UTF8.GetBytes(json1), Encoding.UTF8.GetBytes(json2));

        ConfigLoadResult loaded = SetupConfigLoader.Load(json1);
        Assert.True(loaded.IsValid);
        Assert.Equal(first, loaded.Config);
        Assert.Equal(json1, SetupConfigJson.Serialize(loaded.Config!));
        Assert.Empty(loaded.Diagnostics);
    }

    [Fact]
    public void Generator_UsesDocumentedDefaults()
    {
        SetupConfig config = SetupConfigExamples.CreateDefaultQuicDefaults();

        Assert.Equal("tsubasa-sharp.setup", config.Schema);
        Assert.Equal(1, config.SchemaVersion);
        Assert.Equal(SetupProfile.Default, config.Profile);
        Assert.Equal("TsubasaSharp.Config", config.Metadata!.Generator);
        Assert.Equal("1.0.0", config.Metadata.GeneratorVersion);
        Assert.Null(config.Metadata.GeneratedAtUtc);
        Assert.Equal(32, config.Setup!.MinimumPasswordBytes);
        Assert.Equal("0600", config.Setup.ServerConfigFileMode);

        Assert.Equal(CapturePreference.Tun, config.Preferences!.Capture);
        Assert.True(config.Preferences.Dns!.FakeIp);
        Assert.False(config.Preferences.Dns.Ipv6);
        Assert.True(config.Preferences.Dns.HijackPort53);
        Assert.False(config.Preferences.Dns.ProxyFallbackToDirect);
        Assert.Equal(LogLevel.Info, config.Preferences.Logging!.Level);
        Assert.False(config.Preferences.Logging.Telemetry);
        Assert.False(config.Preferences.Logging.RecordPayloads);
        Assert.False(config.Preferences.Logging.RecordFullTargets);

        Assert.Equal("0.0.0.0", config.Server!.Listen!.Host);
        Assert.Equal(443, config.Server.Listen.Port);
        Assert.Equal("198.51.100.10", config.Server.Upstream!.Host);
        Assert.Equal(1080, config.Server.Upstream.Port);
        Assert.Equal(TransportMode.Auto, config.Server.Transport);
        Assert.Equal(CredentialProvider.Environment, config.Server.PasswordRef!.Provider);
        Assert.Equal("TSUBASA_PASSWORD", config.Server.PasswordRef.Name);

        Assert.Equal("127.0.0.1", config.Client!.Listen!.Host);
        Assert.Equal(1080, config.Client.Listen.Port);
        Assert.Equal("vpn.example", config.Client.Server!.Host);
        Assert.Equal(443, config.Client.Server.Port);
        Assert.Equal(CarrierMode.Auto, config.Client.Carrier);
        Assert.Equal(config.Server.PasswordRef, config.Client.PasswordRef);

        ObfuscationSetup obfuscation = config.Transport!.Obfuscation!;
        Assert.Equal(ObfuscationMode.Quic, obfuscation.Mode);
        Assert.Equal("look-site.example", obfuscation.LookSite!.Host);
        Assert.Equal(443, obfuscation.LookSite.Port);
        Assert.Equal("look-site.example", obfuscation.LookName);
        Assert.Null(obfuscation.ObfsPrefix);

        Assert.Equal(16, config.Transport.Fec!.SourcesPerGeneration);
        Assert.Equal(1, config.Transport.Fec.RepairsPerGeneration);
        Assert.False(config.Transport.Fec.Harq);
        Assert.True(config.Transport.Streams!.Enabled);
        Assert.Equal(33554432, config.Transport.Streams.ConnectionWindowBytes);
        Assert.Equal(32 * 1024 * 1024L, config.Transport.Streams.ConnectionWindowBytes);
        Assert.True(config.Transport.Reorder!.Enabled);
        Assert.Equal(256, config.Transport.Reorder.Depth);
        Assert.Equal(40, config.Transport.Reorder.HoldMilliseconds);
        Assert.Equal(1000, config.Transport.Reorder.LateAcceptMilliseconds);
        Assert.True(config.Transport.SizeDiscovery);
        Assert.False(config.Transport.Multipath);
    }

    [Fact]
    public void Timestamp_IsOmittedByDefault_AndNormalizedToUtcSecondsWhenProvided()
    {
        SetupConfig withoutTimestamp = SetupConfigExamples.CreateDefaultQuicDefaults();
        string withoutJson = SetupConfigJson.Serialize(withoutTimestamp);
        Assert.DoesNotContain("generatedAtUtc", withoutJson, StringComparison.Ordinal);

        var localTime = new DateTimeOffset(2026, 12, 24, 23, 59, 59, 987, TimeSpan.FromHours(8));
        SetupDefaultsRequest request = SetupConfigExamples.CreateDefaultQuicRequest() with
        {
            GeneratedAtUtc = localTime,
        };
        SetupConfig withTimestamp = SetupConfigGenerator.CreateDefaults(request);

        Assert.Equal("2026-12-24T15:59:59Z", withTimestamp.Metadata!.GeneratedAtUtc);
        ConfigLoadResult loaded = SetupConfigLoader.Load(SetupConfigJson.Serialize(withTimestamp));
        Assert.True(loaded.IsValid);
        Assert.Equal(withTimestamp.Metadata.GeneratedAtUtc, loaded.Config!.Metadata!.GeneratedAtUtc);
        Assert.Equal(
            SetupConfigJson.Serialize(withTimestamp),
            SetupConfigJson.Serialize(SetupConfigGenerator.CreateDefaults(request)));
    }

    [Theory]
    [InlineData(ObfsPrefixStyle.None)]
    [InlineData(ObfsPrefixStyle.Random)]
    [InlineData(ObfsPrefixStyle.Tls)]
    public void ExplicitObfsFallback_GeneratesWithoutLookSiteOrLookName(ObfsPrefixStyle prefix)
    {
        SetupDefaultsRequest request = SetupConfigExamples.CreateDefaultQuicRequest() with
        {
            ObfuscationMode = ObfuscationMode.Obfs,
            ObfsPrefix = prefix,
            LookSite = null,
        };

        SetupConfig config = SetupConfigGenerator.CreateDefaults(request);
        ObfuscationSetup obfuscation = config.Transport!.Obfuscation!;
        Assert.Equal(ObfuscationMode.Obfs, obfuscation.Mode);
        Assert.Equal(prefix, obfuscation.ObfsPrefix);
        Assert.Null(obfuscation.LookSite);
        Assert.Null(obfuscation.LookName);

        string json = SetupConfigJson.Serialize(config);
        Assert.DoesNotContain("lookSite", json, StringComparison.Ordinal);
        Assert.DoesNotContain("lookName", json, StringComparison.Ordinal);
        Assert.True(SetupConfigLoader.Load(json).IsValid);
    }

    [Fact]
    public void Generator_RejectsMissingLookSite_NeverFallsBackSilently()
    {
        SetupDefaultsRequest request = SetupConfigExamples.CreateDefaultQuicRequest() with { LookSite = null };
        ConfigGenerationException exception = Assert.Throws<ConfigGenerationException>(
            () => SetupConfigGenerator.CreateDefaults(request));

        Assert.Equal("E_LOOK_SITE_REQUIRED", exception.Code);
        Assert.Equal("$.transport.obfuscation.lookSite", exception.Path);
        Assert.Contains("E_LOOK_SITE_REQUIRED", exception.Message, StringComparison.Ordinal);
        Assert.Single(exception.Diagnostics);
    }

    [Fact]
    public void Generator_RejectsMissingObfsPrefix()
    {
        SetupDefaultsRequest request = SetupConfigExamples.CreateDefaultQuicRequest() with
        {
            ObfuscationMode = ObfuscationMode.Obfs,
            ObfsPrefix = null,
            LookSite = null,
        };
        ConfigGenerationException exception = Assert.Throws<ConfigGenerationException>(
            () => SetupConfigGenerator.CreateDefaults(request));

        Assert.Equal("E_OBFS_PREFIX_REQUIRED", exception.Code);
        Assert.Equal("$.transport.obfuscation.obfsPrefix", exception.Path);
    }

    [Fact]
    public void Generator_RejectsContradictoryLookAndObfsRequest()
    {
        SetupDefaultsRequest quicWithPrefix = SetupConfigExamples.CreateDefaultQuicRequest() with
        {
            ObfsPrefix = ObfsPrefixStyle.Tls,
        };
        ConfigGenerationException quicError = Assert.Throws<ConfigGenerationException>(
            () => SetupConfigGenerator.CreateDefaults(quicWithPrefix));
        Assert.Equal("E_OBFS_PREFIX_UNEXPECTED", quicError.Code);

        SetupDefaultsRequest obfsWithSite = SetupConfigExamples.CreateDefaultQuicRequest() with
        {
            ObfuscationMode = ObfuscationMode.Obfs,
            ObfsPrefix = ObfsPrefixStyle.Random,
        };
        ConfigGenerationException obfsError = Assert.Throws<ConfigGenerationException>(
            () => SetupConfigGenerator.CreateDefaults(obfsWithSite));
        Assert.Equal("E_LOOK_SITE_UNEXPECTED", obfsError.Code);
    }

    [Fact]
    public void Generator_RejectsInvalidLookSiteIpLiteral()
    {
        SetupDefaultsRequest request = SetupConfigExamples.CreateDefaultQuicRequest() with
        {
            LookSite = new EndpointConfig { Host = "203.0.113.7", Port = 443 },
        };
        ConfigGenerationException exception = Assert.Throws<ConfigGenerationException>(
            () => SetupConfigGenerator.CreateDefaults(request));

        Assert.Equal("E_LOOK_SITE_INVALID", exception.Code);
        Assert.Equal("$.transport.obfuscation.lookSite.host", exception.Path);
        Assert.Contains(exception.Diagnostics, d => d.Code == "E_LOOK_NAME_INVALID");
    }

    [Fact]
    public void Generator_ReportsRequestFieldErrorsAsConfigDiagnostics()
    {
        SetupDefaultsRequest missingHost = SetupConfigExamples.CreateDefaultQuicRequest() with { ServerHost = null };
        ConfigGenerationException hostError = Assert.Throws<ConfigGenerationException>(
            () => SetupConfigGenerator.CreateDefaults(missingHost));
        Assert.Contains(hostError.Diagnostics, d => d.Code == "E_FIELD_REQUIRED" && d.Path == "$.client.server.host");

        SetupDefaultsRequest domainUpstream = SetupConfigExamples.CreateDefaultQuicRequest() with
        {
            Upstream = new EndpointConfig { Host = "upstream.example", Port = 1080 },
        };
        ConfigGenerationException upstreamError = Assert.Throws<ConfigGenerationException>(
            () => SetupConfigGenerator.CreateDefaults(domainUpstream));
        Assert.Contains(upstreamError.Diagnostics, d => d.Code == "E_HOST_INVALID" && d.Path == "$.server.upstream.host");

        SetupDefaultsRequest conflictingCarrier = SetupConfigExamples.CreateDefaultQuicRequest() with
        {
            ServerTransport = TransportMode.Udp,
            ClientCarrier = CarrierMode.Auto,
        };
        ConfigGenerationException carrierError = Assert.Throws<ConfigGenerationException>(
            () => SetupConfigGenerator.CreateDefaults(conflictingCarrier));
        Assert.Contains(carrierError.Diagnostics, d => d.Code == "E_CARRIER_CONFLICT" && d.Path == "$.client.carrier");

        SetupDefaultsRequest portConflict = SetupConfigExamples.CreateDefaultQuicRequest() with
        {
            Upstream = new EndpointConfig { Host = "127.0.0.1", Port = 443 },
        };
        ConfigGenerationException conflictError = Assert.Throws<ConfigGenerationException>(
            () => SetupConfigGenerator.CreateDefaults(portConflict));
        Assert.Contains(conflictError.Diagnostics, d => d.Code == "E_PORT_CONFLICT" && d.Path == "$.server.upstream");
    }

    [Fact]
    public void Generator_MobileUdpOnlyStillValidWithAutoServer()
    {
        SetupDefaultsRequest request = SetupConfigExamples.CreateDefaultQuicRequest() with
        {
            ClientCarrier = CarrierMode.Udp,
        };
        SetupConfig config = SetupConfigGenerator.CreateDefaults(request);
        Assert.Equal(CarrierMode.Udp, config.Client!.Carrier);
        Assert.Equal(TransportMode.Auto, config.Server!.Transport);
        TestHelpers.AssertValid(config);
    }

    [Fact]
    public void Generator_OnlyEmitsCredentialReferences_NoPlaintextSecretFields()
    {
        string json = SetupConfigJson.Serialize(SetupConfigExamples.CreateDefaultQuicDefaults());
        Assert.DoesNotContain("\"password\":", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"secret\":", json, StringComparison.Ordinal);
        Assert.Contains("\"passwordRef\"", json, StringComparison.Ordinal);
        Assert.Contains("\"provider\": \"environment\"", json, StringComparison.Ordinal);
        Assert.Contains("\"name\": \"TSUBASA_PASSWORD\"", json, StringComparison.Ordinal);
    }
}
