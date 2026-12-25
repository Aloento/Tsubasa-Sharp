using TsubasaSharp.Dns;
using TsubasaSharp.Rules;
using DnsIpAddress = System.Net.IPAddress;

namespace TsubasaSharp.Routing.Tests;

public sealed class DnsPolicyRoutingBridgeTests
{
    private const string MixedRulesSource = TestRules.ProxyGroup + "\n" +
        "RULE DOMAIN-SUFFIX,cn.example.test,DIRECT\n" +
        "RULE DOMAIN,exact.example.test,PROXY(proxy)\n" +
        "RULE DOMAIN-SUFFIX,blocked.example.test,REJECT\n" +
        "RULE IP-CIDR,0.0.0.0/0,DIRECT,no-resolve\n" +
        "RULE IP-CIDR6,::/0,DIRECT,no-resolve\n" +
        "RULE DST-PORT,443,DIRECT\n" +
        "RULE PROCESS-NAME,example.exe,DIRECT\n" +
        "RULE GEOIP,CN,DIRECT\n" +
        "RULE MATCH,DIRECT";

    private static DnsResolver ResolverFor(
        DnsPolicyBridgeResult bridge, bool fakeIpEnabled, FakeDnsTransport direct, FakeDnsTransport proxy)
        => new(new DnsResolverOptions
        {
            FakeIpEnabled = fakeIpEnabled,
            PolicyRules = bridge.Rules,
            DefaultPolicyAction = bridge.DefaultAction,
            DirectTransports = [direct],
            ProxyTransports = [proxy],
            MaxQueryLogEntries = 0,
        });

    [Fact]
    public void Build_MapsDomainRulesInOrder_AndIgnoresNonDomainRules()
    {
        RuleEngine engine = TestRules.Compile(MixedRulesSource);
        DnsPolicyBridgeResult result = DnsPolicyRoutingBridge.Build(engine);

        Assert.Equal(DnsPolicyAction.Proxy, result.DefaultAction);
        Assert.Equal(result.DefaultAction, result.Policy.DefaultAction);
        Assert.Equal(3, result.Rules.Count);
        Assert.Equal(new[] { 0, 1, 2 }, result.TranslatedRuleIndexes);
        Assert.Equal(RuleType.DomainSuffix, engine.Rules[0].Type);
        Assert.Equal(RuleType.Domain, engine.Rules[1].Type);
        Assert.Equal(RuleType.DomainSuffix, engine.Rules[2].Type);

        DnsPolicyRule directRule = result.Rules[0];
        Assert.Equal("cn.example.test", directRule.Pattern);
        Assert.Equal(DnsPolicyAction.Direct, directRule.Action);
        Assert.Equal(DnsPolicyMatch.Suffix, directRule.Match);
        Assert.Null(directRule.Type);

        DnsPolicyRule proxyRule = result.Rules[1];
        Assert.Equal("exact.example.test", proxyRule.Pattern);
        Assert.Equal(DnsPolicyAction.Proxy, proxyRule.Action);
        Assert.Equal(DnsPolicyMatch.Exact, proxyRule.Match);

        DnsPolicyRule blockRule = result.Rules[2];
        Assert.Equal("blocked.example.test", blockRule.Pattern);
        Assert.Equal(DnsPolicyAction.Block, blockRule.Action);
        Assert.Equal(DnsPolicyMatch.Suffix, blockRule.Match);

        DnsPolicyBridgeGap gap = Assert.IsType<DnsPolicyBridgeGap>(result.StopGap);
        Assert.Equal(8, gap.RuleIndex);
        Assert.Equal(RuleType.Match, gap.RuleType);
        Assert.Contains("MATCH", gap.Reason, StringComparison.Ordinal);
        Assert.Equal(8, result.TranslationStoppedAtRuleIndex);
    }

    [Fact]
    public void Build_PolicyEvaluatesDirectProxyBlock_AndUnknownAsDefaultProxy()
    {
        DnsPolicy policy = DnsPolicyRoutingBridge.CreatePolicy(TestRules.Compile(MixedRulesSource));

        DnsPolicyDecision direct = policy.Evaluate("www.cn.example.test", DnsType.A);
        Assert.Equal(DnsPolicyAction.Direct, direct.Action);
        Assert.NotNull(direct.Rule);
        Assert.False(direct.IsDefault);
        Assert.Equal(DnsPolicyAction.Direct, policy.Evaluate("cn.example.test", DnsType.A).Action);
        Assert.Equal(DnsPolicyAction.Proxy, policy.Evaluate("evilcn.example.test", DnsType.A).Action);

        DnsPolicyDecision proxyRule = policy.Evaluate("exact.example.test", DnsType.A);
        Assert.Equal(DnsPolicyAction.Proxy, proxyRule.Action);
        Assert.NotNull(proxyRule.Rule);
        Assert.False(proxyRule.IsDefault);
        Assert.Equal(DnsPolicyMatch.Exact, proxyRule.Rule!.Match);
        Assert.True(policy.Evaluate("sub.exact.example.test", DnsType.A).IsDefault);

        DnsPolicyDecision blocked = policy.Evaluate("sub.blocked.example.test", DnsType.A);
        Assert.Equal(DnsPolicyAction.Block, blocked.Action);
        Assert.NotNull(blocked.Rule);
        Assert.False(blocked.IsDefault);

        DnsPolicyDecision unknown = policy.Evaluate("unknown.example.test", DnsType.A);
        Assert.Equal(DnsPolicyAction.Proxy, unknown.Action);
        Assert.True(unknown.IsDefault);
        Assert.Equal(DnsPolicyAction.Proxy, policy.Evaluate("example.exe", DnsType.A).Action);
        Assert.Equal(DnsPolicyAction.Proxy, policy.Evaluate("198.18.0.1", DnsType.A).Action);
    }

    [Fact]
    public void ExactDomain_DoesNotMatchSubdomains_ButSuffixDomainDoes()
    {
        RuleEngine engine = TestRules.Compile(TestRules.Lines(
            TestRules.ProxyGroup,
            "RULE DOMAIN,exact.example.test,DIRECT",
            "RULE DOMAIN-SUFFIX,suffix.example.test,DIRECT",
            "RULE MATCH,PROXY(proxy)"));

        DnsPolicyBridgeResult result = DnsPolicyRoutingBridge.Build(engine);
        DnsPolicy policy = result.Policy;

        Assert.Equal(2, result.Rules.Count);
        Assert.Equal(DnsPolicyMatch.Exact, result.Rules[0].Match);
        Assert.Equal(DnsPolicyMatch.Suffix, result.Rules[1].Match);
        Assert.Equal(DnsPolicyAction.Direct, policy.Evaluate("exact.example.test", DnsType.A).Action);
        DnsPolicyDecision subExact = policy.Evaluate("sub.exact.example.test", DnsType.A);
        Assert.Equal(DnsPolicyAction.Proxy, subExact.Action);
        Assert.True(subExact.IsDefault);
        Assert.Equal(DnsPolicyAction.Direct, policy.Evaluate("suffix.example.test", DnsType.A).Action);
        Assert.Equal(DnsPolicyAction.Direct, policy.Evaluate("a.b.suffix.example.test", DnsType.A).Action);
        Assert.True(policy.Evaluate("notsuffix.example.test", DnsType.A).IsDefault);
    }

    [Fact]
    public void DomainKeyword_StopsTranslation_SoLaterDirectCannotBypassIt()
    {
        RuleEngine engine = TestRules.Compile(TestRules.Lines(
            TestRules.ProxyGroup,
            "RULE DOMAIN,first.example.test,DIRECT",
            "RULE DOMAIN-KEYWORD,shop,PROXY(proxy)",
            "RULE DOMAIN-SUFFIX,cn.example.test,DIRECT",
            "RULE MATCH,PROXY(proxy)"));

        DnsPolicyBridgeResult result = DnsPolicyRoutingBridge.Build(engine);
        DnsPolicyBridgeGap gap = Assert.IsType<DnsPolicyBridgeGap>(result.StopGap);

        Assert.Equal(new[] { 0 }, result.TranslatedRuleIndexes);
        Assert.Single(result.Rules);
        Assert.Equal(1, gap.RuleIndex);
        Assert.Equal(RuleType.DomainKeyword, gap.RuleType);
        Assert.Contains("DOMAIN-KEYWORD", gap.Reason, StringComparison.Ordinal);
        Assert.Equal(DnsPolicyAction.Proxy, result.DefaultAction);
        Assert.Equal(DnsPolicyAction.Direct, result.Policy.Evaluate("first.example.test", DnsType.A).Action);
        DnsPolicyDecision laterDirect = result.Policy.Evaluate("www.cn.example.test", DnsType.A);
        Assert.Equal(DnsPolicyAction.Proxy, laterDirect.Action);
        Assert.True(laterDirect.IsDefault);
        Assert.Equal(DnsPolicyAction.Proxy, result.Policy.Evaluate("shop.cn.example.test", DnsType.A).Action);
    }

    [Theory]
    [InlineData("GEOSITE,Example", RuleType.GeoSite, "GEOSITE")]
    [InlineData("RULE-SET,BuiltIn-Example", RuleType.RuleSet, "RULE-SET")]
    public void DatasetMatchers_StopTranslation_BeforeLaterDirectDomains(
        string matcher, RuleType expectedType, string expectedReasonText)
    {
        RuleEngine engine = TestRules.Compile(TestRules.Lines(
            TestRules.ProxyGroup,
            "RULE DOMAIN,first.example.test,DIRECT",
            "RULE " + matcher + ",DIRECT",
            "RULE DOMAIN-SUFFIX,cn.example.test,DIRECT",
            "RULE MATCH,PROXY(proxy)"));

        DnsPolicyBridgeResult result = DnsPolicyRoutingBridge.Build(engine);
        DnsPolicyBridgeGap gap = Assert.IsType<DnsPolicyBridgeGap>(result.StopGap);

        Assert.Equal(new[] { 0 }, result.TranslatedRuleIndexes);
        Assert.Equal(1, gap.RuleIndex);
        Assert.Equal(expectedType, gap.RuleType);
        Assert.Contains(expectedReasonText, gap.Reason, StringComparison.Ordinal);
        Assert.True(result.Policy.Evaluate("www.cn.example.test", DnsType.A).IsDefault);
        Assert.Equal(DnsPolicyAction.Proxy, result.DefaultAction);
    }

    [Theory]
    [InlineData("RULE MATCH,DIRECT")]
    [InlineData("RULE MATCH,PROXY(proxy)")]
    [InlineData("RULE MATCH,REJECT")]
    public void MatchAction_NeverChangesDnsDefaultFromProxy(string matchRule)
    {
        RuleEngine engine = TestRules.Compile(TestRules.Lines(TestRules.ProxyGroup, matchRule));
        DnsPolicyBridgeResult result = DnsPolicyRoutingBridge.Build(engine);

        Assert.Empty(result.Rules);
        Assert.Empty(result.TranslatedRuleIndexes);
        Assert.Equal(DnsPolicyAction.Proxy, result.DefaultAction);
        Assert.Equal(DnsPolicyAction.Proxy, result.Policy.DefaultAction);
        DnsPolicyBridgeGap gap = Assert.IsType<DnsPolicyBridgeGap>(result.StopGap);
        Assert.Equal(RuleType.Match, gap.RuleType);
        DnsPolicyDecision decision = result.Policy.Evaluate("unknown.example.test", DnsType.A);
        Assert.Equal(DnsPolicyAction.Proxy, decision.Action);
        Assert.True(decision.IsDefault);
    }

    [Fact]
    public void NonDomainRulesOnly_YieldEmptyPolicyWithProxyDefault()
    {
        RuleEngine engine = TestRules.Compile(TestRules.Lines(
            TestRules.ProxyGroup,
            "RULE IP-CIDR,198.18.0.0/16,DIRECT,no-resolve",
            "RULE IP-CIDR6,2001:DB8::/32,DIRECT,no-resolve",
            "RULE DST-PORT,443,DIRECT",
            "RULE PROCESS-NAME,example.exe,DIRECT",
            "RULE GEOIP,CN,DIRECT",
            "RULE MATCH,DIRECT"));

        DnsPolicyBridgeResult result = DnsPolicyRoutingBridge.Build(engine);

        Assert.Empty(result.Rules);
        Assert.Empty(result.TranslatedRuleIndexes);
        Assert.Equal(DnsPolicyAction.Proxy, result.DefaultAction);
        Assert.NotNull(result.StopGap);
        Assert.Equal(RuleType.Match, result.StopGap!.RuleType);
        foreach (string name in new[] { "example.test", "198.18.0.1", "example.exe", "unknown.example.test" })
        {
            DnsPolicyDecision decision = result.Policy.Evaluate(name, DnsType.A);
            Assert.Equal(DnsPolicyAction.Proxy, decision.Action);
            Assert.True(decision.IsDefault);
        }
    }

    [Fact]
    public void CreatePolicy_MatchesBuildResult_AndNullEngineIsRejected()
    {
        RuleEngine engine = TestRules.Compile(MixedRulesSource);
        DnsPolicyBridgeResult result = DnsPolicyRoutingBridge.Build(engine);
        DnsPolicy policy = DnsPolicyRoutingBridge.CreatePolicy(engine);

        Assert.Equal(result.Rules, policy.Rules);
        Assert.Equal(result.DefaultAction, policy.DefaultAction);
        Assert.Throws<ArgumentNullException>(() => DnsPolicyRoutingBridge.Build(null!));
        Assert.Throws<ArgumentNullException>(() => DnsPolicyRoutingBridge.CreatePolicy(null!));
    }

    [Fact]
    public async Task BridgeResolver_DirectCnAndRejectAreHonored_WhileIpProcessAndMatchDirectDoNotChangeDns()
    {
        DnsPolicyBridgeResult bridge = DnsPolicyRoutingBridge.Build(TestRules.Compile(MixedRulesSource));
        var directTransport = new FakeDnsTransport("direct", DnsTransportTier.Direct, query => TestDns.AnswerA(query, "203.0.113.50"));
        var proxyTransport = new FakeDnsTransport("proxy", DnsTransportTier.Proxy, query => TestDns.AnswerA(query, "203.0.113.51"));
        DnsResolver resolver = ResolverFor(bridge, fakeIpEnabled: false, directTransport, proxyTransport);

        DnsResolution direct = await resolver.ResolveAsync(TestDns.Query("www.cn.example.test", DnsType.A, id: 0xD001));
        Assert.Equal(DnsQueryOutcome.Success, direct.Outcome);
        Assert.Equal(DnsQuerySource.Direct, direct.Source);
        Assert.Equal(DnsIpAddress.Parse("203.0.113.50"),
            Assert.IsType<DnsResourceRecord>(direct.Response.FirstAnswer(DnsType.A)).Address);
        Assert.Equal(1, directTransport.CallCount);
        Assert.Equal(0, proxyTransport.CallCount);

        DnsResolution proxy = await resolver.ResolveAsync(TestDns.Query("unknown.example.test", DnsType.A, id: 0xD002));
        Assert.Equal(DnsQueryOutcome.Success, proxy.Outcome);
        Assert.Equal(DnsQuerySource.Proxy, proxy.Source);
        Assert.Equal(DnsIpAddress.Parse("203.0.113.51"),
            Assert.IsType<DnsResourceRecord>(proxy.Response.FirstAnswer(DnsType.A)).Address);
        Assert.Equal(1, directTransport.CallCount);
        Assert.Equal(1, proxyTransport.CallCount);

        DnsResolution blocked = await resolver.ResolveAsync(TestDns.Query("sub.blocked.example.test", DnsType.A, id: 0xD003));
        Assert.Equal(DnsQueryOutcome.Blocked, blocked.Outcome);
        Assert.Equal(DnsQuerySource.Blocked, blocked.Source);
        Assert.Equal(DnsRCode.Refused, blocked.RCode);
        Assert.Empty(blocked.Response.Answers);
        Assert.Equal(1, directTransport.CallCount);
        Assert.Equal(1, proxyTransport.CallCount);
    }

    [Fact]
    public async Task BridgeResolver_FakeIpCidrAndMatchDirectRules_DoNotLeakUnknownNamesToDirectDns()
    {
        RuleEngine engine = TestRules.Compile(TestRules.Lines(
            TestRules.ProxyGroup,
            "RULE IP-CIDR,198.18.0.0/16,DIRECT,no-resolve",
            "RULE IP-CIDR,0.0.0.0/0,DIRECT,no-resolve",
            "RULE PROCESS-NAME,example.exe,DIRECT",
            "RULE MATCH,DIRECT"));
        DnsPolicyBridgeResult bridge = DnsPolicyRoutingBridge.Build(engine);
        var directTransport = new FakeDnsTransport("direct", DnsTransportTier.Direct, query => TestDns.AnswerA(query, "203.0.113.50"));
        var proxyTransport = new FakeDnsTransport("proxy", DnsTransportTier.Proxy, query => TestDns.AnswerA(query, "203.0.113.51"));
        DnsResolver resolver = ResolverFor(bridge, fakeIpEnabled: true, directTransport, proxyTransport);

        Assert.Empty(bridge.Rules);
        Assert.Equal(DnsPolicyAction.Proxy, bridge.DefaultAction);

        DnsResolution first = await resolver.ResolveAsync(TestDns.Query("unknown-one.example.test", DnsType.A, id: 0xE001));
        DnsResolution second = await resolver.ResolveAsync(TestDns.Query("unknown-two.example.test", DnsType.A, id: 0xE002));
        DnsResolution repeated = await resolver.ResolveAsync(TestDns.Query("unknown-one.example.test", DnsType.A, id: 0xE003));

        Assert.Equal(DnsQuerySource.FakeIp, first.Source);
        Assert.Equal(DnsQuerySource.FakeIp, second.Source);
        Assert.Equal(DnsQuerySource.FakeIp, repeated.Source);
        DnsResourceRecord firstAnswer = Assert.IsType<DnsResourceRecord>(first.Response.FirstAnswer(DnsType.A));
        DnsResourceRecord secondAnswer = Assert.IsType<DnsResourceRecord>(second.Response.FirstAnswer(DnsType.A));
        Assert.NotNull(firstAnswer.Address);
        Assert.NotNull(secondAnswer.Address);
        Assert.NotEqual(firstAnswer.Address, secondAnswer.Address);
        Assert.True(resolver.Allocator.TryGetDomain(firstAnswer.Address!, out string firstDomain));
        Assert.Equal("unknown-one.example.test", firstDomain);
        Assert.True(resolver.Allocator.TryGetDomain(secondAnswer.Address!, out string secondDomain));
        Assert.Equal("unknown-two.example.test", secondDomain);
        Assert.Equal(2, resolver.Allocator.Count);
        Assert.Equal(0, resolver.Allocator.ReferenceCount("unknown-one.example.test"));
        Assert.Equal(0, directTransport.CallCount);
        Assert.Equal(0, proxyTransport.CallCount);
    }
}
