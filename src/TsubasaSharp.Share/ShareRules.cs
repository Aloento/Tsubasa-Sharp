using System.Globalization;
using System.Text;
using TsubasaSharp.Carrier;
using TsubasaSharp.Client.Core;

namespace TsubasaSharp.Share;

internal static class ShareRules
{
    internal static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static bool ContainsControlOrFormat(string value)
    {
        foreach (char c in value)
        {
            if (char.IsControl(c) || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format)
            {
                return true;
            }
        }

        return false;
    }

    public static bool TryGetStrictUtf8ByteCount(string value, out int byteCount)
    {
        try
        {
            byteCount = StrictUtf8.GetByteCount(value);
            return true;
        }
        catch (EncoderFallbackException)
        {
            byteCount = 0;
            return false;
        }
    }

    public static ShareUriError ValidateName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > ShareProfile.MaxNameLength || name != name.Trim())
        {
            return ShareUriError.InvalidName;
        }

        if (!TryGetStrictUtf8ByteCount(name, out _))
        {
            return ShareUriError.InvalidName;
        }

        return ContainsControlOrFormat(name) ? ShareUriError.ControlCharacter : ShareUriError.None;
    }

    public static bool IsValidEnvironmentVariable(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > ShareProfile.MaxEnvironmentVariableLength || value[0] is < 'A' or > 'Z')
        {
            return false;
        }

        for (int i = 1; i < value.Length; i++)
        {
            char c = value[i];
            if (c is not ((>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Parses canonical decimal text: digits only, no sign, no leading zeros except the value 0.</summary>
    public static bool TryParseCanonicalInt(string? text, int min, int max, out int value)
    {
        value = 0;
        if (string.IsNullOrEmpty(text) || text.Length > 10)
        {
            return false;
        }

        if (text.Length > 1 && text[0] == '0')
        {
            return false;
        }

        foreach (char c in text)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) || parsed < min || parsed > max)
        {
            return false;
        }

        value = parsed;
        return true;
    }

    public static ShareUriError ValidatePassword(string? password)
    {
        if (password is null)
        {
            return ShareUriError.InvalidPassword;
        }

        if (!TryGetStrictUtf8ByteCount(password, out int byteCount))
        {
            return ShareUriError.InvalidPassword;
        }

        if (byteCount < ShareProfile.MinPasswordBytes)
        {
            return ShareUriError.PasswordTooShort;
        }

        if (byteCount > ShareProfile.MaxPasswordBytes)
        {
            return ShareUriError.PasswordTooLong;
        }

        return ContainsControlOrFormat(password) ? ShareUriError.ControlCharacter : ShareUriError.None;
    }

    public static string ToText(ObfsPrefix value) => value switch
    {
        ObfsPrefix.Off => "off",
        ObfsPrefix.Tls => "tls",
        ObfsPrefix.Random => "random",
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    public static string CarrierToText(CarrierSelectionMode value) => value switch
    {
        CarrierSelectionMode.Auto => "auto",
        CarrierSelectionMode.Udp => "udp",
        CarrierSelectionMode.FakeTcp => "fake-tcp",
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    public static bool TryParseCarrier(string? text, out CarrierSelectionMode value)
    {
        switch (text)
        {
            case "auto":
                value = CarrierSelectionMode.Auto;
                return true;
            case "udp":
                value = CarrierSelectionMode.Udp;
                return true;
            case "fake-tcp":
                value = CarrierSelectionMode.FakeTcp;
                return true;
            default:
                value = CarrierSelectionMode.Auto;
                return false;
        }
    }

    public static bool TryParseObfsPrefix(string? text, out ObfsPrefix value)
    {
        switch (text)
        {
            case "off":
                value = ObfsPrefix.Off;
                return true;
            case "tls":
                value = ObfsPrefix.Tls;
                return true;
            case "random":
                value = ObfsPrefix.Random;
                return true;
            default:
                value = default;
                return false;
        }
    }
}
