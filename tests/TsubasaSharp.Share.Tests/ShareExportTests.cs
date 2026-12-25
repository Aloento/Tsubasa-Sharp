using System.Text.Json.Nodes;

namespace TsubasaSharp.Share.Tests;

public sealed class ShareExportTests
{
    private static ShareExportError Verify(string? json)
    {
        bool ok = ShareExport.TryVerifyJson(json, out ShareExportError error);
        return ok ? ShareExportError.None : error;
    }

    private static JsonObject ParseObject(string json) => JsonNode.Parse(json)!.AsObject();

    [Fact]
    public void ToJson_IsSecretFreeVersionedDocument_WithExplicitFlags()
    {
        ShareProfile profile = TestData.Clone(TestData.Profile(), sample: TestData.SampleMarker);

        string json = ShareExport.ToJson(profile);

        Assert.DoesNotContain(TestData.SampleMarker, json);
        Assert.DoesNotContain(profile.Password, json);

        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        Assert.Equal("tsubasa-sharp.share.export", root.GetProperty("schema").GetString());
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.False(root.GetProperty("containsSecret").GetBoolean());
        Assert.False(root.GetProperty("encrypted").GetBoolean());
        Assert.Equal(ShareExport.Warning, root.GetProperty("warning").GetString());
        Assert.Contains("not an encrypted backup", root.GetProperty("warning").GetString());
        Assert.Equal(64, root.GetProperty("integritySha256").GetString()!.Length);

        JsonElement exported = root.GetProperty("profile");
        Assert.Equal(profile.Name, exported.GetProperty("name").GetString());
        Assert.Equal(profile.ServerHost, exported.GetProperty("host").GetString());
        Assert.Equal(profile.ServerPort, exported.GetProperty("port").GetInt32());
        Assert.Equal(profile.FecGeneration, exported.GetProperty("fecGeneration").GetInt32());
        Assert.Equal(profile.FecRepairs, exported.GetProperty("fecRepairs").GetInt32());
        Assert.Equal(profile.Harq, exported.GetProperty("harq").GetBoolean());
        Assert.Equal(profile.Reorder, exported.GetProperty("reorder").GetBoolean());
        Assert.Equal("tls", exported.GetProperty("obfsPrefix").GetString());
        Assert.Equal(profile.PasswordEnvironmentVariable, exported.GetProperty("passwordEnvironmentVariable").GetString());

        Assert.Equal(9, exported.EnumerateObject().Count());
        Assert.All(exported.EnumerateObject(), property =>
        {
            Assert.NotEqual("password", property.Name);
            Assert.NotEqual("secret", property.Name);
        });
    }

    [Fact]
    public void ToJson_IsDeterministic_WithUnixNewlines_AndRoundTripVerifies()
    {
        string first = ShareExport.ToJson(TestData.Profile());
        string second = ShareExport.ToJson(TestData.Profile());

        Assert.Equal(first, second);
        Assert.DoesNotContain("\r", first);
        Assert.True(ShareExport.TryVerifyJson(first, out ShareExportError error));
        Assert.Equal(ShareExportError.None, error);
    }

    [Fact]
    public void ToJson_NormalizesHost_AndVerificationPasses()
    {
        ShareProfile profile = TestData.Clone(TestData.Basic(), host: "VPN.Example.COM");
        string json = ShareExport.ToJson(profile);

        using JsonDocument document = JsonDocument.Parse(json);
        Assert.Equal("vpn.example.com", document.RootElement.GetProperty("profile").GetProperty("host").GetString());
        Assert.True(ShareExport.TryVerifyJson(json, out ShareExportError error));
        Assert.Equal(ShareExportError.None, error);
    }

    [Fact]
    public void ToJson_IsStableForBracketedIPv6AndUnicodeFields()
    {
        ShareProfile profile = TestData.Clone(TestData.Profile(), host: "[2001:DB8::1]");
        string json = ShareExport.ToJson(profile);

        using JsonDocument document = JsonDocument.Parse(json);
        Assert.Equal("2001:db8::1", document.RootElement.GetProperty("profile").GetProperty("host").GetString());
        Assert.Equal(profile.Name, document.RootElement.GetProperty("profile").GetProperty("name").GetString());
        Assert.True(ShareExport.TryVerifyJson(json, out _));
    }

    [Fact]
    public void ToText_IsSecretFreeDiagnostic_WithRedactedPasswordAndWarning()
    {
        ShareProfile profile = TestData.Clone(TestData.Profile(), host: "2001:db8::1", sample: TestData.SampleMarker);

        string text = ShareExport.ToText(profile);

        Assert.DoesNotContain(TestData.SampleMarker, text);
        Assert.DoesNotContain(profile.Password, text);
        Assert.DoesNotContain("\r", text);
        Assert.Contains("Name: " + profile.Name, text);
        Assert.Contains("Server: [2001:db8::1]:8443", text);
        Assert.Contains("FEC: generation=16, repairs=8, harq=true", text);
        Assert.Contains("Reorder: true", text);
        Assert.Contains("ObfsPrefix: tls", text);
        Assert.Contains("Password environment variable: WORK_PASSWORD", text);
        Assert.Contains("Password: <redacted>", text);
        Assert.Contains("not an encrypted backup", text);
        Assert.Equal(text, ShareExport.ToText(TestData.Clone(profile, host: "[2001:DB8::1]")));
    }

    [Fact]
    public void ToText_AndToJson_ValidateProfile_WithoutLeakingSecret()
    {
        ShareProfile invalid = TestData.Clone(TestData.Profile(), sample: TestData.SampleMarker, port: 0);

        ShareUriException jsonError = Assert.Throws<ShareUriException>(() => ShareExport.ToJson(invalid));
        Assert.Equal(ShareUriError.InvalidPort, jsonError.Error);
        Assert.DoesNotContain(TestData.SampleMarker, jsonError.Message);

        ShareUriException textError = Assert.Throws<ShareUriException>(() => ShareExport.ToText(invalid));
        Assert.Equal(ShareUriError.InvalidPort, textError.Error);
        Assert.DoesNotContain(TestData.SampleMarker, textError.Message);
    }

    [Fact]
    public void TryVerifyJson_AcceptsReformattedWhitespaceAndOneLeadingBom()
    {
        string json = ShareExport.ToJson(TestData.Profile());
        string padded = "\n\t  " + json.Replace("\n", "\n    ", StringComparison.Ordinal) + "  \r\n";

        Assert.Equal(ShareExportError.None, Verify(padded));
        Assert.Equal(ShareExportError.None, Verify("\uFEFF" + json));
        Assert.Equal(ShareExportError.EmptyInput, Verify("\uFEFF"));
        Assert.Equal(ShareExportError.InvalidJson, Verify("\uFEFF\uFEFF" + json));
    }

    [Fact]
    public void TryVerifyJson_RejectsSchemaVersionFlagAndWarningChanges()
    {
        string json = ShareExport.ToJson(TestData.Profile());

        JsonObject root = ParseObject(json);
        root["schema"] = "other.schema";
        Assert.Equal(ShareExportError.InvalidSchema, Verify(root.ToJsonString()));

        root = ParseObject(json);
        root["schemaVersion"] = 2;
        Assert.Equal(ShareExportError.UnsupportedVersion, Verify(root.ToJsonString()));

        root = ParseObject(json);
        root["containsSecret"] = true;
        Assert.Equal(ShareExportError.ContainsSecret, Verify(root.ToJsonString()));

        root = ParseObject(json);
        root["encrypted"] = true;
        Assert.Equal(ShareExportError.EncryptedFlag, Verify(root.ToJsonString()));

        root = ParseObject(json);
        root["warning"] = "encrypted backup";
        Assert.Equal(ShareExportError.InvalidField, Verify(root.ToJsonString()));
    }

    [Fact]
    public void TryVerifyJson_RejectsProfileOrChecksumTampering_WithIntegrityMismatch()
    {
        string json = ShareExport.ToJson(TestData.Profile());

        JsonObject root = ParseObject(json);
        root["profile"]!["port"] = 443;
        Assert.Equal(ShareExportError.IntegrityMismatch, Verify(root.ToJsonString()));

        root = ParseObject(json);
        root["profile"]!["name"] = "another name";
        Assert.Equal(ShareExportError.IntegrityMismatch, Verify(root.ToJsonString()));

        root = ParseObject(json);
        root["profile"]!["harq"] = false;
        Assert.Equal(ShareExportError.IntegrityMismatch, Verify(root.ToJsonString()));

        root = ParseObject(json);
        root["integritySha256"] = new string('0', 64);
        Assert.Equal(ShareExportError.IntegrityMismatch, Verify(root.ToJsonString()));

        root = ParseObject(json);
        root["integritySha256"] = "not-hex";
        Assert.Equal(ShareExportError.IntegrityMismatch, Verify(root.ToJsonString()));
    }

    [Fact]
    public void TryVerifyJson_AcceptsUppercaseHexChecksum()
    {
        string json = ShareExport.ToJson(TestData.Profile());
        JsonObject root = ParseObject(json);
        root["integritySha256"] = root["integritySha256"]!.GetValue<string>().ToUpperInvariant();

        Assert.Equal(ShareExportError.None, Verify(root.ToJsonString()));
    }

    [Fact]
    public void TryVerifyJson_RejectsSecretBearingOrUnknownPayloads()
    {
        string json = ShareExport.ToJson(TestData.Profile());

        JsonObject root = ParseObject(json);
        root["profile"]!["password"] = TestData.SampleMarker;
        Assert.Equal(ShareExportError.UnexpectedProperty, Verify(root.ToJsonString()));

        root = ParseObject(json);
        root["secret"] = TestData.SampleMarker;
        Assert.Equal(ShareExportError.UnexpectedProperty, Verify(root.ToJsonString()));

        root = ParseObject(json);
        root["profile"]!["secret"] = TestData.SampleMarker;
        Assert.Equal(ShareExportError.UnexpectedProperty, Verify(root.ToJsonString()));
    }

    [Fact]
    public void TryVerifyJson_RejectsMissingProperties()
    {
        string json = ShareExport.ToJson(TestData.Profile());

        JsonObject root = ParseObject(json);
        root.Remove("profile");
        Assert.Equal(ShareExportError.MissingProperty, Verify(root.ToJsonString()));

        root = ParseObject(json);
        root.Remove("integritySha256");
        Assert.Equal(ShareExportError.MissingProperty, Verify(root.ToJsonString()));

        root = ParseObject(json);
        root["profile"]!.AsObject().Remove("host");
        Assert.Equal(ShareExportError.MissingProperty, Verify(root.ToJsonString()));

        root = ParseObject(json);
        root["profile"]!.AsObject().Remove("passwordEnvironmentVariable");
        Assert.Equal(ShareExportError.MissingProperty, Verify(root.ToJsonString()));
    }

    [Fact]
    public void TryVerifyJson_RejectsDuplicateProperties()
    {
        string json = ShareExport.ToJson(TestData.Profile());
        string withDuplicate = "{\"schema\":\"" + ShareExport.Schema + "\"," + json.TrimStart()[1..];

        Assert.Equal(ShareExportError.DuplicateProperty, Verify(withDuplicate));
    }

    [Fact]
    public void TryVerifyJson_RejectsInvalidFieldValuesAndTypes()
    {
        string json = ShareExport.ToJson(TestData.Profile());

        JsonObject root = ParseObject(json);
        root["profile"]!["port"] = 0;
        Assert.Equal(ShareExportError.InvalidField, Verify(root.ToJsonString()));

        root = ParseObject(json);
        root["profile"]!["port"] = "443";
        Assert.Equal(ShareExportError.InvalidField, Verify(root.ToJsonString()));

        root = ParseObject(json);
        root["profile"]!["host"] = "bad host";
        Assert.Equal(ShareExportError.InvalidField, Verify(root.ToJsonString()));

        root = ParseObject(json);
        root["profile"]!["host"] = "VPN.EXAMPLE.COM";
        Assert.Equal(ShareExportError.InvalidField, Verify(root.ToJsonString()));

        root = ParseObject(json);
        root["profile"]!["obfsPrefix"] = "Off";
        Assert.Equal(ShareExportError.InvalidField, Verify(root.ToJsonString()));

        root = ParseObject(json);
        root["profile"]!["harq"] = "true";
        Assert.Equal(ShareExportError.InvalidField, Verify(root.ToJsonString()));

        root = ParseObject(json);
        root["profile"]!["harq"] = true;
        root["profile"]!["fecRepairs"] = 0;
        Assert.Equal(ShareExportError.InvalidField, Verify(root.ToJsonString()));

        root = ParseObject(json);
        root["schemaVersion"] = "1";
        Assert.Equal(ShareExportError.InvalidField, Verify(root.ToJsonString()));

        root = ParseObject(json);
        root["containsSecret"] = "false";
        Assert.Equal(ShareExportError.InvalidField, Verify(root.ToJsonString()));

        root = ParseObject(json);
        root["profile"] = "not-an-object";
        Assert.Equal(ShareExportError.InvalidField, Verify(root.ToJsonString()));
    }

    [Fact]
    public void TryVerifyJson_RejectsMalformedOrOversizedDocuments()
    {
        Assert.Equal(ShareExportError.EmptyInput, Verify(null));
        Assert.Equal(ShareExportError.EmptyInput, Verify(""));
        Assert.Equal(ShareExportError.EmptyInput, Verify("   "));
        Assert.Equal(ShareExportError.InvalidJson, Verify("not json"));
        Assert.Equal(ShareExportError.InvalidJson, Verify("[]"));
        Assert.Equal(ShareExportError.InvalidJson, Verify("{} trailing"));
        Assert.Equal(ShareExportError.InvalidJson, Verify("null"));
        Assert.Equal(ShareExportError.TooLarge, Verify(ShareExport.ToJson(TestData.Profile()) + new string(' ', ShareExport.MaxDocumentLength)));
    }
}
