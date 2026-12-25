namespace TsubasaSharp.Rules;

/// <summary>
/// A structured parser/validation diagnostic. Line and column are 1-based UTF-16 positions in the original
/// source (column counts one per tab). Line 0, column 0 marks a diagnostic that is not tied to a source line
/// (for example an invalid RuleEngineOptions dataset list).
/// </summary>
public sealed record RuleDiagnostic(int Line, int Column, string Code, string Message)
{
    public override string ToString() => Line + ":" + Column + " [" + Code + "] " + Message;
}

/// <summary>Stable diagnostic codes. Codes are part of the public contract; messages are not.</summary>
public static class RuleErrorCodes
{
    public const string InvalidSource = "invalid-source";
    public const string UnknownStatement = "unknown-statement";
    public const string MissingField = "missing-field";
    public const string UnexpectedField = "unexpected-field";
    public const string UnknownRuleType = "unknown-rule-type";
    public const string UnknownAction = "unknown-action";
    public const string InvalidAction = "invalid-action";
    public const string InvalidOption = "invalid-option";
    public const string OptionNotAllowed = "option-not-allowed";
    public const string UnknownGroup = "unknown-group";
    public const string InvalidGroupName = "invalid-group-name";
    public const string InvalidGroupType = "invalid-group-type";
    public const string UnknownGroupAttribute = "unknown-group-attribute";
    public const string DuplicateGroupAttribute = "duplicate-group-attribute";
    public const string MissingGroupAttribute = "missing-group-attribute";
    public const string DuplicateGroup = "duplicate-group";
    public const string ReservedName = "reserved-name";
    public const string InvalidNodeName = "invalid-node-name";
    public const string DuplicateNode = "duplicate-node";
    public const string GroupNesting = "group-nesting";
    public const string SelectedNotAllowed = "selected-not-allowed";
    public const string SelectedNotMember = "selected-not-member";
    public const string InvalidDomain = "invalid-domain";
    public const string InvalidKeyword = "invalid-keyword";
    public const string InvalidCidr = "invalid-cidr";
    public const string InvalidPort = "invalid-port";
    public const string InvalidCountryCode = "invalid-country-code";
    public const string InvalidSite = "invalid-site";
    public const string InvalidDatasetName = "invalid-dataset-name";
    public const string InvalidProcessName = "invalid-process-name";
    public const string InvalidValue = "invalid-value";
    public const string UnknownDataset = "unknown-dataset";
    public const string DuplicateDataset = "duplicate-dataset";
    public const string InvalidDataset = "invalid-dataset";
    public const string MatchMissing = "match-missing";
    public const string MatchDuplicate = "match-duplicate";
    public const string MatchNotLast = "match-not-last";
}

internal static class RuleDiagnostics
{
    /// <summary>Deterministic order: line, column, code, message (all ordinal).</summary>
    public static List<RuleDiagnostic> SortAndDedupe(IEnumerable<RuleDiagnostic> diagnostics)
    {
        var sorted = diagnostics.ToList();
        sorted.Sort(Compare);
        var result = new List<RuleDiagnostic>(sorted.Count);
        foreach (RuleDiagnostic diagnostic in sorted)
        {
            if (result.Count == 0 || !result[^1].Equals(diagnostic))
            {
                result.Add(diagnostic);
            }
        }

        return result;
    }

    private static int Compare(RuleDiagnostic x, RuleDiagnostic y)
    {
        int result = x.Line.CompareTo(y.Line);
        if (result != 0) return result;
        result = x.Column.CompareTo(y.Column);
        if (result != 0) return result;
        result = string.CompareOrdinal(x.Code, y.Code);
        if (result != 0) return result;
        return string.CompareOrdinal(x.Message, y.Message);
    }
}
