using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;

namespace TsubasaSharp.Update;

/// <summary>
/// Strict JSON loading and the canonical JSON encoder for the update-feed signature payload. The rules mirror
/// scripts/release/canonical_json.py: compact UTF-8, recursively code-point-sorted object keys, preserved array
/// order, Python json.dumps(ensure_ascii=False) string escaping, integers only, and no top-level signature.
/// </summary>
internal static class UpdateFeedJson
{
    internal static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 64,
    };

    public static JsonDocument ParseStrict(ReadOnlyMemory<byte> utf8Json)
    {
        ReadOnlySpan<byte> bytes = utf8Json.Span;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            throw Malformed("The update feed must not start with a UTF-8 byte order mark.");
        if (!Utf8.IsValid(bytes))
            throw Malformed("The update feed is not valid UTF-8.");
        try
        {
            return JsonDocument.Parse(utf8Json, DocumentOptions);
        }
        catch (JsonException ex)
        {
            throw new UpdateFeedException(UpdateFeedError.Malformed, "The update feed is not valid strict JSON.", ex);
        }
    }

    public static List<JsonProperty> ReadUniqueProperties(JsonElement element, string context)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw Malformed($"The {context} must be a JSON object.");
        var properties = new List<JsonProperty>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (!seen.Add(property.Name))
                throw new UpdateFeedException(UpdateFeedError.DuplicateProperty,
                    $"The {context} contains the property '{ShowName(property.Name)}' more than once.");
            properties.Add(property);
        }
        return properties;
    }

    public static string ShowName(string name)
    {
        if (name.Length == 0) return "<empty>";
        int length = Math.Min(name.Length, 64);
        var builder = new StringBuilder(length + 3);
        for (int i = 0; i < length; i++)
        {
            char c = name[i];
            bool safe = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c is '_' or '.' or '-' or ':';
            builder.Append(safe ? c : '?');
        }
        if (name.Length > length) builder.Append("...");
        return builder.ToString();
    }

    /// <summary>Returns canonical JSON bytes of the feed root with the top-level signature property removed.</summary>
    public static byte[] CanonicalizePayload(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw Malformed("The update feed must be a JSON object.");
        List<JsonProperty> properties = ReadUniqueProperties(root, "update feed");
        var buffer = new ArrayBufferWriter<byte>(256);
        buffer.GetSpan(1)[0] = (byte)'{';
        buffer.Advance(1);
        bool first = true;
        foreach (JsonProperty property in SortProperties(properties))
        {
            if (property.NameEquals("signature")) continue;
            if (!first) WriteByte(buffer, (byte)',');
            first = false;
            WriteJsonString(buffer, property.Name);
            WriteByte(buffer, (byte)':');
            WriteCanonicalValue(buffer, property.Value, 1);
        }
        WriteByte(buffer, (byte)'}');
        return buffer.WrittenSpan.ToArray();
    }

    private static List<JsonProperty> SortProperties(List<JsonProperty> properties)
    {
        properties.Sort(static (left, right) => CompareByCodePoint(left.Name, right.Name));
        return properties;
    }

    private static int CompareByCodePoint(string left, string right)
    {
        var leftEnumerator = left.EnumerateRunes();
        var rightEnumerator = right.EnumerateRunes();
        while (true)
        {
            bool hasLeft = leftEnumerator.MoveNext();
            bool hasRight = rightEnumerator.MoveNext();
            if (!hasLeft || !hasRight) return hasLeft ? 1 : hasRight ? -1 : 0;
            int comparison = leftEnumerator.Current.Value.CompareTo(rightEnumerator.Current.Value);
            if (comparison != 0) return comparison;
        }
    }

    private static void WriteCanonicalValue(ArrayBufferWriter<byte> buffer, JsonElement value, int depth)
    {
        if (depth > DocumentOptions.MaxDepth)
            throw Malformed("The update feed exceeds the supported nesting depth.");

        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
            {
                List<JsonProperty> properties = ReadUniqueProperties(value, "JSON object");
                WriteByte(buffer, (byte)'{');
                bool first = true;
                foreach (JsonProperty property in SortProperties(properties))
                {
                    if (!first) WriteByte(buffer, (byte)',');
                    first = false;
                    WriteJsonString(buffer, property.Name);
                    WriteByte(buffer, (byte)':');
                    WriteCanonicalValue(buffer, property.Value, depth + 1);
                }
                WriteByte(buffer, (byte)'}');
                break;
            }
            case JsonValueKind.Array:
            {
                WriteByte(buffer, (byte)'[');
                bool first = true;
                foreach (JsonElement item in value.EnumerateArray())
                {
                    if (!first) WriteByte(buffer, (byte)',');
                    first = false;
                    WriteCanonicalValue(buffer, item, depth + 1);
                }
                WriteByte(buffer, (byte)']');
                break;
            }
            case JsonValueKind.String:
                WriteJsonString(buffer, value.GetString() ?? throw Malformed("The update feed contains an invalid string."));
                break;
            case JsonValueKind.Number:
                if (!value.TryGetInt64(out long integer))
                    throw Malformed("The update feed contains a number that is not an integer in the signed 64-bit range.");
                WriteAscii(buffer, integer.ToString(CultureInfo.InvariantCulture));
                break;
            case JsonValueKind.True:
                WriteAscii(buffer, "true");
                break;
            case JsonValueKind.False:
                WriteAscii(buffer, "false");
                break;
            case JsonValueKind.Null:
                WriteAscii(buffer, "null");
                break;
            default:
                throw Malformed("The update feed contains an unsupported JSON value.");
        }
    }

    private static void WriteJsonString(ArrayBufferWriter<byte> buffer, string value)
    {
        WriteByte(buffer, (byte)'"');
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            switch (c)
            {
                case '"': WriteAscii(buffer, "\\\""); break;
                case '\\': WriteAscii(buffer, "\\\\"); break;
                case '\b': WriteAscii(buffer, "\\b"); break;
                case '\f': WriteAscii(buffer, "\\f"); break;
                case '\n': WriteAscii(buffer, "\\n"); break;
                case '\r': WriteAscii(buffer, "\\r"); break;
                case '\t': WriteAscii(buffer, "\\t"); break;
                default:
                    if (c < 0x20)
                    {
                        WriteAscii(buffer, "\\u");
                        WriteAscii(buffer, ((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else if (c < 0x80)
                    {
                        WriteByte(buffer, (byte)c);
                    }
                    else if (char.IsHighSurrogate(c))
                    {
                        if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
                            throw Malformed("The update feed contains an unpaired surrogate code unit.");
                        WriteRune(buffer, new Rune(c, value[++i]));
                    }
                    else if (char.IsLowSurrogate(c))
                    {
                        throw Malformed("The update feed contains an unpaired surrogate code unit.");
                    }
                    else
                    {
                        WriteRune(buffer, new Rune(c));
                    }
                    break;
            }
        }
        WriteByte(buffer, (byte)'"');
    }

    private static void WriteRune(ArrayBufferWriter<byte> buffer, Rune rune)
    {
        Span<byte> destination = buffer.GetSpan(4);
        int written = rune.EncodeToUtf8(destination);
        buffer.Advance(written);
    }

    private static void WriteAscii(ArrayBufferWriter<byte> buffer, string value)
    {
        Span<byte> destination = buffer.GetSpan(value.Length);
        for (int i = 0; i < value.Length; i++) destination[i] = (byte)value[i];
        buffer.Advance(value.Length);
    }

    private static void WriteByte(ArrayBufferWriter<byte> buffer, byte value)
    {
        buffer.GetSpan(1)[0] = value;
        buffer.Advance(1);
    }

    private static UpdateFeedException Malformed(string message) => new(UpdateFeedError.Malformed, message);
}
