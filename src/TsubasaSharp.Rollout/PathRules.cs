namespace TsubasaSharp.Rollout;

/// <summary>Portable path validation shared by manifest fields and archive extraction.</summary>
internal static class PathRules
{
    public const int MaxRelativePathLength = 512;
    public const int MaxIdentifierLength = 128;

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Validates a canonical, relative, forward-slash file path that is safe on every supported platform.</summary>
    public static bool TryValidateRelativeFilePath(string? path, out string normalized, out string error)
    {
        normalized = string.Empty;
        error = string.Empty;
        if (string.IsNullOrEmpty(path))
        {
            error = "the path is empty";
            return false;
        }

        if (path.Length > MaxRelativePathLength)
        {
            error = "the path is too long";
            return false;
        }

        if (path.Contains('\\'))
        {
            error = "backslash separators are not allowed";
            return false;
        }

        if (path[0] == '/' || path[^1] == '/')
        {
            error = "the path must be relative and must not start or end with a slash";
            return false;
        }

        foreach (var segment in path.Split('/'))
        {
            if (!IsSafeFileSegment(segment, out var segmentError))
            {
                error = segmentError;
                return false;
            }
        }

        normalized = path;
        return true;
    }

    public static bool IsSafeFileSegment(string segment, out string error)
    {
        error = string.Empty;
        if (segment.Length == 0)
        {
            error = "the path contains an empty segment";
            return false;
        }

        if (segment is "." or "..")
        {
            error = "the path contains a traversal segment";
            return false;
        }

        if (segment.EndsWith('.') || segment.EndsWith(' '))
        {
            error = "a path segment ends with a dot or a space";
            return false;
        }

        foreach (var c in segment)
        {
            if (c < 0x20 || c == 0x7F)
            {
                error = "the path contains a control character";
                return false;
            }

            if (c is '\\' or ':' or '<' or '>' or '"' or '|' or '?' or '*')
            {
                error = "the path contains a character that is not portable";
                return false;
            }
        }

        var dot = segment.IndexOf('.');
        var stem = dot >= 0 ? segment[..dot] : segment;
        if (ReservedDeviceNames.Contains(stem))
        {
            error = "the path uses a reserved device name";
            return false;
        }

        return true;
    }

    /// <summary>Release, backup and transaction identifiers are single, non-hidden path segments.</summary>
    public static bool IsSafeId(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxIdentifierLength || !char.IsAsciiLetterOrDigit(value[0]))
        {
            return false;
        }

        foreach (var c in value)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_'))
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsValidRuntimeIdentifier(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 64 || !IsLowerAsciiLetterOrDigit(value[0]) || !IsLowerAsciiLetterOrDigit(value[^1]))
        {
            return false;
        }

        foreach (var c in value)
        {
            if (!IsLowerAsciiLetterOrDigit(c) && c is not ('-' or '.'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsLowerAsciiLetterOrDigit(char c) => (c >= 'a' && c <= 'z') || char.IsAsciiDigit(c);

    public static bool IsLowerHexSha256(string? value)
    {
        if (value is null || value.Length != 64)
        {
            return false;
        }

        foreach (var c in value)
        {
            if (!char.IsAsciiDigit(c) && c is not (>= 'a' and <= 'f'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Combines an already validated relative path with a root and verifies the result stays inside that root.</summary>
    public static string CombineUnderRoot(string root, string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        if (!TryValidateRelativeFilePath(relativePath, out var normalized, out var error) || normalized != relativePath)
        {
            throw new ArgumentException($"Unsafe relative path: {error}.", nameof(relativePath));
        }

        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var separator = Path.DirectorySeparatorChar;
        var candidate = Path.GetFullPath(Path.Combine(rootFull, normalized.Replace('/', separator)));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!candidate.StartsWith(rootFull + separator, comparison))
        {
            throw new ArgumentException("The relative path escapes its root directory.", nameof(relativePath));
        }

        return candidate;
    }
}
