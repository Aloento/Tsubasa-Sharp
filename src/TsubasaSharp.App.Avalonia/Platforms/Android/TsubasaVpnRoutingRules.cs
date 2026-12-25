using System.Text;
using TsubasaSharp.Rules;
using TsubasaSharp.Routing;

namespace TsubasaSharp.App.Avalonia.Platforms.Android;

/// <summary>The one compiled routing engine and its DNS projection, shared by flows and intercepted DNS.</summary>
internal sealed record TsubasaVpnRoutingPlan(RuleEngine Engine, DnsPolicyBridgeResult Bridge);

/// <summary>
/// Compiles and validates user routing rules for the Android VPN. The Android host only supports rules
/// whose decision is identical for a DNS name and the later fake-IP restored flow: MATCH, domain rules,
/// regex-free GEOSITE sites, and domain-only RULE-SET datasets with PROXY(group) or REJECT actions.
/// DIRECT is refused even for MATCH (stricter than the CLI's protected MATCH,DIRECT path) so declared
/// domains and resolved destinations cannot diverge. The compiled engine is reused for both the flow
/// router and the DNS policy; a bridge gap is rejected fail-closed.
/// </summary>
internal static class TsubasaVpnRoutingRules
{
    /// <summary>Returns the safe all-proxy default for null or blank input.</summary>
    public static string Normalize(string? rulesText) =>
        string.IsNullOrWhiteSpace(rulesText) ? TsubasaVpnOptions.DefaultRoutingRules : rulesText;

    /// <summary>Compiles the supplied rules against the given (default built-in) datasets and validates the DNS/flow guard.</summary>
    public static TsubasaVpnRoutingPlan Compile(string? rulesText, RuleEngineOptions? engineOptions = null)
    {
        string text = Normalize(rulesText);
        if (Encoding.UTF8.GetByteCount(text) > TsubasaVpnOptions.MaximumRoutingRulesBytes)
            throw new TsubasaVpnConfigurationException(
                $"The Android routing rules must not exceed {TsubasaVpnOptions.MaximumRoutingRulesBytes} UTF-8 bytes.");

        RuleCompileResult compiled = RuleEngine.Compile(text, engineOptions);
        if (!compiled.Success || compiled.Engine is null)
        {
            string diagnostics = string.Join("; ", compiled.Diagnostics.Take(4).Select(static diagnostic => diagnostic.ToString()));
            throw new TsubasaVpnConfigurationException("The Android routing rules could not be compiled: " + diagnostics);
        }

        RuleEngine engine = compiled.Engine;
        ValidateRuleShapes(engine);
        DnsPolicyBridgeResult bridge = DnsPolicyRoutingBridge.Build(engine);
        if (bridge.StopGap is { } gap)
        {
            throw new TsubasaVpnConfigurationException(
                $"Android routing rule {gap.RuleIndex} ({gap.RuleType}) cannot be applied consistently to DNS and flows; only PROXY or REJECT domain rules and a final MATCH rule are supported.");
        }

        return new TsubasaVpnRoutingPlan(engine, bridge);
    }

    private static void ValidateRuleShapes(RuleEngine engine)
    {
        foreach (CompiledRule rule in engine.Rules)
        {
            if (rule.Action.Kind == RuleActionKind.Direct)
            {
                throw Unsupported(rule, "DIRECT is not supported by the Android VPN; use PROXY(group) or REJECT so DNS and flow routing agree.");
            }

            if (rule.Action.Kind is not (RuleActionKind.Proxy or RuleActionKind.Reject))
                throw Unsupported(rule, "only PROXY(group) and REJECT actions are supported.");

            if (rule.Type == RuleType.Match)
                continue;

            switch (rule.Type)
            {
                case RuleType.Domain:
                case RuleType.DomainSuffix:
                case RuleType.DomainKeyword:
                    continue;
                case RuleType.GeoSite:
                    ValidateGeoSiteRule(engine, rule);
                    continue;
                case RuleType.RuleSet:
                    ValidateRuleSetRule(engine, rule);
                    continue;
                default:
                    throw Unsupported(rule,
                        "only MATCH, DOMAIN, DOMAIN-SUFFIX, DOMAIN-KEYWORD, regex-free GEOSITE and domain-only RULE-SET rules are supported; IP, port and process rules are refused because DNS and flow routing would disagree under fake-IP.");
            }
        }
    }

    private static void ValidateGeoSiteRule(RuleEngine engine, CompiledRule rule)
    {
        bool found = false;
        foreach (GeoSiteDataset dataset in engine.GeoSiteDatasets)
        {
            foreach (GeoSiteEntry entry in dataset.Entries)
            {
                if (!string.Equals(entry.Site, rule.Value, StringComparison.Ordinal))
                    continue;

                found = true;
                if (entry.MatchKind == GeoSiteMatchKind.DomainRegex)
                {
                    throw Unsupported(rule,
                        $"GEOSITE site '{rule.Value}' contains a DOMAIN-REGEX entry; regex-bearing sites are refused because their DNS and flow semantics are not supported consistently.");
                }

                if (entry.MatchKind is not (GeoSiteMatchKind.Domain or GeoSiteMatchKind.DomainSuffix or GeoSiteMatchKind.DomainKeyword))
                    throw Unsupported(rule, $"GEOSITE site '{rule.Value}' contains an unsupported match kind.");
            }
        }

        if (!found)
            throw Unsupported(rule, $"GEOSITE site '{rule.Value}' is not present in the configured datasets.");
    }

    private static void ValidateRuleSetRule(RuleEngine engine, CompiledRule rule)
    {
        if (!engine.TryGetRuleSet(rule.Value, out RuleSetDataset? dataset) || dataset is null)
            throw Unsupported(rule, $"RULE-SET dataset '{rule.Value}' is not present in the configured datasets.");

        foreach (RuleSetEntry entry in dataset.Entries)
        {
            if (entry.Type is not (RuleType.Domain or RuleType.DomainSuffix or RuleType.DomainKeyword))
            {
                throw Unsupported(rule,
                    $"RULE-SET '{rule.Value}' contains a non-domain {entry.Type} entry; only domain-only RULE-SET datasets (DOMAIN, DOMAIN-SUFFIX, DOMAIN-KEYWORD) are supported.");
            }
        }
    }

    private static TsubasaVpnConfigurationException Unsupported(CompiledRule rule, string reason) =>
        new($"Android routing rule {rule.Index} ({rule.Type},{rule.Action.Kind}) is refused: {reason}");
}
