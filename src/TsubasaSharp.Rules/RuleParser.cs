namespace TsubasaSharp.Rules;

/// <summary>The parsed form of a rule document plus syntax diagnostics. Semantic validation happens in RuleEngine.Compile.</summary>
public sealed class RuleParseResult
{
    internal RuleParseResult(
        IReadOnlyList<ParsedGroup> groups,
        IReadOnlyList<ParsedRule> rules,
        IReadOnlyList<RuleDiagnostic> diagnostics,
        int endLine,
        int endColumn,
        IReadOnlySet<string> declaredGroupNames)
    {
        Groups = groups;
        Rules = rules;
        Diagnostics = diagnostics;
        EndLine = endLine;
        EndColumn = endColumn;
        DeclaredGroupNames = declaredGroupNames;
    }

    /// <summary>Group definitions that parsed without line-local errors, in source order.</summary>
    public IReadOnlyList<ParsedGroup> Groups { get; }

    /// <summary>Rule lines that parsed without line-local errors, in source order.</summary>
    public IReadOnlyList<ParsedRule> Rules { get; }

    /// <summary>Deterministically ordered (line, column, code, message) diagnostics.</summary>
    public IReadOnlyList<RuleDiagnostic> Diagnostics { get; }

    public bool HasErrors => Diagnostics.Count > 0;

    /// <summary>1-based position just past the last character; used for end-of-file diagnostics.</summary>
    internal int EndLine { get; }

    internal int EndColumn { get; }

    /// <summary>All group names that were syntactically declared (even if their line had other errors).</summary>
    internal IReadOnlySet<string> DeclaredGroupNames { get; }
}

/// <summary>A syntactically valid GROUP line.</summary>
public sealed class ParsedGroup
{
    internal ParsedGroup(
        string name,
        int line,
        int column,
        string rawText,
        ProxyGroupType type,
        IReadOnlyList<string> nodes,
        string? selectedNode,
        int nameColumn,
        int typeColumn,
        int nodesColumn,
        int selectedColumn,
        int[] nodeColumns)
    {
        Name = name;
        Line = line;
        Column = column;
        RawText = rawText;
        Type = type;
        Nodes = nodes;
        SelectedNode = selectedNode;
        NameColumn = nameColumn;
        TypeColumn = typeColumn;
        NodesColumn = nodesColumn;
        SelectedColumn = selectedColumn;
        NodeColumns = nodeColumns;
    }

    public string Name { get; }
    public int Line { get; }
    public int Column { get; }
    public string RawText { get; }
    public ProxyGroupType Type { get; }
    public IReadOnlyList<string> Nodes { get; }
    public string? SelectedNode { get; }

    internal int NameColumn { get; }
    internal int TypeColumn { get; }
    internal int NodesColumn { get; }
    internal int SelectedColumn { get; }
    internal int[] NodeColumns { get; }
}

/// <summary>A syntactically valid RULE line. Value is the trimmed source text; NormalizedValue is canonical.</summary>
public sealed class ParsedRule
{
    internal ParsedRule(
        int line,
        int column,
        string rawText,
        RuleType type,
        string value,
        string normalizedValue,
        RuleAction action,
        bool noResolve,
        int valueColumn,
        int actionColumn,
        int groupColumn,
        int optionColumn)
    {
        Line = line;
        Column = column;
        RawText = rawText;
        Type = type;
        Value = value;
        NormalizedValue = normalizedValue;
        Action = action;
        NoResolve = noResolve;
        ValueColumn = valueColumn;
        ActionColumn = actionColumn;
        GroupColumn = groupColumn;
        OptionColumn = optionColumn;
    }

    public int Line { get; }

    /// <summary>Column of the RULE keyword.</summary>
    public int Column { get; }

    public string RawText { get; }
    public RuleType Type { get; }

    /// <summary>The value exactly as written (trimmed), or the empty string for MATCH.</summary>
    public string Value { get; }

    public RuleAction Action { get; }
    public bool NoResolve { get; }

    internal string NormalizedValue { get; }
    internal int ValueColumn { get; }
    internal int ActionColumn { get; }
    internal int GroupColumn { get; }
    internal int OptionColumn { get; }
}

/// <summary>Parses the Tsubasa-Sharp rule text language. Never throws for malformed source.</summary>
public static class RuleParser
{
    private readonly record struct Field(int Start, int End);

    public static RuleParseResult Parse(string? source)
    {
        var diagnostics = new List<RuleDiagnostic>();
        var groups = new List<ParsedGroup>();
        var rules = new List<ParsedRule>();
        var declared = new HashSet<string>(StringComparer.Ordinal);
        if (source is null)
        {
            diagnostics.Add(new RuleDiagnostic(1, 1, RuleErrorCodes.InvalidSource, "Rule source is null."));
            return new RuleParseResult(groups.AsReadOnly(), rules.AsReadOnly(), diagnostics.AsReadOnly(), 1, 1, declared);
        }

        string text = source.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        if (text.Length > 0 && text[0] == '\uFEFF')
        {
            text = text[1..];
        }

        int position = 0;
        int lineNumber = 0;
        int endLine = 1;
        int endColumn = 1;
        while (true)
        {
            lineNumber++;
            int lineStart = position;
            int newline = text.IndexOf('\n', position);
            int lineEnd = newline < 0 ? text.Length : newline;

            int commentStart = -1;
            for (int i = lineStart; i < lineEnd; i++)
            {
                if (text[i] == '#' && (i == lineStart || char.IsWhiteSpace(text[i - 1])))
                {
                    commentStart = i;
                    break;
                }
            }

            int contentEnd = commentStart < 0 ? lineEnd : commentStart;
            int start = lineStart;
            while (start < contentEnd && char.IsWhiteSpace(text[start]))
            {
                start++;
            }

            int end = contentEnd;
            while (end > start && char.IsWhiteSpace(text[end - 1]))
            {
                end--;
            }

            if (start < end)
            {
                int keywordEnd = start;
                while (keywordEnd < end && !char.IsWhiteSpace(text[keywordEnd]))
                {
                    keywordEnd++;
                }

                string keyword = text[start..keywordEnd];
                var line = new LineContext(text, lineStart, lineNumber, end, diagnostics);
                if (keyword.Equals("GROUP", StringComparison.OrdinalIgnoreCase))
                {
                    ParseGroupLine(line, start, keywordEnd, groups, declared);
                }
                else if (keyword.Equals("RULE", StringComparison.OrdinalIgnoreCase))
                {
                    ParseRuleLine(line, start, keywordEnd, rules);
                }
                else
                {
                    line.Error(start, RuleErrorCodes.UnknownStatement, "Unknown statement '" + keyword + "'; expected RULE or GROUP.");
                }
            }

            if (newline < 0)
            {
                endLine = lineNumber;
                endColumn = (lineEnd - lineStart) + 1;
                break;
            }

            position = newline + 1;
        }

        return new RuleParseResult(
            groups.AsReadOnly(),
            rules.AsReadOnly(),
            RuleDiagnostics.SortAndDedupe(diagnostics).AsReadOnly(),
            endLine,
            endColumn,
            declared);
    }

    private static List<Field> SplitFields(string text, int start, int end)
    {
        var fields = new List<Field>();
        int fieldStart = start;
        for (int i = start; i <= end; i++)
        {
            if (i != end && text[i] != ',')
            {
                continue;
            }

            int a = fieldStart;
            int b = i;
            while (a < b && char.IsWhiteSpace(text[a]))
            {
                a++;
            }

            while (b > a && char.IsWhiteSpace(text[b - 1]))
            {
                b--;
            }

            fields.Add(new Field(a, b));
            fieldStart = i + 1;
        }

        return fields;
    }

    private static void ParseRuleLine(LineContext line, int keywordStart, int keywordEnd, List<ParsedRule> rules)
    {
        string text = line.Text;
        int restStart = keywordEnd;
        while (restStart < line.ContentEnd && char.IsWhiteSpace(text[restStart]))
        {
            restStart++;
        }

        if (restStart >= line.ContentEnd)
        {
            line.Error(line.ContentEnd, RuleErrorCodes.MissingField, "RULE requires a rule descriptor: RULE <TYPE>,<value>,<ACTION>[,no-resolve].");
            return;
        }

        var fields = SplitFields(text, restStart, line.ContentEnd);
        int diagnosticsBefore = line.Diagnostics.Count;
        string rawText = text[keywordStart..line.ContentEnd];
        string typeText = line.Slice(fields[0]);
        if (typeText.Length == 0)
        {
            line.Error(fields[0].Start, RuleErrorCodes.MissingField, "RULE requires a rule type.");
            return;
        }

        if (!RuleNames.TryParseRuleType(typeText, out RuleType type))
        {
            line.Error(fields[0].Start, RuleErrorCodes.UnknownRuleType, "Unknown rule type '" + typeText + "'.");
            return;
        }

        if (type == RuleType.Match)
        {
            RuleAction? matchAction = null;
            int matchActionColumn = 0;
            int matchGroupColumn = 0;
            if (fields.Count < 2)
            {
                line.Error(line.ContentEnd, RuleErrorCodes.MissingField, "MATCH requires an action: RULE MATCH,<ACTION>.");
            }
            else if (fields.Count > 2)
            {
                line.Error(fields[2].Start, RuleErrorCodes.UnexpectedField, "MATCH takes no value and no option: use RULE MATCH,<ACTION>.");
            }
            else
            {
                matchActionColumn = line.Col(fields[1].Start);
                if (fields[1].Start == fields[1].End)
                {
                    line.Error(fields[1].Start, RuleErrorCodes.MissingField, "MATCH requires an action.");
                }
                else if (TryParseAction(text, fields[1], out matchAction, out string matchCode, out string matchMessage, out int matchGroupOffset))
                {
                    matchGroupColumn = line.Col(fields[1].Start + matchGroupOffset);
                }
                else
                {
                    line.Error(fields[1].Start + matchGroupOffset, matchCode, matchMessage);
                }
            }

            if (line.Diagnostics.Count == diagnosticsBefore && matchAction is not null)
            {
                rules.Add(new ParsedRule(
                    line.LineNumber,
                    line.Col(keywordStart),
                    rawText,
                    RuleType.Match,
                    string.Empty,
                    string.Empty,
                    matchAction,
                    noResolve: false,
                    valueColumn: matchActionColumn,
                    actionColumn: matchActionColumn,
                    groupColumn: matchGroupColumn,
                    optionColumn: 0));
            }

            return;
        }

        if (fields.Count == 1)
        {
            line.Error(line.ContentEnd, RuleErrorCodes.MissingField, RuleNames.ToKeyword(type) + " requires a value and an action: RULE <TYPE>,<value>,<ACTION>[,no-resolve].");
            return;
        }

        if (fields.Count == 2)
        {
            line.Error(line.ContentEnd, RuleErrorCodes.MissingField, "Missing action for " + RuleNames.ToKeyword(type) + "; expected RULE <TYPE>,<value>,<ACTION>.");
            return;
        }

        if (fields.Count > 4)
        {
            line.Error(fields[4].Start, RuleErrorCodes.UnexpectedField, "Too many fields; expected RULE <TYPE>,<value>,<ACTION>[,no-resolve].");
        }

        string rawValue = line.Slice(fields[1]);
        string normalizedValue = string.Empty;
        bool valueOk = false;
        if (rawValue.Length == 0)
        {
            line.Error(fields[1].Start, RuleErrorCodes.MissingField, "Missing value for " + RuleNames.ToKeyword(type) + ".");
        }
        else if (RuleText.TryNormalizeRuleValue(type, rawValue, out normalizedValue, out string valueError))
        {
            valueOk = true;
        }
        else
        {
            line.Error(fields[1].Start, ValueErrorCode(type), valueError + " (in '" + rawValue + "').");
        }

        RuleAction? action = null;
        int actionColumn = line.Col(fields[2].Start);
        int groupColumn = 0;
        if (fields[2].Start == fields[2].End)
        {
            line.Error(fields[2].Start, RuleErrorCodes.MissingField, "Missing action for " + RuleNames.ToKeyword(type) + ".");
        }
        else if (TryParseAction(text, fields[2], out action, out string actionCode, out string actionMessage, out int groupOffset))
        {
            groupColumn = line.Col(fields[2].Start + groupOffset);
        }
        else
        {
            line.Error(fields[2].Start + groupOffset, actionCode, actionMessage);
        }

        bool noResolve = false;
        int optionColumn = 0;
        if (fields.Count >= 4)
        {
            optionColumn = line.Col(fields[3].Start);
            string optionText = line.Slice(fields[3]);
            if (optionText.Length == 0)
            {
                line.Error(fields[3].Start, RuleErrorCodes.InvalidOption, "Option is empty; the only supported option is no-resolve.");
            }
            else if (optionText.Equals("no-resolve", StringComparison.OrdinalIgnoreCase))
            {
                if (SupportsNoResolve(type))
                {
                    noResolve = true;
                }
                else
                {
                    line.Error(fields[3].Start, RuleErrorCodes.OptionNotAllowed, "The no-resolve option is not valid on " + RuleNames.ToKeyword(type) + " rules.");
                }
            }
            else
            {
                line.Error(fields[3].Start, RuleErrorCodes.InvalidOption, "Unknown option '" + optionText + "'; the only supported option is no-resolve.");
            }
        }

        if (line.Diagnostics.Count == diagnosticsBefore && valueOk && action is not null)
        {
            rules.Add(new ParsedRule(
                line.LineNumber,
                line.Col(keywordStart),
                rawText,
                type,
                rawValue,
                normalizedValue,
                action,
                noResolve,
                line.Col(fields[1].Start),
                actionColumn,
                groupColumn,
                optionColumn));
        }
    }

    private static bool SupportsNoResolve(RuleType type) =>
        type is RuleType.IpCidr or RuleType.IpCidr6 or RuleType.GeoIp or RuleType.RuleSet;

    private static string ValueErrorCode(RuleType type) => type switch
    {
        RuleType.Domain or RuleType.DomainSuffix => RuleErrorCodes.InvalidDomain,
        RuleType.DomainKeyword => RuleErrorCodes.InvalidKeyword,
        RuleType.IpCidr or RuleType.IpCidr6 => RuleErrorCodes.InvalidCidr,
        RuleType.DstPort => RuleErrorCodes.InvalidPort,
        RuleType.GeoIp => RuleErrorCodes.InvalidCountryCode,
        RuleType.GeoSite => RuleErrorCodes.InvalidSite,
        RuleType.RuleSet => RuleErrorCodes.InvalidDatasetName,
        RuleType.ProcessName => RuleErrorCodes.InvalidProcessName,
        _ => RuleErrorCodes.InvalidValue,
    };

    private static bool TryParseAction(
        string text,
        Field field,
        out RuleAction? action,
        out string code,
        out string message,
        out int groupOffset)
    {
        action = null;
        code = string.Empty;
        message = string.Empty;
        groupOffset = 0;
        string token = text[field.Start..field.End];
        if (token.Length == 0)
        {
            code = RuleErrorCodes.MissingField;
            message = "Action is required.";
            return false;
        }

        if (token.Equals("DIRECT", StringComparison.OrdinalIgnoreCase))
        {
            action = RuleAction.Direct;
            return true;
        }

        if (token.Equals("REJECT", StringComparison.OrdinalIgnoreCase))
        {
            action = RuleAction.Reject;
            return true;
        }

        const string Prefix = "PROXY";
        if (token.Length >= Prefix.Length && token.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            int p = Prefix.Length;
            while (p < token.Length && char.IsWhiteSpace(token[p]))
            {
                p++;
            }

            if (p < token.Length && token[p] == '(')
            {
                int close = token.LastIndexOf(')');
                bool closingOk = close > p;
                if (closingOk)
                {
                    for (int i = close + 1; i < token.Length; i++)
                    {
                        if (!char.IsWhiteSpace(token[i]))
                        {
                            closingOk = false;
                            break;
                        }
                    }
                }

                if (!closingOk)
                {
                    code = RuleErrorCodes.InvalidAction;
                    message = "Malformed PROXY action; expected PROXY(<group>).";
                    return false;
                }

                string inner = token[(p + 1)..close];
                int lead = 0;
                while (lead < inner.Length && char.IsWhiteSpace(inner[lead]))
                {
                    lead++;
                }

                int trail = inner.Length;
                while (trail > lead && char.IsWhiteSpace(inner[trail - 1]))
                {
                    trail--;
                }

                string group = inner[lead..trail];
                groupOffset = p + 1 + lead;
                if (group.Length == 0 || group.IndexOfAny(['(', ')', ',']) >= 0)
                {
                    code = RuleErrorCodes.InvalidAction;
                    message = "PROXY requires a group name written as PROXY(<group>).";
                    return false;
                }

                if (!RuleText.IsValidName(group))
                {
                    code = RuleErrorCodes.InvalidGroupName;
                    message = "Invalid group name '" + group + "' in PROXY action; names must match [A-Za-z0-9_][A-Za-z0-9_.-]{0,63}.";
                    return false;
                }

                if (RuleText.IsReservedName(group))
                {
                    code = RuleErrorCodes.ReservedName;
                    message = "DIRECT and REJECT are not proxy groups; PROXY(" + group + ") is not allowed.";
                    return false;
                }

                action = RuleAction.Proxy(group);
                return true;
            }

            code = RuleErrorCodes.InvalidAction;
            message = "PROXY requires a group name written as PROXY(<group>).";
            return false;
        }

        code = RuleErrorCodes.UnknownAction;
        message = "Unknown action '" + token + "'; expected PROXY(<group>), DIRECT, or REJECT.";
        return false;
    }

    private static void ParseGroupLine(LineContext line, int keywordStart, int keywordEnd, List<ParsedGroup> groups, HashSet<string> declared)
    {
        string text = line.Text;
        int restStart = keywordEnd;
        while (restStart < line.ContentEnd && char.IsWhiteSpace(text[restStart]))
        {
            restStart++;
        }

        if (restStart >= line.ContentEnd)
        {
            line.Error(line.ContentEnd, RuleErrorCodes.MissingField, "GROUP requires a name and attributes: GROUP <name> type=<manual|latency|fallback> nodes=<node>[,<node>...] [selected=<node>].");
            return;
        }

        var tokens = new List<Field>();
        int i = restStart;
        while (i < line.ContentEnd)
        {
            while (i < line.ContentEnd && char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            if (i >= line.ContentEnd)
            {
                break;
            }

            int start = i;
            while (i < line.ContentEnd && !char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            tokens.Add(new Field(start, i));
        }

        int diagnosticsBefore = line.Diagnostics.Count;
        Field nameField = tokens[0];
        string name = line.Slice(nameField);
        bool nameOk = true;
        if (!RuleText.IsValidName(name))
        {
            line.Error(nameField.Start, RuleErrorCodes.InvalidGroupName, "Invalid group name '" + name + "'; names must match [A-Za-z0-9_][A-Za-z0-9_.-]{0,63}.");
            nameOk = false;
        }
        else if (RuleText.IsReservedName(name))
        {
            line.Error(nameField.Start, RuleErrorCodes.ReservedName, "'" + name + "' is reserved and cannot be a group name.");
            nameOk = false;
        }
        else
        {
            declared.Add(name);
        }

        ProxyGroupType? type = null;
        int typeColumn = 0;
        bool typeAttributeSeen = false;
        List<string>? nodes = null;
        List<int>? nodeColumns = null;
        int nodesColumn = 0;
        bool nodesAttributeSeen = false;
        string? selected = null;
        int selectedColumn = 0;
        int selectedValueIndex = 0;
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int t = 1; t < tokens.Count; t++)
        {
            Field tokenField = tokens[t];
            string token = line.Slice(tokenField);
            int equals = token.IndexOf('=');
            if (equals < 0)
            {
                line.Error(tokenField.Start, RuleErrorCodes.UnknownGroupAttribute, "Expected key=value group attribute, found '" + token + "'.");
                continue;
            }

            string key = token[..equals];
            string value = token[(equals + 1)..];
            int valueStart = tokenField.Start + equals + 1;
            if (key.Length == 0)
            {
                line.Error(tokenField.Start, RuleErrorCodes.UnknownGroupAttribute, "Group attribute name is empty in '" + token + "'.");
                continue;
            }

            if (value.Length == 0)
            {
                line.Error(valueStart, RuleErrorCodes.MissingField, "Group attribute '" + key + "' requires a value.");
                continue;
            }

            if (!seenKeys.Add(key))
            {
                line.Error(tokenField.Start, RuleErrorCodes.DuplicateGroupAttribute, "Duplicate group attribute '" + key + "'.");
                continue;
            }

            if (key.Equals("type", StringComparison.OrdinalIgnoreCase))
            {
                typeAttributeSeen = true;
                typeColumn = line.Col(valueStart);
                if (RuleNames.TryParseGroupType(value, out ProxyGroupType parsedType))
                {
                    type = parsedType;
                }
                else
                {
                    line.Error(valueStart, RuleErrorCodes.InvalidGroupType, "Invalid group type '" + value + "'; expected manual, latency, or fallback.");
                }
            }
            else if (key.Equals("nodes", StringComparison.OrdinalIgnoreCase))
            {
                nodesAttributeSeen = true;
                nodesColumn = line.Col(valueStart);
                nodes = new List<string>();
                nodeColumns = new List<int>();
                int partStart = 0;
                for (int p = 0; p <= value.Length; p++)
                {
                    if (p != value.Length && value[p] != ',')
                    {
                        continue;
                    }

                    string part = value[partStart..p];
                    int partAbsolute = valueStart + partStart;
                    if (part.Length == 0)
                    {
                        line.Error(partAbsolute, RuleErrorCodes.InvalidNodeName, "Empty node name in nodes= list.");
                    }
                    else if (!RuleText.IsValidName(part))
                    {
                        line.Error(partAbsolute, RuleErrorCodes.InvalidNodeName, "Invalid node name '" + part + "'; names must match [A-Za-z0-9_][A-Za-z0-9_.-]{0,63}.");
                    }
                    else if (RuleText.IsReservedName(part))
                    {
                        line.Error(partAbsolute, RuleErrorCodes.ReservedName, "DIRECT and REJECT are not proxy nodes.");
                    }
                    else if (nodes.Contains(part, StringComparer.Ordinal))
                    {
                        line.Error(partAbsolute, RuleErrorCodes.DuplicateNode, "Duplicate node '" + part + "' in group '" + name + "'.");
                    }
                    else
                    {
                        nodes.Add(part);
                        nodeColumns.Add(line.Col(partAbsolute));
                    }

                    partStart = p + 1;
                }
            }
            else if (key.Equals("selected", StringComparison.OrdinalIgnoreCase))
            {
                selectedColumn = line.Col(valueStart);
                selectedValueIndex = valueStart;
                if (!RuleText.IsValidName(value))
                {
                    line.Error(valueStart, RuleErrorCodes.InvalidNodeName, "Invalid selected node name '" + value + "'.");
                }
                else if (RuleText.IsReservedName(value))
                {
                    line.Error(valueStart, RuleErrorCodes.ReservedName, "DIRECT and REJECT are not proxy nodes.");
                }
                else
                {
                    selected = value;
                }
            }
            else
            {
                line.Error(tokenField.Start, RuleErrorCodes.UnknownGroupAttribute, "Unknown group attribute '" + key + "'.");
            }
        }

        if (!typeAttributeSeen)
        {
            line.Error(keywordStart, RuleErrorCodes.MissingGroupAttribute, "GROUP requires type=manual|latency|fallback.");
        }

        if (!nodesAttributeSeen)
        {
            line.Error(keywordStart, RuleErrorCodes.MissingGroupAttribute, "GROUP requires nodes=<node>[,<node>...].");
        }

        if (type is not null && selected is not null)
        {
            if (type != ProxyGroupType.Manual)
            {
                line.Error(selectedValueIndex, RuleErrorCodes.SelectedNotAllowed, "selected= is only valid on manual groups.");
            }
            else if (nodes is not null && !nodes.Contains(selected, StringComparer.Ordinal))
            {
                line.Error(selectedValueIndex, RuleErrorCodes.SelectedNotMember, "Selected node '" + selected + "' is not a member of group '" + name + "'.");
            }
        }

        if (line.Diagnostics.Count == diagnosticsBefore &&
            nameOk &&
            type is not null &&
            nodes is not null &&
            nodeColumns is not null &&
            nodes.Count > 0)
        {
            string rawText = text[keywordStart..line.ContentEnd];
            groups.Add(new ParsedGroup(
                name,
                line.LineNumber,
                line.Col(keywordStart),
                rawText,
                type.Value,
                nodes.AsReadOnly(),
                selected,
                line.Col(nameField.Start),
                typeColumn,
                nodesColumn,
                selectedColumn,
                nodeColumns.ToArray()));
        }
    }

    private sealed class LineContext
    {
        public LineContext(string text, int lineStart, int lineNumber, int contentEnd, List<RuleDiagnostic> diagnostics)
        {
            Text = text;
            LineStart = lineStart;
            LineNumber = lineNumber;
            ContentEnd = contentEnd;
            Diagnostics = diagnostics;
        }

        public string Text { get; }
        public int LineStart { get; }
        public int LineNumber { get; }
        public int ContentEnd { get; }
        public List<RuleDiagnostic> Diagnostics { get; }

        public int Col(int absoluteIndex) => (absoluteIndex - LineStart) + 1;

        public string Slice(Field field) => Text[field.Start..field.End];

        public void Error(int absoluteIndex, string code, string message) =>
            Diagnostics.Add(new RuleDiagnostic(LineNumber, Col(absoluteIndex), code, message));
    }
}
