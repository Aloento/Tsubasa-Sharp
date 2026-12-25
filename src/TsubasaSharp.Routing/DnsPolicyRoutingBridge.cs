using TsubasaSharp.Dns;
using TsubasaSharp.Rules;

namespace TsubasaSharp.Routing;

/// <summary>
/// Why a <see cref="DnsPolicyRoutingBridge"/> could not translate every rule that precedes the MATCH rule.
/// Translation stops at the first such rule and the DNS default stays <see cref="DnsPolicyAction.Proxy"/> so
/// that no later rule (including MATCH) can be applied by accident.
/// </summary>
public sealed record DnsPolicyBridgeGap(int RuleIndex, RuleType RuleType, string Reason);

/// <summary>
/// Result of translating a compiled <see cref="RuleEngine"/> into DNS-only policy.
/// </summary>
/// <param name="Policy">
/// Policy built from the translated rules and the default action. Rules are in engine order.
/// </param>
/// <param name="TranslatedRuleIndexes">
/// Zero-based engine rule indexes that contributed rules or the default action (the MATCH index is
/// included when it was reached). Rules that were ignored as non-domain or came after a gap are absent.
/// </param>
/// <param name="StopGap">The first rule where translation stopped, or null when translation reached MATCH or the end of the rules.</param>
public sealed record DnsPolicyBridgeResult(
    DnsPolicy Policy,
    IReadOnlyList<int> TranslatedRuleIndexes,
    DnsPolicyBridgeGap? StopGap)
{
    /// <summary>
    /// DNS policy rules translated from the engine up to the first gap or MATCH rule. Non-domain rules are
    /// omitted; expanded GEOSITE/RULE-SET domain entries appear in dataset order at the position of their
    /// owning rule. The final MATCH rule is represented by <see cref="DefaultAction"/> and is never appended
    /// as an explicit rule.
    /// </summary>
    public IReadOnlyList<DnsPolicyRule> Rules => Policy.Rules;

    /// <summary>
    /// Action for names no translated rule matched. It is derived from the engine's MATCH rule
    /// (DIRECT/REJECT/PROXY(g) map to Direct/Block/Proxy) only when translation reached MATCH without a gap;
    /// otherwise it stays the fail-closed <see cref="DnsPolicyAction.Proxy"/>.
    /// </summary>
    public DnsPolicyAction DefaultAction => Policy.DefaultAction;

    /// <summary>The rule index where translation stopped, or null when translation reached MATCH or the end.</summary>
    public int? TranslationStoppedAtRuleIndex => StopGap?.RuleIndex;
}

/// <summary>
/// Translates a compiled <see cref="RuleEngine"/> into a DNS policy that mirrors the engine's domain routing.
/// </summary>
/// <remarks>
/// In a DNS-only context (a domain name and no IP, port or process information) the engine skips
/// IP-CIDR/IP-CIDR6/DST-PORT/GEOIP/PROCESS-NAME rules because their conditions can never be satisfied and
/// evaluation continues with the next rule. The bridge does the same: these rule types are omitted without
/// stopping. Domain-capable rules are mapped one-to-one:
/// DOMAIN to <see cref="DnsPolicyMatch.Exact"/>, DOMAIN-SUFFIX to <see cref="DnsPolicyMatch.Suffix"/>,
/// DOMAIN-KEYWORD to <see cref="DnsPolicyMatch.Keyword"/>; GEOSITE and RULE-SET rules are expanded into
/// rules at the original position, using each dataset entry's own match kind (DOMAIN, DOMAIN-SUFFIX,
/// DOMAIN-KEYWORD or DOMAIN-REGEX). Entries of a RULE-SET that are not domain rules are skipped because
/// they can never match a DNS-only query. The first matching policy rule therefore has the same action as
/// the first matching engine rule for every domain reachable through DNS.
///
/// Supported action kinds are DIRECT, REJECT and PROXY to a declared group. The engine's MATCH rule maps
/// to <see cref="DnsPolicyBridgeResult.DefaultAction"/> (DIRECT/Direct, REJECT/Block, PROXY/Proxy) instead
/// of being appended as a catch-all rule, so an engine with only MATCH,PROXY yields an empty rule list and
/// the caller can see the requested default separately. If the engine has no MATCH rule, or translation
/// stops at a gap before MATCH (missing GEOSITE/RULE-SET dataset, an unsupported action kind, or an unsupported
/// rule type), the default remains PROXY; this is deliberately fail-closed and later rules are not used.
///
/// Gaps: GEOSITE entries whose site is absent from every compiled GEOSITE dataset, RULE-SET names that are
/// absent from the engine, rule types other than the ones listed above, and action kinds other than DIRECT,
/// REJECT and PROXY(group). A valid RULE-SET with no domain entries is fully translated (it contributes no
/// rules, like a non-domain rule) and does not create a gap.
/// 
/// END-TO-END CAVEAT FOR DIRECT: this bridge only translates DNS decisions. A domain-bearing DIRECT rule
/// becomes <see cref="DnsPolicyAction.Direct"/>, so the resolver answers via direct DNS with a real address.
/// Unless the flow layer retains the original domain and opens the direct connection by that domain
/// (domain-aware DIRECT), the subsequent RuleFlowRouter decision sees an IP without a domain, cannot match
/// the DIRECT rule again, and may fall through to a later MATCH,PROXY. Do not accept DOMAIN,
/// DOMAIN-SUFFIX, DOMAIN-KEYWORD, GEOSITE or domain-capable RULE-SET rules with DIRECT in the CLI/tunnel
/// validation until that flow-layer behavior exists. MATCH,DIRECT is consistent end-to-end (unmatched DNS
/// queries use Direct; unmatched flows reach the MATCH,DIRECT rule at the IP stage), and non-domain DIRECT
/// rules are omitted from DNS policy and evaluated later on IP flows as usual.
/// </remarks>
public static class DnsPolicyRoutingBridge
{
    /// <summary>Translates <paramref name="engine"/> into DNS-only policy.</summary>
    public static DnsPolicyBridgeResult Build(RuleEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);

        var rules = new List<DnsPolicyRule>();
        var translated = new List<int>();
        DnsPolicyAction defaultAction = DnsPolicyAction.Proxy;
        DnsPolicyBridgeGap? gap = null;

        foreach (CompiledRule rule in engine.Rules)
        {
            if (rule.Type == RuleType.Match)
            {
                DnsPolicyAction? matchAction = MapAction(rule.Action.Kind);
                if (matchAction is null)
                {
                    gap = new DnsPolicyBridgeGap(
                        rule.Index, rule.Type,
                        "The MATCH action kind is not supported by DNS policy; the default stays fail-closed PROXY.");
                    break;
                }

                defaultAction = matchAction.Value;
                translated.Add(rule.Index);
                break;
            }

            // A DNS query carries only a domain name and query type. These rules cannot match in that
            // context, so the engine's evaluator continues past them; the bridge omits them as well.
            if (IsNonDomainRule(rule.Type))
                continue;

            DnsPolicyAction? action = MapAction(rule.Action.Kind);
            if (action is null)
            {
                gap = new DnsPolicyBridgeGap(
                    rule.Index, rule.Type,
                    "The rule action kind is not supported by DNS policy; translation stopped and the default stays fail-closed PROXY.");
                break;
            }

            switch (rule.Type)
            {
                case RuleType.Domain:
                    rules.Add(new DnsPolicyRule(rule.Value, action.Value, Match: DnsPolicyMatch.Exact));
                    translated.Add(rule.Index);
                    break;

                case RuleType.DomainSuffix:
                    rules.Add(new DnsPolicyRule(rule.Value, action.Value, Match: DnsPolicyMatch.Suffix));
                    translated.Add(rule.Index);
                    break;

                case RuleType.DomainKeyword:
                    rules.Add(new DnsPolicyRule(rule.Value, action.Value, Match: DnsPolicyMatch.Keyword));
                    translated.Add(rule.Index);
                    break;

                case RuleType.GeoSite:
                    gap = TranslateGeoSite(engine, rule, action.Value, rules);
                    if (gap is null)
                        translated.Add(rule.Index);
                    break;

                case RuleType.RuleSet:
                    gap = TranslateRuleSet(engine, rule, action.Value, rules);
                    if (gap is null)
                        translated.Add(rule.Index);
                    break;

                default:
                    gap = new DnsPolicyBridgeGap(
                        rule.Index, rule.Type,
                        "This rule type has no DNS-only domain semantics; translation stopped and the default stays fail-closed PROXY.");
                    break;
            }

            if (gap is not null)
                break;
        }

        var policy = new DnsPolicy(rules, defaultAction);
        return new DnsPolicyBridgeResult(policy, translated.AsReadOnly(), gap);
    }

    /// <summary>Convenience wrapper returning only the translated policy (including its mapped default action).</summary>
    public static DnsPolicy CreatePolicy(RuleEngine engine) => Build(engine).Policy;

    private static bool IsNonDomainRule(RuleType type) => type is
        RuleType.IpCidr or
        RuleType.IpCidr6 or
        RuleType.DstPort or
        RuleType.GeoIp or
        RuleType.ProcessName;

    private static DnsPolicyAction? MapAction(RuleActionKind kind) => kind switch
    {
        RuleActionKind.Direct => DnsPolicyAction.Direct,
        RuleActionKind.Reject => DnsPolicyAction.Block,
        RuleActionKind.Proxy => DnsPolicyAction.Proxy,
        _ => null,
    };

    private static DnsPolicyBridgeGap? TranslateGeoSite(
        RuleEngine engine,
        CompiledRule rule,
        DnsPolicyAction action,
        List<DnsPolicyRule> rules)
    {
        int before = rules.Count;
        foreach (GeoSiteDataset dataset in engine.GeoSiteDatasets)
        {
            foreach (GeoSiteEntry entry in dataset.Entries)
            {
                if (!string.Equals(entry.Site, rule.Value, StringComparison.Ordinal))
                    continue;

                DnsPolicyMatch? match = entry.MatchKind switch
                {
                    GeoSiteMatchKind.Domain => DnsPolicyMatch.Exact,
                    GeoSiteMatchKind.DomainSuffix => DnsPolicyMatch.Suffix,
                    GeoSiteMatchKind.DomainKeyword => DnsPolicyMatch.Keyword,
                    GeoSiteMatchKind.DomainRegex => DnsPolicyMatch.Regex,
                    _ => null,
                };
                if (match is null)
                {
                    return new DnsPolicyBridgeGap(
                        rule.Index, rule.Type,
                        "A GEOSITE entry uses an unsupported match kind; translation stopped and the default stays fail-closed PROXY.");
                }

                rules.Add(new DnsPolicyRule(entry.Value, action, Match: match.Value));
            }
        }

        return rules.Count == before
            ? new DnsPolicyBridgeGap(
                rule.Index, rule.Type,
                "The GEOSITE site is not present in any compiled GEOSITE dataset; translation stopped and the default stays fail-closed PROXY.")
            : null;
    }

    private static DnsPolicyBridgeGap? TranslateRuleSet(
        RuleEngine engine,
        CompiledRule rule,
        DnsPolicyAction action,
        List<DnsPolicyRule> rules)
    {
        if (!engine.TryGetRuleSet(rule.Value, out RuleSetDataset? dataset) || dataset is null)
        {
            return new DnsPolicyBridgeGap(
                rule.Index, rule.Type,
                "The RULE-SET dataset is not present in the engine; translation stopped and the default stays fail-closed PROXY.");
        }

        foreach (RuleSetEntry entry in dataset.Entries)
        {
            DnsPolicyMatch? match = entry.Type switch
            {
                RuleType.Domain => DnsPolicyMatch.Exact,
                RuleType.DomainSuffix => DnsPolicyMatch.Suffix,
                RuleType.DomainKeyword => DnsPolicyMatch.Keyword,
                _ => null,
            };
            if (match is null)
                continue;

            rules.Add(new DnsPolicyRule(entry.Value, action, Match: match.Value));
        }

        return null;
    }
}
