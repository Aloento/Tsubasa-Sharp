using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace TsubasaSharp.Update;

/// <summary>Serializes and strictly parses the non-secret staging state file (tsubasa.update-state, version 1).</summary>
internal static class StagedUpdateStateJson
{
    private static readonly string[] Required =
    [
        "schema", "schemaVersion", "platform", "kind", "version", "url", "sha256", "sizeBytes", "stagedAt", "state", "assetFile",
    ];
    private static readonly string[] Optional = ["rid", "abis"];

    public static byte[] Serialize(StagedUpdateRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.DownloadUri is null || !record.DownloadUri.IsAbsoluteUri)
            throw new ArgumentException("Staging state requires an absolute download URL.", nameof(record));

        var buffer = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Indented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }))
        {
            writer.WriteStartObject();
            writer.WriteString("schema", UpdateLimits.StateSchema);
            writer.WriteNumber("schemaVersion", UpdateLimits.StateSchemaVersion);
            writer.WriteString("platform", UpdatePlatforms.ToFeedValue(record.Platform));
            writer.WriteString("kind", UpdatePlatforms.ToFeedValue(record.Kind));
            writer.WriteString("version", record.Version.ToString());
            if (record.Platform == UpdatePlatform.Android)
            {
                writer.WriteStartArray("abis");
                foreach (string abi in record.Abis ?? throw new ArgumentException("Android staging state requires ABIs.", nameof(record)))
                    writer.WriteStringValue(abi);
                writer.WriteEndArray();
            }
            else
            {
                writer.WriteString("rid", record.Rid ?? throw new ArgumentException("Non-Android staging state requires a runtime identifier.", nameof(record)));
            }
            writer.WriteString("url", record.DownloadUri.AbsoluteUri);
            writer.WriteString("sha256", record.Sha256);
            writer.WriteNumber("sizeBytes", record.SizeBytes);
            writer.WriteString("stagedAt", record.StagedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteString("state", "staged");
            writer.WriteString("assetFile", record.AssetFile);
            writer.WriteEndObject();
        }

        byte[] json = buffer.WrittenSpan.ToArray();
        byte[] withNewline = new byte[json.Length + 1];
        json.CopyTo(withNewline, 0);
        withNewline[^1] = (byte)'\n';
        return withNewline;
    }

    public static StagedUpdateRecord? TryParse(ReadOnlyMemory<byte> utf8)
    {
        if (utf8.Length == 0 || utf8.Length > UpdateLimits.MaxStateBytes) return null;
        try
        {
            using JsonDocument document = UpdateFeedJson.ParseStrict(utf8);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var properties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (JsonProperty property in UpdateFeedJson.ReadUniqueProperties(root, "update state"))
                properties.Add(property.Name, property.Value);

            var allowed = new HashSet<string>(Required, StringComparer.Ordinal);
            allowed.UnionWith(Optional);
            foreach (string name in properties.Keys)
            {
                if (!allowed.Contains(name)) return null;
            }
            foreach (string name in Required)
            {
                if (!properties.ContainsKey(name)) return null;
            }

            if (!TryGetString(properties, "schema", out string? schema) || !string.Equals(schema, UpdateLimits.StateSchema, StringComparison.Ordinal)) return null;
            if (!TryGetInt64(properties, "schemaVersion", out long schemaVersion) || schemaVersion != UpdateLimits.StateSchemaVersion) return null;
            if (!TryGetString(properties, "platform", out string? platformText) || !UpdatePlatforms.TryParsePlatform(platformText, out UpdatePlatform platform)) return null;
            if (!TryGetString(properties, "kind", out string? kindText) || !UpdatePlatforms.TryParseAssetKind(kindText, out UpdateAssetKind kind)) return null;
            if (!TryGetString(properties, "version", out string? versionText) || !UpdateSemanticVersion.TryParse(versionText, out UpdateSemanticVersion version)) return null;

            string? rid = null;
            List<string>? abis = null;
            if (platform == UpdatePlatform.Android)
            {
                if (properties.ContainsKey("rid")) return null;
                if (!properties.TryGetValue("abis", out JsonElement abisElement) || abisElement.ValueKind != JsonValueKind.Array) return null;
                abis = new List<string>();
                var seenAbis = new HashSet<string>(StringComparer.Ordinal);
                foreach (JsonElement item in abisElement.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String) return null;
                    string abi = item.GetString()!;
                    if (!UpdateFeedValidation.IsValidAbi(abi) || !seenAbis.Add(abi)) return null;
                    abis.Add(abi);
                }
                if (abis.Count is < 1 or > 8) return null;
            }
            else
            {
                if (properties.ContainsKey("abis")) return null;
                if (!TryGetString(properties, "rid", out rid) || !UpdateFeedValidation.IsValidRuntimeIdentifier(rid)) return null;
            }

            if (!TryGetString(properties, "url", out string? urlText) || !Uri.TryCreate(urlText, UriKind.Absolute, out Uri? downloadUri)) return null;
            if (!UpdateUriPolicy.IsAllowedFetchUri(downloadUri, allowInsecureLoopbackForTests: true, previousUri: null)) return null;
            if (!TryGetString(properties, "sha256", out string? sha256) || !UpdateFeedValidation.IsValidSha256(sha256)) return null;
            if (!TryGetInt64(properties, "sizeBytes", out long sizeBytes) || sizeBytes < 0 || sizeBytes > UpdateLimits.MaxAssetBytes) return null;
            if (!TryGetString(properties, "stagedAt", out string? stagedAtText) || !UpdateFeedValidation.TryParseUtcTimestamp(stagedAtText, out DateTimeOffset stagedAt)) return null;
            if (!TryGetString(properties, "state", out string? stateText) || !string.Equals(stateText, "staged", StringComparison.Ordinal)) return null;
            if (!TryGetString(properties, "assetFile", out string? assetFile) ||
                !UpdateStagingPaths.IsSafePlainFileName(assetFile) ||
                !string.Equals(assetFile, UpdateStagingPaths.GetSafeAssetFileName(downloadUri), StringComparison.Ordinal))
                return null;

            return new StagedUpdateRecord(platform, kind, version, rid, abis, downloadUri, sha256, sizeBytes, stagedAt, UpdateStageState.Staged, assetFile);
        }
        catch (UpdateFeedException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static bool TryGetString(Dictionary<string, JsonElement> properties, string name, [NotNullWhen(true)] out string? value)
    {
        value = null;
        if (!properties.TryGetValue(name, out JsonElement element) || element.ValueKind != JsonValueKind.String) return false;
        value = element.GetString();
        return value is not null;
    }

    private static bool TryGetInt64(Dictionary<string, JsonElement> properties, string name, out long value)
    {
        value = 0;
        return properties.TryGetValue(name, out JsonElement element) &&
               element.ValueKind == JsonValueKind.Number &&
               element.TryGetInt64(out value);
    }
}
