using System.Text.Json.Nodes;

namespace TsubasaSharp.Rollout.Tests;

public sealed class ReleaseManifestTests
{
    private const string KeyId = "release-test";

    private static ECDsa NewKey() => ECDsa.Create(ECCurve.NamedCurves.nistP256);

    private static ReleaseManifest SampleManifest() => new()
    {
        Version = SemanticVersion.Parse("1.2.0"),
        RuntimeIdentifier = "linux-x64",
        ArtifactPath = "tsubasa-sharp-1.2.0-linux-x64.tar.gz",
        Sha256 = new string('a', 64),
        MinVersion = SemanticVersion.Parse("1.0.0"),
        ReleaseNotes = "Fixes and improvements.\nMultiline notes are allowed.",
        PublishedAt = new DateTimeOffset(2026, 12, 25, 6, 0, 0, TimeSpan.Zero),
    };

    private static (ECDsa Key, ReleaseManifestSigner Signer, ReleaseTrustStore Trust, ReleaseManifest Manifest, string Json) CreateSigned()
    {
        var key = NewKey();
        var signer = new ReleaseManifestSigner(key, KeyId);
        var manifest = SampleManifest();
        var json = signer.Sign(manifest);
        return (key, signer, new ReleaseTrustStore(signer.CreateVerificationKey()), manifest, json);
    }

    [Fact]
    public void SignAndVerify_RoundTripsAllFieldsAndExposesCanonicalPayload()
    {
        var (key, _, trust, manifest, json) = CreateSigned();
        using (key)
        {
            var verified = ReleaseManifestVerifier.Verify(json, trust);

            Assert.Equal(KeyId, verified.KeyId);
            Assert.Equal(ReleaseManifestVerifier.SignatureAlgorithm, verified.Algorithm);
            Assert.Equal(manifest, verified.Manifest);
            Assert.Equal(manifest.Version, verified.Manifest.Version);
            Assert.Equal(manifest.MinVersion, verified.Manifest.MinVersion);
            Assert.Equal(manifest.ReleaseNotes, verified.Manifest.ReleaseNotes);
            Assert.Equal(manifest.PublishedAt, verified.Manifest.PublishedAt);
            Assert.Equal(manifest.Sha256, verified.Manifest.Sha256);

            var canonicalText = Encoding.UTF8.GetString(verified.CanonicalPayload.Span);
            Assert.DoesNotContain("\"signature\"", canonicalText, StringComparison.Ordinal);
            Assert.Contains("\"schema\":\"tsubasa.release-manifest\"", canonicalText, StringComparison.Ordinal);
            Assert.StartsWith("{\"artifact\":", canonicalText, StringComparison.Ordinal);

            var signature = Convert.FromBase64String(JsonNode.Parse(json)!["signature"]!["value"]!.GetValue<string>());
            Assert.Equal(64, signature.Length);
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(key.ExportSubjectPublicKeyInfo(), out _);
            Assert.True(ecdsa.VerifyData(verified.CanonicalPayload.Span, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        }
    }

    [Fact]
    public void Verify_OptionalFieldsMayBeAbsent()
    {
        using var key = NewKey();
        var signer = new ReleaseManifestSigner(key, KeyId);
        var trust = new ReleaseTrustStore(signer.CreateVerificationKey());
        var manifest = new ReleaseManifest
        {
            Version = SemanticVersion.Parse("2.0.0-rc.1"),
            RuntimeIdentifier = "win-x64",
            ArtifactPath = "release.zip",
            Sha256 = new string('b', 64),
            PublishedAt = new DateTimeOffset(2027, 1, 2, 3, 4, 5, TimeSpan.Zero),
        };

        var verified = ReleaseManifestVerifier.Verify(Encoding.UTF8.GetBytes(signer.Sign(manifest)), trust);

        Assert.Null(verified.Manifest.MinVersion);
        Assert.Null(verified.Manifest.ReleaseNotes);
        Assert.Equal(manifest, verified.Manifest);
    }

    [Fact]
    public void Verify_AcceptsReformattedAndReorderedJson()
    {
        var (key, _, trust, manifest, json) = CreateSigned();
        using (key)
        {
            var original = JsonNode.Parse(json)!.AsObject();
            var reordered = new JsonObject();
            foreach (var pair in original.Reverse().ToArray())
            {
                reordered[pair.Key] = pair.Value?.DeepClone();
            }

            var reformatted = reordered.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            Assert.NotEqual(json, reformatted);

            var verified = ReleaseManifestVerifier.Verify(reformatted, trust);
            Assert.Equal(manifest, verified.Manifest);
        }
    }

    [Fact]
    public void Verify_CanonicalPayloadIsIndependentOfWhitespaceAndPropertyOrder()
    {
        var (key, _, trust, _, json) = CreateSigned();
        using (key)
        {
            var first = ReleaseManifestVerifier.Verify(json, trust);
            var node = JsonNode.Parse(json)!.AsObject();
            var reordered = new JsonObject();
            foreach (var pair in node.Reverse().ToArray())
            {
                reordered[pair.Key] = pair.Value?.DeepClone();
            }

            var second = ReleaseManifestVerifier.Verify(reordered.ToJsonString(), trust);
            Assert.Equal(first.CanonicalPayload.ToArray(), second.CanonicalPayload.ToArray());
        }
    }

    [Fact]
    public void Verify_TamperedSignedField_IsRejectedAsInvalidSignature()
    {
        var (key, _, trust, _, json) = CreateSigned();
        using (key)
        {
            var node = JsonNode.Parse(json)!.AsObject();
            node["releaseNotes"] = "Tampered notes";
            var tampered = node.ToJsonString();

            var ex = Assert.Throws<ReleaseManifestException>(() => ReleaseManifestVerifier.Verify(tampered, trust));
            Assert.Equal(ReleaseManifestError.InvalidSignature, ex.Error);

            var versionNode = JsonNode.Parse(json)!.AsObject();
            versionNode["version"] = "9.9.9";
            var versionEx = Assert.Throws<ReleaseManifestException>(() => ReleaseManifestVerifier.Verify(versionNode.ToJsonString(), trust));
            Assert.Equal(ReleaseManifestError.InvalidSignature, versionEx.Error);
        }
    }

    [Fact]
    public void Verify_WrongSignerClaimingSameKeyId_IsRejectedAsInvalidSignature()
    {
        using var trustedKey = NewKey();
        using var rogueKey = NewKey();
        var trust = new ReleaseTrustStore(ReleaseVerificationKey.FromKey("primary", trustedKey));
        var rogueSigner = new ReleaseManifestSigner(rogueKey, "primary");
        var json = rogueSigner.Sign(SampleManifest());

        var ex = Assert.Throws<ReleaseManifestException>(() => ReleaseManifestVerifier.Verify(json, trust));
        Assert.Equal(ReleaseManifestError.InvalidSignature, ex.Error);
    }

    [Fact]
    public void Verify_UnknownKeyId_IsRejectedBeforeSignatureCheck()
    {
        using var trustedKey = NewKey();
        using var rogueKey = NewKey();
        var trust = new ReleaseTrustStore(ReleaseVerificationKey.FromKey("primary", trustedKey));
        var json = new ReleaseManifestSigner(rogueKey, "some-other-key").Sign(SampleManifest());

        var ex = Assert.Throws<ReleaseManifestException>(() => ReleaseManifestVerifier.Verify(json, trust));
        Assert.Equal(ReleaseManifestError.UnknownKey, ex.Error);
    }

    [Fact]
    public void TrustStore_SupportsMultipleKeysAndExportsPem()
    {
        using var firstKey = NewKey();
        using var secondKey = NewKey();
        var first = ReleaseVerificationKey.FromKey("first", firstKey);
        var second = new ReleaseVerificationKey("second", secondKey.ExportSubjectPublicKeyInfoPem());
        var trust = new ReleaseTrustStore(first, second);

        Assert.Equal(2, trust.Count);
        Assert.Equal(["first", "second"], trust.KeyIds);
        Assert.Contains("PUBLIC KEY", first.ExportPem(), StringComparison.Ordinal);

        var json = new ReleaseManifestSigner(secondKey, "second").Sign(SampleManifest());
        var verified = ReleaseManifestVerifier.Verify(json, trust);
        Assert.Equal("second", verified.KeyId);
    }

    [Fact]
    public void TrustStore_RejectsEmptyAndDuplicateKeys()
    {
        using var key = NewKey();
        Assert.Throws<ArgumentException>(() => new ReleaseTrustStore());
        Assert.Throws<ArgumentException>(() => new ReleaseTrustStore(ReleaseVerificationKey.FromKey("same", key), ReleaseVerificationKey.FromKey("same", key)));
        Assert.Throws<ArgumentException>(() => new ReleaseVerificationKey("bad key", key.ExportSubjectPublicKeyInfoPem()));
        Assert.Throws<ArgumentException>(() => new ReleaseVerificationKey("bad/key", key.ExportSubjectPublicKeyInfoPem()));
    }

    [Fact]
    public void Keys_OnlyAcceptEcdsaP256()
    {
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        Assert.Throws<ArgumentException>(() => new ReleaseManifestSigner(p384, "k"));
        Assert.Throws<ArgumentException>(() => ReleaseVerificationKey.FromKey("k", p384));
        Assert.Throws<ArgumentException>(() => new ReleaseVerificationKey("k", p384.ExportSubjectPublicKeyInfoPem()));
        Assert.Throws<ArgumentException>(() => new ReleaseVerificationKey("k", Encoding.UTF8.GetBytes("not a key")));
    }

    [Fact]
    public void Verify_DuplicateProperties_AreRejected()
    {
        var (key, _, trust, _, json) = CreateSigned();
        using (key)
        {
            var marker = "\"version\": \"1.2.0\",";
            var index = json.IndexOf(marker, StringComparison.Ordinal);
            Assert.True(index >= 0);
            var duplicated = json.Insert(index + marker.Length, "\n  " + marker);

            var ex = Assert.Throws<ReleaseManifestException>(() => ReleaseManifestVerifier.Verify(duplicated, trust));
            Assert.Equal(ReleaseManifestError.DuplicateProperty, ex.Error);
        }
    }

    [Fact]
    public void Verify_UnknownMissingAndMalformedStructure_AreRejectedBeforeSignatureCheck()
    {
        var (key, _, trust, _, json) = CreateSigned();
        using (key)
        {
            var unknown = JsonNode.Parse(json)!.AsObject();
            unknown["unexpected"] = "value";
            Assert.Equal(ReleaseManifestError.UnknownProperty, Assert.Throws<ReleaseManifestException>(() => ReleaseManifestVerifier.Verify(unknown.ToJsonString(), trust)).Error);

            var missing = JsonNode.Parse(json)!.AsObject();
            missing.Remove("sha256");
            Assert.Equal(ReleaseManifestError.MissingProperty, Assert.Throws<ReleaseManifestException>(() => ReleaseManifestVerifier.Verify(missing.ToJsonString(), trust)).Error);

            var noSignature = JsonNode.Parse(json)!.AsObject();
            noSignature.Remove("signature");
            Assert.Equal(ReleaseManifestError.MissingProperty, Assert.Throws<ReleaseManifestException>(() => ReleaseManifestVerifier.Verify(noSignature.ToJsonString(), trust)).Error);

            Assert.Equal(ReleaseManifestError.Malformed, Assert.Throws<ReleaseManifestException>(() => ReleaseManifestVerifier.Verify("{not json", trust)).Error);
            Assert.Equal(ReleaseManifestError.Malformed, Assert.Throws<ReleaseManifestException>(() => ReleaseManifestVerifier.Verify("[]", trust)).Error);
            var floatSchema = json.Replace("\"schemaVersion\": 1,", "\"schemaVersion\": 1.5,", StringComparison.Ordinal);
            Assert.Equal(ReleaseManifestError.Malformed, Assert.Throws<ReleaseManifestException>(() => ReleaseManifestVerifier.Verify(floatSchema, trust)).Error);

            var badSignature = JsonNode.Parse(json)!.AsObject();
            badSignature["signature"]!["value"] = "not base64 !!!";
            Assert.Equal(ReleaseManifestError.InvalidSignature, Assert.Throws<ReleaseManifestException>(() => ReleaseManifestVerifier.Verify(badSignature.ToJsonString(), trust)).Error);

            var shortSignature = JsonNode.Parse(json)!.AsObject();
            shortSignature["signature"]!["value"] = Convert.ToBase64String(new byte[10]);
            Assert.Equal(ReleaseManifestError.InvalidSignature, Assert.Throws<ReleaseManifestException>(() => ReleaseManifestVerifier.Verify(shortSignature.ToJsonString(), trust)).Error);

            Assert.Equal(ReleaseManifestError.TooLarge, Assert.Throws<ReleaseManifestException>(() => ReleaseManifestVerifier.Verify(json, trust, maxManifestBytes: 128)).Error);
        }
    }

    [Fact]
    public void Verify_UnsupportedAlgorithm_IsRejected()
    {
        var (key, _, trust, _, json) = CreateSigned();
        using (key)
        {
            var node = JsonNode.Parse(json)!.AsObject();
            node["signature"]!["algorithm"] = "rsa-pkcs1-sha256";

            var ex = Assert.Throws<ReleaseManifestException>(() => ReleaseManifestVerifier.Verify(node.ToJsonString(), trust));
            Assert.Equal(ReleaseManifestError.UnsupportedAlgorithm, ex.Error);
        }
    }

    [Fact]
    public void Verify_SignedUnsupportedSchema_IsRejectedAfterSignatureCheck()
    {
        var (key, _, trust, _, json) = CreateSigned();
        using (key)
        {
            var wrongSchema = TestArchive.ReSign(json, key, KeyId, node => node["schema"] = "other.manifest");
            Assert.Equal(ReleaseManifestError.UnsupportedSchema, Assert.Throws<ReleaseManifestException>(() => ReleaseManifestVerifier.Verify(wrongSchema, trust)).Error);

            var wrongVersion = TestArchive.ReSign(json, key, KeyId, node => node["schemaVersion"] = 2);
            Assert.Equal(ReleaseManifestError.UnsupportedSchema, Assert.Throws<ReleaseManifestException>(() => ReleaseManifestVerifier.Verify(wrongVersion, trust)).Error);

            var stringVersion = TestArchive.ReSign(json, key, KeyId, node => node["schemaVersion"] = "1");
            Assert.Equal(ReleaseManifestError.UnsupportedSchema, Assert.Throws<ReleaseManifestException>(() => ReleaseManifestVerifier.Verify(stringVersion, trust)).Error);

        }
    }

    [Fact]
    public void Verify_SignedInvalidFields_AreRejectedAfterSignatureCheck()
    {
        var (key, _, trust, _, json) = CreateSigned();
        using (key)
        {
            var cases = new (string Name, Action<JsonObject> Mutate)[]
            {
                ("version partial", node => node["version"] = "1.2"),
                ("version prefix", node => node["version"] = "v1.2.3"),
                ("version too long", node => node["version"] = "1.2.3-" + new string('a', 70)),
                ("runtime uppercase", node => node["runtimeIdentifier"] = "Linux-X64"),
                ("runtime traversal", node => node["runtimeIdentifier"] = "../linux"),
                ("artifact traversal", node => node["artifact"] = "../install.zip"),
                ("artifact absolute", node => node["artifact"] = "/tmp/install.zip"),
                ("artifact backslash", node => node["artifact"] = "dist\\install.zip"),
                ("artifact wrong suffix", node => node["artifact"] = "install.rar"),
                ("sha uppercase", node => node["sha256"] = new string('A', 64)),
                ("sha short", node => node["sha256"] = "abcd"),
                ("minVersion above version", node => node["minVersion"] = "2.0.0"),
                ("minVersion invalid", node => node["minVersion"] = "latest"),
                ("notes control char", node => node["releaseNotes"] = "bad\u0001note"),
                ("notes too long", node => node["releaseNotes"] = new string('x', 20_000)),
                ("notes wrong type", node => node["releaseNotes"] = 5),
                ("published no zone", node => node["publishedAt"] = "2026-12-25T00:00:00"),
                ("published non-UTC", node => node["publishedAt"] = "2026-12-25T00:00:00+02:00"),
                ("published garbage", node => node["publishedAt"] = "yesterday"),
                ("published wrong type", node => node["publishedAt"] = 12),
            };

            foreach (var (name, mutate) in cases)
            {
                var resigned = TestArchive.ReSign(json, key, KeyId, mutate);
                var ex = Assert.Throws<ReleaseManifestException>(() => ReleaseManifestVerifier.Verify(resigned, trust));
                Assert.True(ex.Error == ReleaseManifestError.InvalidField, $"Case '{name}' produced {ex.Error}: {ex.Message}");
            }
        }
    }

    [Fact]
    public void Signer_RejectsInvalidManifests()
    {
        using var key = NewKey();
        var signer = new ReleaseManifestSigner(key, KeyId);
        var valid = SampleManifest();
        var cases = new (string Name, ReleaseManifest Manifest)[]
        {
            ("runtime identifier", valid with { RuntimeIdentifier = "linux x64" }),
            ("runtime uppercase", valid with { RuntimeIdentifier = "LINUX-X64" }),
            ("artifact traversal", valid with { ArtifactPath = "../evil.zip" }),
            ("artifact absolute", valid with { ArtifactPath = "/evil.zip" }),
            ("artifact extension", valid with { ArtifactPath = "release.exe" }),
            ("uppercase sha", valid with { Sha256 = new string('A', 64) }),
            ("short sha", valid with { Sha256 = "abcd" }),
            ("minVersion newer", valid with { MinVersion = SemanticVersion.Parse("2.0.0") }),
            ("non-UTC publishedAt", valid with { PublishedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.FromHours(2)) }),
            ("control char in notes", valid with { ReleaseNotes = "bad\u0007" }),
            ("notes too long", valid with { ReleaseNotes = new string('x', 20_000) }),
            ("null artifact", valid with { ArtifactPath = null! }),
        };

        foreach (var (name, manifest) in cases)
        {
            var ex = Assert.Throws<ReleaseManifestException>(() => signer.Sign(manifest));
            Assert.True(ex.Error == ReleaseManifestError.InvalidField, $"Case '{name}' produced {ex.Error}: {ex.Message}");
        }
    }
}
