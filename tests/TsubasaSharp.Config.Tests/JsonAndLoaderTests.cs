using System.Text.Json.Nodes;
using TsubasaSharp.Config;
using Xunit;

namespace TsubasaSharp.Config.Tests;

public sealed class JsonAndLoaderTests
{
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{")]
    [InlineData("{\"schema\": \"x\",}")]
    [InlineData("{\"schema\": \"x\"} trailing")]
    public void MalformedOrNonObjectJson_IsRejectedAsJsonInvalid(string json)
    {
        ConfigLoadResult result = SetupConfigLoader.Load(json);
        Assert.False(result.IsValid);
        Assert.Null(result.Config);
        ConfigDiagnostic diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("E_JSON_INVALID", diagnostic.Code);
        Assert.False(string.IsNullOrWhiteSpace(diagnostic.Message));
        Assert.False(string.IsNullOrWhiteSpace(diagnostic.Path));
    }

    [Fact]
    public void UnknownRootAndNestedFields_AreRejected()
    {
        JsonObject root = JsonNode.Parse(SetupConfigJson.Serialize(TestHelpers.ValidDefault()))!.AsObject();
        root["telemetry"] = true;
        ConfigDiagnostic rootError = SingleError(root.ToJsonString());
        Assert.Equal("E_JSON_INVALID", rootError.Code);

        root = JsonNode.Parse(SetupConfigJson.Serialize(TestHelpers.ValidDefault()))!.AsObject();
        root["server"]!["password"] = "hunter2";
        ConfigDiagnostic secretError = SingleError(root.ToJsonString());
        Assert.Equal("E_JSON_INVALID", secretError.Code);
        Assert.StartsWith("$.server", secretError.Path, StringComparison.Ordinal);

        root = JsonNode.Parse(SetupConfigJson.Serialize(TestHelpers.ValidDefault()))!.AsObject();
        root["server"]!["listen"]!["extra"] = true;
        ConfigDiagnostic nestedError = SingleError(root.ToJsonString());
        Assert.Equal("E_JSON_INVALID", nestedError.Code);
        Assert.StartsWith("$.server.listen", nestedError.Path, StringComparison.Ordinal);

        root = JsonNode.Parse(SetupConfigJson.Serialize(TestHelpers.ValidDefault()))!.AsObject();
        root["transport"]!["obfuscation"]!["unknown"] = "x";
        ConfigDiagnostic obfuscationError = SingleError(root.ToJsonString());
        Assert.Equal("E_JSON_INVALID", obfuscationError.Code);
        Assert.StartsWith("$.transport.obfuscation", obfuscationError.Path, StringComparison.Ordinal);
    }

    [Fact]
    public void PropertyNames_AreCaseSensitive()
    {
        JsonObject root = JsonNode.Parse(SetupConfigJson.Serialize(TestHelpers.ValidDefault()))!.AsObject();
        JsonNode? schema = root["schema"]!.DeepClone();
        root.Remove("schema");
        root["Schema"] = schema;
        ConfigDiagnostic diagnostic = SingleError(root.ToJsonString());
        Assert.Equal("E_JSON_INVALID", diagnostic.Code);
    }

    [Fact]
    public void NumericEnumValues_AndUnknownEnumNames_AreRejectedAtParse()
    {
        JsonObject root = JsonNode.Parse(SetupConfigJson.Serialize(TestHelpers.ValidDefault()))!.AsObject();
        root["profile"] = 0;
        ConfigDiagnostic profile = SingleError(root.ToJsonString());
        Assert.Equal("E_JSON_INVALID", profile.Code);
        Assert.Equal("$.profile", profile.Path);

        root = JsonNode.Parse(SetupConfigJson.Serialize(TestHelpers.ValidDefault()))!.AsObject();
        root["profile"] = "global";
        Assert.Equal("E_JSON_INVALID", SingleError(root.ToJsonString()).Code);

        root = JsonNode.Parse(SetupConfigJson.Serialize(TestHelpers.ValidDefault()))!.AsObject();
        root["transport"]!["obfuscation"]!["mode"] = 0;
        ConfigDiagnostic mode = SingleError(root.ToJsonString());
        Assert.Equal("E_JSON_INVALID", mode.Code);
        Assert.Equal("$.transport.obfuscation.mode", mode.Path);

        root = JsonNode.Parse(SetupConfigJson.Serialize(TestHelpers.ValidDefault()))!.AsObject();
        root["transport"]!["obfuscation"]!["mode"] = "tls";
        Assert.Equal("E_JSON_INVALID", SingleError(root.ToJsonString()).Code);

        root = JsonNode.Parse(SetupConfigJson.Serialize(TestHelpers.ValidDefault()))!.AsObject();
        root["server"]!["transport"] = "fake_tcp";
        Assert.Equal("E_JSON_INVALID", SingleError(root.ToJsonString()).Code);
    }

    [Fact]
    public void WrongPropertyTypes_AreRejectedAtParse()
    {
        JsonObject root = JsonNode.Parse(SetupConfigJson.Serialize(TestHelpers.ValidDefault()))!.AsObject();
        root["server"]!["listen"]!["port"] = "443";
        ConfigDiagnostic diagnostic = SingleError(root.ToJsonString());
        Assert.Equal("E_JSON_INVALID", diagnostic.Code);
        Assert.Equal("$.server.listen.port", diagnostic.Path);

        root = JsonNode.Parse(SetupConfigJson.Serialize(TestHelpers.ValidDefault()))!.AsObject();
        root["schemaVersion"] = "1";
        Assert.Equal("E_JSON_INVALID", SingleError(root.ToJsonString()).Code);

        root = JsonNode.Parse(SetupConfigJson.Serialize(TestHelpers.ValidDefault()))!.AsObject();
        root["transport"]!["fec"]!["harq"] = "false";
        Assert.Equal("E_JSON_INVALID", SingleError(root.ToJsonString()).Code);
    }

    [Fact]
    public void TryParse_IsParseOnly_WhileLoaderAlsoValidates()
    {
        SetupConfig semanticallyInvalid = TestHelpers.ValidDefault() with { Schema = null };
        string json = SetupConfigJson.Serialize(semanticallyInvalid);

        bool parsed = SetupConfigJson.TryParse(json, out SetupConfig? config, out IReadOnlyList<ConfigDiagnostic> parseDiagnostics);
        Assert.True(parsed);
        Assert.NotNull(config);
        Assert.Empty(parseDiagnostics);

        ConfigLoadResult loaded = SetupConfigLoader.Load(json);
        Assert.False(loaded.IsValid);
        Assert.NotNull(loaded.Config);
        Assert.Contains(loaded.Diagnostics, d => d.Code == "E_SCHEMA_REQUIRED" && d.Path == "$.schema");
    }

    [Fact]
    public void NullJsonText_IsJsonInvalid()
    {
        ConfigLoadResult result = SetupConfigLoader.Load(null);
        Assert.False(result.IsValid);
        Assert.Null(result.Config);
        Assert.Equal("E_JSON_INVALID", Assert.Single(result.Diagnostics).Code);
    }

    [Fact]
    public void Loader_PreservesAllValidationDiagnosticsInStableOrder()
    {
        SetupConfig invalid = TestHelpers.ValidDefault() with
        {
            Setup = TestHelpers.ValidDefault().Setup! with { MinimumPasswordBytes = 1, ServerConfigFileMode = "0644" },
            Preferences = TestHelpers.ValidDefault().Preferences! with
            {
                Dns = TestHelpers.ValidDefault().Preferences!.Dns! with { ProxyFallbackToDirect = true },
                Logging = TestHelpers.ValidDefault().Preferences!.Logging! with { Telemetry = true },
            },
        };

        ConfigLoadResult first = SetupConfigLoader.Load(SetupConfigJson.Serialize(invalid));
        ConfigLoadResult second = SetupConfigLoader.Load(SetupConfigJson.Serialize(invalid));
        Assert.False(first.IsValid);
        Assert.NotNull(first.Config);

        string[] firstCodes = first.Diagnostics.Select(static d => $"{d.Code}|{d.Path}").ToArray();
        string[] secondCodes = second.Diagnostics.Select(static d => $"{d.Code}|{d.Path}").ToArray();
        Assert.Equal(firstCodes, secondCodes);
        Assert.Contains("E_PASSWORD_POLICY_WEAK|$.setup.minimumPasswordBytes", firstCodes);
        Assert.Contains("E_CONFIG_MODE_INVALID|$.setup.serverConfigFileMode", firstCodes);
        Assert.Contains("E_DNS_DIRECT_FALLBACK_FORBIDDEN|$.preferences.dns.proxyFallbackToDirect", firstCodes);
        Assert.Contains("E_TELEMETRY_FORBIDDEN|$.preferences.logging.telemetry", firstCodes);
    }

    private static ConfigDiagnostic SingleError(string json)
    {
        ConfigLoadResult result = SetupConfigLoader.Load(json);
        Assert.False(result.IsValid);
        Assert.Null(result.Config);
        return Assert.Single(result.Diagnostics);
    }
}
