using System.Reflection;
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

    private static RuleEngine Compile(string source, RuleEngineOptions? options = null)
    {
        RuleCompileResult result = RuleEngine.Compile(source, options);
        Assert.True(
            result.Success,
            "Unexpected compile failure: " + string.Join(" | ", result.Diagnostics.Select(static diagnostic => diagnostic.ToString())));
        Assert.Empty(result.Diagnostics);
        Assert.NotNull(result.Engine);
        return result.Engine;
    }

    private static void AssertRules(
        DnsPolicyBridgeResult result,
        params (string Pattern, DnsPolicyMatch Match, DnsPolicyAction Action)[] expected)
    {
        Assert.Equal(expected.Length, result.Rules.Count);
        for (int i = 0; i < expected.Length; i++)
        {
            DnsPolicyRule rule = result.Rules[i];
            Assert.Equal(expected[i].Pattern, rule.Pattern);
            Assert.Equal(expected[i].Match, rule.Match);
            Assert.Equal(expected[i].Action, rule.Action);
            Assert.Null(rule.Type);
        }
    }

    // RuleCompiler validates GEOSITE/RULE-SET names at compile time, so these defensive gap branches are not
    // reachable through RuleEngine.Compile today. This helper constructs the same immutable engine shape with
    // datasets removed (using the Rules internals) to pin the bridge's fail-closed behavior for future engines.
    private static RuleEngine EngineWithDatasets(
        RuleEngine source, GeoIpDataset[]? geoIp = null, GeoSiteDataset[]? geoSite = null, RuleSetDataset[]? ruleSets = null)
    {
        ConstructorInfo constructor = typeof(RuleEngine).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            new[]
            {
                typeof(IReadOnlyList<CompiledRule>), typeof(IReadOnlyList<ProxyGroup>), typeof(GeoIpDataset[]),
                typeof(GeoSiteDataset[]), typeof(RuleSetDataset[]),
            },
            modifiers: null) ?? throw new InvalidOperationException("RuleEngine internal constructor was not found.");
        object? engine = constructor.Invoke(
        [
            source.Rules,
            source.Groups,
            geoIp ?? source.GeoIpDatasets.ToArray(),
            geoSite ?? source.GeoSiteDatasets.ToArray(),
            ruleSets ?? source.RuleSets.ToArray(),
        ]);
        return Assert.IsType<RuleEngine>(engine);
    }

    [Fact]
    public void Build_MapsDomainRulesInOrder_IgnoresNonDomainRules_AndMapsMatchDirectToDefault()
    {
        RuleEngine engine = Compile(MixedRulesSource);
        Assert.Equal(RuleType.Match, engine.Rules[8].Type);
        DnsPolicyBridgeResult result = DnsPolicyRoutingBridge.Build(engine);

        Assert.Null(result.StopGap);
        Assert.Null(result.TranslationStoppedAtRuleIndex);
        Assert.Equal(DnsPolicyAction.Direct, result.DefaultAction);
        Assert.Equal(result.DefaultAction, result.Policy.DefaultAction);
        Assert.Equal(new[] { 0, 1, 2, 8 }, result.TranslatedRuleIndexes);
        AssertRules(
            result,
            ("cn.example.test", DnsPolicyMatch.Suffix, DnsPolicyAction.Direct),
            ("exact.example.test", DnsPolicyMatch.Exact, DnsPolicyAction.Proxy),
            ("blocked.example.test", DnsPolicyMatch.Suffix, DnsPolicyAction.Block));

        DnsPolicy policy = result.Policy;
        DnsPolicyDecision direct = policy.Evaluate("www.cn.example.test", DnsType.A);
        Assert.Equal(DnsPolicyAction.Direct, direct.Action);
        Assert.Same(result.Rules[0], direct.Rule);
        Assert.False(direct.IsDefault);
        Assert.Equal(DnsPolicyAction.Direct, policy.Evaluate("cn.example.test", DnsType.A).Action);
        Assert.Equal(DnsPolicyAction.Direct, policy.Evaluate("evilcn.example.test", DnsType.A).Action);

        DnsPolicyDecision proxy = policy.Evaluate("exact.example.test", DnsType.A);
        Assert.Equal(DnsPolicyAction.Proxy, proxy.Action);
        Assert.Same(result.Rules[1], proxy.Rule);
        Assert.False(proxy.IsDefault);
        Assert.True(policy.Evaluate("sub.exact.example.test", DnsType.A).IsDefault);

        DnsPolicyDecision blocked = policy.Evaluate("sub.blocked.example.test", DnsType.A);
        Assert.Equal(DnsPolicyAction.Block, blocked.Action);
        Assert.Same(result.Rules[2], blocked.Rule);
        Assert.False(blocked.IsDefault);

        // MATCH,DIRECT becomes the default action, never an appended rule.
        DnsPolicyDecision unknown = policy.Evaluate("unknown.example.test", DnsType.A);
        Assert.Equal(DnsPolicyAction.Direct, unknown.Action);
        Assert.True(unknown.IsDefault);
        Assert.Null(unknown.Rule);
        Assert.Equal(DnsPolicyAction.Direct, policy.Evaluate("example.exe", DnsType.A).Action);
        Assert.Equal(DnsPolicyAction.Direct, policy.Evaluate("198.18.0.1", DnsType.A).Action);
    }

    [Theory]
    [InlineData("RULE MATCH,DIRECT", DnsPolicyAction.Direct)]
    [InlineData("RULE MATCH,PROXY(proxy)", DnsPolicyAction.Proxy)]
    [InlineData("RULE MATCH,REJECT", DnsPolicyAction.Block)]
    public void MatchRule_MapsToDefaultAction_AndIsNotAppendedAsARule(string matchRule, DnsPolicyAction expected)
    {
        RuleEngine engine = Compile(TestRules.Lines(TestRules.ProxyGroup, matchRule));
        DnsPolicyBridgeResult result = DnsPolicyRoutingBridge.Build(engine);

        Assert.Empty(result.Rules);
        Assert.Equal(new[] { 0 }, result.TranslatedRuleIndexes);
        Assert.Null(result.StopGap);
        Assert.Equal(expected, result.DefaultAction);
        Assert.Equal(expected, result.Policy.DefaultAction);
        DnsPolicyDecision decision = result.Policy.Evaluate("unknown.example.test", DnsType.A);
        Assert.Equal(expected, decision.Action);
        Assert.True(decision.IsDefault);
        Assert.Null(decision.Rule);
    }

    [Fact]
    public void DomainKeyword_IsMappedAndFirstMatchOrderIsPreserved()
    {
        RuleEngine engine = Compile(TestRules.Lines(
            TestRules.ProxyGroup,
            "RULE DOMAIN-KEYWORD,ads,REJECT",
            "RULE DOMAIN-KEYWORD,ads,DIRECT",
            "RULE DOMAIN-SUFFIX,shop.example.test,PROXY(proxy)",
            "RULE DOMAIN,exact.example.test,PROXY(proxy)",
            "RULE DOMAIN,exact.example.test,REJECT",
            "RULE DOMAIN-SUFFIX,example.test,DIRECT",
            "RULE MATCH,PROXY(proxy)"));
        DnsPolicyBridgeResult result = DnsPolicyRoutingBridge.Build(engine);

        Assert.Null(result.StopGap);
        Assert.Equal(new[] { 0, 1, 2, 3, 4, 5, 6 }, result.TranslatedRuleIndexes);
        Assert.Equal(DnsPolicyAction.Proxy, result.DefaultAction);
        AssertRules(
            result,
            ("ads", DnsPolicyMatch.Keyword, DnsPolicyAction.Block),
            ("ads", DnsPolicyMatch.Keyword, DnsPolicyAction.Direct),
            ("shop.example.test", DnsPolicyMatch.Suffix, DnsPolicyAction.Proxy),
            ("exact.example.test", DnsPolicyMatch.Exact, DnsPolicyAction.Proxy),
            ("exact.example.test", DnsPolicyMatch.Exact, DnsPolicyAction.Block),
            ("example.test", DnsPolicyMatch.Suffix, DnsPolicyAction.Direct));

        DnsPolicy policy = result.Policy;
        DnsPolicyDecision firstKeyword = policy.Evaluate("ADS.cn.example.test", DnsType.A);
        Assert.Equal(DnsPolicyAction.Block, firstKeyword.Action);
        Assert.Same(result.Rules[0], firstKeyword.Rule);
        Assert.False(firstKeyword.IsDefault);
        Assert.Equal(DnsPolicyAction.Block, policy.Evaluate("my-ads.example.test", DnsType.A).Action);

        DnsPolicyDecision suffixBeforeLaterSuffix = policy.Evaluate("www.shop.example.test", DnsType.A);
        Assert.Equal(DnsPolicyAction.Proxy, suffixBeforeLaterSuffix.Action);
        Assert.Same(result.Rules[2], suffixBeforeLaterSuffix.Rule);
        Assert.Equal(DnsPolicyAction.Direct, policy.Evaluate("www.cn.example.test", DnsType.A).Action);
        DnsPolicyDecision firstExact = policy.Evaluate("exact.example.test", DnsType.A);
        Assert.Equal(DnsPolicyAction.Proxy, firstExact.Action);
        Assert.Same(result.Rules[3], firstExact.Rule);
        Assert.Equal(DnsPolicyAction.Direct, policy.Evaluate("sub.exact.example.test", DnsType.A).Action);
        Assert.True(policy.Evaluate("unrelated.test", DnsType.A).IsDefault);
    }

    [Fact]
    public void GeoSite_ExpandsAllDomainKindsInDatasetOrder_AcrossDatasets_AndSkipsOtherSites()
    {
        GeoSiteDataset first = GeoSiteDataset.Create("geo-sites-test", "1", "unit test", "MIT",
        [
            new GeoSiteEntry("site", GeoSiteMatchKind.DomainSuffix, "cn.example.test"),
            new GeoSiteEntry("other", GeoSiteMatchKind.DomainSuffix, "other.example.test"),
            new GeoSiteEntry("site", GeoSiteMatchKind.DomainKeyword, "ads"),
            new GeoSiteEntry("site", GeoSiteMatchKind.Domain, "exact.example.test"),
            new GeoSiteEntry("site", GeoSiteMatchKind.DomainRegex, "^promo\\d+\\.example\\.test$"),
            new GeoSiteEntry("site", GeoSiteMatchKind.Domain, "prefix.example.test"),
        ]);
        GeoSiteDataset second = GeoSiteDataset.Create("geo-sites-test-2", "1", "unit test", "MIT",
        [
            new GeoSiteEntry("site", GeoSiteMatchKind.DomainSuffix, "second.example.test"),
            new GeoSiteEntry("site", GeoSiteMatchKind.DomainKeyword, "ads"),
            new GeoSiteEntry("unrelated", GeoSiteMatchKind.Domain, "unrelated.example.test"),
        ]);
        var options = new RuleEngineOptions { GeoIpDatasets = [], GeoSiteDatasets = [first, second], RuleSets = [] };
        RuleEngine engine = Compile(TestRules.Lines(
            TestRules.ProxyGroup,
            "RULE DOMAIN,prefix.example.test,DIRECT",
            "RULE GEOSITE,SITE,REJECT",
            "RULE DOMAIN-SUFFIX,after.example.test,DIRECT",
            "RULE MATCH,PROXY(proxy)"), options);
        DnsPolicyBridgeResult result = DnsPolicyRoutingBridge.Build(engine);

        Assert.Null(result.StopGap);
        Assert.Equal(new[] { 0, 1, 2, 3 }, result.TranslatedRuleIndexes);
        Assert.Equal(DnsPolicyAction.Proxy, result.DefaultAction);
        AssertRules(
            result,
            ("prefix.example.test", DnsPolicyMatch.Exact, DnsPolicyAction.Direct),
            ("cn.example.test", DnsPolicyMatch.Suffix, DnsPolicyAction.Block),
            ("ads", DnsPolicyMatch.Keyword, DnsPolicyAction.Block),
            ("exact.example.test", DnsPolicyMatch.Exact, DnsPolicyAction.Block),
            ("^promo\\d+\\.example\\.test$", DnsPolicyMatch.Regex, DnsPolicyAction.Block),
            ("prefix.example.test", DnsPolicyMatch.Exact, DnsPolicyAction.Block),
            ("second.example.test", DnsPolicyMatch.Suffix, DnsPolicyAction.Block),
            ("ads", DnsPolicyMatch.Keyword, DnsPolicyAction.Block),
            ("after.example.test", DnsPolicyMatch.Suffix, DnsPolicyAction.Direct));

        DnsPolicy policy = result.Policy;
        DnsPolicyDecision shadowed = policy.Evaluate("prefix.example.test", DnsType.A);
        Assert.Equal(DnsPolicyAction.Direct, shadowed.Action);
        Assert.Same(result.Rules[0], shadowed.Rule);
        DnsPolicyDecision suffix = policy.Evaluate("Sub.CN.Example.Test.", DnsType.A);
        Assert.Equal(DnsPolicyAction.Block, suffix.Action);
        Assert.Same(result.Rules[1], suffix.Rule);
        DnsPolicyDecision keyword = policy.Evaluate("my-ads-site.test", DnsType.A);
        Assert.Equal(DnsPolicyAction.Block, keyword.Action);
        Assert.Same(result.Rules[2], keyword.Rule);
        DnsPolicyDecision exact = policy.Evaluate("exact.example.test", DnsType.A);
        Assert.Equal(DnsPolicyAction.Block, exact.Action);
        Assert.Same(result.Rules[3], exact.Rule);
        Assert.True(policy.Evaluate("sub.exact.example.test", DnsType.A).IsDefault);
        DnsPolicyDecision regex = policy.Evaluate("PROMO42.example.test", DnsType.A);
        Assert.Equal(DnsPolicyAction.Block, regex.Action);
        Assert.Same(result.Rules[4], regex.Rule);
        Assert.True(policy.Evaluate("x.promo42.example.test", DnsType.A).IsDefault);
        Assert.True(policy.Evaluate("promoX.example.test", DnsType.A).IsDefault);
        DnsPolicyDecision secondDataset = policy.Evaluate("www.second.example.test", DnsType.A);
        Assert.Equal(DnsPolicyAction.Block, secondDataset.Action);
        Assert.Same(result.Rules[6], secondDataset.Rule);
        DnsPolicyDecision after = policy.Evaluate("www.after.example.test", DnsType.A);
        Assert.Equal(DnsPolicyAction.Direct, after.Action);
        Assert.Same(result.Rules[8], after.Rule);
        Assert.True(policy.Evaluate("other.example.test", DnsType.A).IsDefault);
        Assert.True(policy.Evaluate("unrelated.example.test", DnsType.A).IsDefault);
    }

    [Fact]
    public void GeoIpAndProcessAndPortRulesDoNotStopTranslation()
    {
        RuleEngine engine = Compile(TestRules.Lines(
            TestRules.ProxyGroup,
            "RULE IP-CIDR,198.18.0.0/16,DIRECT,no-resolve",
            "RULE IP-CIDR6,2001:DB8::/32,DIRECT,no-resolve",
            "RULE DST-PORT,443,DIRECT",
            "RULE PROCESS-NAME,example.exe,DIRECT",
            "RULE GEOIP,CN,DIRECT",
            "RULE DOMAIN-SUFFIX,cn.example.test,REJECT",
            "RULE MATCH,REJECT"));
        DnsPolicyBridgeResult result = DnsPolicyRoutingBridge.Build(engine);

        Assert.Null(result.StopGap);
        Assert.Equal(new[] { 5, 6 }, result.TranslatedRuleIndexes);
        Assert.Equal(DnsPolicyAction.Block, result.DefaultAction);
        AssertRules(result, ("cn.example.test", DnsPolicyMatch.Suffix, DnsPolicyAction.Block));
        Assert.Equal(DnsPolicyAction.Block, result.Policy.Evaluate("example.exe", DnsType.A).Action);
        Assert.Equal(DnsPolicyAction.Block, result.Policy.Evaluate("198.18.0.1", DnsType.A).Action);
    }

    [Fact]
    public void RuleSet_ExpandsOnlyDomainEntriesInOrder_AndPreservesFirstMatch()
    {
        RuleSetDataset mixed = RuleSetDataset.Create("mixed-set", "1", "unit test", "MIT",
        [
            new RuleSetEntry(RuleType.IpCidr, "203.0.113.0/24"),
            new RuleSetEntry(RuleType.DomainSuffix, "cn.example.test"),
            new RuleSetEntry(RuleType.DomainKeyword, "ads"),
            new RuleSetEntry(RuleType.DstPort, "443"),
            new RuleSetEntry(RuleType.Domain, "exact.example.test"),
            new RuleSetEntry(RuleType.IpCidr6, "2001:db8::/32"),
            new RuleSetEntry(RuleType.ProcessName, "example.exe"),
            new RuleSetEntry(RuleType.DomainSuffix, "second.example.test"),
        ]);
        var options = new RuleEngineOptions { GeoIpDatasets = [], GeoSiteDatasets = [], RuleSets = [mixed] };
        RuleEngine engine = Compile(TestRules.Lines(
            TestRules.ProxyGroup,
            "RULE DOMAIN-SUFFIX,prefix.example.test,DIRECT",
            "RULE RULE-SET,MIXED-SET,REJECT",
            "RULE DOMAIN-SUFFIX,cn.example.test,PROXY(proxy)",
            "RULE MATCH,PROXY(proxy)"), options);
        DnsPolicyBridgeResult result = DnsPolicyRoutingBridge.Build(engine);

        Assert.Null(result.StopGap);
        Assert.Equal(new[] { 0, 1, 2, 3 }, result.TranslatedRuleIndexes);
        Assert.Equal(DnsPolicyAction.Proxy, result.DefaultAction);
        AssertRules(
            result,
            ("prefix.example.test", DnsPolicyMatch.Suffix, DnsPolicyAction.Direct),
            ("cn.example.test", DnsPolicyMatch.Suffix, DnsPolicyAction.Block),
            ("ads", DnsPolicyMatch.Keyword, DnsPolicyAction.Block),
            ("exact.example.test", DnsPolicyMatch.Exact, DnsPolicyAction.Block),
            ("second.example.test", DnsPolicyMatch.Suffix, DnsPolicyAction.Block),
            ("cn.example.test", DnsPolicyMatch.Suffix, DnsPolicyAction.Proxy));

        DnsPolicy policy = result.Policy;
        DnsPolicyDecision before = policy.Evaluate("prefix.example.test", DnsType.A);
        Assert.Equal(DnsPolicyAction.Direct, before.Action);
        Assert.Same(result.Rules[0], before.Rule);
        DnsPolicyDecision shadowed = policy.Evaluate("www.cn.example.test", DnsType.A);
        Assert.Equal(DnsPolicyAction.Block, shadowed.Action);
        Assert.Same(result.Rules[1], shadowed.Rule);
        DnsPolicyDecision keyword = policy.Evaluate("my-ads-site.test", DnsType.A);
        Assert.Equal(DnsPolicyAction.Block, keyword.Action);
        Assert.Same(result.Rules[2], keyword.Rule);
        DnsPolicyDecision exact = policy.Evaluate("exact.example.test", DnsType.A);
        Assert.Equal(DnsPolicyAction.Block, exact.Action);
        Assert.Same(result.Rules[3], exact.Rule);
        Assert.True(policy.Evaluate("sub.exact.example.test", DnsType.A).IsDefault);
        DnsPolicyDecision second = policy.Evaluate("sub.second.example.test", DnsType.A);
        Assert.Equal(DnsPolicyAction.Block, second.Action);
        Assert.Same(result.Rules[4], second.Rule);
        Assert.True(policy.Evaluate("example.exe", DnsType.A).IsDefault);
        Assert.True(policy.Evaluate("203.0.113.5", DnsType.A).IsDefault);
    }

    [Fact]
    public void RuleSet_WithOnlyNonDomainEntries_IsFullyTranslatedWithoutGap()
    {
        RuleSetDataset ipOnly = RuleSetDataset.Create("ip-only", "1", "unit test", "MIT",
        [
            new RuleSetEntry(RuleType.IpCidr, "203.0.113.0/24"),
            new RuleSetEntry(RuleType.DstPort, "443"),
            new RuleSetEntry(RuleType.ProcessName, "example.exe"),
        ]);
        RuleSetDataset empty = RuleSetDataset.Create("empty-set", "1", "unit test", "MIT", []);
        var options = new RuleEngineOptions { GeoIpDatasets = [], GeoSiteDatasets = [], RuleSets = [ipOnly, empty] };
        RuleEngine engine = Compile(TestRules.Lines(
            TestRules.ProxyGroup,
            "RULE DOMAIN,keep.example.test,DIRECT",
            "RULE RULE-SET,ip-only,REJECT",
            "RULE RULE-SET,empty-set,REJECT",
            "RULE MATCH,PROXY(proxy)"), options);
        DnsPolicyBridgeResult result = DnsPolicyRoutingBridge.Build(engine);

        Assert.Null(result.StopGap);
        Assert.Equal(new[] { 0, 1, 2, 3 }, result.TranslatedRuleIndexes);
        Assert.Equal(DnsPolicyAction.Proxy, result.DefaultAction);
        AssertRules(result, ("keep.example.test", DnsPolicyMatch.Exact, DnsPolicyAction.Direct));
        Assert.Equal(DnsPolicyAction.Direct, result.Policy.Evaluate("keep.example.test", DnsType.A).Action);
        DnsPolicyDecision other = result.Policy.Evaluate("other.example.test", DnsType.A);
        Assert.Equal(DnsPolicyAction.Proxy, other.Action);
        Assert.True(other.IsDefault);
    }

    [Fact]
    public void MissingGeoSiteSite_AfterCompilation_StopsTranslationAndFailsClosed()
    {
        RuleEngine compiled = Compile(TestRules.Lines(
            TestRules.ProxyGroup,
            "RULE DOMAIN,first.example.test,DIRECT",
            "RULE GEOSITE,example,REJECT",
            "RULE DOMAIN-SUFFIX,later.example.test,DIRECT",
            "RULE MATCH,DIRECT"));
        RuleEngine engine = EngineWithDatasets(compiled, geoSite: []);
        DnsPolicyBridgeResult result = DnsPolicyRoutingBridge.Build(engine);

        DnsPolicyBridgeGap gap = Assert.IsType<DnsPolicyBridgeGap>(result.StopGap);
        Assert.Equal(1, gap.RuleIndex);
        Assert.Equal(RuleType.GeoSite, gap.RuleType);
        Assert.Contains("GEOSITE", gap.Reason, StringComparison.Ordinal);
        Assert.Equal(1, result.TranslationStoppedAtRuleIndex);
        Assert.Equal(new[] { 0 }, result.TranslatedRuleIndexes);
        Assert.Equal(DnsPolicyAction.Proxy, result.DefaultAction);
        Assert.Equal(DnsPolicyAction.Proxy, result.Policy.DefaultAction);
        AssertRules(result, ("first.example.test", DnsPolicyMatch.Exact, DnsPolicyAction.Direct));
        Assert.Equal(DnsPolicyAction.Direct, result.Policy.Evaluate("first.example.test", DnsType.A).Action);
        // The later DOMAIN-SUFFIX,DIRECT and MATCH,DIRECT must not take effect after the gap.
        foreach (string name in new[] { "www.later.example.test", "sub.example.org", "unknown.example.test" })
        {
            DnsPolicyDecision decision = result.Policy.Evaluate(name, DnsType.A);
            Assert.Equal(DnsPolicyAction.Proxy, decision.Action);
            Assert.True(decision.IsDefault);
        }
    }

    [Fact]
    public void MissingRuleSet_AfterCompilation_StopsTranslationAndFailsClosed()
    {
        RuleEngine compiled = Compile(TestRules.Lines(
            TestRules.ProxyGroup,
            "RULE DOMAIN,first.example.test,DIRECT",
            "RULE RULE-SET,builtin-example,REJECT",
            "RULE DOMAIN-SUFFIX,later.example.test,DIRECT",
            "RULE MATCH,DIRECT"));
        RuleEngine engine = EngineWithDatasets(compiled, ruleSets: []);
        DnsPolicyBridgeResult result = DnsPolicyRoutingBridge.Build(engine);

        DnsPolicyBridgeGap gap = Assert.IsType<DnsPolicyBridgeGap>(result.StopGap);
        Assert.Equal(1, gap.RuleIndex);
        Assert.Equal(RuleType.RuleSet, gap.RuleType);
        Assert.Contains("RULE-SET", gap.Reason, StringComparison.Ordinal);
        Assert.Equal(new[] { 0 }, result.TranslatedRuleIndexes);
        Assert.Equal(DnsPolicyAction.Proxy, result.DefaultAction);
        AssertRules(result, ("first.example.test", DnsPolicyMatch.Exact, DnsPolicyAction.Direct));
        foreach (string name in new[] { "ads.example.test", "www.later.example.test", "unknown.example.test" })
        {
            DnsPolicyDecision decision = result.Policy.Evaluate(name, DnsType.A);
            Assert.Equal(DnsPolicyAction.Proxy, decision.Action);
            Assert.True(decision.IsDefault);
        }
    }

    [Fact]
    public void Bridge_DomainOnlyPolicyDecisionMatchesCompiledEngine_ForEveryMatcherKind()
    {
        GeoSiteDataset geoSite = GeoSiteDataset.Create("geo-cross-check", "1", "unit test", "MIT",
        [
            new GeoSiteEntry("site", GeoSiteMatchKind.DomainSuffix, "cn.example.test"),
            new GeoSiteEntry("site", GeoSiteMatchKind.DomainKeyword, "geokey"),
            new GeoSiteEntry("site", GeoSiteMatchKind.Domain, "geosite.example.test"),
            new GeoSiteEntry("site", GeoSiteMatchKind.DomainRegex, "^geo\\d+\\.example\\.test$"),
        ]);
        RuleSetDataset ruleSet = RuleSetDataset.Create("cross-set", "1", "unit test", "MIT",
        [
            new RuleSetEntry(RuleType.IpCidr, "203.0.113.0/24"),
            new RuleSetEntry(RuleType.DomainSuffix, "cn.example.test"),
            new RuleSetEntry(RuleType.DomainKeyword, "setkey"),
            new RuleSetEntry(RuleType.Domain, "set.example.test"),
        ]);
        var options = new RuleEngineOptions
        {
            GeoIpDatasets = BuiltInDatasets.GeoIpDatasets,
            GeoSiteDatasets = [geoSite],
            RuleSets = [ruleSet],
        };
        RuleEngine engine = Compile(TestRules.Lines(
            TestRules.ProxyGroup,
            "RULE DOMAIN,exact.example.test,REJECT",
            "RULE DOMAIN-SUFFIX,cn.example.test,DIRECT",
            "RULE DOMAIN-KEYWORD,pay,REJECT",
            "RULE GEOSITE,site,REJECT",
            "RULE RULE-SET,cross-set,PROXY(proxy)",
            "RULE IP-CIDR,0.0.0.0/0,DIRECT,no-resolve",
            "RULE DST-PORT,443,DIRECT",
            "RULE PROCESS-NAME,example.exe,DIRECT",
            "RULE GEOIP,CN,DIRECT",
            "RULE MATCH,PROXY(proxy)"), options);
        DnsPolicyBridgeResult bridge = DnsPolicyRoutingBridge.Build(engine);
        Assert.Null(bridge.StopGap);

        string[] names =
        [
            "exact.example.test", "www.cn.example.test", "pay.example.test", "geosite.example.test",
            "geo42.example.test", "geokey.example.test", "set.example.test", "setkey.example.test",
            "ads.example.test", "sub.exact.example.test",
        ];
        foreach (string name in names)
        {
            RuleMatchResult engineResult = engine.Match(RuleMatchContext.FromDomain(name));
            DnsPolicyDecision policyDecision = bridge.Policy.Evaluate(name, DnsType.A);
            DnsPolicyAction expected = engineResult.Outcome switch
            {
                MatchOutcome.Direct => DnsPolicyAction.Direct,
                MatchOutcome.Reject => DnsPolicyAction.Block,
                MatchOutcome.Proxy => DnsPolicyAction.Proxy,
                _ => throw new Xunit.Sdk.XunitException("Unexpected engine outcome for " + name + ": " + engineResult.Outcome),
            };
            Assert.Equal(expected, policyDecision.Action);
            Assert.Equal(engineResult.RuleType is RuleType.Match, policyDecision.IsDefault);
            if (engineResult.RuleType is RuleType.Match)
                Assert.Null(policyDecision.Rule);
            else
                Assert.NotNull(policyDecision.Rule);
        }
    }

    [Fact]
    public void CreatePolicy_MatchesBuildResult_AndNullEngineIsRejected()
    {
        RuleEngine engine = Compile(MixedRulesSource);
        DnsPolicyBridgeResult result = DnsPolicyRoutingBridge.Build(engine);
        DnsPolicy policy = DnsPolicyRoutingBridge.CreatePolicy(engine);

        Assert.Equal(result.Rules, policy.Rules);
        Assert.Equal(result.DefaultAction, policy.DefaultAction);
        Assert.Throws<ArgumentNullException>(() => DnsPolicyRoutingBridge.Build(null!));
        Assert.Throws<ArgumentNullException>(() => DnsPolicyRoutingBridge.CreatePolicy(null!));
    }

    [Fact]
    public async Task BridgeResolver_DirectDomainAndRejectAreHonored_AndExplicitProxyUsesProxyDns()
    {
        DnsPolicyBridgeResult bridge = DnsPolicyRoutingBridge.Build(Compile(MixedRulesSource));
        Assert.Equal(DnsPolicyAction.Direct, bridge.DefaultAction);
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

        DnsResolution proxy = await resolver.ResolveAsync(TestDns.Query("exact.example.test", DnsType.A, id: 0xD004));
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

        // MATCH,DIRECT maps to DefaultAction=Direct, so unmatched names use direct DNS (not proxy DNS).
        DnsResolution defaultDirect = await resolver.ResolveAsync(TestDns.Query("unknown.example.test", DnsType.A, id: 0xD005));
        Assert.Equal(DnsQuerySource.Direct, defaultDirect.Source);
        Assert.Equal(2, directTransport.CallCount);
        Assert.Equal(1, proxyTransport.CallCount);
    }

    [Fact]
    public async Task BridgeResolver_MatchProxyWithOnlyNonDomainRules_KeepsFakeIpAndProxyDefault()
    {
        RuleEngine engine = Compile(TestRules.Lines(
            TestRules.ProxyGroup,
            "RULE IP-CIDR,198.18.0.0/16,DIRECT,no-resolve",
            "RULE IP-CIDR,0.0.0.0/0,DIRECT,no-resolve",
            "RULE PROCESS-NAME,example.exe,DIRECT",
            "RULE MATCH,PROXY(proxy)"));
        DnsPolicyBridgeResult bridge = DnsPolicyRoutingBridge.Build(engine);
        var directTransport = new FakeDnsTransport("direct", DnsTransportTier.Direct, query => TestDns.AnswerA(query, "203.0.113.50"));
        var proxyTransport = new FakeDnsTransport("proxy", DnsTransportTier.Proxy, query => TestDns.AnswerA(query, "203.0.113.51"));
        DnsResolver resolver = ResolverFor(bridge, fakeIpEnabled: true, directTransport, proxyTransport);

        Assert.Empty(bridge.Rules);
        Assert.Equal(new[] { 3 }, bridge.TranslatedRuleIndexes);
        Assert.Null(bridge.StopGap);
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

    [Fact]
    public async Task BridgeResolver_MatchDirectDefaultUsesRealDirectDns_AndDoesNotAllocateFakeIp()
    {
        RuleEngine engine = Compile(TestRules.Lines(
            TestRules.ProxyGroup,
            "RULE IP-CIDR,198.18.0.0/16,DIRECT,no-resolve",
            "RULE PROCESS-NAME,example.exe,DIRECT",
            "RULE MATCH,DIRECT"));
        DnsPolicyBridgeResult bridge = DnsPolicyRoutingBridge.Build(engine);
        var directTransport = new FakeDnsTransport("direct", DnsTransportTier.Direct, query => TestDns.AnswerA(query, "203.0.113.50"));
        var proxyTransport = new FakeDnsTransport("proxy", DnsTransportTier.Proxy, query => TestDns.AnswerA(query, "203.0.113.51"));
        DnsResolver resolver = ResolverFor(bridge, fakeIpEnabled: true, directTransport, proxyTransport);

        Assert.Empty(bridge.Rules);
        Assert.Equal(DnsPolicyAction.Direct, bridge.DefaultAction);
        for (int i = 0; i < 3; i++)
        {
            DnsResolution resolution = await resolver.ResolveAsync(
                TestDns.Query("unknown-" + i + ".example.test", DnsType.A, id: (ushort)(0xE100 + i)));
            Assert.Equal(DnsQueryOutcome.Success, resolution.Outcome);
            Assert.Equal(DnsQuerySource.Direct, resolution.Source);
            Assert.Equal(DnsIpAddress.Parse("203.0.113.50"),
                Assert.IsType<DnsResourceRecord>(resolution.Response.FirstAnswer(DnsType.A)).Address);
        }

        Assert.Equal(3, directTransport.CallCount);
        Assert.Equal(0, proxyTransport.CallCount);
        Assert.Equal(0, resolver.Allocator.Count);
    }
}
