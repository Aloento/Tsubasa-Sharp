namespace TsubasaSharp.Share;

/// <summary>Stable error codes produced by share URI encoding, decoding, and profile validation.</summary>
public enum ShareUriError
{
    /// <summary>No error.</summary>
    None = 0,
    /// <summary>The share text is null or empty.</summary>
    MissingInput,
    /// <summary>The share URI text is longer than <see cref="ShareUriCodec.MaxUriLength"/> characters.</summary>
    TooLong,
    /// <summary>A control or Unicode format character was found in raw URI text or in a decoded field.</summary>
    ControlCharacter,
    /// <summary>The URI does not start with the tsubasa-sharp:// scheme (ASCII case-insensitive).</summary>
    InvalidScheme,
    /// <summary>The authority is neither v1 nor a recognisable version token.</summary>
    InvalidAuthority,
    /// <summary>The authority names a version other than 1.</summary>
    UnsupportedVersion,
    /// <summary>The path is not exactly /share.</summary>
    InvalidPath,
    /// <summary>The URI contains a fragment, which is not part of the format.</summary>
    FragmentNotAllowed,
    /// <summary>No query string follows /share.</summary>
    MissingQuery,
    /// <summary>A query segment is empty, has no '=', or has an empty key.</summary>
    InvalidQuery,
    /// <summary>A query key is not one of the documented field names.</summary>
    UnknownParameter,
    /// <summary>A query key occurs more than once, including the optional env key.</summary>
    DuplicateParameter,
    /// <summary>A required query key is absent.</summary>
    MissingParameter,
    /// <summary>A value contains '%' not followed by two hexadecimal digits.</summary>
    InvalidPercentEncoding,
    /// <summary>A value contains a raw character that must be percent-encoded, or text contains a disallowed character.</summary>
    InvalidCharacter,
    /// <summary>The percent-decoded bytes of a value are not valid UTF-8.</summary>
    InvalidUtf8,
    /// <summary>The host is not a valid canonical IPv4 address, IPv6 literal, or DNS/IDNA hostname.</summary>
    InvalidHost,
    /// <summary>The port is not a canonical integer in 1..65535.</summary>
    InvalidPort,
    /// <summary>The profile name is empty, untrimmed, too long, or not valid Unicode text.</summary>
    InvalidName,
    /// <summary>The password environment variable name does not match [A-Z][A-Z0-9_]{0,127}.</summary>
    InvalidEnvironmentVariable,
    /// <summary>The FEC generation is not a canonical integer in 1..256.</summary>
    InvalidFecGeneration,
    /// <summary>The FEC repair count is out of range or incompatible with enabled HARQ.</summary>
    InvalidFecRepairs,
    /// <summary>The harq value is not exactly true or false.</summary>
    InvalidHarq,
    /// <summary>The reorder value is not exactly true or false.</summary>
    InvalidReorder,
    /// <summary>The obfsPrefix value is not one of off, tls, or random.</summary>
    InvalidObfsPrefix,
    /// <summary>The carrier value is not one of auto, udp, or fake-tcp.</summary>
    InvalidCarrier,
    /// <summary>The password is null or is not valid UTF-16 text.</summary>
    InvalidPassword,
    /// <summary>The password has fewer than 32 UTF-8 bytes.</summary>
    PasswordTooShort,
    /// <summary>The password has more than 1024 UTF-8 bytes.</summary>
    PasswordTooLong,
    /// <summary>The lookName is not a valid QUIC look DNS name or is combined with an incompatible setting.</summary>
    InvalidLookName,
    /// <summary>The upstreamStreams value is not exactly true or false.</summary>
    InvalidUpstreamStreams,
}

/// <summary>
/// Typed failure for share URI and share profile validation. Messages are built only from fixed text and
/// known field names, so they never contain password material or raw caller input.
/// </summary>
public sealed class ShareUriException : FormatException
{
    internal ShareUriException(ShareUriError error, string? parameter = null, string? detail = null)
        : base(BuildMessage(error, parameter, detail))
    {
        if (error == ShareUriError.None)
        {
            throw new ArgumentOutOfRangeException(nameof(error));
        }

        Error = error;
        Parameter = parameter;
    }

    /// <summary>Stable error code.</summary>
    public ShareUriError Error { get; }

    /// <summary>Share field name related to the failure, or null when no single field applies.</summary>
    public string? Parameter { get; }

    internal static string BuildMessage(ShareUriError error, string? parameter, string? detail)
    {
        string message = error switch
        {
            ShareUriError.MissingInput => "Share URI text is empty.",
            ShareUriError.TooLong => $"Share URI text exceeds the maximum length of {ShareUriCodec.MaxUriLength} characters.",
            ShareUriError.ControlCharacter => parameter is null
                ? "Share input contains a control or format character."
                : $"Share field '{parameter}' contains a control or format character.",
            ShareUriError.InvalidScheme => "Share URI must use the tsubasa-sharp:// scheme.",
            ShareUriError.InvalidAuthority => "Share URI authority must be v1.",
            ShareUriError.UnsupportedVersion => "Share URI version is not supported; this build supports version 1 only.",
            ShareUriError.InvalidPath => "Share URI path must be /share.",
            ShareUriError.FragmentNotAllowed => "Share URI fragments are not allowed.",
            ShareUriError.MissingQuery => "Share URI is missing its query string.",
            ShareUriError.InvalidQuery => "Share URI query string is malformed.",
            ShareUriError.UnknownParameter => "Share URI contains an unknown query parameter.",
            ShareUriError.DuplicateParameter => $"Share URI query parameter '{parameter}' appears more than once.",
            ShareUriError.MissingParameter => $"Share URI is missing required field '{parameter}'.",
            ShareUriError.InvalidPercentEncoding => $"Share URI field '{parameter}' contains an invalid percent-encoding.",
            ShareUriError.InvalidCharacter => parameter is null
                ? "Share URI contains an invalid character."
                : $"Share URI field '{parameter}' contains a character that must be percent-encoded.",
            ShareUriError.InvalidUtf8 => $"Share URI field '{parameter}' is not valid UTF-8.",
            ShareUriError.InvalidHost => "Share field 'host' must be a canonical IPv4 address, an IPv6 literal, or a valid DNS/IDNA hostname without a trailing dot.",
            ShareUriError.InvalidPort => "Share field 'port' must be a canonical integer in 1..65535.",
            ShareUriError.InvalidName => "Share field 'name' must be non-empty, trimmed, at most 64 UTF-16 code units, and valid Unicode text.",
            ShareUriError.InvalidEnvironmentVariable => "Share field 'env' must match [A-Z][A-Z0-9_]{0,127}.",
            ShareUriError.InvalidFecGeneration => "Share field 'fecGeneration' must be a canonical integer in 1..256.",
            ShareUriError.InvalidFecRepairs => "Share field 'fecRepairs' must be a canonical integer in 0..256.",
            ShareUriError.InvalidHarq => "Share field 'harq' must be true or false.",
            ShareUriError.InvalidReorder => "Share field 'reorder' must be true or false.",
            ShareUriError.InvalidObfsPrefix => "Share field 'obfsPrefix' must be off, tls, or random.",
            ShareUriError.InvalidCarrier => "Share field 'carrier' must be auto, udp, or fake-tcp.",
            ShareUriError.InvalidPassword => "Share field 'secret' is not a valid password string.",
            ShareUriError.PasswordTooShort => "Share field 'secret' must be at least 32 UTF-8 bytes.",
            ShareUriError.PasswordTooLong => "Share field 'secret' must be at most 1024 UTF-8 bytes.",
            ShareUriError.InvalidLookName => "Share field 'lookName' must be a valid QUIC look DNS name, used only with obfsPrefix off and a non-fake-TCP carrier.",
            ShareUriError.InvalidUpstreamStreams => "Share field 'upstreamStreams' must be true or false.",
            _ => "Share input is invalid.",
        };

        return string.IsNullOrEmpty(detail) ? message : message + " " + detail;
    }
}
