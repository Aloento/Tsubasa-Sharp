using System.Globalization;
using System.Net;

namespace TsubasaSharp.Rules;

/// <summary>
/// Immutable compiled rule engine. Instances are safe for concurrent Match calls; recompilation creates a
/// new instance and never mutates an existing one.
/// </summary>
public sealed class RuleEngine
{
    private readonly IReadOnlyList<CompiledRule> _rules;
    private readonly IReadOnlyList<ProxyGroup> _groups;
    private readonly Dictionary<string, ProxyGroup> _groupsByName;
    private readonly GeoIpDataset[] _geoIpDatasets;
    private readonly GeoSiteDataset[] _geoSiteDatasets;
    private readonly Dictionary<string, RuleSetDataset> _ruleSetsByName;
    private readonly IReadOnlyList<GeoIpDataset> _geoIpDatasetView;
    private readonly IReadOnlyList<GeoSiteDataset> _geoSiteDatasetView;
    private readonly IReadOnlyList<RuleSetDataset> _ruleSetView;

    internal RuleEngine(
        IReadOnlyList<CompiledRule> rules,
        IReadOnlyList<ProxyGroup> groups,
        GeoIpDataset[] geoIpDatasets,
        GeoSiteDataset[] geoSiteDatasets,
        RuleSetDataset[] ruleSets)
    {
        _rules = rules;
        _groups = groups;
        _groupsByName = new Dictionary<string, ProxyGroup>(StringComparer.Ordinal);
        foreach (ProxyGroup group in groups)
        {
            _groupsByName.Add(group.Name, group);
        }

        _geoIpDatasets = geoIpDatasets;
        _geoSiteDatasets = geoSiteDatasets;
        _geoIpDatasetView = Array.AsReadOnly(geoIpDatasets);
        _geoSiteDatasetView = Array.AsReadOnly(geoSiteDatasets);
        var ruleSetsView = new RuleSetDataset[ruleSets.Length];
        Array.Copy(ruleSets, ruleSetsView, ruleSets.Length);
        _ruleSetView = Array.AsReadOnly(ruleSetsView);
        _ruleSetsByName = new Dictionary<string, RuleSetDataset>(StringComparer.OrdinalIgnoreCase);
        foreach (RuleSetDataset dataset in ruleSets)
        {
            _ruleSetsByName.Add(dataset.Metadata.Name, dataset);
        }
    }

    /// <summary>Ordered compiled rules; the list index always equals <see cref="CompiledRule.Index"/>.</summary>
    public IReadOnlyList<CompiledRule> Rules => _rules;

    /// <summary>Declared proxy groups in source order.</summary>
    public IReadOnlyList<ProxyGroup> Groups => _groups;

    /// <summary>Compiled GEOIP datasets in option order (read-only view; entries are immutable).</summary>
    public IReadOnlyList<GeoIpDataset> GeoIpDatasets => _geoIpDatasetView;

    /// <summary>Compiled GEOSITE datasets in option order (read-only view; entries are immutable).</summary>
    public IReadOnlyList<GeoSiteDataset> GeoSiteDatasets => _geoSiteDatasetView;

    /// <summary>Compiled RULE-SET datasets in option order (read-only view; entries are immutable).</summary>
    public IReadOnlyList<RuleSetDataset> RuleSets => _ruleSetView;

    /// <summary>Looks up a compiled RULE-SET dataset by name (case-insensitive), matching rule evaluation.</summary>
    public bool TryGetRuleSet(string name, out RuleSetDataset? dataset)
    {
        ArgumentNullException.ThrowIfNull(name);
        return _ruleSetsByName.TryGetValue(name, out dataset);
    }

    /// <summary>Parses, validates and compiles in one all-or-nothing step. Never throws for malformed text.</summary>
    public static RuleCompileResult Compile(string? source, RuleEngineOptions? options = null) =>
        RuleCompiler.Compile(source, options);

    public bool TryGetGroup(string name, out ProxyGroup? group)
    {
        ArgumentNullException.ThrowIfNull(name);
        return _groupsByName.TryGetValue(name, out group);
    }

    /// <summary>
    /// Evaluates one flow. No DNS, probing or other I/O is performed: unknown materials cause rules to be
    /// recorded in <see cref="RuleMatchResult.Skipped"/> and the scan continues. Unavailable outcomes mean
    /// fail closed and must never be treated as DIRECT by callers.
    /// </summary>
    public RuleMatchResult Match(RuleMatchContext context, RoutingMode mode = RoutingMode.Rule, RuleRuntimeState? runtime = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(context), context.Port, "Port must be in 1..65535 when present.");
        }

        if (mode is not (RoutingMode.Rule or RoutingMode.Global or RoutingMode.Direct))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown routing mode.");
        }

        runtime ??= RuleRuntimeState.Empty;
        string? domain = RuleText.NormalizeContextDomain(context.Domain);
        IPAddress? ip = IpAddressUtil.Normalize(context.IpAddress);
        string? process = RuleText.NormalizeContextProcess(context.ProcessName);
        int? port = context.Port;
        DestinationScope scope = DestinationClassifier.Classify(ip);

        if (mode == RoutingMode.Direct)
        {
            return new RuleMatchResult(
                mode, MatchKind.ModeDirect, MatchOutcome.Direct, scope,
                null, null, null, null, null, RuleAction.Direct,
                null, null, null, null, null, Array.Empty<SkippedRule>(),
                "direct mode bypasses rules and proxy groups.");
        }

        if (scope == DestinationScope.Protected)
        {
            string ipText = ip!.ToString();
            string range = DestinationClassifier.DescribeProtection(ip) ?? "a protected range";
            return new RuleMatchResult(
                mode, MatchKind.ProtectedOverride, MatchOutcome.Direct, scope,
                null, null, null, null, null, RuleAction.Direct,
                null, null, null, MatchField.IpAddress, ipText, Array.Empty<SkippedRule>(),
                "destination " + ipText + " is inside protected range " + range + "; protected destinations are always DIRECT.");
        }

        if (mode == RoutingMode.Global)
        {
            return MatchGlobal(runtime, scope, ip);
        }

        var skipped = new List<SkippedRule>();
        for (int i = 0; i < _rules.Count; i++)
        {
            CompiledRule rule = _rules[i];
            RuleEvaluation evaluation = Evaluate(rule, domain, ip, port, process);
            if (evaluation.Matched)
            {
                return BuildRuleResult(mode, scope, ip, rule, evaluation, skipped, runtime);
            }

            if (evaluation.Skipped)
            {
                skipped.Add(new SkippedRule(rule.Index, rule.RawRule, rule.Type, rule.Value, evaluation.Reason!));
            }
        }

        return new RuleMatchResult(
            mode, MatchKind.Unmatched, MatchOutcome.Unmatched, scope,
            null, null, null, null, null, null,
            null, null, null, null, null,
            skipped.Count == 0 ? Array.Empty<SkippedRule>() : skipped.AsReadOnly(),
            "no rule matched: the compiled engine has no catch-all MATCH rule (validation should make this unreachable).");
    }

    private RuleMatchResult MatchGlobal(RuleRuntimeState runtime, DestinationScope scope, IPAddress? ip)
    {
        if (scope == DestinationScope.Private)
        {
            return new RuleMatchResult(
                RoutingMode.Global, MatchKind.PrivateDefault, MatchOutcome.Direct, scope,
                null, null, null, null, null, RuleAction.Direct,
                null, null, null, MatchField.IpAddress, ip!.ToString(), Array.Empty<SkippedRule>(),
                "global mode: private destination " + ip + " goes DIRECT by default.");
        }

        string? groupName = runtime.GlobalGroup;
        if (string.IsNullOrWhiteSpace(groupName))
        {
            return new RuleMatchResult(
                RoutingMode.Global, MatchKind.ModeGlobal, MatchOutcome.Unavailable, scope,
                null, null, null, null, null, null,
                null, null, null, null, null, Array.Empty<SkippedRule>(),
                "global mode: no global proxy group is configured (fail closed, never DIRECT).");
        }

        if (!_groupsByName.TryGetValue(groupName, out ProxyGroup? group))
        {
            return new RuleMatchResult(
                RoutingMode.Global, MatchKind.ModeGlobal, MatchOutcome.Unavailable, scope,
                null, null, null, null, null, RuleAction.Proxy(groupName),
                groupName, null, null, null, null, Array.Empty<SkippedRule>(),
                "global mode: global group '" + groupName + "' is not defined (fail closed, never DIRECT).");
        }

        RuleAction action = RuleAction.Proxy(group.Name);
        GroupSelection selection = ProxyGroupSelector.Select(group, runtime);
        if (selection.IsAvailable)
        {
            return new RuleMatchResult(
                RoutingMode.Global, MatchKind.ModeGlobal, MatchOutcome.Proxy, scope,
                null, null, null, null, null, action,
                group.Name, selection.ChosenNode, selection, null, null, Array.Empty<SkippedRule>(),
                "global mode: " + selection.Reason);
        }

        return new RuleMatchResult(
            RoutingMode.Global, MatchKind.ModeGlobal, MatchOutcome.Unavailable, scope,
            null, null, null, null, null, action,
            group.Name, null, selection, null, null, Array.Empty<SkippedRule>(),
            "global mode: " + selection.Reason + " (fail closed, never DIRECT).");
    }

    private RuleMatchResult BuildRuleResult(
        RoutingMode mode,
        DestinationScope scope,
        IPAddress? ip,
        CompiledRule rule,
        RuleEvaluation evaluation,
        List<SkippedRule> skipped,
        RuleRuntimeState runtime)
    {
        RuleAction declared = rule.Action;
        IReadOnlyList<SkippedRule> skippedView = skipped.Count == 0 ? Array.Empty<SkippedRule>() : skipped.AsReadOnly();
        RuleMatchResult Create(MatchKind kind, MatchOutcome outcome, RuleAction? effective, string? group, string? chosenNode, GroupSelection? selection, string reason) =>
            new(mode, kind, outcome, scope, rule.Index, rule.RawRule, rule.Type, rule.Value, declared, effective,
                group, chosenNode, selection, evaluation.Field, evaluation.Value, skippedView, reason);

        string prefix = "rule #" + rule.Index + " (" + rule.RawRule + ") matched " + DescribeMatch(evaluation);
        switch (declared.Kind)
        {
            case RuleActionKind.Direct:
                return Create(MatchKind.Rule, MatchOutcome.Direct, RuleAction.Direct, null, null, null, prefix + "; action DIRECT.");
            case RuleActionKind.Reject:
                return Create(MatchKind.Rule, MatchOutcome.Reject, RuleAction.Reject, null, null, null, prefix + "; action REJECT.");
            case RuleActionKind.Proxy:
                break;
            default:
                return Create(MatchKind.Rule, MatchOutcome.Unavailable, null, null, null, null, prefix + "; the compiled rule has an unsupported action.");
        }

        string groupName = declared.Group!;
        if (rule.Type == RuleType.Match && scope == DestinationScope.Private)
        {
            return Create(MatchKind.PrivateDefault, MatchOutcome.Direct, RuleAction.Direct, null, null, null,
                prefix + "; catch-all MATCH with " + declared + " is not an explicit rule for private destination " + ip + ", so it defaults to DIRECT.");
        }

        if (!_groupsByName.TryGetValue(groupName, out ProxyGroup? group))
        {
            return Create(MatchKind.Rule, MatchOutcome.Unavailable, declared, groupName, null, null,
                prefix + "; proxy group '" + groupName + "' is missing from the compiled engine (fail closed, never DIRECT).");
        }

        GroupSelection selection = ProxyGroupSelector.Select(group, runtime);
        if (selection.IsAvailable)
        {
            return Create(MatchKind.Rule, MatchOutcome.Proxy, declared, groupName, selection.ChosenNode, selection, prefix + "; " + selection.Reason);
        }

        return Create(MatchKind.Rule, MatchOutcome.Unavailable, declared, groupName, null, selection,
            prefix + "; group unavailable (fail closed, never DIRECT): " + selection.Reason);
    }

    private static string DescribeMatch(RuleEvaluation evaluation) =>
        evaluation.Field is null
            ? "the catch-all"
            : evaluation.Field.Value.ToString().ToLowerInvariant() + " '" + evaluation.Value + "'";

    private RuleEvaluation Evaluate(CompiledRule rule, string? domain, IPAddress? ip, int? port, string? process)
    {
        switch (rule.Type)
        {
            case RuleType.GeoIp:
                if (ip is null)
                {
                    return RuleEvaluation.Skip(IpMissingReason(rule.NoResolve));
                }

                foreach (GeoIpDataset dataset in _geoIpDatasets)
                {
                    if (dataset.Matches(rule.Value, ip))
                    {
                        return RuleEvaluation.Hit(MatchField.IpAddress, ip.ToString());
                    }
                }

                return RuleEvaluation.Miss;

            case RuleType.GeoSite:
                if (domain is null)
                {
                    return RuleEvaluation.Skip("domain is unknown");
                }

                foreach (GeoSiteDataset dataset in _geoSiteDatasets)
                {
                    if (dataset.Matches(rule.Value, domain))
                    {
                        return RuleEvaluation.Hit(MatchField.Domain, domain);
                    }
                }

                return RuleEvaluation.Miss;

            case RuleType.RuleSet:
                return EvaluateRuleSet(rule, domain, ip, port, process);

            case RuleType.Match:
                return RuleEvaluation.Hit(null, null);

            default:
                return EvaluateLeaf(rule.Type, rule.Value, rule.Cidr, rule.Port, rule.NoResolve, domain, ip, port, process);
        }
    }

    private RuleEvaluation EvaluateRuleSet(CompiledRule rule, string? domain, IPAddress? ip, int? port, string? process)
    {
        if (!_ruleSetsByName.TryGetValue(rule.Value, out RuleSetDataset? dataset))
        {
            return RuleEvaluation.Skip("RULE-SET '" + rule.Value + "' is not present in the compiled engine");
        }

        List<string>? skipReasons = null;
        foreach (RuleSetEntry entry in dataset.Entries)
        {
            RuleEvaluation evaluation = EvaluateLeaf(entry.Type, entry.Value, entry.Cidr, entry.Port, rule.NoResolve, domain, ip, port, process);
            if (evaluation.Matched)
            {
                return RuleEvaluation.Hit(evaluation.Field, evaluation.Value);
            }

            if (evaluation.Skipped)
            {
                skipReasons ??= new List<string>();
                string reason = evaluation.Reason!;
                if (!skipReasons.Contains(reason))
                {
                    skipReasons.Add(reason);
                }
            }
        }

        return skipReasons is null
            ? RuleEvaluation.Miss
            : RuleEvaluation.Skip("RULE-SET '" + rule.Value + "': " + string.Join("; ", skipReasons));
    }

    private static RuleEvaluation EvaluateLeaf(
        RuleType type,
        string value,
        IpCidr? cidr,
        int? rulePort,
        bool noResolve,
        string? domain,
        IPAddress? ip,
        int? contextPort,
        string? process)
    {
        switch (type)
        {
            case RuleType.Domain:
                if (domain is null)
                {
                    return RuleEvaluation.Skip("domain is unknown");
                }

                return domain.Equals(value, StringComparison.Ordinal)
                    ? RuleEvaluation.Hit(MatchField.Domain, domain)
                    : RuleEvaluation.Miss;

            case RuleType.DomainSuffix:
                if (domain is null)
                {
                    return RuleEvaluation.Skip("domain is unknown");
                }

                return domain.Equals(value, StringComparison.Ordinal) || domain.EndsWith("." + value, StringComparison.Ordinal)
                    ? RuleEvaluation.Hit(MatchField.Domain, domain)
                    : RuleEvaluation.Miss;

            case RuleType.DomainKeyword:
                if (domain is null)
                {
                    return RuleEvaluation.Skip("domain is unknown");
                }

                return domain.Contains(value, StringComparison.Ordinal)
                    ? RuleEvaluation.Hit(MatchField.Domain, domain)
                    : RuleEvaluation.Miss;

            case RuleType.IpCidr:
            case RuleType.IpCidr6:
                if (ip is null)
                {
                    return RuleEvaluation.Skip(IpMissingReason(noResolve));
                }

                return cidr is not null && cidr.Contains(ip)
                    ? RuleEvaluation.Hit(MatchField.IpAddress, ip.ToString())
                    : RuleEvaluation.Miss;

            case RuleType.DstPort:
                if (contextPort is null)
                {
                    return RuleEvaluation.Skip("destination port is unknown");
                }

                return contextPort.Value == rulePort
                    ? RuleEvaluation.Hit(MatchField.Port, contextPort.Value.ToString(CultureInfo.InvariantCulture))
                    : RuleEvaluation.Miss;

            case RuleType.ProcessName:
                if (process is null)
                {
                    return RuleEvaluation.Skip("process name is unknown");
                }

                return process.Equals(value, StringComparison.Ordinal)
                    ? RuleEvaluation.Hit(MatchField.ProcessName, process)
                    : RuleEvaluation.Miss;

            default:
                return RuleEvaluation.Miss;
        }
    }

    private static string IpMissingReason(bool noResolve) =>
        noResolve
            ? "no-resolve: destination IP is unknown and resolution is disabled for this rule"
            : "destination IP is unknown; the engine never resolves DNS";

    private readonly struct RuleEvaluation
    {
        private RuleEvaluation(bool matched, bool skipped, MatchField? field, string? value, string? reason)
        {
            Matched = matched;
            Skipped = skipped;
            Field = field;
            Value = value;
            Reason = reason;
        }

        public bool Matched { get; }
        public bool Skipped { get; }
        public MatchField? Field { get; }
        public string? Value { get; }
        public string? Reason { get; }

        public static RuleEvaluation Miss => default;

        public static RuleEvaluation Hit(MatchField? field, string? value) =>
            new(matched: true, skipped: false, field, value, reason: null);

        public static RuleEvaluation Skip(string reason) =>
            new(matched: false, skipped: true, field: null, value: null, reason);
    }
}
