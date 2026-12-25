using Xunit;

namespace TsubasaSharp.Dns.Tests;

public sealed class DnsPolicyTests
{
    private static readonly DnsPolicyRule[] OrderedRules =
    [
        new("ads.example.test", DnsPolicyAction.Block),
        new("ads.example.test", DnsPolicyAction.Direct),
        new("exact.example.test", DnsPolicyAction.Direct, Match: DnsPolicyMatch.Exact),
        new("exact.example.test", DnsPolicyAction.Block, Match: DnsPolicyMatch.Exact),
        new("*.cdn.example.test", DnsPolicyAction.Direct, Match: DnsPolicyMatch.Wildcard),
        new("typed.example.test", DnsPolicyAction.Block, Type: DnsType.TXT),
        new("*.typed-wild.example.test", DnsPolicyAction.Block, Type: DnsType.AAAA, Match: DnsPolicyMatch.Wildcard),
    ];

    [Fact]
    public void Evaluate_FirstMatchWins_AndSuffixMatchesSubdomains()
    {
        var policy = new DnsPolicy(OrderedRules);
        Assert.Equal(7, policy.Rules.Count);
        Assert.Same(OrderedRules[0], policy.Rules[0]);
        Assert.Equal(DnsPolicyAction.Proxy, policy.DefaultAction);

        DnsPolicyDecision blocked = policy.Evaluate("ads.example.test", DnsType.A);
        Assert.Equal(DnsPolicyAction.Block, blocked.Action);
        Assert.Same(OrderedRules[0], blocked.Rule);
        Assert.False(blocked.IsDefault);

        DnsPolicyDecision sub = policy.Evaluate("TRACKER.ADS.Example.TEST.", DnsType.TXT);
        Assert.Equal(DnsPolicyAction.Block, sub.Action);
        Assert.Same(OrderedRules[0], sub.Rule);

        DnsPolicyDecision exact = policy.Evaluate("exact.example.test", DnsType.A);
        Assert.Equal(DnsPolicyAction.Direct, exact.Action);
        Assert.Same(OrderedRules[2], exact.Rule);
        Assert.Equal(DnsPolicyAction.Proxy, policy.Evaluate("sub.exact.example.test", DnsType.A).Action);
        Assert.Equal(DnsPolicyAction.Direct, policy.Evaluate("EXACT.example.test.", DnsType.TXT).Action);
    }

    [Fact]
    public void Evaluate_WildcardMatchesExactlyOneLabel_AndNotTheBareName()
    {
        var policy = new DnsPolicy(OrderedRules);
        DnsPolicyDecision one = policy.Evaluate("a.cdn.example.test", DnsType.A);
        Assert.Equal(DnsPolicyAction.Direct, one.Action);
        Assert.Same(OrderedRules[4], one.Rule);
        Assert.Equal(DnsPolicyAction.Direct, policy.Evaluate("A.CDN.Example.Test.", DnsType.TXT).Action);
        Assert.Equal(DnsPolicyAction.Proxy, policy.Evaluate("a.b.cdn.example.test", DnsType.A).Action);
        Assert.Equal(DnsPolicyAction.Proxy, policy.Evaluate("cdn.example.test", DnsType.A).Action);
        Assert.Equal(DnsPolicyAction.Proxy, policy.Evaluate("badexample.test", DnsType.A).Action);
    }

    [Fact]
    public void Evaluate_TypeConstraintOnlyMatchesThatQType()
    {
        var policy = new DnsPolicy(OrderedRules);
        Assert.Equal(DnsPolicyAction.Proxy, policy.Evaluate("typed.example.test", DnsType.A).Action);
        Assert.Equal(DnsPolicyAction.Block, policy.Evaluate("typed.example.test", DnsType.TXT).Action);
        Assert.Equal(DnsPolicyAction.Proxy, policy.Evaluate("typed.example.test", DnsType.AAAA).Action);
        Assert.Equal(DnsPolicyAction.Proxy, policy.Evaluate("typed.example.test").Action);

        DnsPolicyDecision typedWildcard = policy.Evaluate("x.typed-wild.example.test", DnsType.AAAA);
        Assert.Equal(DnsPolicyAction.Block, typedWildcard.Action);
        Assert.Same(OrderedRules[6], typedWildcard.Rule);
        Assert.Equal(DnsPolicyAction.Proxy, policy.Evaluate("x.typed-wild.example.test", DnsType.A).Action);
        Assert.Equal(DnsPolicyAction.Proxy, policy.Evaluate("x.y.typed-wild.example.test", DnsType.AAAA).Action);
    }

    [Fact]
    public void Evaluate_UsesConfiguredDefaultForUnmatchedAndInvalidNames()
    {
        var proxyDefault = new DnsPolicy(OrderedRules);
        DnsPolicyDecision unmatched = proxyDefault.Evaluate("other.example.test", DnsType.A);
        Assert.Equal(DnsPolicyAction.Proxy, unmatched.Action);
        Assert.Null(unmatched.Rule);
        Assert.True(unmatched.IsDefault);
        Assert.True(proxyDefault.Evaluate("bad..name", DnsType.A).IsDefault);
        Assert.True(proxyDefault.Evaluate("", DnsType.A).IsDefault);

        var directDefault = new DnsPolicy([], DnsPolicyAction.Direct);
        DnsPolicyDecision none = directDefault.Evaluate("anything.example.test", DnsType.A);
        Assert.Equal(DnsPolicyAction.Direct, none.Action);
        Assert.True(none.IsDefault);
        Assert.Equal(DnsPolicyAction.Proxy, new DnsPolicy([]).Evaluate("x.test", DnsType.A).Action);
    }

    [Fact]
    public void Constructor_ValidatesRulesAndActions()
    {
        Assert.Throws<ArgumentNullException>(() => new DnsPolicy(null!));
        Assert.Throws<ArgumentException>(() => new DnsPolicy([new DnsPolicyRule("bad..name", DnsPolicyAction.Block)]));
        Assert.Throws<ArgumentException>(() => new DnsPolicy([new DnsPolicyRule("", DnsPolicyAction.Block)]));
        Assert.Throws<ArgumentException>(() => new DnsPolicy([new DnsPolicyRule("   ", DnsPolicyAction.Block)]));
        Assert.Throws<ArgumentException>(() => new DnsPolicy([new DnsPolicyRule(null!, DnsPolicyAction.Block)]));
        Assert.Throws<ArgumentException>(() => new DnsPolicy([new DnsPolicyRule("*.example.test", DnsPolicyAction.Block)]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DnsPolicy([new DnsPolicyRule("x.test", (DnsPolicyAction)99)]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DnsPolicy([], (DnsPolicyAction)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DnsPolicy([new DnsPolicyRule("x.test", DnsPolicyAction.Block, Match: (DnsPolicyMatch)99)]));
        Assert.Throws<ArgumentException>(() => new DnsPolicy([null!]));

        var wildcard = new DnsPolicy([new DnsPolicyRule("*.example.test", DnsPolicyAction.Direct, Match: DnsPolicyMatch.Wildcard)]);
        Assert.Equal(DnsPolicyAction.Direct, wildcard.Evaluate("a.example.test", DnsType.A).Action);
        Assert.Equal(DnsPolicyAction.Proxy, wildcard.Evaluate("a.b.example.test", DnsType.A).Action);
        Assert.Throws<ArgumentException>(() => new DnsPolicy([new DnsPolicyRule("*.example.test", DnsPolicyAction.Direct, Match: DnsPolicyMatch.Exact)]));
        Assert.Throws<ArgumentException>(() => new DnsPolicy([new DnsPolicyRule("*.", DnsPolicyAction.Direct, Match: DnsPolicyMatch.Wildcard)]));
    }
}
