using TsubasaSharp.Dns;
using TsubasaSharp.Rules;

namespace TsubasaSharp.Routing;

/// <summary>
/// Records where DNS-policy translation stopped because a rule cannot be represented safely.
/// Rules after <see cref="RuleIndex"/> are deliberately not translated.
/// </summary>
public sealed record DnsPolicyBridgeGap(int RuleIndex, RuleType RuleType, string Reason);

/// <summary>Result of translating routing rules into a DNS-only policy.</summary>
public sealed record DnsPolicyBridgeResult(
    DnsPolicy Policy,
    IReadOnlyList<int> TranslatedRuleIndexes,
    DnsPolicyBridgeGap? StopGap)
{
    /// <summary>The translated ordered DNS policy rules.</summary>
    public IReadOnlyList<DnsPolicyRule> Rules => Policy.Rules;

    /// <summary>Always <see cref="DnsPolicyAction.Proxy"/> for policies built by this bridge.</summary>
    public DnsPolicyAction DefaultAction => Policy.DefaultAction;

    /// <summary>The rule index where translation stopped, or null when it reached the end.</summary>
    public int? TranslationStoppedAtRuleIndex => StopGap?.RuleIndex;
}

/// <summary>
/// Builds a conservative <see cref="DnsPolicy"/> from the simple domain rules of a
/// <see cref="RuleEngine"/>: DOMAIN becomes Exact, DOMAIN-SUFFIX becomes Suffix, DIRECT
/// becomes Direct, PROXY becomes Proxy and REJECT becomes Block. Order is preserved so the
/// first matching domain rule still wins.
///
/// Non-domain rules (IP-CIDR, IP-CIDR6, DST-PORT, GEOIP, PROCESS-NAME) have no DNS-only
/// equivalent and are ignored; they can never change DNS policy. RULE-SET, GEOSITE and
/// DOMAIN-KEYWORD may match domains in ways DnsPolicy cannot express; translation stops at
/// the first such rule so a later DIRECT rule cannot bypass an earlier untranslatable
/// matcher. MATCH is also not translated: the DNS default is always Proxy, even when the
/// catch-all routing action is DIRECT or REJECT. The stop is exposed in the result.
///
/// This is a one-way, best-effort projection of routing intent, not a complete rule
/// equivalence. Unsupported rules err toward Proxy DNS (fail-closed), never toward Direct.
/// RuleEngine reloads are not observed: callers rebuild the policy and resolver themselves.
/// </summary>
public static class DnsPolicyRoutingBridge
{
    /// <summary>Translate an engine, returning the policy plus traceability for translation gaps.</summary>
    public static DnsPolicyBridgeResult Build(RuleEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        var rules = new List<DnsPolicyRule>();
        var translated = new List<int>();
        DnsPolicyBridgeGap? stop = null;

        foreach (CompiledRule rule in engine.Rules)
        {
            if (rule.Type is RuleType.Domain or RuleType.DomainSuffix)
            {
                DnsPolicyAction? action = MapAction(rule.Action.Kind);
                if (action is null)
                {
                    stop = new DnsPolicyBridgeGap(
                        rule.Index, rule.Type,
                        "The rule action is not supported; translation stopped and the DNS default remains PROXY.");
                    break;
                }

                DnsPolicyMatch match = rule.Type == RuleType.Domain
                    ? DnsPolicyMatch.Exact
                    : DnsPolicyMatch.Suffix;
                rules.Add(new DnsPolicyRule(rule.Value, action.Value, Type: null, Match: match));
                translated.Add(rule.Index);
                continue;
            }

            if (rule.Type is RuleType.IpCidr or RuleType.IpCidr6 or RuleType.DstPort or RuleType.GeoIp or RuleType.ProcessName)
                continue;

            // Domain-capable matchers that cannot be expressed, MATCH, or an unknown type:
            // stop before any later rule can turn an untranslated matcher into DIRECT DNS.
            stop = new DnsPolicyBridgeGap(rule.Index, rule.Type, StopReason(rule.Type));
            break;
        }

        var policy = new DnsPolicy(rules, DnsPolicyAction.Proxy);
        return new DnsPolicyBridgeResult(policy, translated.AsReadOnly(), stop);
    }

    /// <summary>Convenience wrapper returning only the translated policy.</summary>
    public static DnsPolicy CreatePolicy(RuleEngine engine) => Build(engine).Policy;

    private static DnsPolicyAction? MapAction(RuleActionKind kind) => kind switch
    {
        RuleActionKind.Direct => DnsPolicyAction.Direct,
        RuleActionKind.Reject => DnsPolicyAction.Block,
        RuleActionKind.Proxy => DnsPolicyAction.Proxy,
        _ => null,
    };

    private static string StopReason(RuleType type) => type switch
    {
        RuleType.DomainKeyword =>
            "DOMAIN-KEYWORD cannot be expressed by DnsPolicy and may shadow later rules; translation stopped at this rule.",
        RuleType.GeoSite =>
            "GEOSITE is a dataset matcher whose domain semantics cannot be expressed by DnsPolicy; translation stopped at this rule.",
        RuleType.RuleSet =>
            "RULE-SET may contain domain matchers that cannot be expanded here; translation stopped at this rule.",
        RuleType.Match =>
            "MATCH is a catch-all and is not translated; the DNS default remains the fail-closed PROXY.",
        _ =>
            "This rule type is not a supported domain matcher; translation stopped at this rule.",
    };
}
