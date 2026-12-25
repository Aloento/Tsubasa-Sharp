using System.Globalization;

namespace TsubasaSharp.Rules;

/// <summary>Semantic validation and engine construction. Diagnostics are collected, sorted and deduplicated.</summary>
internal static class RuleCompiler
{
    public static RuleCompileResult Compile(string? source, RuleEngineOptions? options)
    {
        options ??= RuleEngineOptions.Default;
        RuleParseResult parsed = RuleParser.Parse(source);
        var diagnostics = new List<RuleDiagnostic>();
        diagnostics.AddRange(parsed.Diagnostics);

        GeoIpDataset[] geoIp = Snapshot(options.GeoIpDatasets, nameof(RuleEngineOptions.GeoIpDatasets), diagnostics);
        GeoSiteDataset[] geoSites = Snapshot(options.GeoSiteDatasets, nameof(RuleEngineOptions.GeoSiteDatasets), diagnostics);
        RuleSetDataset[] ruleSets = Snapshot(options.RuleSets, nameof(RuleEngineOptions.RuleSets), diagnostics);

        var seenDatasetNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (GeoIpDataset dataset in geoIp)
        {
            AddDatasetName(dataset.Metadata.Name, "GEOIP", seenDatasetNames, diagnostics);
        }

        foreach (GeoSiteDataset dataset in geoSites)
        {
            AddDatasetName(dataset.Metadata.Name, "GEOSITE", seenDatasetNames, diagnostics);
        }

        foreach (RuleSetDataset dataset in ruleSets)
        {
            AddDatasetName(dataset.Metadata.Name, "RULE-SET", seenDatasetNames, diagnostics);
        }

        var groups = new List<ProxyGroup>();
        var groupNames = new HashSet<string>(StringComparer.Ordinal);
        var allGroupNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ParsedGroup parsedGroup in parsed.Groups)
        {
            if (!groupNames.Add(parsedGroup.Name))
            {
                diagnostics.Add(new RuleDiagnostic(
                    parsedGroup.Line,
                    parsedGroup.NameColumn,
                    RuleErrorCodes.DuplicateGroup,
                    "Duplicate proxy group '" + parsedGroup.Name + "'."));
                continue;
            }

            allGroupNames.Add(parsedGroup.Name);
            groups.Add(new ProxyGroup(parsedGroup.Name, parsedGroup.Type, parsedGroup.Nodes, parsedGroup.SelectedNode));
        }

        foreach (ParsedGroup parsedGroup in parsed.Groups)
        {
            for (int n = 0; n < parsedGroup.Nodes.Count; n++)
            {
                string node = parsedGroup.Nodes[n];
                if (allGroupNames.Contains(node))
                {
                    diagnostics.Add(new RuleDiagnostic(
                        parsedGroup.Line,
                        parsedGroup.NodeColumns[n],
                        RuleErrorCodes.GroupNesting,
                        "Node '" + node + "' has the same name as a proxy group; groups contain proxy nodes only and never nest."));
                }
            }
        }

        var rules = new List<CompiledRule>(parsed.Rules.Count);
        int matchCount = 0;
        for (int i = 0; i < parsed.Rules.Count; i++)
        {
            ParsedRule rule = parsed.Rules[i];
            if (rule.Type == RuleType.Match)
            {
                matchCount++;
                if (matchCount > 1)
                {
                    diagnostics.Add(new RuleDiagnostic(
                        rule.Line,
                        rule.Column,
                        RuleErrorCodes.MatchDuplicate,
                        "Duplicate MATCH rule; only one MATCH is allowed (first MATCH is on line " + FirstMatchLine(parsed.Rules) + ")."));
                }

                if (i != parsed.Rules.Count - 1)
                {
                    diagnostics.Add(new RuleDiagnostic(
                        rule.Line,
                        rule.Column,
                        RuleErrorCodes.MatchNotLast,
                        "MATCH must be the last rule; found " + (parsed.Rules.Count - 1 - i) + " rule(s) after it."));
                }
            }

            if (rule.Action.Kind == RuleActionKind.Proxy)
            {
                string groupName = rule.Action.Group!;
                if (!groupNames.Contains(groupName) && !parsed.DeclaredGroupNames.Contains(groupName))
                {
                    diagnostics.Add(new RuleDiagnostic(
                        rule.Line,
                        rule.GroupColumn,
                        RuleErrorCodes.UnknownGroup,
                        "Unknown proxy group '" + groupName + "' in PROXY action."));
                }
            }

            switch (rule.Type)
            {
                case RuleType.GeoIp:
                    if (!geoIp.Any(d => d.ContainsCountry(rule.NormalizedValue)))
                    {
                        diagnostics.Add(new RuleDiagnostic(
                            rule.Line,
                            rule.ValueColumn,
                            RuleErrorCodes.UnknownDataset,
                            "GEOIP country '" + rule.NormalizedValue + "' is not present in any configured GEOIP dataset."));
                    }

                    break;

                case RuleType.GeoSite:
                    if (!geoSites.Any(d => d.ContainsSite(rule.NormalizedValue)))
                    {
                        diagnostics.Add(new RuleDiagnostic(
                            rule.Line,
                            rule.ValueColumn,
                            RuleErrorCodes.UnknownDataset,
                            "GEOSITE site '" + rule.NormalizedValue + "' is not present in any configured GEOSITE dataset."));
                    }

                    break;

                case RuleType.RuleSet:
                    if (!ruleSets.Any(d => string.Equals(d.Metadata.Name, rule.NormalizedValue, StringComparison.OrdinalIgnoreCase)))
                    {
                        diagnostics.Add(new RuleDiagnostic(
                            rule.Line,
                            rule.ValueColumn,
                            RuleErrorCodes.UnknownDataset,
                            "RULE-SET dataset '" + rule.Value + "' is not configured in RuleSets."));
                    }

                    break;
            }

            IpCidr? cidr = null;
            int? port = null;
            if (rule.Type is RuleType.IpCidr or RuleType.IpCidr6)
            {
                cidr = IpCidr.Parse(rule.NormalizedValue);
            }
            else if (rule.Type == RuleType.DstPort)
            {
                port = int.Parse(rule.NormalizedValue, CultureInfo.InvariantCulture);
            }

            rules.Add(new CompiledRule(i, rule, cidr, port));
        }

        if (matchCount == 0)
        {
            diagnostics.Add(new RuleDiagnostic(
                parsed.EndLine,
                parsed.EndColumn,
                RuleErrorCodes.MatchMissing,
                "Missing MATCH rule; the last rule must be RULE MATCH,<ACTION>."));
        }

        if (diagnostics.Count > 0)
        {
            return RuleCompileResult.Failed(RuleDiagnostics.SortAndDedupe(diagnostics).AsReadOnly());
        }

        return RuleCompileResult.Succeeded(new RuleEngine(
            rules.AsReadOnly(),
            groups.AsReadOnly(),
            geoIp,
            geoSites,
            ruleSets));
    }

    private static int FirstMatchLine(IReadOnlyList<ParsedRule> rules)
    {
        foreach (ParsedRule rule in rules)
        {
            if (rule.Type == RuleType.Match)
            {
                return rule.Line;
            }
        }

        return 0;
    }

    private static T[] Snapshot<T>(IReadOnlyList<T>? items, string listName, List<RuleDiagnostic> diagnostics)
        where T : class
    {
        if (items is null)
        {
            diagnostics.Add(new RuleDiagnostic(0, 0, RuleErrorCodes.InvalidDataset, listName + " must not be null."));
            return [];
        }

        var result = new List<T>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            T? item = items[i];
            if (item is null)
            {
                diagnostics.Add(new RuleDiagnostic(0, 0, RuleErrorCodes.InvalidDataset, listName + "[" + i.ToString(CultureInfo.InvariantCulture) + "] is null."));
                continue;
            }

            result.Add(item);
        }

        return result.ToArray();
    }

    private static void AddDatasetName(string name, string kind, HashSet<string> seen, List<RuleDiagnostic> diagnostics)
    {
        if (!seen.Add(name))
        {
            diagnostics.Add(new RuleDiagnostic(
                0,
                0,
                RuleErrorCodes.DuplicateDataset,
                "Dataset name '" + name + "' is defined more than once (duplicate in " + kind + " datasets); dataset names must be unique case-insensitively across all three lists."));
        }
    }
}
