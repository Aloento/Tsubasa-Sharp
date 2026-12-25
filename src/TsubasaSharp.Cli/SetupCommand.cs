using System.Globalization;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Share;

namespace TsubasaSharp.Cli;

internal sealed record SetupServerOptions(
    int Port,
    string Host,
    string? Listen,
    string Name,
    string? ConfigPath,
    string? UriFile,
    bool Force,
    bool Json);

internal static class SetupCommand
{
    public const string SuccessSchema = "tsubasa-sharp.setup.server";
    public const string ErrorSchema = "tsubasa-sharp.setup.server.error";
    public const int SchemaVersion = 1;

    public static int Run(ReadOnlySpan<string> args, TextWriter stdout)
    {
        SetupServerOptions options = Parse(args.ToArray());
        string configPath = options.ConfigPath ?? FullPath(CliPaths.DefaultServerConfigPath(), "--config");
        string listenText = options.Listen ?? $"127.0.0.1:{options.Port.ToString(CultureInfo.InvariantCulture)}";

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
            ServerHost = options.Host,
            ServerPort = options.Port,
            FecGeneration = 16,
            FecRepairs = 0,
            Harq = false,
            Reorder = false,
            ObfsPrefix = ObfsPrefix.Off,
            Password = password,
        };

        ServerConfigFile config;
        try
        {
            config = ServerConfigFile.Create(profile, listen);
        }
        catch (CliOperationException ex) when (ex.Code == "E_SERVER_CONFIG_INVALID")
        {
            throw new CommandLineException("invalid setup server option: " + ex.Message);
        }

        string? uriFile = options.UriFile is null ? null : FullPath(options.UriFile, "--uri-file");
        if (uriFile is not null && SamePath(configPath, uriFile))
            throw new CliOperationException("E_SETUP_PATH_CONFLICT", "--config and --uri-file must name different files.");

        if (Directory.Exists(configPath))
            throw new CliOperationException("E_SETUP_CONFIG_IS_DIRECTORY", $"--config target is a directory: '{configPath}'.");
        if (!options.Force && File.Exists(configPath))
            throw new CliOperationException("E_SETUP_CONFIG_EXISTS", $"server config already exists: '{configPath}'; pass --force to replace it.");
        if (uriFile is not null && Directory.Exists(uriFile))
            throw new CliOperationException("E_SETUP_URI_FILE_IS_DIRECTORY", $"--uri-file target is a directory: '{uriFile}'.");
        if (uriFile is not null && !options.Force && File.Exists(uriFile))
            throw new CliOperationException("E_SETUP_URI_FILE_EXISTS", $"share URI file already exists: '{uriFile}'; pass --force to replace it.");

        string uri;
        try
        {
            uri = ShareUriCodec.Encode(profile);
        }
        catch (ShareUriException ex)
        {
            throw new CliOperationException("E_SETUP_URI_FAILED", $"could not encode the generated share URI ({ex.Error}).");
        }

        bool configExisted = File.Exists(configPath);
        try
        {
            CliSecureFile.WriteAtomic(configPath, config.Serialize() + "\n", overwrite: options.Force);
        }
        catch (CliOperationException ex)
        {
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
                if (!configExisted)
                {
                    try { File.Delete(configPath); } catch (Exception) { }
                }
                if (!options.Force && ex.Code == "E_FILE_EXISTS")
                    throw new CliOperationException("E_SETUP_URI_FILE_EXISTS", $"share URI file already exists: '{uriFile}'; pass --force to replace it.");
                throw new CliOperationException("E_SETUP_URI_WRITE_FAILED", $"could not write share URI file '{uriFile}': {ex.Message}");
            }
        }

        bool containsSecret = uriFile is null;
        string warning = containsSecret
            ? ShareUriCodec.SecretWarning
            : "WARNING: The server configuration contains a secret password, and the share URI was written to a separate file. Keep both files private; do not log or share their contents.";
        string[] nextSteps =
        [
            $"Start the relay: tsubasa-sharp serve --config \"{configPath}\"",
            containsSecret
                ? "Import the share URI privately; do not post it publicly, log it, or include it in bug reports."
                : "Import the share URI from the written file over a private channel, then delete the file once it is no longer needed.",
            "No service was installed or started, no look-site probe was run, and no QR code was generated; service installation and upgrade commands remain planned follow-up work.",
        ];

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
                writer.WriteBoolean("containsSecret", containsSecret);
                writer.WriteBoolean("configContainsSecret", true);
                writer.WriteString("configPath", configPath);
                if (containsSecret) writer.WriteString("shareUri", uri);
                else writer.WriteNull("shareUri");
                if (uriFile is not null) writer.WriteString("uriFile", uriFile);
                else writer.WriteNull("uriFile");
                writer.WriteString("name", profile.Name);
                writer.WriteString("advertise", config.AdvertiseText);
                writer.WriteString("listen", config.ListenText);
                writer.WriteNumber("fecGeneration", profile.FecGeneration);
                writer.WriteNumber("fecRepairs", profile.FecRepairs);
                writer.WriteBoolean("harq", profile.Harq);
                writer.WriteBoolean("reorder", profile.Reorder);
                writer.WriteString("obfsPrefix", ServerConfigFile.ObfsPrefixToText(profile.ObfsPrefix));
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
            stdout.WriteLine("fecGeneration: " + profile.FecGeneration.ToString(CultureInfo.InvariantCulture));
            stdout.WriteLine("fecRepairs: " + profile.FecRepairs.ToString(CultureInfo.InvariantCulture));
            stdout.WriteLine("harq: false");
            stdout.WriteLine("reorder: false");
            stdout.WriteLine("obfsPrefix: off");
            stdout.WriteLine("nextSteps:");
            foreach (string step in nextSteps) stdout.WriteLine("  - " + step);
        }
        return 0;
    }

    public static SetupServerOptions Parse(string[] args)
    {
        if (args.Length == 0 || args[0] != "server")
            throw new CommandLineException("setup requires the 'server' subcommand");

        int? port = null;
        string host = "127.0.0.1";
        string? listen = null;
        string name = "basic-v1";
        string? configPath = null;
        string? uriFile = null;
        bool force = false;
        bool json = false;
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
                case "--force":
                    if (inline is not null) throw new CommandLineException("--force takes no value");
                    force = true;
                    break;
                case "--json":
                    if (inline is not null) throw new CommandLineException("--json takes no value");
                    json = true;
                    break;
                default:
                    throw new CommandLineException(option.StartsWith('-', StringComparison.Ordinal)
                        ? "unknown option for setup server"
                        : "unexpected argument for setup server");
            }
        }

        if (port is null) throw new CommandLineException("missing required option --port PORT");
        return new SetupServerOptions(port.Value, host, listen, name, configPath, uriFile, force, json);
    }

    public static void WriteHelp(TextWriter writer)
    {
        writer.WriteLine("Usage: tsubasa-sharp setup server --port PORT [--host HOST] [--listen HOST:PORT] [--name NAME] [--config PATH] [--force] [--json] [--uri-file PATH]");
        writer.WriteLine("");
        writer.WriteLine("Generates a 32-byte random share password and a strict v1 server configuration (schema tsubasa-sharp.server.config).");
        writer.WriteLine("Defaults: --host 127.0.0.1 (advertised host in the share URI), --listen 127.0.0.1:PORT, --name basic-v1,");
        writer.WriteLine("FEC generation=16 repairs=0, harq=false, reorder=false, obfsPrefix=off, --config = platform default.");
        writer.WriteLine("Linux default config: /etc/tsubasa-sharp/server.json. Windows and macOS use a per-user configuration directory.");
        writer.WriteLine("--host must be a valid share host; --listen accepts an IP literal, '*' or 'localhost' with a port.");
        writer.WriteLine("Existing config or URI files are refused unless --force is given. Files are written atomically with owner-only permissions (0600 on Unix).");
        writer.WriteLine("");
        writer.WriteLine("Text output prints a warning and then the secret share URI. --uri-file writes the URI to a separate owner-only file instead");
        writer.WriteLine("and keeps the URI out of stdout/stderr; --json then reports shareUri=null and containsSecret=false.");
        writer.WriteLine("JSON success schema: tsubasa-sharp.setup.server, v=1, fields: ok, started, serviceManaged, lookSiteChecked, containsSecret,");
        writer.WriteLine("configContainsSecret, configPath, shareUri, uriFile, name, advertise, listen, fecGeneration, fecRepairs, harq, reorder,");
        writer.WriteLine("obfsPrefix, warning, nextSteps. JSON errors use schema tsubasa-sharp.setup.server.error with code and message.");
        writer.WriteLine("This command never starts or installs a service, does not probe look-site connectivity, and does not generate a QR code.");
        writer.WriteLine("Exit codes: 0 created, 1 operational/config failure, 2 usage error.");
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
