using TsubasaSharp.Share;

namespace TsubasaSharp.Cli;

internal sealed record ShareOptions(bool Json, string? Uri, string? File, string Subcommand);

internal static class ShareCommand
{
    public const string ErrorSchema = "tsubasa-sharp.share.error";
    public const int ErrorSchemaVersion = 1;

    public static int Run(ReadOnlySpan<string> args, TextWriter stdout, TextWriter stderr)
    {
        ShareOptions options = Parse(args.ToArray());
        ShareImportResult imported = options.Uri is not null
            ? ShareImport.ImportText(options.Uri)
            : ShareImport.ImportFile(options.File!);

        if (!imported.Success)
        {
            string code = imported.Error == ShareImportError.InvalidUri
                ? "E_SHARE_URI_" + imported.UriError.ToString()
                : "E_SHARE_IMPORT_" + imported.Error.ToString();
            WriteFailure(stdout, stderr, options.Json, code, imported.Message,
                imported.Error.ToString(), imported.UriError.ToString());
            return 1;
        }

        try
        {
            if (options.Json)
                stdout.WriteLine(ShareExport.ToJson(imported.Profile!));
            else
                stdout.WriteLine(ShareExport.ToText(imported.Profile!));
            return 0;
        }
        catch (ShareUriException ex)
        {
            WriteFailure(stdout, stderr, options.Json, "E_SHARE_URI_" + ex.Error.ToString(), ex.Message,
                "InvalidUri", ex.Error.ToString());
            return 1;
        }
    }

    public static ShareOptions Parse(string[] args)
    {
        if (args.Length == 0)
            throw new CommandLineException("share requires the 'inspect' or 'export' subcommand");
        string subcommand = args[0];
        if (subcommand is not ("inspect" or "export"))
            throw new CommandLineException("unknown share subcommand; supported: inspect, export");

        bool json = false;
        string? uri = null;
        string? file = null;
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
                case "--json":
                    if (inline is not null) throw new CommandLineException("--json takes no value");
                    json = true;
                    break;
                case "--uri":
                    if (uri is not null) throw new CommandLineException("--uri may be specified only once");
                    uri = TakeValue();
                    break;
                case "--file":
                    if (file is not null) throw new CommandLineException("--file may be specified only once");
                    file = TakeValue();
                    break;
                default:
                    throw new CommandLineException(option.StartsWith('-', StringComparison.Ordinal)
                        ? "unknown option for share"
                        : "unexpected argument for share");
            }
        }

        if (uri is null && file is null)
            throw new CommandLineException("share inspect/export requires --uri TEXT or --file PATH");
        if (uri is not null && file is not null)
            throw new CommandLineException("specify exactly one of --uri or --file");
        return new ShareOptions(json, uri, file, subcommand);
    }

    public static void WriteHelp(TextWriter writer)
    {
        writer.WriteLine("Usage: tsubasa-sharp share inspect (--uri TEXT | --file PATH) [--json]");
        writer.WriteLine("       tsubasa-sharp share export  (--uri TEXT | --file PATH) [--json]   (same secret-free output)");
        writer.WriteLine("       tsubasa-sharp share qr      (--uri TEXT | --file PATH) [--png PATH] [--terminal] [--json] [--force]   (SECRET OUTPUT)");
        writer.WriteLine("");
        writer.WriteLine("Validates exactly one share URI using ShareImport/ShareUriCodec and prints a secret-free profile description.");
        writer.WriteLine("Text output comes from ShareExport.ToText (Password: <redacted>). --json outputs the secret-free");
        writer.WriteLine("ShareExport JSON: schema tsubasa-sharp.share.export, schemaVersion 2, containsSecret=false, encrypted=false,");
        writer.WriteLine("warning, profile (including carrier), integritySha256. Legacy schemaVersion 1 exports without carrier remain valid and read as auto.");
        writer.WriteLine("The password and share URI are never included in stdout or stderr.");
        writer.WriteLine("Input errors exit 1: non-JSON prints 'tsubasa-sharp: CODE: message' to stderr; --json prints");
        writer.WriteLine("schema tsubasa-sharp.share.error, v=1, ok=false, code, importError, uriError, message to stdout.");
        writer.WriteLine("Codes: E_SHARE_URI_<ShareUriError> or E_SHARE_IMPORT_<ImportError>. Usage errors exit 2.");
        writer.WriteLine("inspect/export never print the URI or password and perform no QR generation, profile saving, environment mutation, or network access.");
        writer.WriteLine("");
        writer.WriteLine("SECRET OUTPUT: share qr validates the same inputs and renders the full share URI as a QR code. In text mode it prints");
        writer.WriteLine("a warning and, by default, a terminal QR containing the password: do not screenshot, paste, or log it. --png PATH writes");
        writer.WriteLine("an owner-only atomic PNG instead of the terminal QR; add --terminal to print both. Existing PNG files are refused unless");
        writer.WriteLine("--force. --png must differ from --file. Render failures use stable codes such as E_SHARE_QR_TOO_LARGE (maximum 2331");
        writer.WriteLine("UTF-8 payload bytes), E_SHARE_QR_PNG_EXISTS, and E_SHARE_QR_PNG_WRITE_FAILED without echoing the input secret.");
        writer.WriteLine("--json never prints the terminal QR, share URI, password, or payload bytes; it takes precedence if --terminal is also given.");
        writer.WriteLine("JSON success: schema tsubasa-sharp.share.qr, v=1, ok=true, containsSecret=true (the operation handles a secret),");
        writer.WriteLine("jsonContainsSecret=false, terminalQr=false, pngWritten, pngPath, pngContainsSecret, warning. Errors use the share.error schema.");
    }

    internal static void WriteFailure(TextWriter stdout, TextWriter stderr, bool json, string code, string message,
        string? importError, string? uriError)
    {
        if (json)
        {
            stdout.WriteLine(CliJson.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("schema", ErrorSchema);
                writer.WriteNumber("v", ErrorSchemaVersion);
                writer.WriteBoolean("ok", false);
                writer.WriteString("code", code);
                if (importError is not null) writer.WriteString("importError", importError);
                else writer.WriteNull("importError");
                if (uriError is not null) writer.WriteString("uriError", uriError);
                else writer.WriteNull("uriError");
                writer.WriteString("message", message);
                writer.WriteEndObject();
            }));
        }
        else
        {
            stderr.WriteLine($"tsubasa-sharp: {code}: {message}");
        }
    }
}
