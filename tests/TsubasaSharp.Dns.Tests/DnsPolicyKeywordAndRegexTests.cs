using Xunit;

namespace TsubasaSharp.Dns.Tests;

public sealed class DnsPolicyKeywordAndRegexTests
{
    [Fact]
    public void Keyword_IsCaseInsensitiveSubstring_AndFirstMatchWins()
    {
        DnsPolicy policy = new(
            [
                new DnsPolicyRule("ads", DnsPolicyAction.Block, Match: DnsPolicyMatch.Keyword),
                new DnsPolicyRule("ads", DnsPolicyAction.Direct, Match: DnsPolicyMatch.Keyword),
            ]);

        DnsPolicyDecision first = policy.Evaluate("My-AdS.example.test.", DnsType.A);
        Assert.Equal(DnsPolicyAction.Block, first.Action);
        Assert.Same(policy.Rules[0], first.Rule);
        Assert.False(first.IsDefault);
        Assert.True(policy.Evaluate("example.test", DnsType.A).IsDefault);
        Assert.Equal(DnsPolicyAction.Proxy, policy.Evaluate("example.test", DnsType.A).Action);
    }

    [Fact]
    public void Keyword_RespectsQTypeFilter()
    {
        DnsPolicy policy = new(
            [new DnsPolicyRule("ads", DnsPolicyAction.Block, DnsType.AAAA, DnsPolicyMatch.Keyword)]);

        Assert.Equal(DnsPolicyAction.Proxy, policy.Evaluate("ads.example.test", DnsType.A).Action);
        Assert.Equal(DnsPolicyAction.Block, policy.Evaluate("ads.example.test", DnsType.AAAA).Action);
    }

    [Fact]
    public void Regex_MatchesNormalizedNameCaseInsensitively_WithoutTrailingDot()
    {
        DnsPolicy policy = new(
            [
                new DnsPolicyRule(@"^promo\d+\.example\.test$", DnsPolicyAction.Block, Match: DnsPolicyMatch.Regex),
                new DnsPolicyRule(@"^chatgpt-async-webps-prod-\S+-\d+\.webpubsub\.azure\.com$", DnsPolicyAction.Direct, Match: DnsPolicyMatch.Regex),
                new DnsPolicyRule("promo", DnsPolicyAction.Direct, Match: DnsPolicyMatch.Keyword),
            ]);

        Assert.Equal(DnsPolicyAction.Block, policy.Evaluate("PROMO42.Example.TEST.", DnsType.A).Action);
        Assert.True(policy.Evaluate("sub.other42.example.test", DnsType.A).IsDefault);
        Assert.Equal(DnsPolicyAction.Direct, policy.Evaluate("promo.example.test", DnsType.A).Action);
        Assert.Equal(DnsPolicyAction.Direct, policy.Evaluate("chatgpt-async-webps-prod-AbC-12.webpubsub.azure.com.", DnsType.A).Action);
    }

    [Fact]
    public void KeywordAndRegex_InvalidPatternsAreRejectedAtConstruction()
    {
        Assert.ThrowsAny<ArgumentException>(() => new DnsPolicy([new DnsPolicyRule(" ", DnsPolicyAction.Block, Match: DnsPolicyMatch.Keyword)]));
        Assert.ThrowsAny<ArgumentException>(() => new DnsPolicy([new DnsPolicyRule("a,b", DnsPolicyAction.Block, Match: DnsPolicyMatch.Keyword)]));
        Assert.ThrowsAny<ArgumentException>(() => new DnsPolicy([new DnsPolicyRule(new string('a', 254), DnsPolicyAction.Block, Match: DnsPolicyMatch.Keyword)]));
        Assert.ThrowsAny<ArgumentException>(() => new DnsPolicy([new DnsPolicyRule("(?=ads)", DnsPolicyAction.Block, Match: DnsPolicyMatch.Regex)]));
    }
}
