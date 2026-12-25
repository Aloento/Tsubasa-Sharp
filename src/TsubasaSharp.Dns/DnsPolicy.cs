namespace TsubasaSharp.Dns;

/// <summary>What the DNS layer should do for a question. This is a DNS-only policy, separate from any routing decision.</summary>
public enum DnsPolicyAction
{
    /// <summary>Reject the question explicitly (resolver answers with <see cref="DnsResolverOptions.BlockedRCode"/>).</summary>
    Block,
    /// <summary>Resolve via real direct DNS transports, never via fake-IP.</summary>
    Direct,
    /// <summary>Use fake-IP synthesis for A (when enabled) and otherwise the proxy DNS transports (never direct).</summary>
    Proxy,
}

public enum DnsPolicyMatch
{
    /// <summary>Matches the domain itself and every subdomain (default).</summary>
    Suffix,
    /// <summary>Matches exactly the normalized name.</summary>
    Exact,
    /// <summary>Matches exactly one label in front of the normalized pattern (e.g. a.test for *.example.test).</summary>
    Wildcard,
}

/// <summary>
/// One ordered DNS policy rule. Rules are evaluated first-match-wins. <see cref="Pattern"/> is a DNS
/// suffix, exact name, or wildcard base (a leading "*." is accepted for <see cref="DnsPolicyMatch.Wildcard"/>).
/// When <see cref="Type"/> is set the rule only applies to that QTYPE. A Block rule anywhere before
/// the matching allow/direct/proxy rule blocks the question.
/// </summary>
public sealed record DnsPolicyRule(
    string Pattern, DnsPolicyAction Action, DnsType? Type = null, DnsPolicyMatch Match = DnsPolicyMatch.Suffix);

public sealed record DnsPolicyDecision(DnsPolicyAction Action, DnsPolicyRule? Rule)
{
    /// <summary>True when the default action applied (no rule matched).</summary>
    public bool IsDefault => Rule is null;
}

/// <summary>
/// Domain policy evaluator for DNS decisions only (Block / Direct / Proxy). It deliberately knows
/// nothing about packet routing: the caller must translate routing intent into DNS rules explicitly.
/// Matching is ASCII case-insensitive and independent of trailing dots. If no rule matches, the
/// default action applies (default: Proxy — fail-closed, unknown domains never go direct by accident).
/// </summary>
public sealed class DnsPolicy
{
    private readonly Rule[] _rules;
    private readonly DnsPolicyRule[] _publicRules;

    public DnsPolicy(IEnumerable<DnsPolicyRule> rules, DnsPolicyAction defaultAction = DnsPolicyAction.Proxy)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ValidateAction(defaultAction, nameof(defaultAction));
        DefaultAction = defaultAction;
        var compiled = new List<Rule>();
        var originals = new List<DnsPolicyRule>();
        foreach (DnsPolicyRule? rule in rules)
        {
            if (rule is null)
                throw new ArgumentException("Policy rules cannot contain null entries.", nameof(rules));
            ValidateAction(rule.Action, nameof(rules));
            compiled.Add(Compile(rule));
            originals.Add(rule);
        }
        _rules = compiled.ToArray();
        _publicRules = originals.ToArray();
    }

    public DnsPolicyAction DefaultAction { get; }

    /// <summary>The rules exactly as supplied, in evaluation order.</summary>
    public IReadOnlyList<DnsPolicyRule> Rules => _publicRules;

    /// <summary>Evaluates rules in order. <paramref name="type"/> null means type-constrained rules do not match.</summary>
    public DnsPolicyDecision Evaluate(string name, DnsType? type = null)
    {
        if (DnsName.TryNormalize(name, out string domain))
        {
            foreach (Rule rule in _rules)
            {
                if (rule.Type is DnsType wanted && (type is not DnsType actual || actual != wanted))
                    continue;
                if (rule.Matches(domain))
                    return new DnsPolicyDecision(rule.Source.Action, rule.Source);
            }
        }
        return new DnsPolicyDecision(DefaultAction, null);
    }

    private static void ValidateAction(DnsPolicyAction action, string paramName)
    {
        if (action is not (DnsPolicyAction.Block or DnsPolicyAction.Direct or DnsPolicyAction.Proxy))
            throw new ArgumentOutOfRangeException(paramName, "Unknown DNS policy action.");
    }

    private static Rule Compile(DnsPolicyRule rule)
    {
        if (string.IsNullOrWhiteSpace(rule.Pattern))
            throw new ArgumentException("A DNS policy rule needs a non-empty Pattern.", nameof(rule));
        string pattern = rule.Pattern.Trim();
        DnsPolicyMatch match = rule.Match;
        if (match == DnsPolicyMatch.Wildcard && pattern.StartsWith("*.", StringComparison.Ordinal))
            pattern = pattern[2..];
        else if (match != DnsPolicyMatch.Wildcard && pattern.StartsWith("*.", StringComparison.Ordinal))
            throw new ArgumentException("A '*.' pattern requires DnsPolicyMatch.Wildcard (or use Suffix/Exact without '*.').", nameof(rule));
        if (!DnsName.TryNormalize(pattern, out string normalized))
            throw new ArgumentException("The policy rule pattern '" + rule.Pattern + "' is not a valid DNS name.", nameof(rule));
        if (match == DnsPolicyMatch.Wildcard && normalized == ".")
            throw new ArgumentException("A wildcard rule needs a non-root base domain.", nameof(rule));
        if (match is not (DnsPolicyMatch.Suffix or DnsPolicyMatch.Exact or DnsPolicyMatch.Wildcard))
            throw new ArgumentOutOfRangeException(nameof(rule), "Unknown DNS policy match kind.");
        return new Rule(rule, normalized);
    }

    private sealed class Rule
    {
        private readonly string _pattern;
        private readonly DnsPolicyMatch _match;

        public Rule(DnsPolicyRule source, string normalizedPattern)
        {
            Source = source;
            _pattern = normalizedPattern;
            _match = source.Match;
            Type = source.Type;
        }

        public DnsPolicyRule Source { get; }
        public DnsType? Type { get; }

        public bool Matches(string normalizedDomain)
        {
            switch (_match)
            {
                case DnsPolicyMatch.Exact:
                    return string.Equals(normalizedDomain, _pattern, StringComparison.Ordinal);
                case DnsPolicyMatch.Wildcard:
                {
                    if (normalizedDomain == "." || normalizedDomain.Length <= _pattern.Length + 1)
                        return false;
                    if (!normalizedDomain.EndsWith(_pattern, StringComparison.Ordinal))
                        return false;
                    int prefixLength = normalizedDomain.Length - _pattern.Length - 1;
                    if (prefixLength <= 0 || normalizedDomain[prefixLength] != '.')
                        return false;
                    return normalizedDomain.AsSpan(0, prefixLength).IndexOf('.') < 0;
                }
                default:
                    return DnsName.MatchesSuffix(normalizedDomain, _pattern);
            }
        }
    }
}
