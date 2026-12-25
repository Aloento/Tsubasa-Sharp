using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TsubasaSharp.Look.Tool;

internal static class EvidenceWriter
{
    public static string Sha256(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    public static string ClassName(QuicPacketClass packetClass) => packetClass switch
    {
        QuicPacketClass.Initial => "initial",
        QuicPacketClass.Handshake => "handshake",
        QuicPacketClass.ShortHeader => "short-header",
        QuicPacketClass.ZeroPadding => "zero-padding",
        _ => "unknown",
    };

    public static LookServerFlightInspection InspectServer(LocalMockSite site)
    {
        byte[] first = site.ClientDatagrams[0];
        byte[] clientDcid = first.AsSpan(6, first[5]).ToArray();
        return LookServerFlightInspector.Inspect(site.ServerDatagrams, clientDcid);
    }

    public static void WriteByteEvidence(string path, LocalMockSite site, LookCalibration calibration)
    {
        LookFirstFlightShape shape = calibration.Samples[0];
        LookServerFlightInspection inspection = InspectServer(site);
        LookServerHelloInfo hello = inspection.ServerHello ?? throw new InvalidOperationException("inspector found no ServerHello in the mock reply");
        LookShapeComparison comparison = LookShapeComparer.Compare(LocalMockSite.PlannedShape(), new LookFirstFlightShape(inspection.Datagrams), site.ClientBytes);
        LookShapeValidationResult validation = LookShapeValidator.ValidateSample(shape);

        using FileStream stream = File.Create(path);
        using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
        writer.WriteStartObject();
        writer.WriteNumber("schemaVersion", 1);
        writer.WriteString("kind", "look-local-udp-mock-evidence");
        writer.WriteString("generatedAtUtc", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        writer.WriteString("provenance", "local loopback UDP mock site + UdpLookSiteProbe; not a public-site capture and not relay integration");
        writer.WriteString("tool", "TsubasaSharp.Look.Tool mock-e2e");

        writer.WriteStartObject("probe");
        writer.WriteString("source", calibration.Source);
        writer.WriteString("siteHost", calibration.SiteHost);
        writer.WriteNumber("sitePort", calibration.SitePort);
        writer.WriteString("sni", calibration.Sni);
        writer.WriteString("observedAt", calibration.ObservedAt.ToString("O", CultureInfo.InvariantCulture));
        writer.WriteEndObject();

        writer.WriteStartObject("ledger");
        writer.WriteNumber("receivedBytes", site.ClientBytes);
        writer.WriteNumber("amplificationFactor", AmplificationLedger.AmplificationFactor);
        writer.WriteNumber("sentBytes", site.ServerBytes);
        writer.WriteNumber("remainingBudget", site.RemainingBudget);
        writer.WriteEndObject();

        writer.WriteStartArray("clientDatagrams");
        for (int i = 0; i < site.ClientDatagrams.Count; i++)
        {
            byte[] datagram = site.ClientDatagrams[i];
            writer.WriteStartObject();
            writer.WriteNumber("index", i);
            writer.WriteNumber("length", datagram.Length);
            writer.WriteString("sha256", Sha256(datagram));
            writer.WriteString("hex", Convert.ToHexString(datagram).ToLowerInvariant());
            writer.WriteEndObject();
        }
        writer.WriteEndArray();

        writer.WriteStartArray("serverDatagrams");
        for (int i = 0; i < site.ServerDatagrams.Count; i++)
        {
            byte[] datagram = site.ServerDatagrams[i];
            LookDatagramShape datagramShape = shape.Datagrams[i];
            writer.WriteStartObject();
            writer.WriteNumber("index", i);
            writer.WriteNumber("length", datagram.Length);
            writer.WriteStartArray("classes");
            foreach (LookPacketShape packet in datagramShape.Packets)
                writer.WriteStringValue(ClassName(packet.Class));
            writer.WriteEndArray();
            writer.WriteNumber("afterMs", datagramShape.AfterMs);
            writer.WriteBoolean("acknowledges", datagramShape.Packets.Any(p => p.Class == QuicPacketClass.Initial && p.Acknowledges));
            writer.WriteStartArray("cryptoRanges");
            foreach (LookPacketShape packet in datagramShape.Packets)
            {
                if (packet.Class != QuicPacketClass.Initial)
                    continue;
                foreach (CryptoRange range in packet.Crypto)
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("offset", range.Offset);
                    writer.WriteNumber("length", range.Length);
                    writer.WriteEndObject();
                }
            }
            writer.WriteEndArray();
            writer.WriteString("sha256", Sha256(datagram));
            writer.WriteString("hex", Convert.ToHexString(datagram).ToLowerInvariant());
            writer.WriteEndObject();
        }
        writer.WriteEndArray();

        writer.WriteStartObject("comparison");
        writer.WriteBoolean("datagramCountMatch", comparison.DatagramCountMatch);
        writer.WriteBoolean("byteLengthsMatch", comparison.ByteLengthsMatch);
        writer.WriteBoolean("packetClassesMatch", comparison.PacketClassesMatch);
        writer.WriteNumber("quadraticSizeDeviation", comparison.QuadraticSizeDeviation);
        writer.WriteNumber("expectedDatagrams", comparison.ExpectedDatagrams);
        writer.WriteNumber("actualDatagrams", comparison.ActualDatagrams);
        writer.WriteNumber("siteBytes", comparison.SiteBytes);
        writer.WriteNumber("ourBytes", comparison.OurBytes);
        writer.WriteNumber("clientBytes", site.ClientBytes);
        writer.WriteNumber("threeTimesBudget", site.ClientBytes * AmplificationLedger.AmplificationFactor);
        writer.WriteBoolean("withinThreeTimes", comparison.WithinThreeTimes ?? false);
        writer.WriteEndObject();

        writer.WriteStartObject("serverHello");
        writer.WriteString("suite", "0x" + hello.Suite.ToString("x4", CultureInfo.InvariantCulture));
        writer.WriteString("group", "0x" + hello.Group.ToString("x4", CultureInfo.InvariantCulture));
        writer.WriteNumber("keyShareBytes", hello.KeyShareLength);
        writer.WriteNumber("helloBytes", hello.HelloLength);
        writer.WriteBoolean("isHelloRetryRequest", hello.IsHelloRetryRequest);
        writer.WriteNumber("helloCryptoBytes", inspection.HelloCryptoBytes);
        writer.WriteString("serverSourceConnectionId", Convert.ToHexString(inspection.ServerSourceConnectionId).ToLowerInvariant());
        writer.WriteEndObject();

        writer.WriteStartObject("shapeValidation");
        writer.WriteBoolean("isValid", validation.IsValid);
        writer.WriteString("reason", validation.Reason.ToString());
        writer.WriteNumber("totalBytes", shape.TotalBytes);
        writer.WriteNumber("datagramCount", shape.DatagramCount);
        writer.WriteEndObject();

        writer.WriteStartArray("notes");
        writer.WriteStringValue("Loopback UDP mock only: it exercises UdpLookSiteProbe, TLS ServerHello inspection, shape JSON and the 3x ledger end to end.");
        writer.WriteStringValue("The six-datagram shape is a synthetic template whose sizes follow the ADR issue arithmetic example: 40,1250,1250,1250,1250,1118 = 6158 bytes.");
        writer.WriteStringValue("This evidence is not complete acceptance evidence, not a public-site capture, and not hidden-traffic evidence.");
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    public static string BuildHexdump(LocalMockSite site, LookCalibration calibration)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Look local UDP mock byte evidence (loopback only; not a public-site capture)");
        sb.AppendLine("# site: localhost:" + site.Port.ToString(CultureInfo.InvariantCulture) + " source=" + calibration.Source);
        sb.AppendLine("# client datagrams=" + site.ClientDatagrams.Count.ToString(CultureInfo.InvariantCulture) + " bytes=" + site.ClientBytes.ToString(CultureInfo.InvariantCulture));
        sb.AppendLine("# server datagrams=" + site.ServerDatagrams.Count.ToString(CultureInfo.InvariantCulture) + " bytes=" + site.ServerBytes.ToString(CultureInfo.InvariantCulture));
        sb.AppendLine("# ledger: received=" + site.ClientBytes.ToString(CultureInfo.InvariantCulture) + " factor=3 sent=" + site.ServerBytes.ToString(CultureInfo.InvariantCulture) + " remaining=" + site.RemainingBudget.ToString(CultureInfo.InvariantCulture));
        for (int i = 0; i < site.ClientDatagrams.Count; i++)
        {
            byte[] datagram = site.ClientDatagrams[i];
            sb.Append("== client[").Append(i.ToString(CultureInfo.InvariantCulture)).Append("] length=").Append(datagram.Length.ToString(CultureInfo.InvariantCulture))
              .Append(" sha256=").AppendLine(Sha256(datagram));
            AppendDump(sb, datagram);
        }
        LookFirstFlightShape shape = calibration.Samples[0];
        for (int i = 0; i < site.ServerDatagrams.Count; i++)
        {
            byte[] datagram = site.ServerDatagrams[i];
            LookDatagramShape datagramShape = shape.Datagrams[i];
            sb.Append("== server[").Append(i.ToString(CultureInfo.InvariantCulture)).Append("] length=").Append(datagram.Length.ToString(CultureInfo.InvariantCulture))
              .Append(" classes=").Append(string.Join(",", datagramShape.Packets.Select(p => ClassName(p.Class))))
              .Append(" acknowledges=").Append(datagramShape.Packets.Any(p => p.Class == QuicPacketClass.Initial && p.Acknowledges) ? "true" : "false")
              .Append(" afterMs=").Append(datagramShape.AfterMs.ToString("0.###", CultureInfo.InvariantCulture))
              .Append(" sha256=").AppendLine(Sha256(datagram));
            AppendDump(sb, datagram);
        }
        return sb.ToString();
    }

    private static void AppendDump(StringBuilder sb, byte[] data)
    {
        const string hex = "0123456789abcdef";
        for (int offset = 0; offset < data.Length; offset += 16)
        {
            sb.Append(offset.ToString("x8", CultureInfo.InvariantCulture)).Append("  ");
            for (int j = 0; j < 16; j++)
            {
                if (offset + j < data.Length)
                    sb.Append(hex[data[offset + j] >> 4]).Append(hex[data[offset + j] & 0xf]).Append(' ');
                else
                    sb.Append("   ");
            }
            sb.Append(" |");
            for (int j = 0; j < 16 && offset + j < data.Length; j++)
            {
                char c = (char)data[offset + j];
                sb.Append(c is >= ' ' and <= '~' ? c : '.');
            }
            sb.Append("|\n");
        }
    }
}
