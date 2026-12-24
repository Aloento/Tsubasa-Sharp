using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace TsubasaSharp.Look;

/// <summary>Format error for calibration JSON with line/byte context where available.</summary>
public sealed class LookFormatException : Exception
{
    public LookFormatException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>Reads and writes the versioned look sample JSON without reflection serializers.</summary>
public static class LookShapeJson
{
    public const int SchemaVersion = 1;

    public static LookCalibration Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
            return ParseCalibration(document.RootElement);
        }
        catch (JsonException ex)
        {
            throw new LookFormatException("Invalid look sample JSON: " + ex.Message, ex);
        }
    }

    private static LookCalibration ParseCalibration(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new LookFormatException("Look sample JSON root must be an object.");
        int version = RequiredInt32(root, "schemaVersion");
        if (version != SchemaVersion)
            throw new LookFormatException($"Unsupported schemaVersion {version}; expected {SchemaVersion}.");

        string host = RequiredString(root, "siteHost");
        int port = RequiredInt32(root, "sitePort");
        string sni = RequiredString(root, "sni");
        if (!root.TryGetProperty("observedAt", out JsonElement observedElement) || observedElement.ValueKind != JsonValueKind.String ||
            !observedElement.TryGetDateTimeOffset(out DateTimeOffset observedAt))
            throw new LookFormatException("Look sample JSON requires an ISO-8601 observedAt timestamp.");
        string source = root.TryGetProperty("source", out JsonElement sourceElement) && sourceElement.ValueKind == JsonValueKind.String
            ? sourceElement.GetString() ?? "unknown"
            : "unknown";

        if (!root.TryGetProperty("samples", out JsonElement samplesElement) || samplesElement.ValueKind != JsonValueKind.Array)
            throw new LookFormatException("Look sample JSON requires a samples array.");

        var samples = new List<LookFirstFlightShape>();
        int sampleIndex = 0;
        foreach (JsonElement sampleElement in samplesElement.EnumerateArray())
        {
            samples.Add(ParseSample(sampleElement, sampleIndex));
            sampleIndex++;
        }

        return new LookCalibration(host, port, sni, samples, observedAt) { Source = source };
    }

    private static LookFirstFlightShape ParseSample(JsonElement sample, int sampleIndex)
    {
        if (sample.ValueKind != JsonValueKind.Object)
            throw new LookFormatException($"samples[{sampleIndex}] must be an object.");
        if (!sample.TryGetProperty("datagrams", out JsonElement datagramsElement) || datagramsElement.ValueKind != JsonValueKind.Array)
            throw new LookFormatException($"samples[{sampleIndex}] requires a datagrams array.");

        var datagrams = new List<LookDatagramShape>();
        int datagramIndex = 0;
        foreach (JsonElement datagramElement in datagramsElement.EnumerateArray())
        {
            datagrams.Add(ParseDatagram(datagramElement, sampleIndex, datagramIndex));
            datagramIndex++;
        }

        return new LookFirstFlightShape(datagrams);
    }

    private static LookDatagramShape ParseDatagram(JsonElement datagram, int sampleIndex, int datagramIndex)
    {
        string at = $"samples[{sampleIndex}].datagrams[{datagramIndex}]";
        if (datagram.ValueKind != JsonValueKind.Object)
            throw new LookFormatException(at + " must be an object.");
        int size = RequiredInt32(datagram, "bytes", at);
        double afterMs = 0;
        if (datagram.TryGetProperty("afterMs", out JsonElement afterElement))
        {
            if (afterElement.ValueKind != JsonValueKind.Number || !afterElement.TryGetDouble(out afterMs) ||
                double.IsNaN(afterMs) || double.IsInfinity(afterMs) || afterMs < 0)
                throw new LookFormatException(at + ".afterMs must be a finite non-negative number.");
        }

        if (!datagram.TryGetProperty("packets", out JsonElement packetsElement) || packetsElement.ValueKind != JsonValueKind.Array)
            throw new LookFormatException(at + " requires a packets array.");

        var packets = new List<LookPacketShape>();
        int packetIndex = 0;
        foreach (JsonElement packetElement in packetsElement.EnumerateArray())
        {
            packets.Add(ParsePacket(packetElement, at + $".packets[{packetIndex}]"));
            packetIndex++;
        }

        return new LookDatagramShape(size, packets, afterMs);
    }

    private static LookPacketShape ParsePacket(JsonElement packet, string at)
    {
        if (packet.ValueKind != JsonValueKind.Object)
            throw new LookFormatException(at + " must be an object.");
        string classText = RequiredString(packet, "class", at);
        QuicPacketClass packetClass = ParseClass(classText, at);
        int size = RequiredInt32(packet, "size", at);
        bool acknowledges = false;
        if (packet.TryGetProperty("acknowledges", out JsonElement ackElement))
        {
            if (ackElement.ValueKind != JsonValueKind.True && ackElement.ValueKind != JsonValueKind.False)
                throw new LookFormatException(at + ".acknowledges must be a boolean.");
            acknowledges = ackElement.GetBoolean();
        }

        var crypto = new List<CryptoRange>();
        if (packet.TryGetProperty("crypto", out JsonElement cryptoElement))
        {
            if (cryptoElement.ValueKind != JsonValueKind.Array)
                throw new LookFormatException(at + ".crypto must be an array.");
            int rangeIndex = 0;
            foreach (JsonElement rangeElement in cryptoElement.EnumerateArray())
            {
                string rangeAt = at + $".crypto[{rangeIndex}]";
                if (rangeElement.ValueKind != JsonValueKind.Object)
                    throw new LookFormatException(rangeAt + " must be an object.");
                int offset = RequiredInt32(rangeElement, "offset", rangeAt);
                int length = rangeElement.TryGetProperty("length", out _)
                    ? RequiredInt32(rangeElement, "length", rangeAt)
                    : RequiredInt32(rangeElement, "len", rangeAt);
                crypto.Add(new CryptoRange(offset, length));
                rangeIndex++;
            }
        }

        return new LookPacketShape(packetClass, size, acknowledges, crypto);
    }

    private static QuicPacketClass ParseClass(string text, string at) => text.ToLowerInvariant() switch
    {
        "initial" or "i" => QuicPacketClass.Initial,
        "handshake" or "h" => QuicPacketClass.Handshake,
        "short" or "short-header" or "shortheader" or "short_header" or "s" => QuicPacketClass.ShortHeader,
        "zero" or "zero-padding" or "zeropadding" or "zero_padding" or "padding" or "z" => QuicPacketClass.ZeroPadding,
        "unknown" or "?" => QuicPacketClass.Unknown,
        _ => throw new LookFormatException(at + $" has unknown packet class '{text}'."),
    };

    public static string ClassName(QuicPacketClass packetClass) => packetClass switch
    {
        QuicPacketClass.Initial => "initial",
        QuicPacketClass.Handshake => "handshake",
        QuicPacketClass.ShortHeader => "short-header",
        QuicPacketClass.ZeroPadding => "zero-padding",
        _ => "unknown",
    };

    public static string SiteHostPort(LookCalibration calibration) =>
        $"{calibration.SiteHost}:{calibration.SitePort.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>Serializes a calibration to canonical JSON (property order is stable).</summary>
    public static string Write(LookCalibration calibration, bool indented = true)
    {
        ArgumentNullException.ThrowIfNull(calibration);
        var options = new JsonWriterOptions { Indented = indented };
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, options))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", SchemaVersion);
            writer.WriteString("site", SiteHostPort(calibration));
            writer.WriteString("siteHost", calibration.SiteHost);
            writer.WriteNumber("sitePort", calibration.SitePort);
            writer.WriteString("sni", calibration.Sni);
            writer.WriteString("observedAt", calibration.ObservedAt.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteString("source", calibration.Source);
            writer.WriteStartArray("samples");
            foreach (LookFirstFlightShape sample in calibration.Samples)
            {
                writer.WriteStartObject();
                writer.WriteStartArray("datagrams");
                foreach (LookDatagramShape datagram in sample.Datagrams)
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("afterMs", Math.Round(datagram.AfterMs, 3));
                    writer.WriteNumber("bytes", datagram.Size);
                    writer.WriteStartArray("packets");
                    foreach (LookPacketShape packet in datagram.Packets)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("class", ClassName(packet.Class));
                        writer.WriteNumber("size", packet.Size);
                        if (packet.Class == QuicPacketClass.Initial)
                        {
                            writer.WriteBoolean("acknowledges", packet.Acknowledges);
                            writer.WriteStartArray("crypto");
                            foreach (CryptoRange range in packet.Crypto)
                            {
                                writer.WriteStartObject();
                                writer.WriteNumber("offset", range.Offset);
                                writer.WriteNumber("length", range.Length);
                                writer.WriteEndObject();
                            }
                            writer.WriteEndArray();
                        }
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static byte[] WriteUtf8(LookCalibration calibration, bool indented = true) =>
        Encoding.UTF8.GetBytes(Write(calibration, indented));

    private static string RequiredString(JsonElement parent, string name, string? at = null)
    {
        if (!parent.TryGetProperty(name, out JsonElement element) || element.ValueKind != JsonValueKind.String)
            throw new LookFormatException((at is null ? "" : at + ".") + name + " must be a string.");
        return element.GetString() ?? throw new LookFormatException((at is null ? "" : at + ".") + name + " must not be null.");
    }

    private static int RequiredInt32(JsonElement parent, string name, string? at = null)
    {
        if (!parent.TryGetProperty(name, out JsonElement element) || element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out int value))
            throw new LookFormatException((at is null ? "" : at + ".") + name + " must be a 32-bit integer.");
        return value;
    }
}
