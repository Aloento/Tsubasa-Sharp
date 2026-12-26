using System.Security;
using System.Text.Json;

using TsubasaSharp.Client.Core;

namespace TsubasaSharp.SystemProxy;

/// <summary>
/// Stores the single restore ledger as JSON under a caller-supplied app-data directory.
/// Writes go to a unique temporary file in the same directory, are flushed to disk, and are then
/// moved over the ledger path in one rename, so a crash cannot leave a half-written ledger.
/// </summary>
public sealed class SystemProxyLedgerStore
{
    /// <summary>File name of the ledger inside <see cref="DirectoryPath"/>.</summary>
    public const string FileName = "system-proxy-ledger.json";

    private const string CurrentSchema = "tsubasa.system-proxy.ledger";
    private const int CurrentVersion = 1;

    public SystemProxyLedgerStore(string? appDataDirectory = null)
    {
        if (appDataDirectory is null)
        {
            appDataDirectory = GetDefaultDirectory();
        }
        else if (string.IsNullOrWhiteSpace(appDataDirectory))
        {
            throw new ArgumentException("The app-data directory must not be empty or whitespace.", nameof(appDataDirectory));
        }

        try
        {
            DirectoryPath = Path.GetFullPath(appDataDirectory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ArgumentException("The app-data directory is not a valid path.", nameof(appDataDirectory), ex);
        }

        LedgerPath = Path.Combine(DirectoryPath, FileName);
    }

    /// <summary>Absolute path of the directory that holds the ledger.</summary>
    public string DirectoryPath { get; }

    /// <summary>Absolute path of the ledger file.</summary>
    public string LedgerPath { get; }

    /// <summary>True when a ledger file currently exists at <see cref="LedgerPath"/>.</summary>
    public bool Exists => File.Exists(LedgerPath);

    /// <summary>
    /// Default app-data directory: <c>TsubasaSharp</c> under the platform's local application data folder
    /// (<c>%LocalAppData%</c> on Windows, <c>$XDG_DATA_HOME</c>/<c>~/.local/share</c> on Linux,
    /// <c>~/Library/Application Support</c> on macOS), falling back to the user profile and then the temp directory.
    /// A valid <c>TSUBASA_ELEVATION_DATA_DIR</c> published by an elevated launch takes precedence.
    /// </summary>
    public static string GetDefaultDirectory()
    {
        if (ElevationDataDirectory.TryResolveProcessOverride(out string elevatedDataDirectory))
            return elevatedDataDirectory;

        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(root))
        {
            root = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        if (string.IsNullOrEmpty(root))
        {
            root = Path.GetTempPath();
        }

        return Path.Combine(root, "TsubasaSharp");
    }

    /// <summary>
    /// Reads and validates the ledger. Returns <c>null</c> when no ledger exists.
    /// Malformed, unsupported, or inconsistent ledgers raise <see cref="SystemProxyErrorCode.LedgerCorrupt"/>
    /// and the file is never modified. I/O failures raise <see cref="SystemProxyErrorCode.LedgerUnavailable"/>.
    /// </summary>
    public SystemProxyLedger? Read()
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(LedgerPath);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (IsIoFailure(ex))
        {
            throw Unavailable($"The restore ledger '{LedgerPath}' could not be read: {ex.Message}", ex);
        }

        var memory = bytes.AsMemory();
        if (memory.Length >= 3 && memory.Span[0] == 0xEF && memory.Span[1] == 0xBB && memory.Span[2] == 0xBF)
        {
            memory = memory[3..];
        }

        try
        {
            using var document = JsonDocument.Parse(memory, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 64,
            });
            RejectDuplicateProperties(document.RootElement);

            var parsed = document.RootElement.Deserialize(SystemProxyJsonContext.Default.SystemProxyLedgerDocument);
            if (parsed is null)
            {
                throw SystemProxyLedgerValidation.Corrupt("the ledger document is empty.");
            }

            if (!string.Equals(parsed.Schema, CurrentSchema, StringComparison.Ordinal))
            {
                throw SystemProxyLedgerValidation.Corrupt(
                    $"unsupported schema '{parsed.Schema}'. Expected '{CurrentSchema}'.");
            }

            if (parsed.Version != CurrentVersion)
            {
                throw SystemProxyLedgerValidation.Corrupt(
                    $"unsupported ledger version {parsed.Version}. This build reads version {CurrentVersion}.");
            }

            var ledger = new SystemProxyLedger
            {
                BackendName = parsed.BackendName,
                Endpoint = parsed.Endpoint,
                Original = parsed.Original,
                AppliedAtUtc = parsed.AppliedAtUtc,
            };
            SystemProxyLedgerValidation.Validate(ledger);
            return ledger;
        }
        catch (JsonException ex)
        {
            throw SystemProxyLedgerValidation.Corrupt($"the ledger JSON is invalid: {ex.Message}", ex);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            throw SystemProxyLedgerValidation.Corrupt($"the ledger is invalid: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Atomically replaces the ledger with <paramref name="ledger"/>. The directory is created when needed.
    /// A failed write leaves any previous ledger untouched and cleans up the temporary file.
    /// </summary>
    public void Write(SystemProxyLedger ledger)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        SystemProxyLedgerValidation.Validate(ledger);

        var document = new SystemProxyLedgerDocument
        {
            Schema = CurrentSchema,
            Version = CurrentVersion,
            BackendName = ledger.BackendName,
            Endpoint = ledger.Endpoint,
            Original = ledger.Original,
            AppliedAtUtc = ledger.AppliedAtUtc,
        };

        string? temporaryPath = null;
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            temporaryPath = Path.Combine(DirectoryPath, $".{FileName}.{Guid.NewGuid():N}.tmp");
            using (var stream = new FileStream(
                       temporaryPath,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       bufferSize: 4096,
                       FileOptions.WriteThrough))
            {
                JsonSerializer.Serialize(stream, document, SystemProxyJsonContext.Default.SystemProxyLedgerDocument);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, LedgerPath, overwrite: true);
            temporaryPath = null;
        }
        catch (Exception ex) when (IsIoFailure(ex) || ex is JsonException)
        {
            throw Unavailable($"The restore ledger '{LedgerPath}' could not be written: {ex.Message}", ex);
        }
        finally
        {
            if (temporaryPath is not null)
            {
                TryDeleteFile(temporaryPath);
            }
        }
    }

    /// <summary>Deletes the ledger if it exists. Missing ledgers are not an error.</summary>
    public void Delete()
    {
        try
        {
            File.Delete(LedgerPath);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // Already absent.
        }
        catch (Exception ex) when (IsIoFailure(ex))
        {
            throw Unavailable($"The restore ledger '{LedgerPath}' could not be removed: {ex.Message}", ex);
        }
    }

    private static SystemProxyException Unavailable(string message, Exception innerException) =>
        new(SystemProxyErrorCode.LedgerUnavailable, message, innerException);

    private static bool IsIoFailure(Exception exception) =>
        exception is IOException
            or UnauthorizedAccessException
            or NotSupportedException
            or SecurityException;

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (IsIoFailure(ex))
        {
            // Best-effort cleanup of a temporary file; the previous ledger was never touched.
        }
    }

    private static void RejectDuplicateProperties(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    if (!names.Add(property.Name))
                    {
                        throw SystemProxyLedgerValidation.Corrupt(
                            $"the property '{property.Name}' is defined more than once in the same object.");
                    }

                    RejectDuplicateProperties(property.Value);
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    RejectDuplicateProperties(item);
                }

                break;
        }
    }
}
