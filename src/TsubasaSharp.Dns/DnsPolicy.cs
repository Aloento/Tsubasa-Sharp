using System.Text.RegularExpressions;

namespace TsubasaSharp.Dns;

/// <summary>What the DNS layer should do for a question. This is a DNS-only policy, separate from any routing decision.</summary>
public enum DnsPolicyAction
{
    /// <summary>Reject the question explicitly (resolver answers with <see cref="DnsResolverOptions.BlockedRCode"/>).</summary>
    Block,
    /// <summary>Resolve via real direct DNS transports, never via fake-IP.</summary>
    Direct,
    /// <summary>Use fake-IP synthesis for A when enabled. Other questions use proxy DNS transports (never direct); with fake-IP enabled and no proxy transports configured they receive an empty NODATA response. In fake-IP mode, real address records (A/AAAA in every section and SVCB/HTTPS address hints) are stripped from proxy-tier answers.</summary>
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

    /// <summary>
    /// Case-insensitive substring of the normalized domain without its trailing dot (the same semantics as
    /// the routing language's DOMAIN-KEYWORD). The pattern is a keyword, not a DNS name, so it is not
    /// validated as one; it must be non-empty, at most 253 characters and contain no whitespace, control
    /// characters or commas.
    /// </summary>
    Keyword,

    /// <summary>
    /// A .NET regular expression evaluated (with <see cref="RegexOptions.IgnoreCase"/>,
    /// <c>CultureInvariant</c> and <c>NonBacktracking</c>) against the normalized, lower-case domain
    /// without its trailing dot. Patterns that the non-backtracking engine cannot compile are rejected
    /// when the policy is constructed; there is no backtracking fallback.
    /// </summary>
    Regex,
}

/// <summary>
/// One ordered DNS policy rule. Rules are evaluated first-match-wins. <see cref="Pattern"/> is a DNS
/// suffix, exact name, wildcard base (a leading "*." is accepted for <see cref="DnsPolicyMatch.Wildcard"/>),
/// keyword or regular expression. Name-based patterns are canonicalized as DNS names; keyword and regex
/// patterns are matched against the canonical name without its trailing dot.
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

        if (match == DnsPolicyMatch.Keyword)
        {
            if (pattern.Length > 253)
                throw new ArgumentException("A keyword policy rule cannot be longer than 253 characters.", nameof(rule));
            foreach (char c in pattern)
            {
                if (char.IsWhiteSpace(c) || char.IsControl(c) || c == ',')
                    throw new ArgumentException("A keyword policy rule cannot contain whitespace, a control character, or a comma.", nameof(rule));
            }

            string keyword = pattern.ToLowerInvariant();
            return new Rule(rule, keyword, keyword, null);
        }

        if (match == DnsPolicyMatch.Regex)
        {
            if (pattern.Length > 1024)
                throw new ArgumentException("A regex policy rule cannot be longer than 1024 characters.", nameof(rule));
            Regex regex;
            try
            {
                regex = new Regex(
                    pattern,
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                throw new ArgumentException("The policy rule regex is invalid or not supported by the non-backtracking engine.", nameof(rule), ex);
            }

            return new Rule(rule, pattern, null, regex);
        }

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
        return new Rule(rule, normalized, null, null);
    }

    private sealed class Rule
    {
        private readonly string _pattern;
        private readonly string? _keyword;
        private readonly Regex? _regex;
        private readonly DnsPolicyMatch _match;

        public Rule(DnsPolicyRule source, string normalizedPattern, string? keyword, Regex? regex)
        {
            Source = source;
            _pattern = normalizedPattern;
            _keyword = keyword;
            _regex = regex;
            _match = source.Match;
            Type = source.Type;
        }

        public DnsPolicyRule Source { get; }
        public DnsType? Type { get; }

        public bool Matches(string normalizedDomain)
        {
            if (_match is DnsPolicyMatch.Keyword or DnsPolicyMatch.Regex)
            {
                string bare = normalizedDomain == "." ? string.Empty : normalizedDomain[..^1];
                return _match == DnsPolicyMatch.Keyword
                    ? bare.Contains(_keyword!, StringComparison.Ordinal)
                    : _regex!.IsMatch(bare);
            }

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
