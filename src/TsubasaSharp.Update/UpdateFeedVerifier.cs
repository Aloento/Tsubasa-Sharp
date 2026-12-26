using System.Text;
using System.Text.Json;

namespace TsubasaSharp.Update;

/// <summary>
/// Verifies and validates signed tsubasa.update-feed v1 documents. The signature is checked over the canonical
/// payload before any schema field from the document is trusted.
/// </summary>
public static class UpdateFeedVerifier
{
    private static readonly string[] TopLevelRequired =
    [
        "schema", "schemaVersion", "channel", "version", "commit", "publishedAt", "generatedAt", "assets", "signature",
    ];

    private static readonly string[] TopLevelOptional = ["minVersion", "releaseNotes"];
    private static readonly string[] AssetRequired = ["platform", "kind", "file", "sha256", "size"];
    private static readonly string[] AssetOptional = ["rid", "abis"];

    /// <summary>Verifies a UTF-8 JSON string. The feed URI is the configured logical feed location used to resolve relative asset files.</summary>
    public static VerifiedUpdateFeed Verify(string json, UpdateTrustStore trustStore, Uri feedUri, bool allowInsecureLoopbackForTests = false)
    {
        ArgumentNullException.ThrowIfNull(json);
        return Verify(Encoding.UTF8.GetBytes(json), trustStore, feedUri, allowInsecureLoopbackForTests);
    }

    /// <summary>Verifies a UTF-8 JSON document. The feed URI is the configured logical feed location used to resolve relative asset files.</summary>
    public static VerifiedUpdateFeed Verify(ReadOnlyMemory<byte> utf8Json, UpdateTrustStore trustStore, Uri feedUri, bool allowInsecureLoopbackForTests = false)
    {
        ArgumentNullException.ThrowIfNull(trustStore);
        ArgumentNullException.ThrowIfNull(feedUri);

        if (utf8Json.Length > UpdateLimits.MaxFeedBytes)
            throw new UpdateFeedException(UpdateFeedError.TooLarge, "The update feed exceeds the 256 KiB size limit.");
        if (!UpdateUriPolicy.IsAllowedFetchUri(feedUri, allowInsecureLoopbackForTests, previousUri: null))
            throw new UpdateFeedException(UpdateFeedError.InsecureUri, "The update feed URI must use HTTPS. Plain HTTP is allowed only for loopback tests when explicitly enabled.");

        using JsonDocument document = UpdateFeedJson.ParseStrict(utf8Json);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw Malformed("The update feed must be a JSON object.");

        List<JsonProperty> topList = UpdateFeedJson.ReadUniqueProperties(root, "update feed");
        if (!TryGetProperty(topList, "signature", out JsonElement signatureElement))
            throw new UpdateFeedException(UpdateFeedError.MissingProperty, "The update feed is missing the required property 'signature'.");

        // Envelope and canonicalization errors are checked before any schema fields are consulted.
        SignatureEnvelope signature = ParseSignatureEnvelope(signatureElement);
        byte[] canonicalPayload = UpdateFeedJson.CanonicalizePayload(root);

        if (!trustStore.TryGetKey(signature.KeyId, out UpdateVerificationKey key))
            throw new UpdateFeedException(UpdateFeedError.UnknownKey, $"The update feed is signed with the unknown key id '{signature.KeyId}'.");
        if (!key.Verify(canonicalPayload, signature.Value))
            throw new UpdateFeedException(UpdateFeedError.InvalidSignature, "The update feed signature is not valid for the trusted signing key.");

        // The signature over the canonical payload is valid; only now interpret the remaining fields.
        var properties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (JsonProperty property in topList) properties.Add(property.Name, property.Value);
        CheckKeys(properties, TopLevelRequired, TopLevelOptional, "update feed");

        string schema = RequireString(properties, "schema", "schema", "update feed");
        if (!string.Equals(schema, UpdateLimits.FeedSchema, StringComparison.Ordinal))
            throw new UpdateFeedException(UpdateFeedError.UnsupportedSchema, "The update feed schema is not supported.");

        JsonElement schemaVersionElement = properties["schemaVersion"];
        if (schemaVersionElement.ValueKind != JsonValueKind.Number ||
            !schemaVersionElement.TryGetInt64(out long schemaVersion) ||
            schemaVersion != UpdateLimits.FeedSchemaVersion)
            throw new UpdateFeedException(UpdateFeedError.UnsupportedSchema, "The update feed schema version is not supported.");

        string channel = RequireString(properties, "channel", "channel", "update feed");
        if (!UpdateFeedValidation.IsValidChannel(channel))
            throw InvalidField("channel", "must match ^[a-z0-9][a-z0-9-]{0,31}$");

        string versionText = RequireString(properties, "version", "version", "update feed");
        if (!UpdateSemanticVersion.TryParse(versionText, out UpdateSemanticVersion version))
            throw InvalidField("version", "must be a strict SemVer version of at most 64 characters");
        if (version.BuildMetadata.Length != 0)
            throw InvalidField("version", "must not include build metadata");

        string commit = RequireString(properties, "commit", "commit", "update feed");
        if (!UpdateFeedValidation.IsValidCommit(commit))
            throw InvalidField("commit", "must be 7 to 40 lowercase hexadecimal characters");

        DateTimeOffset publishedAt = RequireUtcTimestamp(properties, "publishedAt");
        DateTimeOffset generatedAt = RequireUtcTimestamp(properties, "generatedAt");

        UpdateSemanticVersion? minVersion = null;
        if (properties.TryGetValue("minVersion", out _))
        {
            string minVersionText = RequireString(properties, "minVersion", "minVersion", "update feed");
            if (!UpdateSemanticVersion.TryParse(minVersionText, out UpdateSemanticVersion parsedMinVersion))
                throw InvalidField("minVersion", "must be a strict SemVer version of at most 64 characters");
            if (parsedMinVersion.BuildMetadata.Length != 0)
                throw InvalidField("minVersion", "must not include build metadata");
            if (parsedMinVersion > version)
                throw InvalidField("minVersion", "must not be greater than version");
            minVersion = parsedMinVersion;
        }

        string? releaseNotes = null;
        if (properties.TryGetValue("releaseNotes", out JsonElement notesElement))
        {
            if (notesElement.ValueKind != JsonValueKind.String)
                throw InvalidField("releaseNotes", "must be a string");
            releaseNotes = notesElement.GetString()!;
            if (!UpdateFeedValidation.IsValidReleaseNotes(releaseNotes))
                throw InvalidField("releaseNotes", "must be at most 16384 characters and must not contain disallowed control characters");
        }

        JsonElement assetsElement = properties["assets"];
        if (assetsElement.ValueKind != JsonValueKind.Array)
            throw InvalidField("assets", "must be an array");
        int assetCount = assetsElement.GetArrayLength();
        if (assetCount < 1 || assetCount > UpdateLimits.MaxFeedAssets)
            throw InvalidField("assets", "must contain between 1 and 128 assets");

        var assets = new List<VerifiedUpdateAsset>(assetCount);
        var seenFiles = new HashSet<string>(StringComparer.Ordinal);
        var seenSlots = new HashSet<string>(StringComparer.Ordinal);
        int index = 0;
        foreach (JsonElement assetElement in assetsElement.EnumerateArray())
        {
            assets.Add(ParseAsset(assetElement, index, feedUri, allowInsecureLoopbackForTests, seenFiles, seenSlots));
            index++;
        }

        return new VerifiedUpdateFeed(
            channel, version, commit, publishedAt, generatedAt, minVersion, releaseNotes,
            assets.ToArray(), signature.KeyId, feedUri, canonicalPayload);
    }

    private static VerifiedUpdateAsset ParseAsset(
        JsonElement element,
        int index,
        Uri feedUri,
        bool allowInsecureLoopbackForTests,
        HashSet<string> seenFiles,
        HashSet<string> seenSlots)
    {
        string path = $"assets[{index}]";
        if (element.ValueKind != JsonValueKind.Object)
            throw InvalidField(path, "must be an object");

        var properties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (JsonProperty property in UpdateFeedJson.ReadUniqueProperties(element, path)) properties.Add(property.Name, property.Value);
        CheckKeys(properties, AssetRequired, AssetOptional, path);

        string platformText = RequireString(properties, "platform", path + ".platform", path);
        if (!UpdatePlatforms.TryParsePlatform(platformText, out UpdatePlatform platform))
            throw InvalidField(path + ".platform", "must be one of windows, linux, macos, android");

        string kindText = RequireString(properties, "kind", path + ".kind", path);
        if (!UpdatePlatforms.TryParseAssetKind(kindText, out UpdateAssetKind kind))
            throw InvalidField(path + ".kind", "must be one of installer, cli, desktop, apk");

        string file = RequireString(properties, "file", path + ".file", path);
        if (!UpdateFeedValidation.IsValidRelativePath(file))
            throw InvalidField(path + ".file", "must be a canonical relative forward-slash path with no traversal, query, fragment, percent encoding, or reserved device names");
        if (!seenFiles.Add(file))
            throw InvalidField(path + ".file", "duplicates another asset's file");

        string sha256 = RequireString(properties, "sha256", path + ".sha256", path);
        if (!UpdateFeedValidation.IsValidSha256(sha256))
            throw InvalidField(path + ".sha256", "must be 64 lowercase hexadecimal characters");

        JsonElement sizeElement = properties["size"];
        if (sizeElement.ValueKind != JsonValueKind.Number || !sizeElement.TryGetInt64(out long sizeBytes) || sizeBytes < 0)
            throw InvalidField(path + ".size", "must be a non-negative integer");
        if (sizeBytes > UpdateLimits.MaxContractAssetSize)
            throw InvalidField(path + ".size", "exceeds the feed contract limit of 9007199254740991 bytes");
        if (sizeBytes > UpdateLimits.MaxAssetBytes)
            throw InvalidField(path + ".size", $"exceeds the client download limit of {UpdateLimits.MaxAssetBytes} bytes");

        string? rid = null;
        IReadOnlyList<string>? abis = null;
        string slot;
        if (platform == UpdatePlatform.Android)
        {
            if (properties.ContainsKey("rid"))
                throw InvalidField(path + ".rid", "must not be present for Android assets");
            if (!properties.TryGetValue("abis", out JsonElement abisElement) || abisElement.ValueKind != JsonValueKind.Array)
                throw InvalidField(path + ".abis", "is required and must be an array for Android assets");
            var abiList = new List<string>();
            var seenAbis = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonElement abiElement in abisElement.EnumerateArray())
            {
                if (abiElement.ValueKind != JsonValueKind.String)
                    throw InvalidField(path + ".abis", "must contain only strings");
                string abi = abiElement.GetString()!;
                if (!UpdateFeedValidation.IsValidAbi(abi))
                    throw InvalidField(path + ".abis", "contains an ABI that does not match ^[a-z0-9][a-z0-9_-]{0,31}$");
                if (!seenAbis.Add(abi))
                    throw InvalidField(path + ".abis", "contains duplicate ABI entries");
                abiList.Add(abi);
            }
            if (abiList.Count < 1 || abiList.Count > 8)
                throw InvalidField(path + ".abis", "must contain between 1 and 8 ABI entries");
            abis = abiList;
            slot = string.Join("\u001f", "android", kindText, string.Join("\u001f", abiList));
        }
        else
        {
            if (properties.ContainsKey("abis"))
                throw InvalidField(path + ".abis", "must not be present for non-Android assets");
            if (kind == UpdateAssetKind.Apk)
                throw InvalidField(path + ".kind", "apk is only allowed for Android assets");
            if (!properties.TryGetValue("rid", out JsonElement ridElement) || ridElement.ValueKind != JsonValueKind.String)
                throw InvalidField(path + ".rid", "is required and must be a string for non-Android assets");
            rid = ridElement.GetString()!;
            if (!UpdateFeedValidation.IsValidRuntimeIdentifier(rid))
                throw InvalidField(path + ".rid", "must match ^[a-z0-9](?:[a-z0-9.-]{0,62}[a-z0-9])?$");
            slot = string.Join("\u001f", platformText, kindText, rid);
        }

        if (!seenSlots.Add(slot))
            throw InvalidField(path, "duplicates another asset with the same platform, kind and rid/abis slot");

        if (!UpdateUriPolicy.TryResolveAssetUri(feedUri, file, allowInsecureLoopbackForTests, out Uri downloadUri))
            throw InvalidField(path + ".file", "does not resolve to an allowed HTTPS URL against the feed URL");

        return new VerifiedUpdateAsset(platform, kind, file, downloadUri, sha256, sizeBytes, rid, abis);
    }

    private static SignatureEnvelope ParseSignatureEnvelope(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw InvalidSignature("The signature property must be an object.");
        var properties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (JsonProperty property in UpdateFeedJson.ReadUniqueProperties(element, "signature envelope")) properties.Add(property.Name, property.Value);
        if (properties.Count != 3 ||
            !properties.TryGetValue("algorithm", out JsonElement algorithmElement) ||
            !properties.TryGetValue("keyId", out JsonElement keyIdElement) ||
            !properties.TryGetValue("value", out JsonElement valueElement))
            throw InvalidSignature("The signature envelope must contain exactly algorithm, keyId and value.");
        if (algorithmElement.ValueKind != JsonValueKind.String ||
            keyIdElement.ValueKind != JsonValueKind.String ||
            valueElement.ValueKind != JsonValueKind.String)
            throw InvalidSignature("The signature envelope fields must be strings.");

        string algorithm = algorithmElement.GetString()!;
        if (!string.Equals(algorithm, UpdateLimits.SignatureAlgorithm, StringComparison.Ordinal))
            throw new UpdateFeedException(UpdateFeedError.UnsupportedAlgorithm, $"The update feed signature algorithm '{UpdateFeedJson.ShowName(algorithm)}' is not supported.");

        string keyId = keyIdElement.GetString()!;
        if (!UpdateFeedValidation.IsValidKeyId(keyId))
            throw InvalidSignature("The signature key id is invalid.");

        string value = valueElement.GetString()!;
        if (value.Length != 88)
            throw InvalidSignature("The signature value must be canonical base64 of 64 bytes.");
        Span<byte> decoded = stackalloc byte[64];
        if (!Convert.TryFromBase64String(value, decoded, out int written) || written != 64)
            throw InvalidSignature("The signature value must be canonical base64 of 64 bytes.");
        if (!string.Equals(Convert.ToBase64String(decoded), value, StringComparison.Ordinal))
            throw InvalidSignature("The signature value must be canonical base64 of 64 bytes.");
        return new SignatureEnvelope(keyId, decoded.ToArray());
    }

    private static void CheckKeys(Dictionary<string, JsonElement> properties, string[] required, string[] optional, string context)
    {
        var allowed = new HashSet<string>(required, StringComparer.Ordinal);
        allowed.UnionWith(optional);
        foreach (string name in properties.Keys)
        {
            if (!allowed.Contains(name))
                throw new UpdateFeedException(UpdateFeedError.UnknownProperty, $"The {context} contains the unknown property '{UpdateFeedJson.ShowName(name)}'.");
        }
        foreach (string name in required)
        {
            if (!properties.ContainsKey(name))
                throw new UpdateFeedException(UpdateFeedError.MissingProperty, $"The {context} is missing the required property '{name}'.");
        }
    }

    private static string RequireString(Dictionary<string, JsonElement> properties, string name, string path, string context)
    {
        JsonElement element = properties[name];
        if (element.ValueKind != JsonValueKind.String)
            throw InvalidField(path, "must be a string");
        return element.GetString() ?? throw InvalidField(path, "must be a valid string");
    }

    private static DateTimeOffset RequireUtcTimestamp(Dictionary<string, JsonElement> properties, string name)
    {
        string text = RequireString(properties, name, name, "update feed");
        if (!UpdateFeedValidation.TryParseUtcTimestamp(text, out DateTimeOffset timestamp))
            throw InvalidField(name, "must be a UTC ISO-8601 timestamp in the contract form (Z or +00:00, up to 7 fractional digits)");
        return timestamp;
    }

    private static bool TryGetProperty(List<JsonProperty> properties, string name, out JsonElement value)
    {
        foreach (JsonProperty property in properties)
        {
            if (string.Equals(property.Name, name, StringComparison.Ordinal))
            {
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static UpdateFeedException Malformed(string message) => new(UpdateFeedError.Malformed, message);
    private static UpdateFeedException InvalidField(string path, string detail) => new(UpdateFeedError.InvalidField, $"The update feed field '{path}' is invalid: {detail}.");
    private static UpdateFeedException InvalidSignature(string message) => new(UpdateFeedError.InvalidSignature, message);

    private readonly record struct SignatureEnvelope(string KeyId, byte[] Value);
}
