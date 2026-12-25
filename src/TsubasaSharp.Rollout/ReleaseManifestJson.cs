using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace TsubasaSharp.Rollout;

internal static class ReleaseManifestJson
{
    public static readonly JsonWriterOptions CanonicalWriterOptions = new()
    {
        Indented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static readonly JsonWriterOptions DocumentWriterOptions = new()
    {
        Indented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static void WriteUnsignedFields(Utf8JsonWriter writer, ReleaseManifest manifest)
    {
        writer.WriteString("schema", ReleaseManifestVerifier.Schema);
        writer.WriteNumber("schemaVersion", ReleaseManifestVerifier.SchemaVersion);
        writer.WriteString("version", manifest.Version.ToString());
        writer.WriteString("runtimeIdentifier", manifest.RuntimeIdentifier);
        writer.WriteString("artifact", manifest.ArtifactPath);
        writer.WriteString("sha256", manifest.Sha256);
        if (manifest.MinVersion is { } minVersion)
        {
            writer.WriteString("minVersion", minVersion.ToString());
        }

        if (manifest.ReleaseNotes is not null)
        {
            writer.WriteString("releaseNotes", manifest.ReleaseNotes);
        }

        writer.WriteString("publishedAt", manifest.PublishedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
    }

    public static byte[] WriteUnsignedUtf8(ReleaseManifest manifest)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, CanonicalWriterOptions))
        {
            writer.WriteStartObject();
            WriteUnsignedFields(writer, manifest);
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>
    /// Canonical form signed by releases: UTF-8 JSON without insignificant whitespace, object properties in
    /// ordinal key order, arrays in their original order, integers in invariant form, and the top-level
    /// <c>signature</c> property excluded.
    /// </summary>
    public static byte[] CanonicalizeManifestPayload(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new ReleaseManifestException(ReleaseManifestError.Malformed, "The release manifest must be a JSON object.");
        }

        var properties = new List<JsonProperty>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
        {
            if (!seen.Add(property.Name))
            {
                throw new ReleaseManifestException(ReleaseManifestError.DuplicateProperty, $"The release manifest contains the property '{property.Name}' more than once.");
            }

            if (!string.Equals(property.Name, "signature", StringComparison.Ordinal))
            {
                properties.Add(property);
            }
        }

        properties.Sort(static (left, right) => string.CompareOrdinal(left.Name, right.Name));
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, CanonicalWriterOptions))
        {
            writer.WriteStartObject();
            foreach (var property in properties)
            {
                writer.WritePropertyName(property.Name);
                WriteCanonicalValue(writer, property.Value);
            }

            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteCanonicalValue(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var properties = new List<JsonProperty>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    if (!seen.Add(property.Name))
                    {
                        throw new ReleaseManifestException(ReleaseManifestError.DuplicateProperty, $"The release manifest contains the property '{property.Name}' more than once.");
                    }

                    properties.Add(property);
                }

                properties.Sort(static (left, right) => string.CompareOrdinal(left.Name, right.Name));
                writer.WriteStartObject();
                foreach (var property in properties)
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonicalValue(writer, property.Value);
                }

                writer.WriteEndObject();
                break;
            }

            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteCanonicalValue(writer, item);
                }

                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(element.GetString());
                break;
            case JsonValueKind.Number:
                if (!element.TryGetInt64(out var number))
                {
                    throw new ReleaseManifestException(ReleaseManifestError.Malformed, "Only integer numbers are permitted in a release manifest.");
                }

                writer.WriteNumberValue(number);
                break;
            case JsonValueKind.True:
                writer.WriteBooleanValue(true);
                break;
            case JsonValueKind.False:
                writer.WriteBooleanValue(false);
                break;
            case JsonValueKind.Null:
                writer.WriteNullValue();
                break;
            default:
                throw new ReleaseManifestException(ReleaseManifestError.Malformed, "The release manifest contains an unsupported JSON value.");
        }
    }

    public static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);
}
