using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace TsubasaSharp.Cli;

internal sealed record StatusOptions(bool Json, string StateFile);

internal sealed record StatusEvidence(
    string Source,
    string Status,
    string Detail,
    string? Path = null,
    int? Pid = null,
    string? ReportedState = null,
    string? UpdatedAt = null,
    long? AgeMs = null,
    string? Health = null);

internal sealed record StatusReport(
    string State,
    string Health,
    string HealthSource,
    bool Stale,
    string Reason,
    string Detail,
    string CheckedAt,
    string StateFile,
    IReadOnlyList<StatusEvidence> Evidence);

internal enum StateFileReadKind
{
    Missing,
    Valid,
    Stale,
    Invalid,
    Unreadable,
}

internal sealed record ServiceStateDocument(
    string State,
    DateTimeOffset UpdatedAt,
    int? Pid,
    DateTimeOffset? ProcessStartTimeUtc,
    string? Listen,
    string? Health);

internal sealed record StateFileRead(
    StateFileReadKind Kind,
    string EvidenceStatus,
    string Detail,
    ServiceStateDocument? Document,
    string Reason,
    long? AgeMs);

internal enum ProcessInspectionKind
{
    Match,
    AliveWithoutExpectedStart,
    NotRunning,
    IdentityMismatch,
    LookupFailed,
    StartTimeUnavailable,
}

internal sealed record ProcessInspection(ProcessInspectionKind Kind, string EvidenceStatus, string Detail);

internal static class StatusCommand
{
    public const string StateSchema = "tsubasa-sharp.service-state";
    public const int StateVersion = 1;
    public const int MaxStateFileBytes = 64 * 1024;
    public static readonly TimeSpan MaxStatusAge = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan FutureTolerance = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan ProcessStartTolerance = TimeSpan.FromSeconds(2);

    public static int Run(ReadOnlySpan<string> args, TextWriter stdout)
    {
        StatusOptions options = Parse(args.ToArray());
        DateTimeOffset now = DateTimeOffset.UtcNow;
        StatusReport report = BuildReport(options, now);
        if (options.Json)
            stdout.WriteLine(CliJson.Write(writer => WriteJson(writer, report)));
        else
            WriteText(stdout, report);
        return 0;
    }

    public static string DefaultStateFilePath()
    {
        if (OperatingSystem.IsWindows())
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            if (string.IsNullOrEmpty(root)) root = AppContext.BaseDirectory;
            return Path.Combine(root, "TsubasaSharp", "status.json");
        }
        if (OperatingSystem.IsMacOS()) return "/Library/Application Support/TsubasaSharp/status.json";
        return "/run/tsubasa-sharp/status.json";
    }

    private static StatusOptions Parse(string[] args)
    {
        bool json = false;
        string? stateFile = null;
        for (int i = 0; i < args.Length; i++)
        {
            string raw = args[i];
            int equals = raw.IndexOf('=');
            string name = equals >= 0 ? raw[..equals] : raw;
            string? inline = equals >= 0 ? raw[(equals + 1)..] : null;
            string TakeValue()
            {
                if (inline is not null) return inline;
                if (i + 1 >= args.Length) throw new CommandLineException($"option {name} requires a value");
                return args[++i];
            }

            switch (name)
            {
                case "--json":
                    if (inline is not null) throw new CommandLineException("--json takes no value");
                    json = true;
                    break;
                case "--state-file":
                    string requested = TakeValue();
                    if (requested.Length == 0) throw new CommandLineException("--state-file requires a non-empty path");
                    try
                    {
                        stateFile = Path.GetFullPath(requested);
                    }
                    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                    {
                        throw new CommandLineException("--state-file: path is not valid");
                    }
                    break;
                default:
                    throw new CommandLineException(name.StartsWith('-')
                        ? $"unknown option '{name}' for status"
                        : "unexpected argument for status");
            }
        }

        return new StatusOptions(json, stateFile ?? Path.GetFullPath(DefaultStateFilePath()));
    }

    internal static StatusReport BuildReport(StatusOptions options, DateTimeOffset now)
    {
        StateFileRead read = ReadStateFile(options.StateFile, now);
        var evidence = new List<StatusEvidence>
        {
            new("state-file", read.EvidenceStatus, read.Detail,
                Path: options.StateFile,
                ReportedState: read.Document?.State,
                UpdatedAt: read.Document is null ? null : CliJson.UtcTimestamp(read.Document.UpdatedAt),
                AgeMs: read.AgeMs,
                Health: read.Document?.Health),
        };
        string checkedAt = CliJson.UtcTimestamp(now);

        if (read.Kind == StateFileReadKind.Missing)
        {
            evidence.Add(ProcessNotChecked("State file is missing; no process was named."));
            AddListenerAndManagerEvidence(evidence);
            return new StatusReport("stopped", "unknown", "none", false, "state_file_missing",
                "No service state file exists at the configured path and this build has no service-manager status integration; no running service is known.",
                checkedAt, options.StateFile, evidence);
        }
        if (read.Kind == StateFileReadKind.Unreadable)
        {
            evidence.Add(ProcessNotChecked("State file could not be read; no process liveness claim was evaluated."));
            AddListenerAndManagerEvidence(evidence);
            return new StatusReport("unknown", "unknown", "none", false, read.Reason,
                $"{read.Detail} Service state is unknown.", checkedAt, options.StateFile, evidence);
        }
        if (read.Kind == StateFileReadKind.Invalid)
        {
            evidence.Add(ProcessNotChecked("State file was invalid; no process liveness claim was evaluated."));
            AddListenerAndManagerEvidence(evidence);
            return new StatusReport("unknown", "unknown", "none", false, read.Reason,
                $"{read.Detail} Service state is unknown.", checkedAt, options.StateFile, evidence);
        }
        if (read.Kind == StateFileReadKind.Stale)
        {
            evidence.Add(ProcessNotChecked("State file is stale; process liveness was not evaluated."));
            AddListenerAndManagerEvidence(evidence);
            return new StatusReport("unknown", "unknown", "none", true, "state_file_stale",
                "State file is stale (older than 30 seconds); service state is unknown.", checkedAt, options.StateFile, evidence);
        }

        ServiceStateDocument document = read.Document!;
        switch (document.State)
        {
            case "stopped":
                if (document.Pid is null)
                {
                    evidence.Add(ProcessNotChecked("State file reports stopped and names no process."));
                    AddListenerAndManagerEvidence(evidence);
                    return new StatusReport("stopped", "unknown", "none", false, "state_file_stopped",
                        "State file reports stopped; no running service is indicated.", checkedAt, options.StateFile, evidence);
                }
                else
                {
                    ProcessInspection stoppedInspection = InspectProcess(document.Pid.Value, document.ProcessStartTimeUtc);
                    AddProcessEvidence(evidence, document.Pid.Value, stoppedInspection);
                    AddListenerAndManagerEvidence(evidence);
                    if (stoppedInspection.Kind is ProcessInspectionKind.NotRunning or ProcessInspectionKind.IdentityMismatch)
                    {
                        return new StatusReport("stopped", "unknown", "none", false, "state_file_stopped",
                            "State file reports stopped; any named PID does not correspond to a live service process.", checkedAt, options.StateFile, evidence);
                    }
                    if (stoppedInspection.Kind == ProcessInspectionKind.LookupFailed)
                    {
                        return new StatusReport("unknown", "unknown", "none", false, "process_lookup_failed",
                            "State file reports stopped but the named PID could not be inspected; service state is unknown.", checkedAt, options.StateFile, evidence);
                    }
                    return new StatusReport("unknown", "unknown", "none", false, "state_file_contradiction",
                        "State file reports stopped but the named PID is alive or unverified; service state is unknown.", checkedAt, options.StateFile, evidence);
                }

            case "running":
                if (document.Pid is null)
                {
                    evidence.Add(ProcessNotChecked("State file reports running but names no pid."));
                    AddListenerAndManagerEvidence(evidence);
                    return new StatusReport("unknown", "unknown", "none", false, "process_identity_missing",
                        "State file reports running without a pid; service state is unknown.", checkedAt, options.StateFile, evidence);
                }
                else
                {
                    ProcessInspection runningInspection = InspectProcess(document.Pid.Value, document.ProcessStartTimeUtc);
                    AddProcessEvidence(evidence, document.Pid.Value, runningInspection);
                    AddListenerAndManagerEvidence(evidence);
                    if (runningInspection.Kind == ProcessInspectionKind.Match)
                    {
                        string health = document.Health ?? "unknown";
                        string healthSource = health == "unknown" ? "none" : "state-file";
                        string detail = $"State file reports running and PID {document.Pid.Value} matches processStartTimeUtc; health is {health} with source {healthSource}. Listener health was not probed.";
                        return new StatusReport("running", health, healthSource, false, "state_file_reports_running",
                            detail, checkedAt, options.StateFile, evidence);
                    }
                    if (runningInspection.Kind == ProcessInspectionKind.NotRunning)
                    {
                        return new StatusReport("unknown", "unknown", "none", false, "process_not_running",
                            "State file reports running, but the named PID is not running; service state is unknown.", checkedAt, options.StateFile, evidence);
                    }
                    if (runningInspection.Kind == ProcessInspectionKind.IdentityMismatch)
                    {
                        return new StatusReport("unknown", "unknown", "none", false, "process_identity_mismatch",
                            "State file reports running, but the named PID start time does not match (possible PID reuse); service state is unknown.", checkedAt, options.StateFile, evidence);
                    }
                    if (runningInspection.Kind == ProcessInspectionKind.LookupFailed)
                    {
                        return new StatusReport("unknown", "unknown", "none", false, "process_lookup_failed",
                            "State file reports running, but the named PID could not be inspected; service state is unknown.", checkedAt, options.StateFile, evidence);
                    }
                    if (runningInspection.Kind == ProcessInspectionKind.StartTimeUnavailable)
                    {
                        return new StatusReport("unknown", "unknown", "none", false, "process_identity_unverified",
                            "State file reports running, but processStartTimeUtc could not be verified against the live PID; service state is unknown.", checkedAt, options.StateFile, evidence);
                    }
                    return new StatusReport("unknown", "unknown", "none", false, "process_identity_missing",
                        "State file reports running but omits processStartTimeUtc; PID liveness alone does not confirm process identity, so service state is unknown.", checkedAt, options.StateFile, evidence);
                }

            default:
                evidence.Add(ProcessNotChecked("State file reports unknown; no process liveness claim was evaluated."));
                AddListenerAndManagerEvidence(evidence);
                return new StatusReport("unknown", "unknown", "none", false, "state_file_unknown",
                    "State file reports unknown; no health is inferred.", checkedAt, options.StateFile, evidence);
        }
    }

    private static StateFileRead ReadStateFile(string path, DateTimeOffset now)
    {
        byte[] bytes;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > MaxStateFileBytes)
                return InvalidRead("State file exceeds the 64 KiB limit.", "state_file_invalid");
            if (stream.Length < 0)
                return InvalidRead("State file length is invalid.", "state_file_invalid");
            bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new StateFileRead(StateFileReadKind.Missing, "missing",
                "No service state file exists at the configured path.", null, "state_file_missing", null);
        }
        catch (UnauthorizedAccessException)
        {
            return UnreadableRead("State file could not be read: access denied.");
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException)
        {
            return UnreadableRead($"State file could not be read: {ex.GetType().Name}.");
        }

        if (bytes.Length == 0) return InvalidRead("State file is empty.", "state_file_invalid");

        ServiceStateDocument? document;
        string? parseError;
        try
        {
            using JsonDocument parsed = JsonDocument.Parse(bytes, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
            });
            if (!TryParseDocument(parsed.RootElement, out document, out parseError))
                return InvalidRead(parseError ?? "State file does not match the service-state schema.", "state_file_invalid");
        }
        catch (JsonException)
        {
            return InvalidRead("State file is not valid JSON.", "state_file_invalid");
        }

        TimeSpan age = now - document!.UpdatedAt;
        if (age < -FutureTolerance)
        {
            return new StateFileRead(StateFileReadKind.Invalid, "invalid",
                "State file updatedAt is more than 5 seconds in the future; evidence was rejected.", null,
                "state_file_future_timestamp", null);
        }
        if (age > MaxStatusAge)
        {
            long staleAgeMs = checked((long)Math.Floor(age.TotalMilliseconds));
            return new StateFileRead(StateFileReadKind.Stale, "stale",
                "State file is older than 30 seconds.", document, "state_file_stale", staleAgeMs);
        }

        long ageMs = age <= TimeSpan.Zero ? 0 : checked((long)Math.Floor(age.TotalMilliseconds));
        return new StateFileRead(StateFileReadKind.Valid, "valid",
            "State file is fresh and structurally valid.", document, "state_file_valid", ageMs);
    }

    private static StateFileRead InvalidRead(string detail, string reason) =>
        new(StateFileReadKind.Invalid, "invalid", detail, null, reason, null);

    private static StateFileRead UnreadableRead(string detail) =>
        new(StateFileReadKind.Unreadable, "unreadable", detail, null, "state_file_unreadable", null);

    private static bool TryParseDocument(JsonElement root, out ServiceStateDocument? document, out string? error)
    {
        document = null;
        error = null;
        if (root.ValueKind != JsonValueKind.Object)
        {
            error = "State file root must be a JSON object.";
            return false;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        bool hasSchema = false, hasVersion = false, hasState = false, hasUpdatedAt = false, hasPid = false, hasStart = false, hasListen = false, hasHealth = false;
        string? schema = null, state = null, updatedRaw = null, startRaw = null, listen = null, health = null;
        int? version = null, pid = null;

        foreach (JsonProperty property in root.EnumerateObject())
        {
            if (!seen.Add(property.Name))
            {
                error = "State file contains a duplicate property.";
                return false;
            }
            switch (property.Name)
            {
                case "schema":
                    hasSchema = true;
                    if (!TryReadString(property.Value, out schema)) { error = "State file schema must be a string."; return false; }
                    break;
                case "version":
                    hasVersion = true;
                    if (!TryReadInt(property.Value, out version)) { error = "State file version must be an integer."; return false; }
                    break;
                case "state":
                    hasState = true;
                    if (!TryReadString(property.Value, out state)) { error = "State file state must be a string."; return false; }
                    break;
                case "updatedAt":
                    hasUpdatedAt = true;
                    if (!TryReadString(property.Value, out updatedRaw)) { error = "State file updatedAt must be a string."; return false; }
                    break;
                case "pid":
                    hasPid = true;
                    if (!TryReadInt(property.Value, out pid)) { error = "State file pid must be an integer."; return false; }
                    break;
                case "processStartTimeUtc":
                    hasStart = true;
                    if (!TryReadString(property.Value, out startRaw)) { error = "State file processStartTimeUtc must be a string."; return false; }
                    break;
                case "listen":
                    hasListen = true;
                    if (!TryReadString(property.Value, out listen)) { error = "State file listen must be a string."; return false; }
                    break;
                case "health":
                    hasHealth = true;
                    if (!TryReadString(property.Value, out health)) { error = "State file health must be a string."; return false; }
                    break;
                default:
                    error = "State file contains an unknown property.";
                    return false;
            }
        }

        if (!hasSchema || schema != StateSchema)
        {
            error = "State file schema must be 'tsubasa-sharp.service-state'.";
            return false;
        }
        if (!hasVersion || version != StateVersion)
        {
            error = "State file version must be 1.";
            return false;
        }
        if (!hasState || state is not ("running" or "stopped" or "unknown"))
        {
            error = "State file state must be running, stopped or unknown.";
            return false;
        }
        if (!hasUpdatedAt || !TryParseUtcTimestamp(updatedRaw, out DateTimeOffset updatedAt))
        {
            error = "State file updatedAt must be a UTC ISO-8601 timestamp ending in Z.";
            return false;
        }
        DateTimeOffset? processStartTimeUtc = null;
        if (hasStart)
        {
            if (!TryParseUtcTimestamp(startRaw, out DateTimeOffset parsedStart))
            {
                error = "State file processStartTimeUtc must be a UTC ISO-8601 timestamp ending in Z.";
                return false;
            }
            processStartTimeUtc = parsedStart;
        }
        if (hasPid && pid is null or <= 0)
        {
            error = "State file pid must be a positive integer.";
            return false;
        }
        if (hasListen && (listen!.Length == 0 || listen.Length > 256 || listen.Any(char.IsControl)))
        {
            error = "State file listen must be a non-empty printable string of at most 256 characters.";
            return false;
        }
        if (hasHealth && health is not ("healthy" or "unhealthy" or "unknown"))
        {
            error = "State file health must be healthy, unhealthy or unknown.";
            return false;
        }

        document = new ServiceStateDocument(state!, updatedAt, pid, processStartTimeUtc, listen, health);
        return true;
    }

    private static bool TryReadString(JsonElement element, out string? value)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            value = element.GetString();
            return value is not null;
        }
        value = null;
        return false;
    }

    private static bool TryReadInt(JsonElement element, out int? value)
    {
        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out int parsed))
        {
            value = parsed;
            return true;
        }
        value = null;
        return false;
    }

    private static bool TryParseUtcTimestamp(string? text, out DateTimeOffset value)
    {
        value = default;
        if (string.IsNullOrEmpty(text) || text.Length > 64 || text[^1] != 'Z') return false;
        if (text.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))) return false;
        if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value)) return false;
        return value.Offset == TimeSpan.Zero;
    }

    private static ProcessInspection InspectProcess(int pid, DateTimeOffset? expectedStart)
    {
        try
        {
            using Process process = Process.GetProcessById(pid);
            if (process.HasExited)
                return new ProcessInspection(ProcessInspectionKind.NotRunning, "not-found", $"PID {pid} is not running.");
            if (expectedStart is null)
                return new ProcessInspection(ProcessInspectionKind.AliveWithoutExpectedStart, "alive-unverified",
                    $"PID {pid} is running; no processStartTimeUtc was supplied, so identity is unverified.");

            DateTime start;
            try
            {
                start = process.StartTime.ToUniversalTime();
            }
            catch (InvalidOperationException)
            {
                return new ProcessInspection(ProcessInspectionKind.NotRunning, "not-found", $"PID {pid} is not running.");
            }
            catch (Exception ex) when (ex is Win32Exception or NotSupportedException or UnauthorizedAccessException)
            {
                return new ProcessInspection(ProcessInspectionKind.StartTimeUnavailable, "unverified",
                    $"PID {pid} is running but its start time could not be read ({ex.GetType().Name}); identity is unverified.");
            }

            double seconds = Math.Abs((start - expectedStart.Value.UtcDateTime).TotalSeconds);
            if (seconds <= ProcessStartTolerance.TotalSeconds)
                return new ProcessInspection(ProcessInspectionKind.Match, "alive",
                    $"PID {pid} is running and its start time matches processStartTimeUtc.");
            return new ProcessInspection(ProcessInspectionKind.IdentityMismatch, "identity-mismatch",
                $"PID {pid} is running but its start time does not match processStartTimeUtc (possible PID reuse).");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return new ProcessInspection(ProcessInspectionKind.NotRunning, "not-found", $"PID {pid} is not running.");
        }
        catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException or NotSupportedException)
        {
            return new ProcessInspection(ProcessInspectionKind.LookupFailed, "unavailable",
                $"Could not inspect PID {pid} ({ex.GetType().Name}); process liveness is unverified.");
        }
    }

    private static StatusEvidence ProcessNotChecked(string detail) => new("process", "not-checked", detail);

    private static void AddProcessEvidence(List<StatusEvidence> evidence, int pid, ProcessInspection inspection) =>
        evidence.Add(new StatusEvidence("process", inspection.EvidenceStatus, inspection.Detail, Pid: pid));

    private static void AddListenerAndManagerEvidence(List<StatusEvidence> evidence)
    {
        evidence.Add(new StatusEvidence("listener", "not-checked",
            "Listener/port occupancy was not probed and is never treated as health evidence."));
        evidence.Add(new StatusEvidence("service-manager", "unsupported",
            "No systemd or other service-manager status integration is implemented in this build; state comes only from the state file."));
    }

    private static void WriteJson(Utf8JsonWriter writer, StatusReport report)
    {
        writer.WriteStartObject();
        writer.WriteString("schema", "tsubasa-sharp.status");
        writer.WriteNumber("v", 1);
        writer.WriteString("state", report.State);
        writer.WriteString("health", report.Health);
        writer.WriteString("healthSource", report.HealthSource);
        writer.WriteBoolean("stale", report.Stale);
        writer.WriteString("reason", report.Reason);
        writer.WriteString("detail", report.Detail);
        writer.WriteString("checkedAt", report.CheckedAt);
        writer.WriteString("stateFile", report.StateFile);
        writer.WriteStartArray("evidence");
        foreach (StatusEvidence item in report.Evidence)
        {
            writer.WriteStartObject();
            writer.WriteString("source", item.Source);
            writer.WriteString("status", item.Status);
            if (item.Path is not null) writer.WriteString("path", item.Path);
            if (item.Pid is int pid) writer.WriteNumber("pid", pid);
            if (item.ReportedState is not null) writer.WriteString("reportedState", item.ReportedState);
            if (item.UpdatedAt is not null) writer.WriteString("updatedAt", item.UpdatedAt);
            if (item.AgeMs is long ageMs) writer.WriteNumber("ageMs", ageMs);
            if (item.Health is not null) writer.WriteString("health", item.Health);
            writer.WriteString("detail", item.Detail);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteText(TextWriter writer, StatusReport report)
    {
        writer.WriteLine("schema: tsubasa-sharp.status");
        writer.WriteLine("v: 1");
        writer.WriteLine($"state: {report.State}");
        writer.WriteLine($"health: {report.Health}");
        writer.WriteLine($"healthSource: {report.HealthSource}");
        writer.WriteLine($"stale: {(report.Stale ? "true" : "false")}");
        writer.WriteLine($"reason: {report.Reason}");
        writer.WriteLine($"detail: {report.Detail}");
        writer.WriteLine($"checkedAt: {report.CheckedAt}");
        writer.WriteLine($"stateFile: {report.StateFile}");
        writer.WriteLine("evidence:");
        foreach (StatusEvidence item in report.Evidence)
        {
            var parts = new List<string> { $"source={item.Source}", $"status={item.Status}" };
            if (item.Path is not null) parts.Add($"path={item.Path}");
            if (item.Pid is int pid) parts.Add($"pid={pid}");
            if (item.ReportedState is not null) parts.Add($"reportedState={item.ReportedState}");
            if (item.UpdatedAt is not null) parts.Add($"updatedAt={item.UpdatedAt}");
            if (item.AgeMs is long ageMs) parts.Add($"ageMs={ageMs}");
            if (item.Health is not null) parts.Add($"health={item.Health}");
            writer.WriteLine($"  - {string.Join(" ", parts)}: {item.Detail}");
        }
    }

    public static void WriteHelp(TextWriter writer)
    {
        writer.WriteLine("Usage: tsubasa-sharp status [--json] [--state-file PATH]");
        writer.WriteLine($"Default state file on this platform: {DefaultStateFilePath()}");
        writer.WriteLine("");
        writer.WriteLine("Reports stopped, running or unknown from a service-written state file. With --json, prints one UTF-8 JSON object:");
        writer.WriteLine("  {schema:'tsubasa-sharp.status', v:1, state:'stopped|running|unknown', health:'healthy|unhealthy|unknown',");
        writer.WriteLine("   healthSource:'state-file|none', stale:bool, reason, detail, checkedAt, stateFile, evidence:[...]}.");
        writer.WriteLine("Each evidence item has source, status, detail and optional path/pid/reportedState/updatedAt/ageMs/health.");
        writer.WriteLine("Evidence sources: state-file, process (when a PID is named), listener (always not-checked), service-manager");
        writer.WriteLine("(always unsupported in this build). Listener/port occupancy is never probed or used as health evidence.");
        writer.WriteLine("");
        writer.WriteLine("State file contract (strict JSON; unknown, duplicate or missing required fields are rejected):");
        writer.WriteLine("  {\"schema\":\"tsubasa-sharp.service-state\",\"version\":1,\"state\":\"running\",\"updatedAt\":\"2026-01-01T00:00:00Z\",");
        writer.WriteLine("   \"pid\":1234,\"processStartTimeUtc\":\"2026-01-01T00:00:00Z\",\"listen\":\"HOST:PORT\",\"health\":\"healthy\"}");
        writer.WriteLine("schema, version, state and updatedAt are required. Timestamps must be UTC ISO-8601 ending in Z.");
        writer.WriteLine("pid and processStartTimeUtc are both required to confirm running (PID must be live and start time match within 2 s).");
        writer.WriteLine("health is optional (healthy/unhealthy/unknown) and is copied only for a confirmed running state; otherwise unknown.");
        writer.WriteLine("listed listen is informational and never probed. A file older than 30 s is stale => state unknown, stale=true.");
        writer.WriteLine("A missing file or fresh stopped file => stopped (reason state_file_missing or state_file_stopped).");
        writer.WriteLine("Invalid/unreadable files (state_file_invalid/state_file_unreadable), stale files (state_file_stale), future timestamps");
        writer.WriteLine("(state_file_future_timestamp), unconfirmed running claims (process_identity_missing/process_identity_mismatch/");
        writer.WriteLine("process_identity_unverified/process_not_running/process_lookup_failed) or contradictions (state_file_contradiction)");
        writer.WriteLine("=> unknown. A confirmed running file uses reason=state_file_reports_running; a file claiming unknown uses");
        writer.WriteLine("state_file_unknown. No systemd/service-manager integration exists yet, so a missing state file reports stopped");
        writer.WriteLine("with reason=state_file_missing (no running service is known).");
        writer.WriteLine("Exit codes: 0 when a status report was produced (including stopped/running/unknown); 2 usage error.");
    }
}
