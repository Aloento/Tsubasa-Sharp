using System.Net;
using TsubasaSharp.App.Avalonia.Platforms.Android;
using TsubasaSharp.Dns;
using TsubasaSharp.Rules;
using TsubasaSharp.Routing;
using Xunit;

namespace TsubasaSharp.Android.Rules.Tests;

public sealed class TsubasaVpnRoutingRulesTests
{
    private const string Group = "GROUP g type=manual nodes=relay selected=relay\n";

    [Fact]
    public void Compile_DefaultRules_AreAllProxyForBothFlowAndDns()
    {
        TsubasaVpnRoutingPlan plan = TsubasaVpnRoutingRules.Compile(null);

        Assert.Equal(TsubasaVpnOptions.DefaultRoutingRules, TsubasaVpnRoutingRules.Normalize("  \n\t"));
        Assert.Null(plan.Bridge.StopGap);
        Assert.Equal(DnsPolicyAction.Proxy, plan.Bridge.Policy.DefaultAction);
        Assert.Equal(MatchOutcome.Proxy, plan.Engine.Match(RuleMatchContext.FromDomain("unlisted.test")).Outcome);
        Assert.Equal(MatchOutcome.Proxy, plan.Engine.Match(RuleMatchContext.FromIp(IPAddress.Parse("203.0.113.9"))).Outcome);
        Assert.Equal(DnsPolicyAction.Proxy, plan.Bridge.Policy.Evaluate("unlisted.test").Action);
    }

    [Fact]
    public void Compile_DomainKeywordAndGeoSite_ShareOneEngineAndDnsProjection()
    {
        string rules = Group +
            "RULE DOMAIN-SUFFIX,blocked.test,REJECT\n" +
            "RULE GEOSITE,example,PROXY(g)\n" +
            "RULE DOMAIN-KEYWORD,tracker,REJECT\n" +
            "RULE MATCH,REJECT";

        TsubasaVpnRoutingPlan plan = TsubasaVpnRoutingRules.Compile(rules);

        Assert.Null(plan.Bridge.StopGap);
        Assert.Equal(4, plan.Engine.Rules.Count);
        Assert.Equal([0, 1, 2, 3], plan.Bridge.TranslatedRuleIndexes);
        AssertPolicy(plan, "blocked.test", DnsPolicyAction.Block);
        AssertPolicy(plan, "www.example.org", DnsPolicyAction.Proxy);
        AssertPolicy(plan, "my-tracker.test", DnsPolicyAction.Block);
        AssertPolicy(plan, "other.test", DnsPolicyAction.Block);

        RuleMatchResult blocked = plan.Engine.Match(RuleMatchContext.FromDomain("blocked.test"));
        Assert.Equal(MatchOutcome.Reject, blocked.Outcome);
        Assert.Equal(0, blocked.RuleIndex);
        RuleMatchResult exampleOrg = plan.Engine.Match(RuleMatchContext.FromDomain("www.example.org"));
        Assert.Equal(MatchOutcome.Proxy, exampleOrg.Outcome);
        Assert.Equal(1, exampleOrg.RuleIndex);
        RuleMatchResult keyword = plan.Engine.Match(RuleMatchContext.FromDomain("my-tracker.test"));
        Assert.Equal(MatchOutcome.Reject, keyword.Outcome);
        Assert.Equal(2, keyword.RuleIndex);
        RuleMatchResult fallback = plan.Engine.Match(RuleMatchContext.FromDomain("other.test"));
        Assert.Equal(MatchOutcome.Reject, fallback.Outcome);
        Assert.Equal(3, fallback.RuleIndex);
    }

    [Fact]
    public void Compile_DomainOnlyRuleSet_IsTranslatedToDnsAndUsedByFlows()
    {
        RuleSetDataset dataset = RuleSetDataset.Create("android-domain-set", "1", "unit test", "MIT", [
            new RuleSetEntry(RuleType.Domain, "exact.test"),
            new RuleSetEntry(RuleType.DomainSuffix, "suffix.test"),
            new RuleSetEntry(RuleType.DomainKeyword, "keyword"),
        ]);
        var options = new RuleEngineOptions
        {
            GeoIpDatasets = [],
            GeoSiteDatasets = [],
            RuleSets = [dataset],
        };
        string rules = Group +
            "RULE RULE-SET,android-domain-set,PROXY(g)\n" +
            "RULE MATCH,REJECT";

        TsubasaVpnRoutingPlan plan = TsubasaVpnRoutingRules.Compile(rules, options);

        Assert.Null(plan.Bridge.StopGap);
        Assert.Equal([0, 1], plan.Bridge.TranslatedRuleIndexes);
        foreach (string name in new[] { "exact.test", "www.suffix.test", "has-keyword.test" })
        {
            AssertPolicy(plan, name, DnsPolicyAction.Proxy);
            RuleMatchResult match = plan.Engine.Match(RuleMatchContext.FromDomain(name));
            Assert.Equal(MatchOutcome.Proxy, match.Outcome);
            Assert.Equal(0, match.RuleIndex);
        }
        AssertPolicy(plan, "unlisted.test", DnsPolicyAction.Block);
        RuleMatchResult fallback = plan.Engine.Match(RuleMatchContext.FromDomain("unlisted.test"));
        Assert.Equal(MatchOutcome.Reject, fallback.Outcome);
        Assert.Equal(1, fallback.RuleIndex);
    }

    [Fact]
    public void Compile_MixedRuleSet_IsRefusedBeforeAnyServiceStart()
    {
        string rules = Group + "RULE RULE-SET,builtin-example,PROXY(g)\nRULE MATCH,REJECT";

        TsubasaVpnConfigurationException error = Assert.Throws<TsubasaVpnConfigurationException>(
            () => TsubasaVpnRoutingRules.Compile(rules));

        Assert.Contains("Android routing rule 0", error.Message, StringComparison.Ordinal);
        Assert.Contains("non-domain IpCidr", error.Message, StringComparison.Ordinal);
        Assert.Contains("domain-only RULE-SET", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Compile_RegexBearingGeoSite_IsRefusedEvenThoughTheBridgeCouldTranslateIt()
    {
        GeoSiteDataset site = GeoSiteDataset.Create("regex-site", "1", "unit test", "MIT", [
            new GeoSiteEntry("regex-site", GeoSiteMatchKind.DomainRegex, "^ads[0-9]+\\.test$"),
        ]);
        var options = new RuleEngineOptions { GeoIpDatasets = [], GeoSiteDatasets = [site], RuleSets = [] };
        string rules = Group + "RULE GEOSITE,regex-site,PROXY(g)\nRULE MATCH,REJECT";

        TsubasaVpnConfigurationException error = Assert.Throws<TsubasaVpnConfigurationException>(
            () => TsubasaVpnRoutingRules.Compile(rules, options));

        Assert.Contains("DOMAIN-REGEX", error.Message, StringComparison.Ordinal);
        Assert.Contains("regex-bearing sites are refused", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("RULE IP-CIDR,203.0.113.0/24,PROXY(g)\nRULE MATCH,REJECT", "only MATCH")]
    [InlineData("RULE DST-PORT,443,PROXY(g)\nRULE MATCH,REJECT", "only MATCH")]
    [InlineData("RULE GEOIP,CN,PROXY(g)\nRULE MATCH,REJECT", "only MATCH")]
    [InlineData("RULE PROCESS-NAME,curl,PROXY(g)\nRULE MATCH,REJECT", "only MATCH")]
    [InlineData("RULE MATCH,DIRECT", "DIRECT is not supported")]
    [InlineData("RULE DOMAIN-SUFFIX,ok.test,DIRECT\nRULE MATCH,REJECT", "DIRECT is not supported")]
    public void Compile_UnsupportedRuleShapesOrDirectActions_AreRefused(string body, string expected)
    {
        TsubasaVpnConfigurationException error = Assert.Throws<TsubasaVpnConfigurationException>(
            () => TsubasaVpnRoutingRules.Compile(Group + body));

        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("GEOSITE,missing-site,PROXY(g)")]
    [InlineData("RULE-SET,missing-set,PROXY(g)")]
    [InlineData("GEOSITE,example,DIRECT")]
    public void Compile_DirectGeoSiteOrUnknownDataset_IsRefused(string rule)
    {
        TsubasaVpnConfigurationException error = Assert.Throws<TsubasaVpnConfigurationException>(
            () => TsubasaVpnRoutingRules.Compile(Group + "RULE " + rule + "\nRULE MATCH,REJECT"));

        Assert.NotEqual(string.Empty, error.Message);
    }

    [Fact]
    public void Compile_MissingOrOversizedOrMalformedRules_AreRefusedWithSafeMessages()
    {
        var oversized = new string('A', TsubasaVpnOptions.MaximumRoutingRulesBytes + 1);
        TsubasaVpnConfigurationException tooLarge = Assert.Throws<TsubasaVpnConfigurationException>(
            () => TsubasaVpnRoutingRules.Compile(oversized));
        Assert.Contains(TsubasaVpnOptions.MaximumRoutingRulesBytes.ToString(), tooLarge.Message, StringComparison.Ordinal);

        TsubasaVpnConfigurationException malformed = Assert.Throws<TsubasaVpnConfigurationException>(
            () => TsubasaVpnRoutingRules.Compile("NOT A RULE\nRULE MATCH,PROXY(g)"));
        Assert.Contains("could not be compiled", malformed.Message, StringComparison.Ordinal);

        TsubasaVpnConfigurationException unknownSite = Assert.Throws<TsubasaVpnConfigurationException>(
            () => TsubasaVpnRoutingRules.Compile("RULE GEOSITE,example,PROXY(g)\nRULE MATCH,REJECT"));
        Assert.Contains("could not be compiled", unknownSite.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Compile_RejectDefault_IsPreservedForDnsAndUnmatchedFlows()
    {
        TsubasaVpnRoutingPlan plan = TsubasaVpnRoutingRules.Compile(Group +
            "RULE DOMAIN,only.test,PROXY(g)\nRULE MATCH,REJECT");

        AssertPolicy(plan, "only.test", DnsPolicyAction.Proxy);
        AssertPolicy(plan, "child.only.test", DnsPolicyAction.Block);
        AssertPolicy(plan, "other.test", DnsPolicyAction.Block);
        Assert.Equal(MatchOutcome.Reject, plan.Engine.Match(RuleMatchContext.FromDomain("child.only.test")).Outcome);
        Assert.Equal(MatchOutcome.Reject, plan.Engine.Match(RuleMatchContext.FromDomain("other.test")).Outcome);
    }

    [Fact]
    public void Options_Validate_RunsTheRoutingGuardBeforeApplyingTheVpn()
    {
        var options = new TsubasaVpnOptions
        {
            SessionName = "Tsubasa-Sharp",
            Ipv4Address = IPAddress.Parse(TsubasaVpnOptions.DefaultIpv4Address),
            Ipv4PrefixLength = TsubasaVpnOptions.DefaultIpv4PrefixLength,
            Routes = [TsubasaVpnRoute.DefaultRoute],
            DnsServers = [IPAddress.Parse("1.1.1.1")],
            Mtu = TsubasaVpnOptions.DefaultMtu,
            BlockingIo = false,
            RoutingRules = Group + "RULE RULE-SET,builtin-example,PROXY(g)\nRULE MATCH,REJECT",
        };

        TsubasaVpnConfigurationException error = Assert.Throws<TsubasaVpnConfigurationException>(options.Validate);

        Assert.Contains("non-domain IpCidr", error.Message, StringComparison.Ordinal);
    }

    private static void AssertPolicy(TsubasaVpnRoutingPlan plan, string name, DnsPolicyAction expected)
    {
        DnsPolicyDecision decision = plan.Bridge.Policy.Evaluate(name, DnsType.A);
        Assert.Equal(expected, decision.Action);
    }
}
