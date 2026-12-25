using System.Globalization;
using System.Text.Json;
using TsubasaSharp.SystemProxy;

namespace TsubasaSharp.Cli;

internal sealed record SystemProxyCliOptions(
    string Command,
    SystemProxyEndpoint? Endpoint,
    string? DataDirectory,
    bool Json);

internal sealed record SystemProxyReport(
    string Command,
    bool Ok,
    string Outcome,
    bool Supported,
    string Backend,
    IReadOnlyList<string> Roles,
    SystemProxyEndpoint? Endpoint,
    string? AppliedAt,
    bool LedgerPresent,
    string LedgerPath,
    string? ErrorCode,
    string? ErrorMessage);

internal static class SystemProxyCommand
{
    public const string Schema = "tsubasa-sharp.system-proxy";
    public const int SchemaVersion = 1;

    public static void WriteHelp(TextWriter writer)
    {
        writer.WriteLine("Usage: tsubasa-sharp system-proxy status  [--data-dir DIR] [--json]");
        writer.WriteLine("       tsubasa-sharp system-proxy enable  --endpoint HOST:PORT [--data-dir DIR] [--json]");
        writer.WriteLine("       tsubasa-sharp system-proxy disable [--data-dir DIR] [--json]");
        writer.WriteLine("       tsubasa-sharp system-proxy recover [--data-dir DIR] [--json]");
        writer.WriteLine("");
        writer.WriteLine("Configures this machine's manual system proxy for a local socks5 listener, using the same");
        writer.WriteLine("platform backend and restore ledger as the desktop app. The ledger is system-proxy-ledger.json");
        writer.WriteLine("in the shared app-data directory; --data-dir overrides that directory for this command only.");
        writer.WriteLine("");
        writer.WriteLine("Commands:");
        writer.WriteLine("  status   Read-only report: backend support, supported roles, ledger presence, the recorded");
        writer.WriteLine("           endpoint and apply time. Never changes operating-system settings or the ledger.");
        writer.WriteLine("  enable   Capture the original settings in the ledger, then point the operating-system manual");
        writer.WriteLine("           proxy at --endpoint. The ledger is kept so disable or recover can restore the original");
        writer.WriteLine("           settings; the system proxy stays enabled after this command exits. Running enable");
        writer.WriteLine("           again for the same endpoint while still applied is a no-op; a different endpoint");
        writer.WriteLine("           resolves the previous apply first, as the shared SystemProxyManager defines.");
        writer.WriteLine("           A failed apply automatically restores the captured settings when possible.");
        writer.WriteLine("  disable  Restore the original settings recorded in the ledger and delete it. 'restore' is an");
        writer.WriteLine("           alias. With no ledger the command succeeds as alreadyDisabled; an existing ledger is");
        writer.WriteLine("           never dropped when the backend is unavailable or the restore fails.");
        writer.WriteLine("  recover  Startup-style recovery for a retained ledger: if the applied settings are still in");
        writer.WriteLine("           place they are restored (restored); settings already equal to the original only drop");
        writer.WriteLine("           the ledger (alreadyRestored); newer user changes are left untouched and the ledger is");
        writer.WriteLine("           forgotten (skippedUserModified). A corrupt or foreign ledger is preserved and fails.");
        writer.WriteLine("");
        writer.WriteLine("Options:");
        writer.WriteLine("  --endpoint HOST:PORT   Required by enable; the local proxy endpoint to apply. Use HOST:PORT or");
        writer.WriteLine("                         [IPv6]:PORT, port 1..65535. It is normally the socks5 --control ready listen address.");
        writer.WriteLine("  --data-dir DIR         Directory holding system-proxy-ledger.json; defaults to the shared app-data directory.");
        writer.WriteLine("  --json                 Print one JSON report object (schema " + Schema + ", v=" + SchemaVersion + ") to stdout.");
        writer.WriteLine("                         For usage errors JSON is not printed; for operational errors the report has");
        writer.WriteLine("                         ok=false and error={code,message} and is still written to stdout.");
        writer.WriteLine("  -h, --help             Show this help.");
        writer.WriteLine("");
        writer.WriteLine("Not every platform supports every proxy role; roles lists only what this backend actually configures");
        writer.WriteLine("(for example Windows configures HTTP and HTTPS). No password or credential is read or written by");
        writer.WriteLine("this command; platform credentials are outside the proxy role settings managed here.");
        writer.WriteLine("");
        writer.WriteLine("Exit codes: 0 success or status report, 1 operational failure (including unsupported backend,");
        writer.WriteLine("ledgerCorrupt, applyFailed, restoreFailed), 2 usage error. status returns 0 for idle/ledgerPresent.");
        writer.WriteLine("Report fields: schema, v, command, ok, outcome, supported, backend, roles, endpoint, appliedAt,");
        writer.WriteLine("ledgerPresent, ledgerPath, error. Outcomes: status idle|ledgerPresent; enable enabled; disable");
        writer.WriteLine("disabled|alreadyDisabled; recover nothingToRecover|restored|alreadyRestored|skippedUserModified.");
        writer.WriteLine("Operational error codes: unsupported, notApplied, settingsUnavailable, ledgerCorrupt, ledgerUnavailable,");
        writer.WriteLine("applyFailed, restoreFailed, cancelled, internalError.");
        writer.WriteLine("");
        writer.WriteLine("For a session that applies and restores automatically, use 'tsubasa-sharp socks5 --system-proxy'.");
    }

    public static async Task<int> RunAsync(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken = default,
        Func<SystemProxyCliOptions, SystemProxyManager>? managerFactory = null)
    {
        if (CommandLine.HasHelpFlag(args))
        {
            WriteHelp(stdout);
            return 0;
        }

        SystemProxyCliOptions options;
        try
        {
            options = Parse(args);
        }
        catch (CommandLineException ex)
        {
            stderr.WriteLine("tsubasa-sharp: " + ex.Message);
            stderr.WriteLine("Try 'tsubasa-sharp system-proxy --help'.");
            return 2;
        }

        SystemProxyManager manager;
        try
        {
            manager = managerFactory is null ? new SystemProxyManager(options.DataDirectory) : managerFactory(options);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return WriteFailure(options, manager: null, stdout, stderr, "internalError", "Could not initialize the system proxy manager: " + ex.Message);
        }

        // The manager is intentionally never disposed here. Dispose is the normal-exit cleanup that restores
        // the original settings whenever a ledger exists, so disposing after enable would undo the command,
        // and disposing after a read-only status would change the operating system.
        try
        {
            switch (options.Command)
            {
                case "status":
                {
                    try
                    {
                        SystemProxyLedger? ledger = manager.LedgerStore.Read();
                        return Emit(options, CreateReport(manager, "status", ledger is null ? "idle" : "ledgerPresent", ok: true), stdout);
                    }
                    catch (SystemProxyException ex)
                    {
                        return WriteFailure(options, manager, stdout, stderr, ErrorCode(ex.Code), ex.Message, "ledgerUnreadable");
                    }
                }
                case "enable":
                {
                    await manager.EnableAsync(options.Endpoint!, cancellationToken).ConfigureAwait(false);
                    return Emit(options, CreateReport(manager, "enable", "enabled", ok: true), stdout);
                }
                case "disable":
                {
                    if (!manager.IsSupported && !manager.LedgerStore.Exists)
                        return Emit(options, CreateReport(manager, "disable", "alreadyDisabled", ok: true), stdout);
                    try
                    {
                        await manager.DisableAsync(cancellationToken).ConfigureAwait(false);
                        return Emit(options, CreateReport(manager, "disable", "disabled", ok: true), stdout);
                    }
                    catch (SystemProxyException ex) when (ex.Code == SystemProxyErrorCode.NotApplied)
                    {
                        return Emit(options, CreateReport(manager, "disable", "alreadyDisabled", ok: true), stdout);
                    }
                }
                case "recover":
                {
                    SystemProxyRecoveryResult result = await manager.RecoverIfNeededAsync(cancellationToken).ConfigureAwait(false);
                    return Emit(options, CreateReport(manager, "recover", RecoveryOutcomeText(result.Outcome), ok: true), stdout);
                }
                default:
                    throw new InvalidOperationException("Unhandled system-proxy command '" + options.Command + "'.");
            }
        }
        catch (SystemProxyException ex)
        {
            return WriteFailure(options, manager, stdout, stderr, ErrorCode(ex.Code), ex.Message);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return WriteFailure(options, manager, stdout, stderr, "cancelled",
                "The system proxy operation was cancelled. Run 'tsubasa-sharp system-proxy recover' if a restore ledger remains.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return WriteFailure(options, manager, stdout, stderr, "internalError", ex.Message);
        }
    }

    internal static string ErrorCode(SystemProxyErrorCode code) => code switch
    {
        SystemProxyErrorCode.Unsupported => "unsupported",
        SystemProxyErrorCode.NotApplied => "notApplied",
        SystemProxyErrorCode.SettingsUnavailable => "settingsUnavailable",
        SystemProxyErrorCode.LedgerCorrupt => "ledgerCorrupt",
        SystemProxyErrorCode.LedgerUnavailable => "ledgerUnavailable",
        SystemProxyErrorCode.ApplyFailed => "applyFailed",
        SystemProxyErrorCode.RestoreFailed => "restoreFailed",
        _ => "internalError",
    };

    internal static string RecoveryOutcomeText(SystemProxyRecoveryOutcome outcome) => outcome switch
    {
        SystemProxyRecoveryOutcome.NothingToRecover => "nothingToRecover",
        SystemProxyRecoveryOutcome.Restored => "restored",
        SystemProxyRecoveryOutcome.AlreadyRestored => "alreadyRestored",
        SystemProxyRecoveryOutcome.SkippedUserModified => "skippedUserModified",
        _ => "unknown",
    };

    internal static IReadOnlyList<string> RoleNames(SystemProxyRole roles)
    {
        var names = new List<string>(3);
        if ((roles & SystemProxyRole.Http) != 0) names.Add("http");
        if ((roles & SystemProxyRole.Https) != 0) names.Add("https");
        if ((roles & SystemProxyRole.Socks) != 0) names.Add("socks");
        return names;
    }

    private static SystemProxyCliOptions Parse(string[] args)
    {
        string? command = null;
        string? endpointText = null;
        string? dataDirectory = null;
        bool json = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            string? inline = null;
            string name = arg;
            int equals = arg.IndexOf('=');
            if (arg.StartsWith("--", StringComparison.Ordinal) && equals > 0)
            {
                name = arg[..equals];
                inline = arg[(equals + 1)..];
            }

            string TakeValue()
            {
                if (inline != null) return inline;
                if (i + 1 >= args.Length) throw new CommandLineException("option " + name + " requires a value");
                return args[++i];
            }

            if (name == "--json")
            {
                if (inline != null) throw new CommandLineException("--json takes no value");
                json = true;
                continue;
            }

            if (name == "--data-dir")
            {
                dataDirectory = TakeValue();
                continue;
            }

            if (name == "--endpoint")
            {
                endpointText = TakeValue();
                continue;
            }

            if (arg.StartsWith('-', StringComparison.Ordinal))
                throw new CommandLineException("unknown option '" + arg + "' for system-proxy");

            if (command != null)
                throw new CommandLineException("unexpected argument '" + arg + "'");

            command = arg.ToLowerInvariant() switch
            {
                "restore" => "disable",
                "status" or "enable" or "disable" or "recover" => arg.ToLowerInvariant(),
                _ => throw new CommandLineException("unknown system-proxy command '" + arg + "'; expected status, enable, disable or recover"),
            };
        }

        if (command == null)
            throw new CommandLineException("missing system-proxy command; expected status, enable, disable or recover");
        if (command == "enable" && endpointText == null)
            throw new CommandLineException("missing required option --endpoint HOST:PORT");
        if (command != "enable" && endpointText != null)
            throw new CommandLineException("--endpoint is only valid with enable");

        SystemProxyEndpoint? endpoint = endpointText == null ? null : ParseEndpoint(endpointText);

        if (dataDirectory != null)
        {
            if (string.IsNullOrWhiteSpace(dataDirectory))
                throw new CommandLineException("--data-dir requires a non-empty directory path");
            try
            {
                dataDirectory = Path.GetFullPath(dataDirectory);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new CommandLineException("--data-dir: " + ex.Message);
            }
        }

        return new SystemProxyCliOptions(command, endpoint, dataDirectory, json);
    }

    internal static SystemProxyEndpoint ParseEndpoint(string text)
    {
        string host;
        string portText;
        if (text.StartsWith('[', StringComparison.Ordinal))
        {
            int close = text.IndexOf(']');
            if (close < 0 || close + 1 >= text.Length || text[close + 1] != ':')
                throw new CommandLineException("--endpoint: expected HOST:PORT or [IPv6]:PORT, got '" + text + "'");
            host = text[1..close];
            portText = text[(close + 2)..];
        }
        else
        {
            int colon = text.LastIndexOf(':');
            if (colon <= 0)
                throw new CommandLineException("--endpoint: expected HOST:PORT, got '" + text + "'");
            host = text[..colon];
            portText = text[(colon + 1)..];
            if (host.Contains(':', StringComparison.Ordinal))
                throw new CommandLineException("--endpoint: IPv6 literals must be bracketed, got '" + text + "'");
        }

        if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port is < 1 or > 65535)
            throw new CommandLineException("--endpoint: port must be an integer in 1..65535, got '" + portText + "'");

        try
        {
            return new SystemProxyEndpoint(host, port);
        }
        catch (ArgumentException ex)
        {
            throw new CommandLineException("--endpoint: " + ex.Message);
        }
    }

    private static SystemProxyReport CreateReport(
        SystemProxyManager manager,
        string command,
        string outcome,
        bool ok,
        string? errorCode = null,
        string? errorMessage = null)
    {
        SystemProxyLedger? ledger = null;
        bool ledgerReadFailed = false;
        try
        {
            ledger = manager.LedgerStore.Read();
        }
        catch (SystemProxyException ex)
        {
            ledgerReadFailed = true;
            if (ok)
            {
                ok = false;
                outcome = "ledgerUnreadable";
                errorCode = ErrorCode(ex.Code);
                errorMessage = ex.Message;
            }
        }

        return new SystemProxyReport(
            command,
            ok,
            outcome,
            manager.IsSupported,
            manager.BackendName,
            RoleNames(manager.SupportedRoles),
            ledger?.Endpoint,
            ledger is null ? null : CliJson.UtcTimestamp(ledger.AppliedAtUtc),
            ledger is not null || ledgerReadFailed,
            manager.LedgerStore.LedgerPath,
            errorCode,
            errorMessage);
    }

    private static int Emit(SystemProxyCliOptions options, SystemProxyReport report, TextWriter stdout)
    {
        if (options.Json)
        {
            stdout.WriteLine(Serialize(report));
        }
        else
        {
            stdout.WriteLine("system-proxy: " + report.Outcome);
            stdout.WriteLine("supported: " + (report.Supported ? "true" : "false"));
            stdout.WriteLine("backend: " + report.Backend);
            stdout.WriteLine("roles: " + (report.Roles.Count == 0 ? "none" : string.Join(", ", report.Roles)));
            stdout.WriteLine("ledger: " + (report.LedgerPresent ? "present" : "absent"));
            stdout.WriteLine("ledgerPath: " + report.LedgerPath);
            if (report.Endpoint is { } endpoint) stdout.WriteLine("endpoint: " + endpoint);
            if (report.AppliedAt is { } appliedAt) stdout.WriteLine("appliedAt: " + appliedAt);
        }

        stdout.Flush();
        return report.Ok ? 0 : 1;
    }

    private static int WriteFailure(
        SystemProxyCliOptions options,
        SystemProxyManager? manager,
        TextWriter stdout,
        TextWriter stderr,
        string code,
        string message,
        string outcome = "error")
    {
        SystemProxyReport report = manager is null
            ? new SystemProxyReport(
                options.Command,
                false,
                outcome,
                false,
                string.Empty,
                Array.Empty<string>(),
                null,
                null,
                false,
                new SystemProxyLedgerStore(options.DataDirectory).LedgerPath,
                code,
                message)
            : CreateReport(manager, options.Command, outcome, ok: false, errorCode: code, errorMessage: message);

        if (options.Json)
        {
            stdout.WriteLine(Serialize(report));
            stdout.Flush();
        }
        else
        {
            stderr.WriteLine("tsubasa-sharp: system-proxy: " + code + ": " + message);
            stderr.Flush();
        }

        return 1;
    }

    private static string Serialize(SystemProxyReport report) => CliJson.Write(writer =>
    {
        writer.WriteStartObject();
        writer.WriteString("schema", Schema);
        writer.WriteNumber("v", SchemaVersion);
        writer.WriteString("command", report.Command);
        writer.WriteBoolean("ok", report.Ok);
        writer.WriteString("outcome", report.Outcome);
        writer.WriteBoolean("supported", report.Supported);
        writer.WriteString("backend", report.Backend);
        writer.WriteStartArray("roles");
        foreach (string role in report.Roles) writer.WriteStringValue(role);
        writer.WriteEndArray();
        if (report.Endpoint is { } endpoint)
        {
            writer.WriteStartObject("endpoint");
            writer.WriteString("host", endpoint.Host);
            writer.WriteNumber("port", endpoint.Port);
            writer.WriteEndObject();
        }
        else
        {
            writer.WriteNull("endpoint");
        }

        if (report.AppliedAt is null) writer.WriteNull("appliedAt");
        else writer.WriteString("appliedAt", report.AppliedAt);
        writer.WriteBoolean("ledgerPresent", report.LedgerPresent);
        writer.WriteString("ledgerPath", report.LedgerPath);
        if (report.ErrorCode is null)
        {
            writer.WriteNull("error");
        }
        else
        {
            writer.WriteStartObject("error");
            writer.WriteString("code", report.ErrorCode);
            writer.WriteString("message", report.ErrorMessage ?? string.Empty);
            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    });
}
