using System.Globalization;

namespace TsubasaSharp.Rollout;

/// <summary>
/// A strict Semantic Versioning 2.0.0 version. Ordering, equality and hashing follow SemVer precedence,
/// so build metadata is preserved by <see cref="ToString"/> but ignored for comparison.
/// </summary>
public readonly struct SemanticVersion : IComparable<SemanticVersion>, IEquatable<SemanticVersion>
{
    private readonly string? _prerelease;
    private readonly string? _buildMetadata;

    public SemanticVersion(int major, int minor, int patch, string? prerelease = null, string? buildMetadata = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(major);
        ArgumentOutOfRangeException.ThrowIfNegative(minor);
        ArgumentOutOfRangeException.ThrowIfNegative(patch);
        if (prerelease is not null && !IsValidPrerelease(prerelease))
        {
            throw new ArgumentException("The value is not a valid SemVer prerelease string.", nameof(prerelease));
        }

        if (buildMetadata is not null && !IsValidBuildMetadata(buildMetadata))
        {
            throw new ArgumentException("The value is not a valid SemVer build metadata string.", nameof(buildMetadata));
        }

        Major = major;
        Minor = minor;
        Patch = patch;
        _prerelease = prerelease;
        _buildMetadata = buildMetadata;
    }

    public int Major { get; }

    public int Minor { get; }

    public int Patch { get; }

    public string Prerelease => _prerelease ?? string.Empty;

    public string BuildMetadata => _buildMetadata ?? string.Empty;

    public bool IsPrerelease => _prerelease is not null;

    /// <summary>Parses a strict SemVer 2.0.0 string. Leading zeros, a leading 'v' and partial versions are rejected.</summary>
    public static bool TryParse(string? text, out SemanticVersion version)
    {
        version = default;
        if (string.IsNullOrEmpty(text) || text.Length > 128)
        {
            return false;
        }

        var core = text.AsSpan();
        string? build = null;
        var plus = core.IndexOf('+');
        if (plus >= 0)
        {
            build = core[(plus + 1)..].ToString();
            core = core[..plus];
            if (!IsValidBuildMetadata(build))
            {
                return false;
            }
        }

        string? prerelease = null;
        var dash = core.IndexOf('-');
        if (dash >= 0)
        {
            prerelease = core[(dash + 1)..].ToString();
            core = core[..dash];
            if (!IsValidPrerelease(prerelease))
            {
                return false;
            }
        }

        var parts = core.ToString().Split('.');
        if (parts.Length != 3 ||
            !TryParseCoreNumber(parts[0], out var major) ||
            !TryParseCoreNumber(parts[1], out var minor) ||
            !TryParseCoreNumber(parts[2], out var patch))
        {
            return false;
        }

        version = new SemanticVersion(major, minor, patch, prerelease, build);
        return true;
    }

    /// <summary>Parses a strict SemVer 2.0.0 string or throws <see cref="FormatException"/>.</summary>
    public static SemanticVersion Parse(string? text)
    {
        if (!TryParse(text, out var version))
        {
            throw new FormatException("The value is not a valid Semantic Versioning 2.0.0 version.");
        }

        return version;
    }

    public int CompareTo(SemanticVersion other)
    {
        var result = Major.CompareTo(other.Major);
        if (result != 0)
        {
            return result;
        }

        result = Minor.CompareTo(other.Minor);
        if (result != 0)
        {
            return result;
        }

        result = Patch.CompareTo(other.Patch);
        if (result != 0)
        {
            return result;
        }

        return ComparePrerelease(_prerelease, other._prerelease);
    }

    public bool Equals(SemanticVersion other) => CompareTo(other) == 0;

    public override bool Equals(object? obj) => obj is SemanticVersion other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Major);
        hash.Add(Minor);
        hash.Add(Patch);
        hash.Add(_prerelease, StringComparer.Ordinal);
        return hash.ToHashCode();
    }

    public override string ToString()
    {
        var text = string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}");
        if (_prerelease is not null)
        {
            text += "-" + _prerelease;
        }

        if (_buildMetadata is not null)
        {
            text += "+" + _buildMetadata;
        }

        return text;
    }

    public static bool operator ==(SemanticVersion left, SemanticVersion right) => left.Equals(right);

    public static bool operator !=(SemanticVersion left, SemanticVersion right) => !left.Equals(right);

    public static bool operator <(SemanticVersion left, SemanticVersion right) => left.CompareTo(right) < 0;

    public static bool operator >(SemanticVersion left, SemanticVersion right) => left.CompareTo(right) > 0;

    public static bool operator <=(SemanticVersion left, SemanticVersion right) => left.CompareTo(right) <= 0;

    public static bool operator >=(SemanticVersion left, SemanticVersion right) => left.CompareTo(right) >= 0;

    private static int ComparePrerelease(string? left, string? right)
    {
        if (left is null)
        {
            return right is null ? 0 : 1;
        }

        if (right is null)
        {
            return -1;
        }

        var leftParts = left.Split('.');
        var rightParts = right.Split('.');
        var count = Math.Min(leftParts.Length, rightParts.Length);
        for (var i = 0; i < count; i++)
        {
            var a = leftParts[i];
            var b = rightParts[i];
            var aNumeric = IsNumericIdentifier(a);
            var bNumeric = IsNumericIdentifier(b);
            if (aNumeric && bNumeric)
            {
                var byLength = a.Length.CompareTo(b.Length);
                if (byLength != 0)
                {
                    return byLength;
                }

                var byValue = string.CompareOrdinal(a, b);
                if (byValue != 0)
                {
                    return byValue;
                }
            }
            else if (aNumeric != bNumeric)
            {
                return aNumeric ? -1 : 1;
            }
            else
            {
                var byValue = string.CompareOrdinal(a, b);
                if (byValue != 0)
                {
                    return byValue;
                }
            }
        }

        return leftParts.Length.CompareTo(rightParts.Length);
    }

    private static bool TryParseCoreNumber(ReadOnlySpan<char> text, out int value)
    {
        value = 0;
        if (text.IsEmpty || (text.Length > 1 && text[0] == '0'))
        {
            return false;
        }

        foreach (var c in text)
        {
            if (!char.IsAsciiDigit(c))
            {
                return false;
            }
        }

        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static bool IsValidPrerelease(string value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        foreach (var identifier in value.Split('.'))
        {
            if (identifier.Length == 0)
            {
                return false;
            }

            if (IsNumericIdentifier(identifier) && identifier.Length > 1 && identifier[0] == '0')
            {
                return false;
            }

            foreach (var c in identifier)
            {
                if (!char.IsAsciiLetterOrDigit(c) && c != '-')
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool IsValidBuildMetadata(string value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        foreach (var identifier in value.Split('.'))
        {
            if (identifier.Length == 0)
            {
                return false;
            }

            foreach (var c in identifier)
            {
                if (!char.IsAsciiLetterOrDigit(c) && c != '-')
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool IsNumericIdentifier(string value)
    {
        foreach (var c in value)
        {
            if (!char.IsAsciiDigit(c))
            {
                return false;
            }
        }

        return value.Length > 0;
    }
}
