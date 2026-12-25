using System.Globalization;
using System.Text;

namespace TsubasaSharp.Dns;

/// <summary>
/// DNS presentation-name helpers. Names are ASCII labels joined by dots with one optional
/// trailing dot; label bytes outside printable ASCII (and dot/backslash) are escaped as
/// \DDD, which is also understood on input. Comparison/normalization is ASCII
/// case-insensitive and always yields a single trailing dot.
/// </summary>
public static class DnsName
{
    public const int MaxWireLength = 255;
    public const int MaxLabelLength = 63;
    private const int MaxNameLength = 253;

    /// <summary>Parses a presentation name into raw label byte arrays. Throws <see cref="DnsFormatException"/> if invalid.</summary>
    public static byte[][] Parse(string? name)
    {
        if (!TryParse(name, out byte[][]? labels))
            throw new DnsFormatException(DnsFormatError.InvalidName, "The DNS name is not valid: '" + name + "'.");
        return labels;
    }

    public static bool TryParse(string? name, out byte[][] labels)
    {
        labels = [];
        if (name is null)
            return false;
        if (name.Length == 0 || name == ".")
            return name.Length == 1;
        if (name[^1] == '.')
            name = name[..^1];
        if (name.Length == 0 || name.Length > MaxNameLength)
            return false;

        var parsed = new List<byte[]>(4);
        int wireLength = 1;
        int index = 0;
        while (index < name.Length)
        {
            var current = new List<byte>();
            int labelStart = index;
            while (index < name.Length && name[index] != '.')
            {
                char c = name[index];
                if (c == '\\')
                {
                    if (index + 1 >= name.Length)
                        return false;
                    if (index + 3 < name.Length && IsDigit(name[index + 1]) && IsDigit(name[index + 2]) && IsDigit(name[index + 3]))
                    {
                        int value = (name[index + 1] - '0') * 100 + (name[index + 2] - '0') * 10 + (name[index + 3] - '0');
                        if (value > 255)
                            return false;
                        current.Add((byte)value);
                        index += 4;
                    }
                    else
                    {
                        char escaped = name[index + 1];
                        if (escaped > 0x7F)
                            return false;
                        current.Add((byte)escaped);
                        index += 2;
                    }
                    continue;
                }
                if (c <= 0x20 || c >= 0x7F)
                    return false;
                current.Add((byte)c);
                index++;
            }
            if (current.Count == 0 || current.Count > MaxLabelLength)
                return false;
            wireLength += current.Count + 1;
            if (wireLength > MaxWireLength)
                return false;
            parsed.Add(current.ToArray());
            if (index < name.Length)
            {
                index++; // skip '.'
                if (index == name.Length)
                    return false; // an empty label (double trailing dot)
            }
        }
        labels = parsed.ToArray();
        return labels.Length > 0;
    }

    private static bool IsDigit(char c) => c is >= '0' and <= '9';

    /// <summary>Formats raw labels as a presentation name; the root is "." and other names end with a dot.</summary>
    public static string Format(IReadOnlyList<byte[]> labels)
    {
        ArgumentNullException.ThrowIfNull(labels);
        if (labels.Count == 0)
            return ".";
        var builder = new StringBuilder();
        for (int i = 0; i < labels.Count; i++)
        {
            if (i > 0)
                builder.Append('.');
            builder.Append(EscapeLabel(labels[i]));
        }
        builder.Append('.');
        return builder.ToString();
    }

    /// <summary>Escapes one label. With <paramref name="lowercase"/> ASCII letters are folded for canonical keys.</summary>
    public static string EscapeLabel(ReadOnlySpan<byte> label, bool lowercase = false)
    {
        var builder = new StringBuilder(label.Length);
        foreach (byte b in label)
        {
            if (b == '.')
                builder.Append("\\.");
            else if (b == '\\')
                builder.Append("\\\\");
            else if (b <= 0x20 || b >= 0x7F)
                builder.Append('\\').Append(((int)b).ToString("D3", CultureInfo.InvariantCulture));
            else if (lowercase && b is >= (byte)'A' and <= (byte)'Z')
                builder.Append((char)(b + 32));
            else
                builder.Append((char)b);
        }
        return builder.ToString();
    }

    /// <summary>True when the string is a well-formed presentation name or the root ".".</summary>
    public static bool IsValid(string? name) => TryParse(name, out _);

    /// <summary>ASCII-lowercases the name and appends a trailing dot (root becomes "."). Throws on invalid input.</summary>
    public static string Normalize(string? name)
    {
        if (!TryNormalize(name, out string normalized))
            throw new DnsFormatException(DnsFormatError.InvalidName, "The DNS name is not valid: '" + name + "'.");
        return normalized;
    }

    public static bool TryNormalize(string? name, out string normalized)
    {
        normalized = string.Empty;
        if (!TryParse(name, out byte[][]? labels))
            return false;
        if (labels.Length == 0)
        {
            normalized = ".";
            return true;
        }
        normalized = Format(labels, lowercase: true);
        return true;
    }

    /// <summary>Formats parsed labels with ASCII lowercasing and a trailing dot.</summary>
    public static string Format(IReadOnlyList<byte[]> labels, bool lowercase)
    {
        ArgumentNullException.ThrowIfNull(labels);
        if (labels.Count == 0)
            return ".";
        var builder = new StringBuilder();
        for (int i = 0; i < labels.Count; i++)
        {
            if (i > 0)
                builder.Append('.');
            builder.Append(EscapeLabel(labels[i], lowercase));
        }
        builder.Append('.');
        return builder.ToString();
    }

    /// <summary>
    /// Returns true when <paramref name="name"/> equals <paramref name="suffix"/> or is a subdomain
    /// of it. An entry starting with "*." matches exactly one additional label (wildcard semantics);
    /// a leading dot entry matches any subdomain but not the bare suffix. Inputs are normalized
    /// case-insensitively; the root suffix matches every valid name.
    /// </summary>
    public static bool MatchesSuffix(string? name, string? suffix)
    {
        if (!TryNormalize(name, out string candidate) || !TryNormalize(suffix, out string pattern))
            return false;
        if (pattern == ".")
            return true;
        if (pattern.StartsWith("*.", StringComparison.Ordinal))
        {
            string parent = pattern[2..];
            string withoutStar = candidate.TrimEnd('.');
            int dot = withoutStar.IndexOf('.');
            if (dot < 0)
                return false;
            string tail = withoutStar[(dot + 1)..] + ".";
            return string.Equals(tail, parent, StringComparison.Ordinal);
        }
        if (pattern.StartsWith('.'))
        {
            string parent = pattern[1..];
            return candidate.Length > parent.Length && candidate.EndsWith(parent, StringComparison.Ordinal) && candidate[candidate.Length - parent.Length - 1] == '.';
        }
        return string.Equals(candidate, pattern, StringComparison.Ordinal)
            || (candidate.Length > pattern.Length && candidate.EndsWith(pattern, StringComparison.Ordinal) && candidate[candidate.Length - pattern.Length - 1] == '.');
    }
}
