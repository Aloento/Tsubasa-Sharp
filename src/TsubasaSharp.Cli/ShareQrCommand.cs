using System.Globalization;
using TsubasaSharp.Share;

namespace TsubasaSharp.Cli;

internal sealed record ShareQrOptions(bool Json, bool Terminal, bool Force, string? Uri, string? File, string? Png);

/// <summary>Explicit secret-output QR command; JSON output is metadata only and never includes payload bytes.</summary>
internal static class ShareQrCommand
{
    public const string SuccessSchema = "tsubasa-sharp.share.qr";
    public const int SchemaVersion = 1;
    internal const string Warning = "WARNING: This QR code contains the share URI and connection password. Do not screenshot, paste, or log it; keep any PNG owner-only and delete it after import.";

    public static int Run(ReadOnlySpan<string> args, TextWriter stdout, TextWriter stderr)
    {
        ShareQrOptions options = Parse(args.ToArray());
        ShareImportResult imported = options.Uri is not null
            ? ShareImport.ImportText(options.Uri)
            : ShareImport.ImportFile(options.File!);
        if (!imported.Success)
        {
            string code = imported.Error == ShareImportError.InvalidUri
                ? "E_SHARE_URI_" + imported.UriError.ToString()
                : "E_SHARE_IMPORT_" + imported.Error.ToString();
            ShareCommand.WriteFailure(stdout, stderr, options.Json, code, imported.Message,
                imported.Error.ToString(), imported.UriError.ToString());
            return 1;
        }

        try
        {
            return RunValidated(options, imported.Profile!, stdout);
        }
        catch (CliOperationException ex)
        {
            ShareCommand.WriteFailure(stdout, stderr, options.Json, ex.Code, ex.Message, null, null);
            return 1;
        }
    }

    private static int RunValidated(ShareQrOptions options, ShareProfile profile, TextWriter stdout)
    {
        if (options.Png is not null && options.File is not null && SamePath(options.Png, TryFullPath(options.File)))
            throw new CliOperationException("E_SHARE_QR_PATH_CONFLICT", "--file and --png must name different files.");
        if (options.Png is not null && Directory.Exists(options.Png))
            throw new CliOperationException("E_SHARE_QR_PNG_IS_DIRECTORY", $"--png target is a directory: '{options.Png}'.");
        if (options.Png is not null && !options.Force && File.Exists(options.Png))
            throw new CliOperationException("E_SHARE_QR_PNG_EXISTS", $"PNG file already exists: '{options.Png}'; pass --force to replace it.");

        string uri;
        try
        {
            uri = ShareUriCodec.Encode(profile);
        }
        catch (ShareUriException ex)
        {
            throw new CliOperationException("E_SHARE_URI_" + ex.Error.ToString(), ex.Message);
        }

        // Text mode defaults to the terminal QR; --png writes a PNG and --terminal adds the terminal form.
        // Validation/rendering happens in memory before a destination file is touched.
        bool terminal = !options.Json && (options.Terminal || options.Png is null);
        byte[]? pngBytes = options.Png is null ? null : CliQr.RenderPng(uri, "E_SHARE_QR_TOO_LARGE", "share URI");
        string? terminalText = terminal ? CliQr.RenderTerminal(uri, "E_SHARE_QR_TOO_LARGE", "share URI") : null;

        bool pngWritten = false;
        if (options.Png is not null)
        {
            try
            {
                CliSecureFile.WriteAtomicBytes(options.Png, pngBytes!, overwrite: options.Force, displayPath: options.Png);
            }
            catch (CliOperationException ex)
            {
                if (!options.Force && ex.Code == "E_FILE_EXISTS")
                    throw new CliOperationException("E_SHARE_QR_PNG_EXISTS", $"PNG file already exists: '{options.Png}'; pass --force to replace it.");
                throw new CliOperationException("E_SHARE_QR_PNG_WRITE_FAILED", $"could not write QR PNG '{options.Png}': {ex.Message}");
            }
            pngWritten = true;
        }

        if (options.Json)
        {
            stdout.WriteLine(CliJson.Write(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("schema", SuccessSchema);
                writer.WriteNumber("v", SchemaVersion);
                writer.WriteBoolean("ok", true);
                // This flag describes the secret-handling operation, not the JSON body.
                writer.WriteBoolean("containsSecret", true);
                writer.WriteBoolean("jsonContainsSecret", false);
                writer.WriteBoolean("terminalQr", false);
                writer.WriteBoolean("pngWritten", pngWritten);
                if (options.Png is not null) writer.WriteString("pngPath", options.Png);
                else writer.WriteNull("pngPath");
                writer.WriteBoolean("pngContainsSecret", pngWritten);
                writer.WriteString("warning", Warning);
                writer.WriteEndObject();
            }));
        }
        else
        {
            stdout.WriteLine("warning: " + Warning);
            stdout.WriteLine("schema: " + SuccessSchema);
            stdout.WriteLine("v: " + SchemaVersion.ToString(CultureInfo.InvariantCulture));
            stdout.WriteLine("ok: true");
            stdout.WriteLine("containsSecret: true");
            stdout.WriteLine($"terminalQr: {(terminal ? "true" : "false")}");
            stdout.WriteLine($"pngWritten: {(pngWritten ? "true" : "false")}");
            stdout.WriteLine("pngPath: " + (options.Png ?? "<none>"));
            if (terminal)
            {
                stdout.WriteLine("warning: The terminal QR code below contains the share URI and connection password. Do not screenshot, paste, or log it; share it only over a private channel.");
                stdout.WriteLine(terminalText);
            }
        }
        return 0;
    }

    public static ShareQrOptions Parse(string[] args)
    {
        bool json = false;
        bool terminalFlag = false;
        bool force = false;
        string? uri = null;
        string? file = null;
        string? png = null;
        for (int i = 0; i < args.Length; i++)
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
                case "--terminal":
                    if (inline is not null) throw new CommandLineException("--terminal takes no value");
                    terminalFlag = true;
                    break;
                case "--force":
                    if (inline is not null) throw new CommandLineException("--force takes no value");
                    force = true;
                    break;
                case "--uri":
                    if (uri is not null) throw new CommandLineException("--uri may be specified only once");
                    uri = TakeValue();
                    break;
                case "--file":
                    if (file is not null) throw new CommandLineException("--file may be specified only once");
                    file = TakeValue();
                    break;
                case "--png":
                    if (png is not null) throw new CommandLineException("--png may be specified only once");
                    string pngValue = TakeValue();
                    if (pngValue.Length == 0) throw new CommandLineException("--png requires a non-empty path");
                    try
                    {
                        png = Path.GetFullPath(pngValue);
                    }
                    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                    {
                        throw new CommandLineException("--png: path is not valid");
                    }
                    break;
                default:
                    throw new CommandLineException(option.StartsWith('-', StringComparison.Ordinal)
                        ? "unknown option for share qr"
                        : "unexpected argument for share qr");
            }
        }

        if (uri is null && file is null)
            throw new CommandLineException("share qr requires --uri TEXT or --file PATH");
        if (uri is not null && file is not null)
            throw new CommandLineException("specify exactly one of --uri or --file");
        return new ShareQrOptions(json, terminalFlag, force, uri, file, png);
    }

    private static string? TryFullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static bool SamePath(string left, string? right)
    {
        if (right is null) return false;
        StringComparison comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(left, right, comparison);
    }
}
