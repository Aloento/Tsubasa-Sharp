using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TsubasaSharp.Rollout;

/// <summary>
/// Verifies the ECDSA P-256 signature of a release manifest before any manifest field is parsed or trusted.
/// The signature covers the canonical manifest bytes with the top-level <c>signature</c> property removed.
/// </summary>
public static class ReleaseManifestVerifier
{
    public const string Schema = "tsubasa.release-manifest";
    public const int SchemaVersion = 1;
    public const string SignatureAlgorithm = "ecdsa-p256-sha256";
    public const int DefaultMaxManifestBytes = 64 * 1024;

    private const int SignatureLength = 64;

    private static readonly string[] AllowedTopLevelProperties =
    [
        "schema", "schemaVersion", "version", "runtimeIdentifier", "artifact", "sha256",
        "minVersion", "releaseNotes", "publishedAt", "signature",
    ];

    private static readonly string[] RequiredTopLevelProperties =
    [
        "schema", "schemaVersion", "version", "runtimeIdentifier", "artifact", "sha256", "publishedAt", "signature",
    ];

    private static readonly string[] AllowedSignatureProperties = ["algorithm", "keyId", "value"];

    public static VerifiedReleaseManifest Verify(string json, ReleaseTrustStore trustStore, int maxManifestBytes = DefaultMaxManifestBytes)
    {
        ArgumentNullException.ThrowIfNull(json);
        var bytes = Encoding.UTF8.GetBytes(json);
        return Verify(bytes, trustStore, maxManifestBytes);
    }

    public static VerifiedReleaseManifest Verify(ReadOnlyMemory<byte> utf8Json, ReleaseTrustStore trustStore, int maxManifestBytes = DefaultMaxManifestBytes)
    {
        ArgumentNullException.ThrowIfNull(trustStore);
        if (maxManifestBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxManifestBytes));
        }

        if (utf8Json.Length > maxManifestBytes)
        {
            throw new ReleaseManifestException(ReleaseManifestError.TooLarge, $"The release manifest is {utf8Json.Length} bytes, which exceeds the limit of {maxManifestBytes} bytes.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(utf8Json, new JsonDocumentOptions
            {
                MaxDepth = 16,
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false,
            });
        }
        catch (JsonException ex)
        {
            throw new ReleaseManifestException(ReleaseManifestError.Malformed, "The release manifest is not valid JSON: " + ex.Message, ex);
        }

        using (document)
        {
            return VerifyDocument(document.RootElement, trustStore);
        }
    }

    private static VerifiedReleaseManifest VerifyDocument(JsonElement root, ReleaseTrustStore trustStore)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw Malformed("The release manifest must be a JSON object.");
        }

        var properties = ReadUniqueProperties(root, AllowedTopLevelProperties, "release manifest");
        foreach (var required in RequiredTopLevelProperties)
        {
            if (!properties.ContainsKey(required))
            {
                throw new ReleaseManifestException(ReleaseManifestError.MissingProperty, $"The release manifest is missing the required property '{required}'.");
            }
        }

        if (properties["signature"].ValueKind != JsonValueKind.Object)
        {
            throw new ReleaseManifestException(ReleaseManifestError.InvalidSignature, "The 'signature' property must be a JSON object.");
        }

        var signatureProperties = ReadUniqueProperties(properties["signature"], AllowedSignatureProperties, "signature envelope");
        foreach (var required in AllowedSignatureProperties)
        {
            if (!signatureProperties.ContainsKey(required))
            {
                throw new ReleaseManifestException(ReleaseManifestError.InvalidSignature, $"The signature envelope is missing the property '{required}'.");
            }
        }

        var algorithm = RequireString(signatureProperties["algorithm"], "signature.algorithm", ReleaseManifestError.UnsupportedAlgorithm);
        if (!string.Equals(algorithm, SignatureAlgorithm, StringComparison.Ordinal))
        {
            throw new ReleaseManifestException(ReleaseManifestError.UnsupportedAlgorithm, $"The manifest signature algorithm '{algorithm}' is not supported; expected '{SignatureAlgorithm}'.");
        }

        var keyId = RequireString(signatureProperties["keyId"], "signature.keyId", ReleaseManifestError.InvalidSignature);
        var signatureText = RequireString(signatureProperties["value"], "signature.value", ReleaseManifestError.InvalidSignature);
        byte[] signature;
        try
        {
            signature = Convert.FromBase64String(signatureText);
        }
        catch (FormatException ex)
        {
            throw new ReleaseManifestException(ReleaseManifestError.InvalidSignature, "The manifest signature is not valid base64.", ex);
        }

        if (signature.Length != SignatureLength)
        {
            throw new ReleaseManifestException(ReleaseManifestError.InvalidSignature, "The manifest signature is not a 64-byte ECDSA P-256 IEEE P1363 signature.");
        }

        if (!trustStore.TryGetKey(keyId, out var trustedKey))
        {
            throw new ReleaseManifestException(ReleaseManifestError.UnknownKey, $"The manifest is signed with an untrusted key id '{keyId}'.");
        }

        var canonicalPayload = ReleaseManifestJson.CanonicalizeManifestPayload(root);
        if (!trustedKey.Verify(canonicalPayload, signature))
        {
            throw new ReleaseManifestException(ReleaseManifestError.InvalidSignature, "The manifest signature does not match the signed content or the trusted key.");
        }

        // The signature is valid: only now are field values parsed and trusted.
        var schema = RequireString(properties["schema"], "schema", ReleaseManifestError.InvalidField);
        if (!string.Equals(schema, Schema, StringComparison.Ordinal))
        {
            throw new ReleaseManifestException(ReleaseManifestError.UnsupportedSchema, $"The manifest schema '{schema}' is not supported; expected '{Schema}'.");
        }

        var schemaVersionElement = properties["schemaVersion"];
        if (schemaVersionElement.ValueKind != JsonValueKind.Number || !schemaVersionElement.TryGetInt32(out var schemaVersion))
        {
            throw new ReleaseManifestException(ReleaseManifestError.UnsupportedSchema, "The manifest schemaVersion must be an integer.");
        }

        if (schemaVersion != SchemaVersion)
        {
            throw new ReleaseManifestException(ReleaseManifestError.UnsupportedSchema, $"Manifest schema version {schemaVersion} is not supported; expected {SchemaVersion}.");
        }

        var versionText = RequireString(properties["version"], "version", ReleaseManifestError.InvalidField);
        if (versionText.Length > ReleaseManifestValidator.MaxVersionTextLength || !SemanticVersion.TryParse(versionText, out var version))
        {
            throw InvalidField("version", "expected a strict SemVer 2.0.0 version");
        }

        var runtimeIdentifier = RequireString(properties["runtimeIdentifier"], "runtimeIdentifier", ReleaseManifestError.InvalidField);
        if (!PathRules.IsValidRuntimeIdentifier(runtimeIdentifier))
        {
            throw InvalidField("runtimeIdentifier", "expected a lowercase runtime identifier such as linux-x64");
        }

        var artifact = RequireString(properties["artifact"], "artifact", ReleaseManifestError.InvalidField);
        if (!PathRules.TryValidateRelativeFilePath(artifact, out var normalizedArtifact, out var artifactError) || !string.Equals(normalizedArtifact, artifact, StringComparison.Ordinal))
        {
            throw InvalidField("artifact", string.IsNullOrEmpty(artifactError) ? "expected a canonical relative path" : artifactError);
        }

        var sha256 = RequireString(properties["sha256"], "sha256", ReleaseManifestError.InvalidField);
        if (!PathRules.IsLowerHexSha256(sha256))
        {
            throw InvalidField("sha256", "expected exactly 64 lowercase hexadecimal characters");
        }

        SemanticVersion? minVersion = null;
        if (properties.TryGetValue("minVersion", out var minVersionElement))
        {
            var minVersionText = RequireString(minVersionElement, "minVersion", ReleaseManifestError.InvalidField);
            if (minVersionText.Length > ReleaseManifestValidator.MaxVersionTextLength || !SemanticVersion.TryParse(minVersionText, out var parsedMinVersion))
            {
                throw InvalidField("minVersion", "expected a strict SemVer 2.0.0 version");
            }

            minVersion = parsedMinVersion;
        }

        string? releaseNotes = null;
        if (properties.TryGetValue("releaseNotes", out var notesElement))
        {
            releaseNotes = RequireString(notesElement, "releaseNotes", ReleaseManifestError.InvalidField);
            if (!ReleaseManifestValidator.TryValidateReleaseNotes(releaseNotes, out var notesError))
            {
                throw InvalidField("releaseNotes", notesError);
            }
        }

        var publishedAtText = RequireString(properties["publishedAt"], "publishedAt", ReleaseManifestError.InvalidField);
        var isUtcDesignator = publishedAtText.EndsWith('Z') || publishedAtText.EndsWith("+00:00", StringComparison.Ordinal);
        if (!isUtcDesignator ||
            !DateTimeOffset.TryParse(publishedAtText, CultureInfo.InvariantCulture, DateTimeStyles.None, out var publishedAt) ||
            publishedAt.Offset != TimeSpan.Zero)
        {
            throw InvalidField("publishedAt", "expected an ISO 8601 UTC timestamp ending in Z");
        }

        var manifest = new ReleaseManifest
        {
            Version = version,
            RuntimeIdentifier = runtimeIdentifier,
            ArtifactPath = artifact,
            Sha256 = sha256,
            MinVersion = minVersion,
            ReleaseNotes = releaseNotes,
            PublishedAt = publishedAt,
        };
        ReleaseManifestValidator.Validate(manifest);

        return new VerifiedReleaseManifest
        {
            Manifest = manifest,
            KeyId = keyId,
            CanonicalPayload = canonicalPayload,
        };
    }

    private static Dictionary<string, JsonElement> ReadUniqueProperties(JsonElement element, string[] allowedProperties, string context)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!allowedProperties.Contains(property.Name, StringComparer.Ordinal))
            {
                throw new ReleaseManifestException(ReleaseManifestError.UnknownProperty, $"The {context} contains the unknown property '{property.Name}'.");
            }

            if (!result.TryAdd(property.Name, property.Value))
            {
                throw new ReleaseManifestException(ReleaseManifestError.DuplicateProperty, $"The {context} contains the property '{property.Name}' more than once.");
            }
        }

        return result;
    }

    private static string RequireString(JsonElement element, string propertyName, ReleaseManifestError error)
    {
        if (element.ValueKind != JsonValueKind.String)
        {
            throw new ReleaseManifestException(error, $"The manifest property '{propertyName}' must be a string.");
        }

        return element.GetString()!;
    }

    private static ReleaseManifestException Malformed(string message) => new(ReleaseManifestError.Malformed, message);

    private static ReleaseManifestException InvalidField(string field, string message) =>
        new(ReleaseManifestError.InvalidField, $"The manifest field '{field}' is invalid: {message}.");
}
