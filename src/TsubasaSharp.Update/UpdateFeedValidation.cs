using System.Globalization;
using System.Text;

namespace TsubasaSharp.Update;

/// <summary>Field validators matching scripts/release/release_schema.py for tsubasa.update-feed v1.</summary>
internal static class UpdateFeedValidation
{
    public static bool IsLowerAlphaNumeric(char c) => (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');
    public static bool IsAlphaNumeric(char c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9');

    public static bool IsValidChannel(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 32 || !IsLowerAlphaNumeric(value[0])) return false;
        for (int i = 1; i < value.Length; i++)
        {
            char c = value[i];
            if (!IsLowerAlphaNumeric(c) && c != '-') return false;
        }
        return true;
    }

    public static bool IsValidCommit(string? value)
    {
        if (value is null || value.Length < 7 || value.Length > 40) return false;
        foreach (char c in value)
        {
            if (!char.IsAsciiDigit(c) && c is not (>= 'a' and <= 'f')) return false;
        }
        return true;
    }

    public static bool IsValidKeyId(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 64 || !IsAlphaNumeric(value[0])) return false;
        for (int i = 1; i < value.Length; i++)
        {
            char c = value[i];
            if (!IsAlphaNumeric(c) && c is not ('.' or '_' or ':' or '-')) return false;
        }
        return true;
    }

    public static bool IsValidSha256(string? value)
    {
        if (value is null || value.Length != 64) return false;
        foreach (char c in value)
        {
            if (!char.IsAsciiDigit(c) && c is not (>= 'a' and <= 'f')) return false;
        }
        return true;
    }

    public static bool IsValidRuntimeIdentifier(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 64) return false;
        if (!IsLowerAlphaNumeric(value[0]) || !IsLowerAlphaNumeric(value[^1])) return false;
        for (int i = 1; i < value.Length - 1; i++)
        {
            char c = value[i];
            if (!IsLowerAlphaNumeric(c) && c != '.' && c != '-') return false;
        }
        return true;
    }

    public static bool IsValidAbi(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 32 || !IsLowerAlphaNumeric(value[0])) return false;
        for (int i = 1; i < value.Length; i++)
        {
            char c = value[i];
            if (!IsLowerAlphaNumeric(c) && c != '_' && c != '-') return false;
        }
        return true;
    }

    public static bool IsValidRelativePath(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > UpdateLimits.MaxRelativePathLength) return false;
        if (value[0] == '/' || value[^1] == '/') return false;
        foreach (char c in value)
        {
            // Percent-encoding, query strings and fragments can make a relative-looking name resolve to a
            // different URL semantics after Uri normalization. Feed file names are literal plain names only.
            if (c == '\\' || c == ':' || c == '%' || c == '?' || c == '#' || c < 0x20 || c == 0x7F) return false;
        }

        foreach (string segment in value.Split('/'))
        {
            if (segment.Length == 0 || segment == "." || segment == "..") return false;
            if (segment[^1] == ' ' || segment[^1] == '.') return false;
            int dot = segment.IndexOf('.');
            string baseName = dot >= 0 ? segment[..dot] : segment;
            if (IsReservedWindowsDeviceName(baseName)) return false;
        }
        return true;
    }

    public static bool IsReservedWindowsDeviceName(string baseName)
    {
        if (baseName.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            baseName.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            baseName.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            baseName.Equals("NUL", StringComparison.OrdinalIgnoreCase))
            return true;
        if (baseName.Length == 4 && (baseName.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || baseName.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)))
            return baseName[3] is >= '1' and <= '9';
        return false;
    }

    public static bool IsValidReleaseNotes(string? value)
    {
        if (value is null) return false;
        int count = 0;
        foreach (Rune rune in value.EnumerateRunes())
        {
            int codePoint = rune.Value;
            if (codePoint < 0x20 && rune.Value is not ('\n' or '\r' or '\t')) return false;
            if (codePoint is >= 0x7F and <= 0x9F) return false;
            if (++count > UpdateLimits.MaxReleaseNotes) return false;
        }
        return true;
    }

    /// <summary>Parses the exact UTC timestamp form accepted by the feed schema (Z or +00:00, 1-7 fractional digits).</summary>
    public static bool TryParseUtcTimestamp(string? value, out DateTimeOffset timestamp)
    {
        timestamp = default;
        if (value is null || value.Length < 20) return false;
        if (value[4] != '-' || value[7] != '-' || value[10] != 'T' || value[13] != ':' || value[16] != ':') return false;
        if (!TryParseFixedDigits(value, 0, 4, out int year) ||
            !TryParseFixedDigits(value, 5, 2, out int month) ||
            !TryParseFixedDigits(value, 8, 2, out int day) ||
            !TryParseFixedDigits(value, 11, 2, out int hour) ||
            !TryParseFixedDigits(value, 14, 2, out int minute) ||
            !TryParseFixedDigits(value, 17, 2, out int second))
            return false;

        int index = 19;
        long fractionalTicks = 0;
        if (index < value.Length && value[index] == '.')
        {
            index++;
            int start = index;
            int fraction = 0;
            while (index < value.Length && char.IsAsciiDigit(value[index]))
            {
                if (index - start >= 7) return false;
                fraction = fraction * 10 + (value[index] - '0');
                index++;
            }
            int digits = index - start;
            if (digits == 0) return false;
            for (; digits < 7; digits++) fraction *= 10;
            fractionalTicks = fraction;
        }

        bool suffixOk;
        if (index == value.Length - 1 && value[index] == 'Z')
        {
            suffixOk = true;
        }
        else if (index == value.Length - 6 && value[index] == '+' && value[index + 1] == '0' && value[index + 2] == '0' && value[index + 3] == ':' && value[index + 4] == '0' && value[index + 5] == '0')
        {
            suffixOk = true;
        }
        else
        {
            suffixOk = false;
        }
        if (!suffixOk) return false;

        try
        {
            timestamp = new DateTimeOffset(year, month, day, hour, minute, second, TimeSpan.Zero).AddTicks(fractionalTicks);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            timestamp = default;
            return false;
        }
    }

    private static bool TryParseFixedDigits(string value, int start, int length, out int number)
    {
        number = 0;
        for (int i = start; i < start + length; i++)
        {
            char c = value[i];
            if (!char.IsAsciiDigit(c)) return false;
            number = number * 10 + (c - '0');
        }
        return true;
    }
}
