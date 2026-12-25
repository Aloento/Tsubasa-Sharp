using System.Globalization;

namespace TsubasaSharp.Update;

/// <summary>
/// Small strict Semantic Versioning 2.0.0 value used by the update feed. Build metadata is ignored for
/// precedence and equality; prerelease identifiers are compared using the SemVer 2.0.0 rules.
/// </summary>
public readonly struct UpdateSemanticVersion : IComparable<UpdateSemanticVersion>, IEquatable<UpdateSemanticVersion>, IComparable
{
    private readonly string? _prerelease;
    private readonly string? _buildMetadata;

    public UpdateSemanticVersion(int major, int minor, int patch, string? prerelease = null, string? buildMetadata = null)
    {
        if (major < 0) throw new ArgumentOutOfRangeException(nameof(major));
        if (minor < 0) throw new ArgumentOutOfRangeException(nameof(minor));
        if (patch < 0) throw new ArgumentOutOfRangeException(nameof(patch));

        string pre = prerelease ?? string.Empty;
        string build = buildMetadata ?? string.Empty;
        if (pre.Length != 0 && !IsValidPrerelease(pre))
            throw new ArgumentException("The prerelease identifier is not valid SemVer.", nameof(prerelease));
        if (build.Length != 0 && !IsValidBuildMetadata(build))
            throw new ArgumentException("The build metadata is not valid SemVer.", nameof(buildMetadata));

        if (major > int.MaxValue || minor > int.MaxValue || patch > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(major));

        Major = major;
        Minor = minor;
        Patch = patch;
        _prerelease = pre;
        _buildMetadata = build;

        if (ToString().Length > UpdateLimits.MaxVersionLength)
            throw new ArgumentException("The semantic version exceeds 64 characters.", nameof(prerelease));
    }

    public int Major { get; }
    public int Minor { get; }
    public int Patch { get; }
    public string Prerelease => _prerelease ?? string.Empty;
    public string BuildMetadata => _buildMetadata ?? string.Empty;
    public bool IsPrerelease => Prerelease.Length != 0;

    public static UpdateSemanticVersion Parse(string value)
    {
        if (!TryParse(value, out var version))
            throw new FormatException("The value is not a valid semantic version.");
        return version;
    }

    public static bool TryParse(string? value, out UpdateSemanticVersion version)
    {
        version = default;
        if (string.IsNullOrEmpty(value) || value.Length > UpdateLimits.MaxVersionLength)
            return false;

        string main = value;
        string? build = null;
        int plus = value.IndexOf('+');
        if (plus >= 0)
        {
            if (value.IndexOf('+', plus + 1) >= 0) return false;
            build = value[(plus + 1)..];
            if (!IsValidBuildMetadata(build)) return false;
            main = value[..plus];
        }

        string? prerelease = null;
        int dash = main.IndexOf('-');
        if (dash >= 0)
        {
            prerelease = main[(dash + 1)..];
            if (!IsValidPrerelease(prerelease)) return false;
            main = main[..dash];
        }

        string[] parts = main.Split('.');
        if (parts.Length != 3) return false;
        if (!TryParseNumeric(parts[0], out int major) ||
            !TryParseNumeric(parts[1], out int minor) ||
            !TryParseNumeric(parts[2], out int patch))
            return false;

        try
        {
            version = new UpdateSemanticVersion(major, minor, patch, prerelease, build);
            return true;
        }
        catch (ArgumentException)
        {
            version = default;
            return false;
        }
    }

    public int CompareTo(UpdateSemanticVersion other)
    {
        int result = Major.CompareTo(other.Major);
        if (result != 0) return result;
        result = Minor.CompareTo(other.Minor);
        if (result != 0) return result;
        result = Patch.CompareTo(other.Patch);
        if (result != 0) return result;

        bool thisPre = IsPrerelease;
        bool otherPre = other.IsPrerelease;
        if (!thisPre && !otherPre) return 0;
        if (!thisPre) return 1;
        if (!otherPre) return -1;

        string[] left = Prerelease.Split('.');
        string[] right = other.Prerelease.Split('.');
        int count = Math.Min(left.Length, right.Length);
        for (int i = 0; i < count; i++)
        {
            string a = left[i];
            string b = right[i];
            bool aNumeric = IsAllDigits(a);
            bool bNumeric = IsAllDigits(b);
            if (aNumeric && bNumeric)
            {
                result = CompareNumericIdentifiers(a, b);
                if (result != 0) return result;
            }
            else if (aNumeric)
            {
                return -1;
            }
            else if (bNumeric)
            {
                return 1;
            }
            else
            {
                result = string.CompareOrdinal(a, b);
                if (result != 0) return result;
            }
        }
        return left.Length.CompareTo(right.Length);
    }

    public int CompareTo(object? obj)
    {
        if (obj is null) return 1;
        if (obj is UpdateSemanticVersion other) return CompareTo(other);
        throw new ArgumentException("The object is not an UpdateSemanticVersion.", nameof(obj));
    }

    public bool Equals(UpdateSemanticVersion other) => CompareTo(other) == 0;
    public override bool Equals(object? obj) => obj is UpdateSemanticVersion other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(Major, Minor, Patch, Prerelease);
    public override string ToString()
    {
        string value = string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}");
        if (IsPrerelease) value += "-" + Prerelease;
        if (BuildMetadata.Length != 0) value += "+" + BuildMetadata;
        return value;
    }

    public static bool operator ==(UpdateSemanticVersion left, UpdateSemanticVersion right) => left.CompareTo(right) == 0;
    public static bool operator !=(UpdateSemanticVersion left, UpdateSemanticVersion right) => left.CompareTo(right) != 0;
    public static bool operator <(UpdateSemanticVersion left, UpdateSemanticVersion right) => left.CompareTo(right) < 0;
    public static bool operator >(UpdateSemanticVersion left, UpdateSemanticVersion right) => left.CompareTo(right) > 0;
    public static bool operator <=(UpdateSemanticVersion left, UpdateSemanticVersion right) => left.CompareTo(right) <= 0;
    public static bool operator >=(UpdateSemanticVersion left, UpdateSemanticVersion right) => left.CompareTo(right) >= 0;

    private static bool TryParseNumeric(string value, out int number)
    {
        number = 0;
        if (value.Length == 0) return false;
        for (int i = 0; i < value.Length; i++)
        {
            if (!char.IsAsciiDigit(value[i])) return false;
        }
        if (value.Length > 1 && value[0] == '0') return false;
        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number >= 0;
    }

    private static bool IsAllDigits(string value)
    {
        if (value.Length == 0) return false;
        foreach (char c in value)
        {
            if (!char.IsAsciiDigit(c)) return false;
        }
        return true;
    }

    private static int CompareNumericIdentifiers(string left, string right)
    {
        int leftStart = 0;
        int rightStart = 0;
        while (leftStart < left.Length && left[leftStart] == '0') leftStart++;
        while (rightStart < right.Length && right[rightStart] == '0') rightStart++;
        int leftLength = left.Length - leftStart;
        int rightLength = right.Length - rightStart;
        if (leftLength != rightLength) return leftLength.CompareTo(rightLength);
        return string.CompareOrdinal(left, leftStart, right, rightStart, leftLength);
    }

    private static bool IsValidPrerelease(string value)
    {
        if (value.Length == 0) return false;
        foreach (string identifier in value.Split('.'))
        {
            if (identifier.Length == 0) return false;
            bool allDigits = true;
            foreach (char c in identifier)
            {
                if (!IsIdentifierChar(c)) return false;
                if (!char.IsAsciiDigit(c)) allDigits = false;
            }
            if (allDigits && identifier.Length > 1 && identifier[0] == '0') return false;
        }
        return true;
    }

    private static bool IsValidBuildMetadata(string value)
    {
        if (value.Length == 0) return false;
        foreach (string identifier in value.Split('.'))
        {
            if (identifier.Length == 0) return false;
            foreach (char c in identifier)
            {
                if (!IsIdentifierChar(c)) return false;
            }
        }
        return true;
    }

    private static bool IsIdentifierChar(char c) =>
        char.IsAsciiLetterOrDigit(c) || c == '-';
}
