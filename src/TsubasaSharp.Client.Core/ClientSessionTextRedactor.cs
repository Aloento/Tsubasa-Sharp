using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace TsubasaSharp.Client.Core;

/// <summary>
/// Redaction for engine text. Removes credential-shaped fragments and literal occurrences of the
/// resolved launch password (when supplied) before the text reaches logs or snapshots.
/// </summary>
internal static class ClientSessionTextRedactor
{
    private const string SensitiveKeys = "password|passwd|pwd|passphrase|secret|token|api[_-]?key|authorization";
    private const RegexOptions PatternOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;

    private static readonly Regex BearerPattern = new(@"\bBearer\s+[A-Za-z0-9._~+/=-]+", PatternOptions);
    private static readonly Regex BasicPattern = new(@"\bBasic\s+[A-Za-z0-9+/]{12,}={0,2}", PatternOptions);
    private static readonly Regex UrlUserInfoPattern = new(@"(\b[a-z][a-z0-9+.-]*://)[^/\s@:]+:[^/\s@]+@", PatternOptions);
    private static readonly Regex FlagPattern = new(@"--(?<flag>password|passwd|pwd|passphrase|secret|token|api[_-]?key|authorization)(?:\s*=\s*|\s+)(?:""[^""\r\n]*""|'[^'\r\n]*'|[^\s,;&]+)", PatternOptions);
    private static readonly Regex WhitespacePattern = new(@"\s+", PatternOptions);
    private static readonly ConcurrentDictionary<string, Regex> AssignmentPatterns = new(StringComparer.Ordinal);

    internal static string Redact(
        string? text,
        string? passwordEnvironmentVariable,
        int maxLength,
        string? secretValue = null)
    {
        if (string.IsNullOrWhiteSpace(text) || maxLength <= 0)
        {
            return string.Empty;
        }

        string result = text.Trim();
        result = BearerPattern.Replace(result, "Bearer [REDACTED]");
        result = BasicPattern.Replace(result, "Basic [REDACTED]");
        result = UrlUserInfoPattern.Replace(result, "$1[REDACTED]@");
        result = FlagPattern.Replace(result, match => "--" + match.Groups["flag"].Value + " [REDACTED]");
        Regex assignment = GetAssignmentPattern(passwordEnvironmentVariable ?? string.Empty);
        result = assignment.Replace(
            result,
            match => match.Groups["key"].Value + match.Groups["quote"].Value + "=[REDACTED]");
        if (!string.IsNullOrEmpty(secretValue))
        {
            // Replace the trimmed form first so a surrounding-space variant cannot leave the
            // core value behind, then remove any exact occurrence. Pattern redaction runs first
            // so a short password that occurs inside a keyword cannot disable pattern matching.
            string trimmedSecret = secretValue.Trim();
            if (trimmedSecret.Length > 0 && !string.Equals(trimmedSecret, secretValue, StringComparison.Ordinal))
            {
                result = result.Replace(trimmedSecret, "[REDACTED]", StringComparison.Ordinal);
            }

            result = result.Replace(secretValue, "[REDACTED]", StringComparison.Ordinal);
        }

        result = WhitespacePattern.Replace(result, " ").Trim();
        return Truncate(result, maxLength);
    }

    private static Regex GetAssignmentPattern(string environmentVariable) =>
        AssignmentPatterns.GetOrAdd(environmentVariable, static name =>
        {
            string keys = name.Length == 0 ? SensitiveKeys : $"{SensitiveKeys}|{Regex.Escape(name)}";
            return new Regex(
                $@"(?<key>\b(?:{keys})\b)(?<quote>[""']?)\s*[:=]\s*(?<value>""[^""\r\n]*""|'[^'\r\n]*'|[^\s,;&]+)",
                PatternOptions);
        });

    private static string Truncate(string text, int maxLength)
    {
        if (text.Length <= maxLength)
        {
            return text;
        }

        if (maxLength <= 1)
        {
            return text[..maxLength];
        }

        int cut = maxLength - 1;
        if (char.IsHighSurrogate(text[cut - 1]))
        {
            cut--;
        }

        return string.Concat(text.AsSpan(0, cut), "…");
    }
}
