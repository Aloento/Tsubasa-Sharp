using System.Security;
using System.Text;

namespace TsubasaSharp.Share;

/// <summary>Stable error codes for share text/file import.</summary>
public enum ShareImportError
{
    /// <summary>Import succeeded.</summary>
    None = 0,
    /// <summary>The supplied text or file contained no URI after trimming ASCII whitespace and a leading BOM.</summary>
    EmptyInput,
    /// <summary>The share text exceeds the caller's character limit.</summary>
    TextTooLarge,
    /// <summary>The file bytes are not valid UTF-8 (UTF-16 and other encodings are deliberately not accepted).</summary>
    InvalidUtf8,
    /// <summary>The file exceeds the configured byte limit.</summary>
    FileTooLarge,
    /// <summary>The file could not be opened or read.</summary>
    IoFailure,
    /// <summary>The text is not a valid share URI; see <see cref="ShareImportResult.UriError"/> for the reason.</summary>
    InvalidUri,
}

/// <summary>
/// Result of importing share text or a share file. The message is built only from fixed text and safe
/// error descriptions; it never includes password material or file contents.
/// </summary>
public sealed class ShareImportResult
{
    private ShareImportResult(ShareProfile? profile, ShareImportError error, ShareUriError uriError, string message)
    {
        Profile = profile;
        Error = error;
        UriError = uriError;
        Message = message;
    }

    /// <summary>True when <see cref="Profile"/> was decoded and validated.</summary>
    public bool Success => Profile is not null;

    /// <summary>The decoded share payload (contains the secret) on success; otherwise null.</summary>
    public ShareProfile? Profile { get; }

    /// <summary>Stable import error code.</summary>
    public ShareImportError Error { get; }

    /// <summary>Specific URI/profile validation error when <see cref="Error"/> is <see cref="ShareImportError.InvalidUri"/>.</summary>
    public ShareUriError UriError { get; }

    /// <summary>Safe human-readable message.</summary>
    public string Message { get; }

    internal static ShareImportResult Ok(ShareProfile profile)
        => new(profile, ShareImportError.None, ShareUriError.None, "The share URI was imported successfully.");

    internal static ShareImportResult Fail(ShareImportError error, string message, ShareUriError uriError = ShareUriError.None)
        => new(null, error, uriError, message);

    /// <summary>Redacted representation; never includes the profile or password.</summary>
    public override string ToString()
    {
        return Success
            ? "[Tsubasa-Sharp share import: success; secret withheld]"
            : $"[Tsubasa-Sharp share import: {Error}{(UriError == ShareUriError.None ? string.Empty : "/" + UriError)}]";
    }
}

/// <summary>
/// Client-side import helpers for pasting share URI text or opening a local UTF-8 text file. Import only
/// decodes and validates: it never persists a profile, sets an environment variable, or writes the secret.
/// </summary>
public static class ShareImport
{
    /// <summary>Default maximum share file size in bytes (64 KiB).</summary>
    public const int DefaultMaxFileBytes = 64 * 1024;

    /// <summary>Default maximum share text length in UTF-16 code units after trimming, equal to <see cref="ShareUriCodec.MaxUriLength"/>.</summary>
    public const int DefaultMaxTextChars = ShareUriCodec.MaxUriLength;

    /// <summary>
    /// Validates pasted or otherwise supplied share text. One leading UTF-8 BOM and surrounding ASCII spaces,
    /// tabs, CR and LF are ignored; any other extra text or control character is rejected by the codec.
    /// </summary>
    public static ShareImportResult ImportText(string? text, int maxChars = DefaultMaxTextChars)
    {
        if (maxChars < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxChars), maxChars, "maxChars must be positive.");
        }

        if (text is null)
        {
            return ShareImportResult.Fail(ShareImportError.EmptyInput, "The share text is empty.");
        }

        string trimmed = TrimShareText(text);
        if (trimmed.Length == 0)
        {
            return ShareImportResult.Fail(ShareImportError.EmptyInput, "The share text is empty.");
        }

        if (trimmed.Length > maxChars)
        {
            return ShareImportResult.Fail(
                ShareImportError.TextTooLarge,
                $"The share text exceeds the limit of {maxChars} characters.");
        }

        try
        {
            return ShareImportResult.Ok(ShareUriCodec.Decode(trimmed));
        }
        catch (ShareUriException ex)
        {
            return ShareImportResult.Fail(ShareImportError.InvalidUri, ex.Message, ex.Error);
        }
    }

    /// <summary>
    /// Reads a local UTF-8 text file containing exactly one share URI (leading/trailing ASCII whitespace and a
    /// leading BOM allowed) and validates it. Files larger than <paramref name="maxBytes"/> are rejected
    /// before the full content is read. Other encodings, including UTF-16, are rejected as invalid UTF-8.
    /// </summary>
    public static ShareImportResult ImportFile(string? path, long maxBytes = DefaultMaxFileBytes)
    {
        if (maxBytes < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBytes), maxBytes, "maxBytes must be positive.");
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            return ShareImportResult.Fail(ShareImportError.IoFailure, "The share file path is empty.");
        }

        byte[] bytes;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.CanSeek && stream.Length > maxBytes)
            {
                return ShareImportResult.Fail(
                    ShareImportError.FileTooLarge,
                    $"The share file exceeds the limit of {maxBytes} bytes.");
            }

            using var memory = new MemoryStream();
            byte[] buffer = new byte[8192];
            long total = 0;
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                if (total > maxBytes)
                {
                    return ShareImportResult.Fail(
                        ShareImportError.FileTooLarge,
                        $"The share file exceeds the limit of {maxBytes} bytes.");
                }

                memory.Write(buffer, 0, read);
            }

            bytes = memory.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or SecurityException)
        {
            return ShareImportResult.Fail(ShareImportError.IoFailure, "The share file could not be opened or read.");
        }

        if (bytes.Length == 0)
        {
            return ShareImportResult.Fail(ShareImportError.EmptyInput, "The share file is empty.");
        }

        string text;
        try
        {
            text = ShareRules.StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return ShareImportResult.Fail(ShareImportError.InvalidUtf8, "The share file is not valid UTF-8.");
        }

        return ImportText(text, ShareUriCodec.MaxUriLength);
    }

    private static string TrimShareText(string text)
    {
        int start = 0;
        int end = text.Length;
        if (start < end && text[start] == '\uFEFF')
        {
            start++;
        }

        while (start < end && IsAsciiWhitespace(text[start]))
        {
            start++;
        }

        while (end > start && IsAsciiWhitespace(text[end - 1]))
        {
            end--;
        }

        return text[start..end];
    }

    private static bool IsAsciiWhitespace(char c) => c is ' ' or '\t' or '\r' or '\n';
}
