using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace TsubasaSharp.Update.Tests;

public sealed class FeedVerificationTests
{
    private const string PythonKeyId = "python-fixture-key-2026";

    [Fact]
    public void PythonSignedFixtureVerifiesAndMatchesCanonicalPayload()
    {
        string feedJson = File.ReadAllText(TestSupport.FixturePath("python-signed-feed.json"));
        string publicPem = File.ReadAllText(TestSupport.FixturePath("python-signed-public.pem"));
        byte[] expectedCanonical = File.ReadAllBytes(TestSupport.FixturePath("python-signed-canonical.json"));
        var trustStore = new UpdateTrustStore([UpdateVerificationKey.Parse(PythonKeyId, publicPem)]);
        var feedUri = new Uri("https://updates.example.test/releases/latest.json");

        VerifiedUpdateFeed feed = UpdateFeedVerifier.Verify(feedJson, trustStore, feedUri);

        Assert.Equal("stable", feed.Channel);
        Assert.Equal("1.4.0", feed.Version.ToString());
        Assert.Equal("0123456789abcdef0123456789abcdef01234567", feed.Commit);
        Assert.Equal("1.0.0", feed.MinVersion?.ToString());
        Assert.Equal(PythonKeyId, feed.KeyId);
        Assert.Equal("安全更新\nFixes & improvements: <checked>.", feed.ReleaseNotes);
        Assert.Equal(4, feed.Assets.Count);
        Assert.Equal(expectedCanonical, feed.CanonicalPayload);
        Assert.DoesNotContain("\"signature\":", Encoding.UTF8.GetString(feed.CanonicalPayload.Span));
        Assert.Contains("\"assets\":[", Encoding.UTF8.GetString(feed.CanonicalPayload.Span));
        VerifiedUpdateAsset windows = feed.Assets[0];
        Assert.Equal(UpdatePlatform.Windows, windows.Platform);
        Assert.Equal(UpdateAssetKind.Installer, windows.Kind);
        Assert.Equal("win-x64", windows.Rid);
        Assert.Null(windows.Abis);
        Assert.Equal("https://updates.example.test/releases/TsubasaSharp-1.4.0-win-x64-setup.zip", windows.DownloadUri.AbsoluteUri);
        VerifiedUpdateAsset android = feed.Assets[3];
        Assert.Equal(UpdatePlatform.Android, android.Platform);
        Assert.Equal(UpdateAssetKind.Apk, android.Kind);
        Assert.Null(android.Rid);
        Assert.Equal("arm64-v8a", Assert.Single(android.Abis!));
    }

    [Fact]
    public void DefaultTrustStoreEmbedsDemoKeyOnly()
    {
        Assert.Equal("tsubasa-demo-2026", UpdateTrustStore.DefaultKeyId);
        Assert.Single(UpdateTrustStore.Default.Keys);
        Assert.True(UpdateTrustStore.Default.TryGetKey("tsubasa-demo-2026", out UpdateVerificationKey key));
        string exported = key.ExportPem();
        Assert.Contains("-----BEGIN PUBLIC KEY-----", exported);
        Assert.DoesNotContain("PRIVATE KEY", exported);
        Assert.Contains("MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE", exported);
    }

    [Fact]
    public void CanonicalizationMatchesPythonEscapingAndCodePointKeyOrder()
    {
        const string raw = "{\"\\uE000\":1,\"\\uD83D\\uDE00\":2,\"z\":null,\"assets\":[{\"size\":10,\"name\":\"caf\\u00e9 \\uD83D\\uDE00 \\\"quoted\\\" \\\\ slash \\n tab\\t ctrl\\u0001\"},true,false,-3],\"B\":\"line\\u2028sep\"}";
        const string expected = "{\"B\":\"line\u2028sep\",\"assets\":[{\"name\":\"café 😀 \\\"quoted\\\" \\\\ slash \\n tab\\t ctrl\\u0001\",\"size\":10},true,false,-3],\"z\":null,\"\uE000\":1,\"\U0001F600\":2}";

        using JsonDocument document = UpdateFeedJson.ParseStrict(Encoding.UTF8.GetBytes(raw));
        byte[] canonical = UpdateFeedJson.CanonicalizePayload(document.RootElement);

        Assert.Equal(expected, Encoding.UTF8.GetString(canonical));
        Assert.Equal(Encoding.UTF8.GetByteCount(expected), canonical.Length);
    }

    [Fact]
    public void TamperedSignedFieldsAreRejectedBeforeSchemaUse()
    {
        using var key = TestSupport.NewKey();
        string signed = TestSupport.CreateSignedFeed(key);

        string[] mutations =
        [
            "\"version\": \"1.4.0\" -> \"1.4.1\"",
            "\"sha256\" -> zeros",
            "\"size\" -> 1025",
            "\"releaseNotes\" -> changed",
        ];
        foreach (string mutation in mutations)
        {
            JsonObject feed = JsonNode.Parse(signed)!.AsObject();
            if (mutation.StartsWith("\"version\"", StringComparison.Ordinal)) feed["version"] = "1.4.1";
            else if (mutation.StartsWith("\"sha256\"", StringComparison.Ordinal)) feed["assets"]![0]!["sha256"] = new string('0', 64);
            else if (mutation.StartsWith("\"size\"", StringComparison.Ordinal)) feed["assets"]![0]!["size"] = 1025;
            else feed["releaseNotes"] = "changed";
            UpdateFeedException ex = Assert.Throws<UpdateFeedException>(() => TestSupport.VerifyFeed(feed.ToJsonString(), key));
            Assert.Equal(UpdateFeedError.InvalidSignature, ex.Error);
        }
    }

    [Fact]
    public void TamperedSignatureBytesAreRejected()
    {
        using var key = TestSupport.NewKey();
        JsonObject feed = JsonNode.Parse(TestSupport.CreateSignedFeed(key))!.AsObject();
        byte[] signature = Convert.FromBase64String(feed["signature"]!["value"]!.GetValue<string>());
        signature[0] ^= 0x01;
        feed["signature"]!["value"] = Convert.ToBase64String(signature);

        UpdateFeedException ex = Assert.Throws<UpdateFeedException>(() => TestSupport.VerifyFeed(feed.ToJsonString(), key));

        Assert.Equal(UpdateFeedError.InvalidSignature, ex.Error);
    }

    [Fact]
    public void WrongKeyUnknownKeyAndUnsupportedAlgorithmAreRejected()
    {
        using var trusted = TestSupport.NewKey();
        using var other = TestSupport.NewKey();
        string sameKeyIdOtherKey = TestSupport.CreateSignedFeed(other);
        UpdateFeedException wrongKey = Assert.Throws<UpdateFeedException>(() => TestSupport.VerifyFeed(sameKeyIdOtherKey, trusted));
        Assert.Equal(UpdateFeedError.InvalidSignature, wrongKey.Error);

        using var unknown = TestSupport.NewKey("unknown-key-2026");
        string unknownKeyFeed = TestSupport.CreateSignedFeed(unknown);
        UpdateFeedException unknownKey = Assert.Throws<UpdateFeedException>(() => TestSupport.VerifyFeed(unknownKeyFeed, trusted));
        Assert.Equal(UpdateFeedError.UnknownKey, unknownKey.Error);

        JsonObject feed = JsonNode.Parse(TestSupport.CreateSignedFeed(trusted))!.AsObject();
        feed["signature"]!["algorithm"] = "rsa-pss-sha256";
        UpdateFeedException algorithm = Assert.Throws<UpdateFeedException>(() => TestSupport.VerifyFeed(feed.ToJsonString(), trusted));
        Assert.Equal(UpdateFeedError.UnsupportedAlgorithm, algorithm.Error);
    }

    [Fact]
    public void SignatureEnvelopeStructureAndEncodingAreStrict()
    {
        using var key = TestSupport.NewKey();
        string signed = TestSupport.CreateSignedFeed(key);

        JsonObject missing = JsonNode.Parse(signed)!.AsObject();
        missing.Remove("signature");
        Assert.Equal(UpdateFeedError.MissingProperty, Assert.Throws<UpdateFeedException>(() => TestSupport.VerifyFeed(missing.ToJsonString(), key)).Error);

        string[] invalidValues =
        [
            "abc",
            " \"not-short\" ",
        ];
        JsonObject original = JsonNode.Parse(signed)!.AsObject();
        string originalValue = original["signature"]!["value"]!.GetValue<string>();
        string[] extraValue = [originalValue + "=", originalValue[..^1] + "A=", " " + originalValue];
        foreach (string value in extraValue.Concat(invalidValues))
        {
            JsonObject mutated = JsonNode.Parse(signed)!.AsObject();
            mutated["signature"]!["value"] = value;
            Assert.Equal(UpdateFeedError.InvalidSignature, Assert.Throws<UpdateFeedException>(() => TestSupport.VerifyFeed(mutated.ToJsonString(), key)).Error);
        }

        JsonObject extraProperty = JsonNode.Parse(signed)!.AsObject();
        extraProperty["signature"]!["extra"] = true;
        Assert.Equal(UpdateFeedError.InvalidSignature, Assert.Throws<UpdateFeedException>(() => TestSupport.VerifyFeed(extraProperty.ToJsonString(), key)).Error);

        JsonObject missingMember = JsonNode.Parse(signed)!.AsObject();
        missingMember["signature"]!.AsObject().Remove("keyId");
        Assert.Equal(UpdateFeedError.InvalidSignature, Assert.Throws<UpdateFeedException>(() => TestSupport.VerifyFeed(missingMember.ToJsonString(), key)).Error);
    }

    [Fact]
    public void DuplicatePropertiesAnywhereAreRejected()
    {
        using var key = TestSupport.NewKey();
        string signed = TestSupport.CreateSignedFeed(key);

        string duplicateVersion = signed.Replace("\"schemaVersion\": 1,", "\"schemaVersion\": 1,\n  \"version\": \"9.9.9\",", StringComparison.Ordinal);
        Assert.NotEqual(signed, duplicateVersion);
        Assert.Equal(UpdateFeedError.DuplicateProperty, Assert.Throws<UpdateFeedException>(() => TestSupport.VerifyFeed(duplicateVersion, key)).Error);

        string duplicateAsset = signed.Replace("\"platform\": \"windows\",", "\"platform\": \"windows\",\n        \"platform\": \"linux\",", StringComparison.Ordinal);
        Assert.NotEqual(signed, duplicateAsset);
        Assert.Equal(UpdateFeedError.DuplicateProperty, Assert.Throws<UpdateFeedException>(() => TestSupport.VerifyFeed(duplicateAsset, key)).Error);

        string duplicateSignature = signed.Replace("\"algorithm\": \"ecdsa-p256-sha256\",", "\"algorithm\": \"ecdsa-p256-sha256\",\n    \"algorithm\": \"ecdsa-p256-sha256\",", StringComparison.Ordinal);
        Assert.NotEqual(signed, duplicateSignature);
        Assert.Equal(UpdateFeedError.DuplicateProperty, Assert.Throws<UpdateFeedException>(() => TestSupport.VerifyFeed(duplicateSignature, key)).Error);
    }

    [Fact]
    public void SignedUnknownAndMissingFieldsAreRejectedAfterSignatureVerification()
    {
        using var key = TestSupport.NewKey();

        string WithMutation(Action<JsonObject> mutate)
        {
            JsonObject feed = TestSupport.BuildUnsignedFeed("1.4.0", TestSupport.DefaultAssets());
            mutate(feed);
            return TestSupport.SignFeed(feed, key.Key, key.KeyId);
        }

        Assert.Equal(UpdateFeedError.UnknownProperty, Assert.Throws<UpdateFeedException>(() => TestSupport.VerifyFeed(WithMutation(f => f["unexpected"] = true), key)).Error);
        Assert.Equal(UpdateFeedError.UnknownProperty, Assert.Throws<UpdateFeedException>(() => TestSupport.VerifyFeed(WithMutation(f => f["assets"]![0]!["unexpected"] = true), key)).Error);
        Assert.Equal(UpdateFeedError.MissingProperty, Assert.Throws<UpdateFeedException>(() => TestSupport.VerifyFeed(WithMutation(f => f.Remove("commit")), key)).Error);
        Assert.Equal(UpdateFeedError.MissingProperty, Assert.Throws<UpdateFeedException>(() => TestSupport.VerifyFeed(WithMutation(f => f["assets"]![0]!.AsObject().Remove("sha256")), key)).Error);
        Assert.Equal(UpdateFeedError.UnsupportedSchema, Assert.Throws<UpdateFeedException>(() => TestSupport.VerifyFeed(WithMutation(f => f["schema"] = "tsubasa.update-feed.v2"), key)).Error);
        Assert.Equal(UpdateFeedError.UnsupportedSchema, Assert.Throws<UpdateFeedException>(() => TestSupport.VerifyFeed(WithMutation(f => f["schemaVersion"] = 2), key)).Error);
    }

    [Fact]
    public void InvalidSignedFieldsAreRejected()
    {
        using var key = TestSupport.NewKey();
        string WithMutation(Action<JsonObject> mutate)
        {
            JsonObject feed = TestSupport.BuildUnsignedFeed("1.4.0", TestSupport.DefaultAssets());
            mutate(feed);
            return TestSupport.SignFeed(feed, key.Key, key.KeyId);
        }

        var mutations = new (string Name, Action<JsonObject> Mutate)[]
        {
            ("bad semver", f => f["version"] = "1.4"),
            ("leading zero semver", f => f["version"] = "01.4.0"),
            ("uppercase channel", f => f["channel"] = "Stable"),
            ("bad commit", f => f["commit"] = "xyz"),
            ("non-UTC offset", f => f["publishedAt"] = "2026-06-01T12:00:00+02:00"),
            ("minVersion greater", f => f["minVersion"] = "9.0.0"),
            ("control in notes", f => f["releaseNotes"] = "bad\u0001note"),
            ("empty assets", f => f["assets"] = new JsonArray()),
            ("traversal file", f => f["assets"]![0]!["file"] = "../evil.zip"),
            ("percent encoded traversal file", f => f["assets"]![0]!["file"] = "%2e%2e/evil.zip"),
            ("percent encoded segment", f => f["assets"]![0]!["file"] = "dir/%2e%2e/evil.zip"),
            ("query in file", f => f["assets"]![0]!["file"] = "Tsubasa.zip?download=1"),
            ("fragment in file", f => f["assets"]![0]!["file"] = "Tsubasa.zip#fragment"),
            ("build metadata version", f => f["version"] = "1.4.0+build.5"),
            ("build metadata minVersion", f => f["minVersion"] = "1.0.0+build.5"),
            ("device file", f => f["assets"]![0]!["file"] = "dir/CON.txt"),
            ("uppercase sha", f => f["assets"]![0]!["sha256"] = new string('A', 64)),
            ("negative size", f => f["assets"]![0]!["size"] = -1),
            ("over client cap", f => f["assets"]![0]!["size"] = UpdateLimits.MaxAssetBytes + 1),
            ("android rid", f => f["assets"]![3]!["rid"] = "android-arm64"),
            ("android missing abis", f => f["assets"]![3]!.AsObject().Remove("abis")),
            ("windows abis", f => f["assets"]![0]!["abis"] = new JsonArray("arm64-v8a")),
            ("windows apk", f => f["assets"]![0]!["kind"] = "apk"),
            ("duplicate file", f => f["assets"]![1]!["file"] = f["assets"]![0]!["file"]!.GetValue<string>()),
            ("duplicate slot", f => { f["assets"]![1]!["platform"] = "windows"; f["assets"]![1]!["kind"] = "installer"; f["assets"]![1]!["rid"] = "win-x64"; }),
        };

        foreach ((string name, Action<JsonObject> mutate) in mutations)
        {
            string json = WithMutation(mutate);
            UpdateFeedException ex = Assert.Throws<UpdateFeedException>(() => TestSupport.VerifyFeed(json, key));
            Assert.True(ex.Error is UpdateFeedError.InvalidField or UpdateFeedError.UnknownProperty, $"{name}: got {ex.Error}");
        }
    }

    [Fact]
    public void MalformedJsonAndByteOrderMarkAreRejected()
    {
        using var key = TestSupport.NewKey();
        string signed = TestSupport.CreateSignedFeed(key);
        Uri uri = TestSupport.DefaultFeedUri;

        byte[] bom = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(signed)];
        Assert.Equal(UpdateFeedError.Malformed, Assert.Throws<UpdateFeedException>(() => UpdateFeedVerifier.Verify(bom, key.Trust, uri)).Error);
        foreach (byte[] input in new[]
        {
            Encoding.UTF8.GetBytes("{\"schema\": \"x\",}"),
            Encoding.UTF8.GetBytes("// comment\n{}"),
            Encoding.UTF8.GetBytes("[1,2,3]"),
            Encoding.UTF8.GetBytes(""),
            new byte[] { 0xFF, 0xFE },
        })
        {
            Assert.Equal(UpdateFeedError.Malformed, Assert.Throws<UpdateFeedException>(() => UpdateFeedVerifier.Verify(input, key.Trust, uri)).Error);
        }
    }

    [Fact]
    public void FeedSizeAndUriPolicyAreEnforcedBeforeParsing()
    {
        using var key = TestSupport.NewKey();
        string signed = TestSupport.CreateSignedFeed(key);

        byte[] tooLarge = new byte[UpdateLimits.MaxFeedBytes + 1];
        Array.Fill(tooLarge, (byte)' ');
        Assert.Equal(UpdateFeedError.TooLarge, Assert.Throws<UpdateFeedException>(() => UpdateFeedVerifier.Verify(tooLarge, key.Trust, TestSupport.DefaultFeedUri)).Error);

        var plainHttp = new Uri("http://updates.example.test/latest.json");
        Assert.Equal(UpdateFeedError.InsecureUri, Assert.Throws<UpdateFeedException>(() => UpdateFeedVerifier.Verify(signed, key.Trust, plainHttp)).Error);

        var loopback = new Uri("http://127.0.0.1:5100/releases/latest.json");
        Assert.Equal(UpdateFeedError.InsecureUri, Assert.Throws<UpdateFeedException>(() => UpdateFeedVerifier.Verify(signed, key.Trust, loopback)).Error);
        VerifiedUpdateFeed verified = UpdateFeedVerifier.Verify(signed, key.Trust, loopback, allowInsecureLoopbackForTests: true);
        Assert.Equal("http://127.0.0.1:5100/releases/TsubasaSharp-1.4.0-win-x64.zip", verified.Assets[0].DownloadUri.AbsoluteUri);
    }

    [Fact]
    public void TrustStoreRejectsPrivateWrongCurveAndDuplicateKeys()
    {
        using var p256 = TestSupport.NewKey();
        string privatePem = p256.Key.ExportPkcs8PrivateKeyPem();
        Assert.Throws<ArgumentException>(() => UpdateVerificationKey.Parse("some-key", privatePem));

        using ECDsa p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        Assert.Throws<ArgumentException>(() => UpdateVerificationKey.FromKey("some-key", p384));
        Assert.Throws<ArgumentException>(() => UpdateVerificationKey.Parse("bad key id!", p256.Key.ExportSubjectPublicKeyInfoPem()));
        UpdateVerificationKey parsed = UpdateVerificationKey.Parse("some-key", p256.Key.ExportSubjectPublicKeyInfoPem());
        Assert.Equal(p256.Key.ExportSubjectPublicKeyInfoPem(), parsed.ExportPem());
        UpdateVerificationKey parsedAgain = UpdateVerificationKey.Parse("some-key", p256.Key.ExportSubjectPublicKeyInfoPem());
        Assert.Throws<ArgumentException>(() => new UpdateTrustStore([]));
        Assert.Throws<ArgumentException>(() => new UpdateTrustStore([parsed, parsed]));
        Assert.Throws<ArgumentException>(() => new UpdateTrustStore([parsed, parsedAgain]));
    }
}
