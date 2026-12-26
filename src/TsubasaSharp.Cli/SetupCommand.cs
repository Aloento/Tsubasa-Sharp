using System.Globalization;
using TsubasaSharp.Carrier;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Share;

namespace TsubasaSharp.Cli;

internal sealed record SetupServerOptions(
    int Port,
    string? Host,
    string? Listen,
    string Name,
    string? ConfigPath,
    string? UriFile,
    string? QrPng,
    bool Force,
    bool Json,
    CarrierSelectionMode Transport = CarrierSelectionMode.Auto);

internal static class SetupCommand
{
    public const string SuccessSchema = "tsubasa-sharp.setup.server";
    public const string ErrorSchema = "tsubasa-sharp.setup.server.error";
    public const int SchemaVersion = 1;

    public static int Run(ReadOnlySpan<string> args, TextWriter stdout)
    {
        SetupServerOptions options = Parse(args.ToArray());
        string configPath = options.ConfigPath ?? FullPath(CliPaths.DefaultServerConfigPath(), "--config");
        string listenText = options.Listen ?? SetupEndpoint.DefaultListenText(options.Port);
        string advertisedHost = SetupEndpoint.ResolveAdvertisedHost(options.Host);

        System.Net.IPEndPoint listen;
        try
        {
            listen = ServerConfigFile.ParseListenEndpoint(listenText);
        }
        catch (CliOperationException ex) when (ex.Code == "E_SERVER_CONFIG_INVALID")
        {
            throw new CommandLineException("--listen: " + ex.Message);
        }

        string password = SharePassword.Generate(32);
        var profile = new ShareProfile
        {
            Name = options.Name,
            ServerHost = advertisedHost,
            ServerPort = options.Port,
            FecGeneration = 16,
            FecRepairs = 0,
            Harq = false,
            Reorder = false,
            ObfsPrefix = ObfsPrefix.Off,
            Password = password,
            Carrier = options.Transport,
        };

        ServerConfigFile config;
        try
        {
            config = ServerConfigFile.Create(profile, listen, options.Transport);
        }
        catch (CliOperationException ex) when (ex.Code == "E_SERVER_CONFIG_INVALID")
        {
            throw new CommandLineException("invalid setup server option: " + ex.Message);
        }

        string? uriFile = options.UriFile is null ? null : FullPath(options.UriFile, "--uri-file");
        string? qrPng = options.QrPng is null ? null : FullPath(options.QrPng, "--qr-png");
        if (uriFile is not null && SamePath(configPath, uriFile))
            throw new CliOperationException("E_SETUP_PATH_CONFLICT", "--config and --uri-file must name different files.");
        if (qrPng is not null && SamePath(configPath, qrPng))
            throw new CliOperationException("E_SETUP_PATH_CONFLICT", "--config and --qr-png must name different files.");
        if (qrPng is not null && uriFile is not null && SamePath(qrPng, uriFile))
            throw new CliOperationException("E_SETUP_PATH_CONFLICT", "--uri-file and --qr-png must name different files.");

        if (Directory.Exists(configPath))
            throw new CliOperationException("E_SETUP_CONFIG_IS_DIRECTORY", $"--config target is a directory: '{configPath}'.");
        if (!options.Force && File.Exists(configPath))
            throw new CliOperationException("E_SETUP_CONFIG_EXISTS", $"server config already exists: '{configPath}'; pass --force to replace it.");
        if (uriFile is not null && Directory.Exists(uriFile))
            throw new CliOperationException("E_SETUP_URI_FILE_IS_DIRECTORY", $"--uri-file target is a directory: '{uriFile}'.");
        if (uriFile is not null && !options.Force && File.Exists(uriFile))
            throw new CliOperationException("E_SETUP_URI_FILE_EXISTS", $"share URI file already exists: '{uriFile}'; pass --force to replace it.");
        if (qrPng is not null && Directory.Exists(qrPng))
            throw new CliOperationException("E_SETUP_QR_PNG_IS_DIRECTORY", $"--qr-png target is a directory: '{qrPng}'.");
        if (qrPng is not null && !options.Force && File.Exists(qrPng))
            throw new CliOperationException("E_SETUP_QR_PNG_EXISTS", $"QR PNG file already exists: '{qrPng}'; pass --force to replace it.");

        string uri;
        try
        {
            uri = ShareUriCodec.Encode(profile);
        }
        catch (ShareUriException ex)
        {
            throw new CliOperationException("E_SETUP_URI_FAILED", $"could not encode the generated share URI ({ex.Error}).");
        }

        // Validate and render every QR in memory before touching any destination files.
        // Text mode prints the URI unless --uri-file suppresses it. The terminal QR is the default text form,
        // but an explicit --qr-png selects PNG-only QR output and suppresses the terminal QR.
        bool printUri = !options.Json && uriFile is null;
        bool terminalQr = printUri && qrPng is null;
        byte[]? qrPngBytes = qrPng is null ? null : CliQr.RenderPng(uri, "E_SETUP_QR_TOO_LARGE", "share URI");
        string? terminalQrText = terminalQr ? CliQr.RenderTerminal(uri, "E_SETUP_QR_TOO_LARGE", "share URI") : null;

        bool containsSecret = printUri;
        bool qrPngContainsSecret = qrPng is not null;
        bool hostLoopback = SetupEndpoint.IsLoopbackHost(profile.ServerHost);
        bool listenLoopback = System.Net.IPAddress.IsLoopback(config.ListenAddress);
        string secretWarning = containsSecret
            ? ShareUriCodec.SecretWarning
            : "WARNING: This server configuration contains a secret connection password" +
              (qrPng is not null ? " and the QR PNG contains that secret" : string.Empty) + ". Keep secret files private; do not log or share them.";
        string endpointWarning = string.Empty;
        if (hostLoopback)
            endpointWarning += $" WARNING: advertised host '{profile.ServerHost}' is a loopback address, so this share URI is usable only on this machine. Pass --host <reachable-IPv4-or-DNS-name> to advertise a remote endpoint.";
        if (listenLoopback)
            endpointWarning += $" WARNING: listen endpoint '{config.ListenText}' is loopback-only and cannot accept remote clients; use --listen *:{options.Port.ToString(CultureInfo.InvariantCulture)} (or omit --listen) to accept remote IPv4 and IPv6 clients.";
        if (hostLoopback || listenLoopback)
            endpointWarning += " Re-running setup to fix endpoints needs --force to replace existing files.";
        string qrPngWarning = qrPng is not null
            ? $" WARNING: The QR PNG '{qrPng}' contains the share URI and password; keep it owner-only and delete it after import."
            : string.Empty;
        string transportWarning = options.Transport switch
        {
            CarrierSelectionMode.FakeTcp => " transport fake-tcp requires Linux x64/arm64 with root (or CAP_NET_RAW/CAP_NET_ADMIN) and iptables/nftables, or Windows x64 run as Administrator with WinDivert.dll and WinDivert64.sys beside the executable; setup does not check whether this host is ready.",
            CarrierSelectionMode.Auto => " transport auto uses UDP and also listens on fake-TCP on Linux x64/arm64 (raw sockets and iptables/nftables) or Windows x64 (Administrator and WinDivert.dll/WinDivert64.sys beside the executable) when the runtime probe succeeds.",
            _ => string.Empty,
        };
        string warning = secretWarning + endpointWarning + qrPngWarning + transportWarning + " No firewall rules were changed.";

        var steps = new List<string>
        {
            $"Start the relay: tsubasa-sharp serve --config \"{configPath}\"",
        };
        if (hostLoopback)
            steps.Add("For remote clients, re-run setup with --host <reachable-IPv4-or-IPv6-address-or-DNS-name> (use --force when replacing existing files); the current share URI is loopback-only.");
        if (listenLoopback)
            steps.Add($"For remote clients, use --listen *:{options.Port.ToString(CultureInfo.InvariantCulture)} or omit --listen; the current listener is loopback-only.");
        string portText = options.Port.ToString(CultureInfo.InvariantCulture);
        steps.Add(options.Transport switch
        {
            CarrierSelectionMode.FakeTcp => $"If remote clients should connect, allow TCP port {portText} (fake-TCP uses raw IPv4/TCP packets) in the host firewall and any NAT/router. The server needs Linux x64/arm64 raw sockets plus iptables/nftables, or Windows x64 run as Administrator with WinDivert.dll and WinDivert64.sys beside the executable; Windows arm64 and other platforms are unsupported. No firewall rules were changed.",
            CarrierSelectionMode.Auto => $"If remote clients should connect, allow UDP port {portText}; transport auto also listens on fake-TCP (TCP port {portText}) on Linux x64/arm64 with raw sockets and iptables/nftables, or on Windows x64 run as Administrator with WinDivert.dll and WinDivert64.sys beside the executable. Windows arm64 falls back to UDP. No firewall rules were changed.",
            _ => $"If remote clients should connect, allow UDP port {portText} in the host firewall and any NAT/router. No firewall rules were changed.",
        });
        if (options.Json)
            steps.Add("JSON output never includes the share URI, password, or QR code. Use --uri-file PATH to write the URI privately for automation, or omit --json to print the URI and terminal QR.");
        else if (containsSecret)
            steps.Add("Import the share URI or terminal QR privately; never post, screenshot, or log the secret URI/QR.");
        else
            steps.Add("Import the share URI from the written file over a private channel, then delete it once it is no longer needed.");
        if (uriFile is not null)
            steps.Add($"The share URI file at '{uriFile}' contains a secret password; keep it owner-only and delete it after import.");
        if (qrPng is not null)
            steps.Add($"The QR PNG at '{qrPng}' contains the share URI and password; keep it owner-only and delete it after import.");
        steps.Add("No service was installed or started and no look-site probe was run; service installation and upgrade/rollback commands are not available.");
        string[] nextSteps = steps.ToArray();

        // Write the secret PNG first so a QR write failure leaves a new config/URI file untouched.
        bool qrExisted = qrPng is not null && File.Exists(qrPng);
        bool configExisted = File.Exists(configPath);
        if (qrPngBytes is not null)
        {
            try
            {
                CliSecureFile.WriteAtomicBytes(qrPng!, qrPngBytes, overwrite: options.Force, displayPath: qrPng);
            }
            catch (CliOperationException ex)
            {
                if (!options.Force && ex.Code == "E_FILE_EXISTS")
                    throw new CliOperationException("E_SETUP_QR_PNG_EXISTS", $"QR PNG file already exists: '{qrPng}'; pass --force to replace it.");
                throw new CliOperationException("E_SETUP_QR_PNG_WRITE_FAILED", $"could not write QR PNG '{qrPng}': {ex.Message}");
            }
        }

        try
        {
            CliSecureFile.WriteAtomic(configPath, config.Serialize() + "\n", overwrite: options.Force,
                aclPolicy: CliFileAclPolicy.ServerConfig);
        }
        catch (CliOperationException ex)
        {
            if (qrPng is not null && !qrExisted) TryDeleteNewFile(qrPng);
            if (!options.Force && ex.Code == "E_FILE_EXISTS")
                throw new CliOperationException("E_SETUP_CONFIG_EXISTS", $"server config already exists: '{configPath}'; pass --force to replace it.");
            throw new CliOperationException("E_SETUP_WRITE_FAILED", $"could not write server config '{configPath}': {ex.Message}");
        }

        if (uriFile is not null)
        {
            try
            {
                CliSecureFile.WriteAtomic(uriFile, uri + "\n", overwrite: options.Force);
            }
            catch (CliOperationException ex)
            {
                if (!configExisted) TryDeleteNewFile(configPath);
                if (qrPng is not null && !qrExisted) TryDeleteNewFile(qrPng);
                if (!options.Force && ex.Code == "E_FILE_EXISTS")
                    throw new CliOperationException("E_SETUP_URI_FILE_EXISTS", $"share URI file already exists: '{uriFile}'; pass --force to replace it.");
                throw new CliOperationException("E_SETUP_URI_WRITE_FAILED", $"could not write share URI file '{uriFile}': {ex.Message}");
            }
        }

        if (options.Json)
        {
            stdout.WriteLine(CliJson.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("schema", SuccessSchema);
                writer.WriteNumber("v", SchemaVersion);
                writer.WriteBoolean("ok", true);
                writer.WriteBoolean("started", false);
                writer.WriteBoolean("serviceManaged", false);
                writer.WriteBoolean("lookSiteChecked", false);
                // JSON is always secret-free: containsSecret describes this output stream.
                writer.WriteBoolean("containsSecret", false);
                writer.WriteBoolean("configContainsSecret", true);
                writer.WriteString("configPath", configPath);
                writer.WriteNull("shareUri");
                if (uriFile is not null) writer.WriteString("uriFile", uriFile);
                else writer.WriteNull("uriFile");
                writer.WriteString("name", profile.Name);
                writer.WriteString("advertise", config.AdvertiseText);
                writer.WriteString("listen", config.ListenText);
                writer.WriteString("transport", ServerConfigFile.TransportToText(config.Transport));
                writer.WriteNumber("fecGeneration", profile.FecGeneration);
                writer.WriteNumber("fecRepairs", profile.FecRepairs);
                writer.WriteBoolean("harq", profile.Harq);
                writer.WriteBoolean("reorder", profile.Reorder);
                writer.WriteString("obfsPrefix", ServerConfigFile.ObfsPrefixToText(profile.ObfsPrefix));
                writer.WriteBoolean("terminalQr", false);
                if (qrPng is not null) writer.WriteString("qrPng", qrPng);
                else writer.WriteNull("qrPng");
                writer.WriteBoolean("qrPngContainsSecret", qrPngContainsSecret);
                writer.WriteString("warning", warning);
                writer.WriteStartArray("nextSteps");
                foreach (string step in nextSteps) writer.WriteStringValue(step);
                writer.WriteEndArray();
                writer.WriteEndObject();
            }));
        }
        else
        {
            stdout.WriteLine("warning: " + warning);
            if (containsSecret) stdout.WriteLine("shareUri: " + uri);
            else stdout.WriteLine("shareUri: <not printed; see uriFile>");
            stdout.WriteLine("schema: " + SuccessSchema);
            stdout.WriteLine("v: " + SchemaVersion.ToString(CultureInfo.InvariantCulture));
            stdout.WriteLine("ok: true");
            stdout.WriteLine("started: false");
            stdout.WriteLine("serviceManaged: false");
            stdout.WriteLine("lookSiteChecked: false");
            stdout.WriteLine($"containsSecret: {(containsSecret ? "true" : "false")}");
            stdout.WriteLine("configContainsSecret: true");
            stdout.WriteLine("configPath: " + configPath);
            stdout.WriteLine("uriFile: " + (uriFile ?? "<none>"));
            stdout.WriteLine("name: " + profile.Name);
            stdout.WriteLine("advertise: " + config.AdvertiseText);
            stdout.WriteLine("listen: " + config.ListenText);
            stdout.WriteLine("transport: " + ServerConfigFile.TransportToText(config.Transport));
            stdout.WriteLine("fecGeneration: " + profile.FecGeneration.ToString(CultureInfo.InvariantCulture));
            stdout.WriteLine("fecRepairs: " + profile.FecRepairs.ToString(CultureInfo.InvariantCulture));
            stdout.WriteLine("harq: false");
            stdout.WriteLine("reorder: false");
            stdout.WriteLine("obfsPrefix: off");
            stdout.WriteLine($"terminalQr: {(terminalQr ? "true" : "false")}");
            stdout.WriteLine("qrPng: " + (qrPng ?? "<none>"));
            stdout.WriteLine($"qrPngContainsSecret: {(qrPngContainsSecret ? "true" : "false")}");
            stdout.WriteLine("nextSteps:");
            foreach (string step in nextSteps) stdout.WriteLine("  - " + step);
            if (terminalQr)
            {
                stdout.WriteLine("warning: The terminal QR code below contains the share URI and connection password. Do not screenshot, paste, or log it; share it only over a private channel.");
                stdout.WriteLine(terminalQrText);
            }
        }
        return 0;
    }

    public static SetupServerOptions Parse(string[] args)
    {
        if (args.Length == 0 || args[0] != "server")
            throw new CommandLineException("setup requires the 'server' subcommand");

        int? port = null;
        string? host = null;
        string? listen = null;
        string name = "basic-v1";
        string? configPath = null;
        string? uriFile = null;
        string? qrPng = null;
        bool force = false;
        bool json = false;
        CarrierSelectionMode transport = CarrierSelectionMode.Auto;
        for (int i = 1; i < args.Length; i++)
        {
            string raw = args[i];
            int equals = raw.IndexOf('=');
            string option = equals >= 0 ? raw[..equals] : raw;
            string? inline = equals >= 0 ? raw[(equals + 1)..] : null;
            string TakeValue()
            {
                if (inline is not null) return inline;
                if (i + 1 >= args.Length) throw new CommandLineException($"option {option} requires a value");
                return args[++i];
            }

            switch (option)
            {
                case "--port":
                    if (port is not null) throw new CommandLineException("--port may be specified only once");
                    string portText = TakeValue();
                    if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out int parsedPort) || parsedPort is < 1 or > 65535)
                        throw new CommandLineException("--port must be an integer in 1..65535");
                    port = parsedPort;
                    break;
                case "--host":
                    string hostValue = TakeValue();
                    if (hostValue.Length == 0) throw new CommandLineException("--host requires a non-empty value");
                    host = hostValue;
                    break;
                case "--listen":
                    string listenValue = TakeValue();
                    if (listenValue.Length == 0) throw new CommandLineException("--listen requires a non-empty value");
                    listen = listenValue;
                    break;
                case "--name":
                    string nameValue = TakeValue();
                    if (nameValue.Length == 0) throw new CommandLineException("--name requires a non-empty value");
                    name = nameValue;
                    break;
                case "--config":
                    string configValue = TakeValue();
                    if (configValue.Length == 0) throw new CommandLineException("--config requires a non-empty path");
                    configPath = FullPath(configValue, "--config");
                    break;
                case "--uri-file":
                    string uriValue = TakeValue();
                    if (uriValue.Length == 0) throw new CommandLineException("--uri-file requires a non-empty path");
                    uriFile = FullPath(uriValue, "--uri-file");
                    break;
                case "--qr-png":
                    string qrValue = TakeValue();
                    if (qrValue.Length == 0) throw new CommandLineException("--qr-png requires a non-empty path");
                    qrPng = FullPath(qrValue, "--qr-png");
                    break;
                case "--force":
                    if (inline is not null) throw new CommandLineException("--force takes no value");
                    force = true;
                    break;
                case "--json":
                    if (inline is not null) throw new CommandLineException("--json takes no value");
                    json = true;
                    break;
                case "--transport":
                case "--carrier":
                    string transportValue = TakeValue();
                    try
                    {
                        transport = ServerConfigFile.ParseTransport(transportValue);
                    }
                    catch (CliOperationException)
                    {
                        throw new CommandLineException($"--transport: expected udp, fake-tcp or auto, got '{transportValue}'");
                    }
                    break;
                default:
                    throw new CommandLineException(option.StartsWith('-', StringComparison.Ordinal)
                        ? "unknown option for setup server"
                        : "unexpected argument for setup server");
            }
        }

        if (port is null) throw new CommandLineException("missing required option --port PORT");
        return new SetupServerOptions(port.Value, host, listen, name, configPath, uriFile, qrPng, force, json, transport);
    }

    public static void WriteHelp(TextWriter writer)
    {
        writer.WriteLine("Usage: tsubasa-sharp setup server --port PORT [--host HOST] [--listen HOST:PORT] [--name NAME]");
        writer.WriteLine("                                    [--config PATH] [--uri-file PATH] [--qr-png PATH] [--transport udp|fake-tcp|auto] [--force] [--json]");
        writer.WriteLine("");
        writer.WriteLine("Generates a 32-byte random share password and a strict v1 server configuration (schema tsubasa-sharp.server.config).");
        writer.WriteLine("Defaults: --listen *:PORT (all IPv4 and IPv6 interfaces), --host = first usable advertised IPv4 address from an up,");
        writer.WriteLine("non-loopback, non-tunnel network interface (excluding loopback and 169.254.0.0/16), falling back to 127.0.0.1.");
        writer.WriteLine("Explicit --host and --listen values are preserved. When the advertised host is loopback, text and JSON output");
        writer.WriteLine("include a warning that the share URI is local-only and suggest --host <reachable-IPv4-or-DNS-name>.");
        writer.WriteLine("Other defaults: --name basic-v1, --transport auto, FEC generation=16 repairs=0, harq=false, reorder=false, obfsPrefix=off,");
        writer.WriteLine("transport udp listens on UDP only; transport fake-tcp requires Linux x64/arm64 with root or CAP_NET_RAW/CAP_NET_ADMIN and iptables/nftables,");
        writer.WriteLine("or Windows x64 run as Administrator with WinDivert.dll and WinDivert64.sys beside the executable. Windows arm64 is unsupported for fake-TCP.");
        writer.WriteLine("transport auto (default) listens on UDP and adds fake-TCP on the same port when the server supports it, staying on UDP otherwise.");
        writer.WriteLine("--config = platform default (Linux: /etc/tsubasa-sharp/server.json; Windows and macOS use a per-user directory).");
        writer.WriteLine("--host must be a valid share host; --listen accepts an IP literal, '*' or 'localhost' with a port. No firewall rules are changed.");
        writer.WriteLine("Existing config or URI files are refused unless --force is given. Files are written atomically with owner-only permissions (0600 on Unix).");
        writer.WriteLine("");
        writer.WriteLine("Text output (default) prints a warning, the secret share URI, and a terminal QR code encoding the same secret URI.");
        writer.WriteLine("The terminal QR contains the connection password: do not screenshot, paste, or log it. --uri-file PATH writes the URI");
        writer.WriteLine("to an owner-only file and suppresses both the URI and terminal QR from text output. --qr-png PATH writes the full");
        writer.WriteLine("share URI as an owner-only QR PNG and selects PNG-only QR output (no terminal QR); text output still prints the");
        writer.WriteLine("share URI unless --uri-file is also supplied (then both secret URI and terminal QR are suppressed).");
        writer.WriteLine("Existing URI/QR files are refused unless --force. --config, --uri-file, and --qr-png must name different files.");
        writer.WriteLine("A share URI larger than the QR maximum of 2331 UTF-8 bytes fails with E_SETUP_QR_TOO_LARGE before any files are written.");
        writer.WriteLine("");
        writer.WriteLine("SECURITY CONTRACT: JSON success/error output NEVER contains the share URI, password, QR payload, or terminal QR.");
        writer.WriteLine("In JSON, shareUri is always null, containsSecret is always false, terminalQr is false, and configContainsSecret is true.");
        writer.WriteLine("qrPngContainsSecret is true when --qr-png was requested. Automation must use --uri-file to obtain the secret URI.");
        writer.WriteLine("JSON success schema: tsubasa-sharp.setup.server, v=1, fields: ok, started, serviceManaged, lookSiteChecked, containsSecret,");
        writer.WriteLine("configContainsSecret, configPath, shareUri, uriFile, name, advertise, listen, transport, fecGeneration, fecRepairs, harq, reorder,");
        writer.WriteLine("obfsPrefix, terminalQr, qrPng, qrPngContainsSecret, warning, nextSteps.");
        writer.WriteLine("JSON errors use schema tsubasa-sharp.setup.server.error, v=1, ok=false, started=false, code, message (secret-free).");
        writer.WriteLine("Text output reports the same contract fields plus shareUri and terminalQr unless --uri-file suppresses them.");
        writer.WriteLine("This command never starts or installs a service and does not probe look-site connectivity; firewall/next steps are advisory only.");
        writer.WriteLine("Exit codes: 0 created, 1 operational/config failure, 2 usage error.");
    }

    // Only used for a file whose absence was confirmed before this run created it.
    private static void TryDeleteNewFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception)
        {
            // Best-effort cleanup after a failed multi-file write; keep the original safe error.
        }
    }

    private static string FullPath(string value, string option)
    {
        try
        {
            return Path.GetFullPath(value);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new CommandLineException($"{option}: path is not valid");
        }
    }

    private static bool SamePath(string left, string right)
    {
        StringComparison comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(left, right, comparison);
    }
}
