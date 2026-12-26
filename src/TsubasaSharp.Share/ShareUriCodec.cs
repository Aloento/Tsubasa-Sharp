using System.Globalization;
using System.Text;
using TsubasaSharp.Carrier;
using TsubasaSharp.Client.Core;

namespace TsubasaSharp.Share;

/// <summary>
/// Encoder/decoder for the versioned Tsubasa-Sharp share URI:
/// <c>tsubasa-sharp://v1/share?host=...&amp;port=...&amp;name=...&amp;fecGeneration=...&amp;fecRepairs=...&amp;harq=...&amp;reorder=...&amp;obfsPrefix=...&amp;carrier=...&amp;upstreamStreams=...&amp;lookName=...&amp;env=...&amp;secret=...</c>.
/// Values use strict UTF-8 percent-encoding with only RFC 3986 unreserved characters left literal ('+' is
/// never treated as a space). All fields except the optional <c>env</c>, <c>carrier</c>, <c>upstreamStreams</c> and <c>lookName</c> are required; duplicate and unknown
/// parameters, fragments, other paths or versions, and any control/format characters are rejected.
/// The URI embeds the password; see <see cref="SecretWarning"/> and <see cref="EncodeDocument"/>.
/// </summary>
public static class ShareUriCodec
{
    /// <summary>Share URI scheme.</summary>
    public const string Scheme = "tsubasa-sharp";

    /// <summary>Current share format version.</summary>
    public const int CurrentVersion = 1;

    /// <summary>The only accepted path for share URIs.</summary>
    public const string Path = "/share";

    /// <summary>Maximum accepted/emitted share URI length in UTF-16 code units.</summary>
    public const int MaxUriLength = 8192;

    /// <summary>Fixed warning for outputs that carry a share URI, which always embeds the password.</summary>
    public const string SecretWarning =
        "WARNING: This share URI contains a secret password; anyone who obtains it can connect to the server. " +
        "Do not log it, paste it publicly, or include it in bug reports.";

    private const string UriPrefix = Scheme + "://";
    private const string VersionToken = "v1";
    private const string UpperHexDigits = "0123456789ABCDEF";

    private static readonly string[] RequiredParameters =
    [
        "host", "port", "name", "fecGeneration", "fecRepairs", "harq", "reorder", "obfsPrefix", "secret",
    ];

    private static readonly string[] KnownParameters =
    [
        "host", "port", "name", "fecGeneration", "fecRepairs", "harq", "reorder", "obfsPrefix", "carrier", "upstreamStreams", "lookName", "env", "secret",
    ];

    /// <summary>
    /// Encodes a profile to canonical share URI text. The host is normalized first; the other fields are
    /// validated. Throws <see cref="ShareUriException"/> for invalid input; messages never include the password.
    /// The returned text contains the password and must be handled as a secret.
    /// </summary>
    public static string Encode(ShareProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ShareProfile normalized = profile.NormalizeAndValidate();
        return EncodeCore(normalized);
    }

    /// <summary>
    /// Encodes a profile and returns it with an explicit <see cref="ShareUriDocument.ContainsSecret"/> flag
    /// and <see cref="ShareUriDocument.Warning"/> text.
    /// </summary>
    public static ShareUriDocument EncodeDocument(ShareProfile profile)
    {
        return new ShareUriDocument(Encode(profile));
    }

    /// <summary>Decodes and validates share URI text; throws <see cref="ShareUriException"/> on any failure.</summary>
    public static ShareProfile Decode(string uriText)
    {
        if (string.IsNullOrEmpty(uriText))
        {
            throw new ShareUriException(ShareUriError.MissingInput);
        }

        if (uriText.Length > MaxUriLength)
        {
            throw new ShareUriException(ShareUriError.TooLong);
        }

        if (ShareRules.ContainsControlOrFormat(uriText))
        {
            throw new ShareUriException(ShareUriError.ControlCharacter);
        }

        if (!uriText.StartsWith(UriPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new ShareUriException(ShareUriError.InvalidScheme);
        }

        if (uriText.Contains('#'))
        {
            throw new ShareUriException(ShareUriError.FragmentNotAllowed);
        }

        int pathStart = uriText.IndexOf('/', UriPrefix.Length);
        if (pathStart < 0)
        {
            throw new ShareUriException(ShareUriError.InvalidPath);
        }

        string authority = uriText[UriPrefix.Length..pathStart];
        if (!authority.Equals(VersionToken, StringComparison.OrdinalIgnoreCase))
        {
            throw new ShareUriException(IsVersionToken(authority)
                ? ShareUriError.UnsupportedVersion
                : ShareUriError.InvalidAuthority);
        }

        int queryStart = uriText.IndexOf('?', pathStart);
        string path = queryStart < 0 ? uriText[pathStart..] : uriText[pathStart..queryStart];
        if (!string.Equals(path, Path, StringComparison.Ordinal))
        {
            throw new ShareUriException(ShareUriError.InvalidPath);
        }

        if (queryStart < 0)
        {
            throw new ShareUriException(ShareUriError.MissingQuery);
        }

        ReadOnlySpan<char> query = uriText.AsSpan(queryStart + 1);
        if (query.IsEmpty)
        {
            throw new ShareUriException(ShareUriError.MissingQuery);
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        int offset = 0;
        while (true)
        {
            ReadOnlySpan<char> rest = query[offset..];
            int ampersand = rest.IndexOf('&');
            ReadOnlySpan<char> segment = ampersand < 0 ? rest : rest[..ampersand];
            if (segment.IsEmpty)
            {
                throw new ShareUriException(ShareUriError.InvalidQuery);
            }

            int equals = segment.IndexOf('=');
            if (equals <= 0)
            {
                throw new ShareUriException(ShareUriError.InvalidQuery);
            }

            string key = segment[..equals].ToString();
            if (Array.IndexOf(KnownParameters, key) < 0)
            {
                throw new ShareUriException(ShareUriError.UnknownParameter);
            }

            if (values.ContainsKey(key))
            {
                throw new ShareUriException(ShareUriError.DuplicateParameter, key);
            }

            values.Add(key, DecodeValue(segment[(equals + 1)..], key));

            if (ampersand < 0)
            {
                break;
            }

            offset += ampersand + 1;
        }

        foreach (string required in RequiredParameters)
        {
            if (!values.ContainsKey(required))
            {
                throw new ShareUriException(ShareUriError.MissingParameter, required);
            }
        }

        if (!ShareHost.TryNormalize(values["host"], out string host))
        {
            throw new ShareUriException(ShareUriError.InvalidHost, "host");
        }

        if (!ShareRules.TryParseCanonicalInt(values["port"], ShareProfile.MinServerPort, ShareProfile.MaxServerPort, out int port))
        {
            throw new ShareUriException(ShareUriError.InvalidPort, "port");
        }

        ShareUriError nameError = ShareRules.ValidateName(values["name"]);
        if (nameError != ShareUriError.None)
        {
            throw new ShareUriException(nameError, "name");
        }

        if (!ShareRules.TryParseCanonicalInt(values["fecGeneration"], ShareProfile.MinFecGeneration, ShareProfile.MaxFecGeneration, out int fecGeneration))
        {
            throw new ShareUriException(ShareUriError.InvalidFecGeneration, "fecGeneration");
        }

        if (!ShareRules.TryParseCanonicalInt(values["fecRepairs"], ShareProfile.MinFecRepairs, ShareProfile.MaxFecRepairs, out int fecRepairs))
        {
            throw new ShareUriException(ShareUriError.InvalidFecRepairs, "fecRepairs");
        }

        if (!TryParseBool(values["harq"], out bool harq))
        {
            throw new ShareUriException(ShareUriError.InvalidHarq, "harq");
        }

        if (!TryParseBool(values["reorder"], out bool reorder))
        {
            throw new ShareUriException(ShareUriError.InvalidReorder, "reorder");
        }

        if (harq && fecRepairs == 0)
        {
            throw new ShareUriException(ShareUriError.InvalidFecRepairs, "fecRepairs", "harq requires at least one repair.");
        }

        if (!ShareRules.TryParseObfsPrefix(values["obfsPrefix"], out ObfsPrefix obfsPrefix))
        {
            throw new ShareUriException(ShareUriError.InvalidObfsPrefix, "obfsPrefix");
        }

        CarrierSelectionMode carrier = CarrierSelectionMode.Auto;
        if (values.TryGetValue("carrier", out string? carrierText) && !ShareRules.TryParseCarrier(carrierText, out carrier))
        {
            throw new ShareUriException(ShareUriError.InvalidCarrier, "carrier");
        }

        bool upstreamStreams = false;
        if (values.TryGetValue("upstreamStreams", out string? upstreamStreamsText) && !TryParseBool(upstreamStreamsText, out upstreamStreams))
        {
            throw new ShareUriException(ShareUriError.InvalidUpstreamStreams, "upstreamStreams");
        }

        string? lookName = null;
        if (values.TryGetValue("lookName", out string? lookNameText))
        {
            if (!ClientProfile.IsValidLookName(lookNameText))
            {
                throw new ShareUriException(ShareUriError.InvalidLookName, "lookName");
            }

            if (obfsPrefix != ObfsPrefix.Off)
            {
                throw new ShareUriException(ShareUriError.InvalidLookName, "lookName", "lookName cannot be combined with an obfsPrefix other than off.");
            }

            if (carrier == CarrierSelectionMode.FakeTcp)
            {
                throw new ShareUriException(ShareUriError.InvalidLookName, "carrier", "lookName requires the UDP carrier and cannot be combined with fake-tcp.");
            }

            lookName = lookNameText;
        }

        string environmentVariable = ShareProfile.DefaultPasswordEnvironmentVariable;
        if (values.TryGetValue("env", out string? encodedEnvironmentVariable))
        {
            if (!ShareRules.IsValidEnvironmentVariable(encodedEnvironmentVariable))
            {
                throw new ShareUriException(ShareUriError.InvalidEnvironmentVariable, "env");
            }

            environmentVariable = encodedEnvironmentVariable;
        }

        string password = values["secret"];
        ShareUriError passwordError = ShareRules.ValidatePassword(password);
        if (passwordError != ShareUriError.None)
        {
            throw new ShareUriException(passwordError, "secret");
        }

        return new ShareProfile
        {
            Name = values["name"],
            ServerHost = host,
            ServerPort = port,
            FecGeneration = fecGeneration,
            FecRepairs = fecRepairs,
            Harq = harq,
            Reorder = reorder,
            ObfsPrefix = obfsPrefix,
            Carrier = carrier,
            UpstreamStreams = upstreamStreams,
            LookName = lookName,
            PasswordEnvironmentVariable = environmentVariable,
            Password = password,
        };
    }

    /// <summary>Non-throwing decode. On failure <paramref name="profile"/> is null and <paramref name="error"/> is stable.</summary>
    public static bool TryDecode(string? uriText, out ShareProfile? profile, out ShareUriError error)
    {
        try
        {
            profile = Decode(uriText!);
            error = ShareUriError.None;
            return true;
        }
        catch (ShareUriException ex)
        {
            profile = null;
            error = ex.Error;
            return false;
        }
    }

    private static string EncodeCore(ShareProfile profile)
    {
        var builder = new StringBuilder(256);
        builder.Append(UriPrefix).Append(VersionToken).Append(Path);
        builder.Append("?host=").Append(PercentEncode(profile.ServerHost));
        builder.Append("&port=").Append(profile.ServerPort.ToString(CultureInfo.InvariantCulture));
        builder.Append("&name=").Append(PercentEncode(profile.Name));
        builder.Append("&fecGeneration=").Append(profile.FecGeneration.ToString(CultureInfo.InvariantCulture));
        builder.Append("&fecRepairs=").Append(profile.FecRepairs.ToString(CultureInfo.InvariantCulture));
        builder.Append("&harq=").Append(profile.Harq ? "true" : "false");
        builder.Append("&reorder=").Append(profile.Reorder ? "true" : "false");
        builder.Append("&obfsPrefix=").Append(ShareRules.ToText(profile.ObfsPrefix));
        if (profile.Carrier != CarrierSelectionMode.Auto)
            builder.Append("&carrier=").Append(ShareRules.CarrierToText(profile.Carrier));
        if (profile.UpstreamStreams)
            builder.Append("&upstreamStreams=true");
        if (profile.LookName is not null)
            builder.Append("&lookName=").Append(PercentEncode(profile.LookName));
        builder.Append("&env=").Append(PercentEncode(profile.PasswordEnvironmentVariable));
        builder.Append("&secret=").Append(PercentEncode(profile.Password));

        string uri = builder.ToString();
        if (uri.Length > MaxUriLength)
        {
            throw new ShareUriException(ShareUriError.TooLong);
        }

        return uri;
    }

    private static bool IsVersionToken(string authority)
    {
        if (authority.Length < 2 || (authority[0] != 'v' && authority[0] != 'V'))
        {
            return false;
        }

        for (int i = 1; i < authority.Length; i++)
        {
            if (authority[i] is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryParseBool(string text, out bool value)
    {
        switch (text)
        {
            case "true":
                value = true;
                return true;
            case "false":
                value = false;
                return true;
            default:
                value = false;
                return false;
        }
    }

    private static string DecodeValue(ReadOnlySpan<char> raw, string parameter)
    {
        if (raw.IndexOf('%') < 0)
        {
            foreach (char c in raw)
            {
                if (!IsUnreserved(c))
                {
                    throw new ShareUriException(ShareUriError.InvalidCharacter, parameter);
                }
            }

            return raw.ToString();
        }

        byte[] bytes = new byte[raw.Length];
        int count = 0;
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (c == '%')
            {
                if (i + 2 >= raw.Length)
                {
                    throw new ShareUriException(ShareUriError.InvalidPercentEncoding, parameter);
                }

                int high = HexValue(raw[i + 1]);
                int low = HexValue(raw[i + 2]);
                if (high < 0 || low < 0)
                {
                    throw new ShareUriException(ShareUriError.InvalidPercentEncoding, parameter);
                }

                bytes[count++] = (byte)((high << 4) | low);
                i += 2;
            }
            else
            {
                if (!IsUnreserved(c))
                {
                    throw new ShareUriException(ShareUriError.InvalidCharacter, parameter);
                }

                bytes[count++] = (byte)c;
            }
        }

        try
        {
            return ShareRules.StrictUtf8.GetString(bytes, 0, count);
        }
        catch (DecoderFallbackException)
        {
            throw new ShareUriException(ShareUriError.InvalidUtf8, parameter);
        }
    }

    private static string PercentEncode(string value)
    {
        byte[] bytes = ShareRules.StrictUtf8.GetBytes(value);
        bool needsEscaping = false;
        foreach (byte b in bytes)
        {
            if (!IsUnreserved((char)b))
            {
                needsEscaping = true;
                break;
            }
        }

        if (!needsEscaping)
        {
            return value;
        }

        var builder = new StringBuilder(bytes.Length * 3);
        foreach (byte b in bytes)
        {
            char c = (char)b;
            if (IsUnreserved(c))
            {
                builder.Append(c);
            }
            else
            {
                builder.Append('%');
                builder.Append(UpperHexDigits[b >> 4]);
                builder.Append(UpperHexDigits[b & 0x0F]);
            }
        }

        return builder.ToString();
    }

    private static bool IsUnreserved(char c)
    {
        return (c is >= 'A' and <= 'Z')
            || (c is >= 'a' and <= 'z')
            || (c is >= '0' and <= '9')
            || c is '-' or '.' or '_' or '~';
    }

    private static int HexValue(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'A' and <= 'F' => c - 'A' + 10,
        >= 'a' and <= 'f' => c - 'a' + 10,
        _ => -1,
    };
}
