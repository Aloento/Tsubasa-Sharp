using System.Globalization;
using System.Text.Json;

namespace TsubasaSharp.Look.Tool;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        try
        {
            return await RunAsync(args).ConfigureAwait(false);
        }
        catch (LookConfigurationException ex)
        {
            Console.Error.WriteLine("error[" + ex.Code + "]: " + ex.Message);
            return 1;
        }
        catch (LookProbeException ex)
        {
            Console.Error.WriteLine("probe-error[" + ex.Error + "]: " + ex.Message);
            return 1;
        }
        catch (LookCalibrationException ex)
        {
            Console.Error.WriteLine("calibration-error: " + ex.Message);
            return 1;
        }
        catch (LookFormatException ex)
        {
            Console.Error.WriteLine("format-error: " + ex.Message);
            return 1;
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine("usage-error: " + ex.Message);
            return 2;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or InvalidOperationException)
        {
            Console.Error.WriteLine("error: " + ex.Message);
            return 1;
        }
    }

    private static async Task<int> RunAsync(string[] args)
    {
        if (args.Length == 0)
        {
            PrintUsage(Console.Error);
            return 2;
        }
        switch (args[0])
        {
            case "--help":
            case "-h":
            case "help":
                PrintUsage(Console.Out);
                return 0;
            case "mock-e2e":
                return await MockE2EAsync(args[1..]).ConfigureAwait(false);
            case "probe":
                return await ProbeAsync(args[1..]).ConfigureAwait(false);
            case "validate":
                return Validate(args[1..]);
            case "compare":
                return Compare(args[1..]);
            case "replay":
                return Replay(args[1..]);
            default:
                Console.Error.WriteLine("unknown command: " + args[0]);
                PrintUsage(Console.Error);
                return 2;
        }
    }

    private static void PrintUsage(TextWriter writer)
    {
        writer.WriteLine("m4-look: TsubasaSharp.Look slice tool (non-production harness)");
        writer.WriteLine("Usage:");
        writer.WriteLine("  mock-e2e --out-dir <dir>");
        writer.WriteLine("  probe --site <host[:port]> [--sni <host>] [--samples N] [--max-attempts N]");
        writer.WriteLine("        [--read-wait-ms N] [--flight-gap-ms N] [--timeout-ms N] --out <file>");
        writer.WriteLine("  validate --file <calibration.json>");
        writer.WriteLine("  compare --expected <calibration.json> --actual <calibration.json> [--client-bytes N]");
        writer.WriteLine("  replay --input <calibration.json> --out-dir <dir> [--sample-index N] [--client-bytes N]");
        writer.WriteLine();
        writer.WriteLine("mock-e2e uses a loopback UDP mock site only; it is not a public-site capture.");
        writer.WriteLine("replay builds an offline server flight for a calibration shape; it sends no packets.");
    }

    private static async Task<int> MockE2EAsync(string[] args)
    {
        string outDir = RequireOption(args, "--out-dir");
        Directory.CreateDirectory(outDir);
        string calibrationPath = Path.Combine(outDir, "mock-probe-calibration.json");
        string evidencePath = Path.Combine(outDir, "mock-byte-evidence.json");
        string hexdumpPath = Path.Combine(outDir, "mock-first-flight.hexdump.txt");

        await using var site = new LocalMockSite();
        var options = new LookProbeOptions
        {
            Samples = 1,
            MaxAttempts = 1,
            ReadWait = TimeSpan.FromMilliseconds(250),
            FlightGap = TimeSpan.FromMilliseconds(100),
        };
        var probe = new UdpLookSiteProbe(options);
        LookCalibration calibration = await probe.ProbeAsync("localhost", site.Port, "localhost", CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
        await site.Completion.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

        if (calibration.Samples.Count != 1)
            throw new InvalidOperationException("mock-e2e expected exactly one valid sample, got " + calibration.Samples.Count.ToString(CultureInfo.InvariantCulture));
        LookFirstFlightShape shape = calibration.Samples[0];
        LookShapeValidationResult validation = LookShapeValidator.ValidateSample(shape);
        if (!validation.IsValid)
            throw new InvalidOperationException("mock-e2e produced an invalid sample: " + validation.Reason + ": " + validation.Message);
        if (shape.TotalBytes != 6158 || shape.DatagramCount != 6)
            throw new InvalidOperationException("mock-e2e expected 6 datagrams / 6158 bytes, got " + shape.DatagramCount.ToString(CultureInfo.InvariantCulture) + " / " + shape.TotalBytes.ToString(CultureInfo.InvariantCulture));
        if (site.ClientBytes != 2500 || site.ServerBytes != 6158 || site.RemainingBudget != 1342)
            throw new InvalidOperationException("mock-e2e ledger mismatch: client=" + site.ClientBytes.ToString(CultureInfo.InvariantCulture) + " server=" + site.ServerBytes.ToString(CultureInfo.InvariantCulture) + " remaining=" + site.RemainingBudget.ToString(CultureInfo.InvariantCulture));

        LookServerFlightInspection inspection = EvidenceWriter.InspectServer(site);
        LookServerHelloInfo hello = inspection.ServerHello ?? throw new InvalidOperationException("mock-e2e inspector found no ServerHello");
        if (inspection.HelloCryptoBytes != hello.HelloLength || hello.HelloLength != 1178 || hello.KeyShareLength != 1120 || hello.Group != 0x11ec || hello.Suite != 0x1301 || hello.IsHelloRetryRequest)
            throw new InvalidOperationException("mock-e2e ServerHello inspection mismatch");

        string calibrationJson = LookShapeJson.Write(calibration, indented: true);
        LookShapeCatalog reloaded = LookShapeCatalog.LoadJson(calibrationJson, 4);
        if (reloaded.Samples.Count != 1 || reloaded.Samples[0].TotalBytes != 6158)
            throw new InvalidOperationException("mock-e2e calibration JSON round-trip failed");

        EvidenceWriter.WriteByteEvidence(evidencePath, site, calibration);
        await File.WriteAllTextAsync(calibrationPath, calibrationJson).ConfigureAwait(false);
        await File.WriteAllTextAsync(hexdumpPath, EvidenceWriter.BuildHexdump(site, calibration)).ConfigureAwait(false);

        Console.WriteLine("mock-e2e: ok (loopback UDP mock, not a public-site capture)");
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"probe: source={calibration.Source} site={calibration.SiteHost}:{calibration.SitePort} sni={calibration.Sni} samples={calibration.Samples.Count}"));
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"shape: datagrams={shape.DatagramCount} bytes={shape.TotalBytes} sizes={string.Join(",", shape.Datagrams.Select(d => d.Size))}"));
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"ledger: received={site.ClientBytes} factor=3 sent={site.ServerBytes} budget={site.ClientBytes * 3} remaining={site.RemainingBudget}"));
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"serverHello: bytes={hello.HelloLength} suite=0x{hello.Suite:x4} group=0x{hello.Group:x4} keyShare={hello.KeyShareLength} crypto={inspection.HelloCryptoBytes}"));
        Console.WriteLine("files: " + calibrationPath + ", " + evidencePath + ", " + hexdumpPath);
        return 0;
    }

    private static async Task<int> ProbeAsync(string[] args)
    {
        string siteText = RequireOption(args, "--site");
        string outPath = RequireOption(args, "--out");
        if (!LookSiteRules.TryParse(siteText, out LookSiteAddress? parsed, out string? siteError))
            throw new LookConfigurationException(LookErrorCodes.SiteUnsuitable, siteError ?? "invalid --site value");
        string sni = GetOption(args, "--sni") ?? parsed!.Host;
        LookSiteAddress address = LookSiteRules.ParseRequired(siteText, sni);
        var options = new LookProbeOptions
        {
            Samples = IntOption(args, "--samples", 1, 1),
            MaxAttempts = IntOption(args, "--max-attempts", 1, 1),
            ReadWait = TimeSpan.FromMilliseconds(IntOption(args, "--read-wait-ms", 700, 1)),
            FlightGap = TimeSpan.FromMilliseconds(IntOption(args, "--flight-gap-ms", 100, 0)),
        };
        int timeoutMs = IntOption(args, "--timeout-ms", 15000, 1);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(timeoutMs));
        var probe = new UdpLookSiteProbe(options);
        try
        {
            LookCalibration calibration = await probe.ProbeAsync(address.Host, address.Port, sni, cts.Token).ConfigureAwait(false);
            _ = LookShapeCatalog.FromCalibration(calibration, 4);
            string json = LookShapeJson.Write(calibration, indented: true);
            string? directory = Path.GetDirectoryName(Path.GetFullPath(outPath));
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(outPath, json).ConfigureAwait(false);
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"probe: ok site={calibration.SiteHost}:{calibration.SitePort} sni={calibration.Sni} samples={calibration.Samples.Count} source={calibration.Source} observedAt={calibration.ObservedAt:O}"));
            for (int i = 0; i < calibration.Samples.Count; i++)
            {
                LookFirstFlightShape sample = calibration.Samples[i];
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  sample[{i}] datagrams={sample.DatagramCount} bytes={sample.TotalBytes} sizes={string.Join(",", sample.Datagrams.Select(d => d.Size))}"));
            }
            Console.WriteLine("out: " + outPath);
            return 0;
        }
        catch (LookProbeException ex)
        {
            WriteProbeError(outPath, address, sni, timeoutMs, "LookProbeException", ex.Error, null, ex.Message);
            Console.Error.WriteLine("probe failed [" + ex.Error + "]: " + ex.Message);
            return 2;
        }
        catch (LookCalibrationException ex)
        {
            WriteProbeError(outPath, address, sni, timeoutMs, "LookCalibrationException", null, LookErrorCodes.CalibrationFailed, ex.Message);
            Console.Error.WriteLine("probe calibration failed: " + ex.Message);
            return 2;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            string message = string.Create(CultureInfo.InvariantCulture, $"probe did not finish within {timeoutMs} ms");
            WriteProbeError(outPath, address, sni, timeoutMs, "Timeout", null, null, message);
            Console.Error.WriteLine("probe failed: " + message);
            return 2;
        }
    }

    private static int Validate(string[] args)
    {
        string file = RequireOption(args, "--file");
        LookCalibration calibration = LookShapeJson.Parse(File.ReadAllText(file));
        LookShapeCatalog catalog = LookShapeCatalog.FromCalibration(calibration, 4);
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"valid: source={catalog.Source} samples={catalog.Samples.Count} rejected={catalog.Rejected.Count} explicitTestFallback={(catalog.IsExplicitTestFallback ? "true" : "false")}"));
        foreach ((LookFirstFlightShape _, LookRejectReason reason, string message) in catalog.Rejected)
            Console.WriteLine("  rejected: " + reason + ": " + message);
        for (int i = 0; i < catalog.Samples.Count; i++)
        {
            LookFirstFlightShape sample = catalog.Samples[i];
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  sample[{i}]: datagrams={sample.DatagramCount} packets={sample.PacketCount} bytes={sample.TotalBytes} sizes={string.Join(",", sample.Datagrams.Select(d => d.Size))}"));
        }
        return 0;
    }

    private static int Compare(string[] args)
    {
        string expectedPath = RequireOption(args, "--expected");
        string actualPath = RequireOption(args, "--actual");
        string? clientText = GetOption(args, "--client-bytes");
        int? clientBytes = null;
        if (clientText is not null)
        {
            if (!int.TryParse(clientText, NumberStyles.None, CultureInfo.InvariantCulture, out int parsedClientBytes))
                throw new ArgumentException("--client-bytes expects a non-negative integer, got '" + clientText + "'");
            clientBytes = parsedClientBytes;
        }
        LookShapeCatalog expected = LookShapeCatalog.LoadJson(File.ReadAllText(expectedPath), 4);
        LookShapeCatalog actual = LookShapeCatalog.LoadJson(File.ReadAllText(actualPath), 4);
        LookShapeComparison comparison = LookShapeComparer.Compare(expected.Samples[0], actual.Samples[0], clientBytes);
        Console.WriteLine(LookShapeComparer.Describe(comparison));
        Console.WriteLine(FormattableString.Invariant($"datagramCountMatch={(comparison.DatagramCountMatch ? "true" : "false")} byteLengthsMatch={(comparison.ByteLengthsMatch ? "true" : "false")} packetClassesMatch={(comparison.PacketClassesMatch ? "true" : "false")}"));
        Console.WriteLine(FormattableString.Invariant($"siteBytes={comparison.SiteBytes} ourBytes={comparison.OurBytes} clientBytes={(comparison.ClientBytes?.ToString(CultureInfo.InvariantCulture) ?? "n/a")} threeTimesBudget={(comparison.ThreeTimesBudget?.ToString(CultureInfo.InvariantCulture) ?? "n/a")} withinThreeTimes={(comparison.WithinThreeTimes.HasValue ? (comparison.WithinThreeTimes.Value ? "true" : "false") : "n/a")}"));
        return comparison.ByteLengthsMatch && comparison.PacketClassesMatch ? 0 : 1;
    }

    private static int Replay(string[] args)
    {
        string input = RequireOption(args, "--input");
        string outDir = RequireOption(args, "--out-dir");
        int sampleIndex = IntOption(args, "--sample-index", 0, 0);
        int clientBytes = IntOption(args, "--client-bytes", 2500, 1);
        Directory.CreateDirectory(outDir);
        LookShapeCatalog catalog = LookShapeCatalog.LoadJson(File.ReadAllText(input), 4);
        if (sampleIndex >= catalog.Samples.Count)
            throw new ArgumentException("--sample-index is out of range; the calibration has " + catalog.Samples.Count.ToString(CultureInfo.InvariantCulture) + " valid sample(s)");
        LookFirstFlightShape expected = catalog.Samples[sampleIndex];
        byte[] serverHello = ToolTls.ServerHello(); // 1178-byte ServerHello, empty legacy_session_id echo
        byte[] clientDcid = [0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88];
        byte[] serverScid = [0xa1, 0xa2, 0xa3, 0xa4, 0xa5, 0xa6, 0xa7, 0xa8];
        var material = new LookServerHandshakeMaterial
        {
            ServerHello = serverHello,
            ReplyBody = Enumerable.Range(0, 64).Select(i => unchecked((byte)(0xc0 + (i % 29)))).ToArray(),
            ClientDestinationConnectionId = clientDcid,
            ClientSourceConnectionId = [],
            ServerSourceConnectionId = serverScid,
            HandshakeProtectionKey = [0x10, 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17, 0x18, 0x19, 0x1a, 0x1b, 0x1c, 0x1d, 0x1e, 0x1f],
            AcknowledgedPacketNumber = 1,
        };
        var ledger = new AmplificationLedger();
        ledger.AccountReceived(clientBytes);
        LookServerFlightResult result = new LookServerFlightBuilder(new PatternRandom()).Build(expected, material, ledger);
        LookServerFlightInspection inspection = LookServerFlightInspector.Inspect(result.Datagrams, clientDcid);
        LookServerHelloInfo hello = inspection.ServerHello ?? throw new InvalidOperationException("replay inspector found no ServerHello in the built reply");
        LookFirstFlightShape actual = new(inspection.Datagrams);
        LookShapeComparison comparison = LookShapeComparer.Compare(expected, actual, clientBytes);

        var safeName = new string(Path.GetFileNameWithoutExtension(input).Where(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_').ToArray());
        if (safeName.Length == 0)
            safeName = "calibration";
        string evidencePath = Path.Combine(outDir, "replay-" + safeName + ".json");
        using (FileStream stream = File.Create(evidencePath))
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", 1);
            writer.WriteString("kind", "m4-look-shape-replay-evidence");
            writer.WriteString("generatedAtUtc", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteString("provenance", "offline replay of a calibration shape through LookServerFlightBuilder and the server-flight inspector; this command sends no packets");
            writer.WriteString("tool", "TsubasaSharp.Look.Tool replay");
            writer.WriteString("input", Path.GetFileName(input));
            writer.WriteNumber("sampleIndex", sampleIndex);
            writer.WriteNumber("clientBytes", clientBytes);
            writer.WriteStartObject("ledger");
            writer.WriteNumber("receivedBytes", clientBytes);
            writer.WriteNumber("amplificationFactor", AmplificationLedger.AmplificationFactor);
            writer.WriteNumber("sentBytes", result.SentBytes);
            writer.WriteNumber("remainingBudget", ledger.RemainingBudget);
            writer.WriteEndObject();
            writer.WriteStartObject("build");
            writer.WriteNumber("plannedDatagrams", result.PlannedDatagrams);
            writer.WriteNumber("plannedBytes", result.PlannedBytes);
            writer.WriteNumber("sentBytes", result.SentBytes);
            writer.WriteBoolean("isComplete", result.IsComplete);
            writer.WriteBoolean("replySent", result.ReplySent);
            writer.WriteNumber("firstUnsentDatagramIndex", result.FirstUnsentDatagramIndex);
            writer.WriteString("stopReason", result.StopReason.ToString());
            writer.WriteEndObject();
            writer.WriteStartObject("comparison");
            writer.WriteBoolean("datagramCountMatch", comparison.DatagramCountMatch);
            writer.WriteBoolean("byteLengthsMatch", comparison.ByteLengthsMatch);
            writer.WriteBoolean("packetClassesMatch", comparison.PacketClassesMatch);
            writer.WriteNumber("quadraticSizeDeviation", comparison.QuadraticSizeDeviation);
            writer.WriteNumber("expectedDatagrams", comparison.ExpectedDatagrams);
            writer.WriteNumber("actualDatagrams", comparison.ActualDatagrams);
            writer.WriteNumber("siteBytes", comparison.SiteBytes);
            writer.WriteNumber("ourBytes", comparison.OurBytes);
            writer.WriteNumber("clientBytes", clientBytes);
            writer.WriteNumber("threeTimesBudget", (long)clientBytes * AmplificationLedger.AmplificationFactor);
            writer.WriteBoolean("withinThreeTimes", comparison.WithinThreeTimes ?? false);
            if (comparison.FirstMismatch is not null)
            {
                writer.WriteStartObject("firstMismatch");
                writer.WriteString("field", comparison.FirstMismatch.Field);
                writer.WriteNumber("datagramIndex", comparison.FirstMismatch.DatagramIndex);
                writer.WriteNumber("packetIndex", comparison.FirstMismatch.PacketIndex);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
            writer.WriteStartObject("serverHello");
            writer.WriteString("suite", "0x" + hello.Suite.ToString("x4", CultureInfo.InvariantCulture));
            writer.WriteString("group", "0x" + hello.Group.ToString("x4", CultureInfo.InvariantCulture));
            writer.WriteNumber("keyShareBytes", hello.KeyShareLength);
            writer.WriteNumber("helloBytes", hello.HelloLength);
            writer.WriteNumber("helloCryptoBytes", inspection.HelloCryptoBytes);
            writer.WriteBoolean("isHelloRetryRequest", hello.IsHelloRetryRequest);
            writer.WriteString("serverSourceConnectionId", Convert.ToHexString(inspection.ServerSourceConnectionId).ToLowerInvariant());
            writer.WriteEndObject();
            WriteShape(writer, "expectedShape", expected);
            WriteShape(writer, "actualShape", actual);
            writer.WriteStartArray("notes");
            writer.WriteStringValue("Offline shape replay only: no packet is sent by this command and no relay/CLI integration is implied.");
            writer.WriteStringValue("The expected shape comes from the named calibration JSON, which may originate from a public look-site probe; the server reply bytes here are newly built locally.");
            writer.WriteStringValue("A non-complete result is the 3x byte ledger truncating the plan at a datagram boundary; Q is diagnostic and is not a budget.");
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"replay: input={Path.GetFileName(input)} sample={sampleIndex} clientBytes={clientBytes}"));
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"expected: datagrams={expected.DatagramCount} bytes={expected.TotalBytes} sizes={string.Join(",", expected.Datagrams.Select(d => d.Size))}"));
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"actual: datagrams={actual.DatagramCount} bytes={actual.TotalBytes} sizes={string.Join(",", actual.Datagrams.Select(d => d.Size))} classes={string.Join("|", actual.Datagrams.Select(d => string.Join("+", d.Packets.Select(p => EvidenceWriter.ClassName(p.Class)))))}"));
        Console.WriteLine(LookShapeComparer.Describe(comparison));
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"build: complete={result.IsComplete} replySent={result.ReplySent} sent={result.SentBytes}/{result.PlannedBytes} firstUnsent={result.FirstUnsentDatagramIndex} stop={result.StopReason} remaining={ledger.RemainingBudget}"));
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"serverHello: bytes={hello.HelloLength} crypto={inspection.HelloCryptoBytes} suite=0x{hello.Suite:x4} group=0x{hello.Group:x4} keyShare={hello.KeyShareLength}"));
        Console.WriteLine("out: " + evidencePath);
        return 0;
    }

    private static void WriteShape(Utf8JsonWriter writer, string propertyName, LookFirstFlightShape shape)
    {
        writer.WriteStartObject(propertyName);
        writer.WriteNumber("datagramCount", shape.DatagramCount);
        writer.WriteNumber("totalBytes", shape.TotalBytes);
        writer.WriteStartArray("datagrams");
        foreach (LookDatagramShape datagram in shape.Datagrams)
        {
            writer.WriteStartObject();
            writer.WriteNumber("bytes", datagram.Size);
            writer.WriteNumber("afterMs", datagram.AfterMs);
            writer.WriteStartArray("packets");
            foreach (LookPacketShape packet in datagram.Packets)
            {
                writer.WriteStartObject();
                writer.WriteString("class", EvidenceWriter.ClassName(packet.Class));
                writer.WriteNumber("size", packet.Size);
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
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteProbeError(string path, LookSiteAddress address, string sni, int timeoutMs, string kind, LookProbeError? probeError, string? code, string message)
    {
        try
        {
            string fullPath = Path.GetFullPath(path);
            string? directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            using FileStream stream = File.Create(fullPath);
            using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", 1);
            writer.WriteString("kind", "m4-look-probe-error");
            writer.WriteString("tool", "m4-look");
            writer.WriteString("site", address.ToString());
            writer.WriteString("sni", sni);
            writer.WriteString("observedAtUtc", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteNumber("timeoutMs", timeoutMs);
            writer.WriteStartObject("error");
            writer.WriteString("kind", kind);
            if (code is not null)
                writer.WriteString("code", code);
            if (probeError is not null)
                writer.WriteString("probeError", probeError.Value.ToString());
            writer.WriteString("message", message);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.Error.WriteLine("could not write probe error file: " + ex.Message);
        }
    }

    private static string RequireOption(string[] args, string name) =>
        GetOption(args, name) ?? throw new ArgumentException("missing required option " + name);

    private static string? GetOption(string[] args, string name)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] != name)
                continue;
            if (i + 1 >= args.Length)
                throw new ArgumentException("option " + name + " requires a value");
            return args[i + 1];
        }
        return null;
    }

    private static int IntOption(string[] args, string name, int fallback, int minimum)
    {
        string? text = GetOption(args, name);
        if (text is null)
            return fallback;
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value) || value < minimum)
            throw new ArgumentException("option " + name + " expects an integer >= " + minimum.ToString(CultureInfo.InvariantCulture) + ", got '" + text + "'");
        return value;
    }
}
