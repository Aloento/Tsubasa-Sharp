using System.Net;

namespace TsubasaSharp.Rules.Tests;

public sealed class ModeAndProtectionTests
{
    private const string GroupOnlyEngine = "GROUP g type=manual nodes=n1 selected=n1\nRULE MATCH,PROXY(g)\n";

    private const string GroupedEngine =
        "GROUP manual type=manual nodes=n1,n2 selected=n1\n" +
        "GROUP latency type=latency nodes=slow,fast\n" +
        "GROUP fallback type=fallback nodes=down,up\n" +
        "RULE DOMAIN,example.test,DIRECT\n" +
        "RULE GEOIP,CN,REJECT\n" +
        "RULE MATCH,REJECT\n";

    private static TimeSpan Ms(double milliseconds) => TimeSpan.FromMilliseconds(milliseconds);

    private static RuleRuntimeState HealthyGroupRuntime(string globalGroup) =>
        RuleRuntimeState.Empty
            .WithGlobalGroup(globalGroup)
            .WithNode("n1", true, Ms(50))
            .WithNode("n2", true, Ms(1))
            .WithNode("slow", true, Ms(80))
            .WithNode("fast", true, Ms(10))
            .WithNode("down", false)
            .WithNode("up", true, Ms(300));

    [Theory]
    [InlineData("127.0.0.1", "127.0.0.0/8")]
    [InlineData("127.255.255.255", "127.0.0.0/8")]
    [InlineData("0.0.0.0", "0.0.0.0/8")]
    [InlineData("0.255.255.255", "0.0.0.0/8")]
    [InlineData("169.254.0.1", "169.254.0.0/16")]
    [InlineData("169.254.255.255", "169.254.0.0/16")]
    [InlineData("224.0.0.1", "224.0.0.0/4")]
    [InlineData("239.255.255.255", "224.0.0.0/4")]
    [InlineData("255.255.255.255", "255.255.255.255/32")]
    [InlineData("::", "::/128")]
    [InlineData("::1", "::1/128")]
    [InlineData("fe80::1", "fe80::/10")]
    [InlineData("febf:ffff:ffff:ffff:ffff:ffff:ffff:ffff", "fe80::/10")]
    [InlineData("ff02::1", "ff00::/8")]
    [InlineData("ff05::2", "ff00::/8")]
    [InlineData("::ffff:127.0.0.1", "127.0.0.0/8")]
    [InlineData("::ffff:169.254.1.1", "169.254.0.0/16")]
    public void ProtectedDestination_IsAlwaysDirect_EvenWithMatchProxyAndHealthyGroup(string address, string range)
    {
        RuleEngine engine = TestEngines.Compile(GroupOnlyEngine);
        RuleRuntimeState runtime = HealthyGroupRuntime("g");
        RuleMatchContext context = RuleMatchContext.FromIp(IPAddress.Parse(address));

        RuleMatchResult result = engine.Match(context, RoutingMode.Rule, runtime);

        string expectedIp = context.IpAddress!.IsIPv4MappedToIPv6 ? context.IpAddress.MapToIPv4().ToString() : context.IpAddress.ToString();
        Assert.Equal(DestinationScope.Protected, result.Scope);
        Assert.Equal(RoutingMode.Rule, result.Mode);
        Assert.Equal(MatchKind.ProtectedOverride, result.Kind);
        Assert.Equal(MatchOutcome.Direct, result.Outcome);
        Assert.True(result.Available);
        Assert.True(result.ProtectedOverride);
        Assert.False(result.PrivateDefault);
        Assert.Equal(RuleAction.Direct, result.Action);
        Assert.Null(result.RuleAction);
        Assert.Null(result.RuleIndex);
        Assert.Null(result.RawRule);
        Assert.Null(result.RuleType);
        Assert.Null(result.RuleValue);
        Assert.Null(result.Group);
        Assert.Null(result.ChosenNode);
        Assert.Null(result.Selection);
        Assert.Equal(MatchField.IpAddress, result.MatchedField);
        Assert.Equal(expectedIp, result.MatchedValue);
        Assert.Empty(result.Skipped);
        Assert.Contains(range, result.Reason);
        Assert.Contains("always DIRECT", result.Reason);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("224.0.0.1")]
    public void ProtectedDestination_AlsoOverridesGlobalModeAndGlobalGroup(string address)
    {
        RuleEngine engine = TestEngines.Compile(GroupedEngine);

        RuleMatchResult result = engine.Match(
            RuleMatchContext.FromIp(IPAddress.Parse(address)),
            RoutingMode.Global,
            HealthyGroupRuntime("latency"));

        Assert.Equal(RoutingMode.Global, result.Mode);
        Assert.Equal(MatchKind.ProtectedOverride, result.Kind);
        Assert.Equal(MatchOutcome.Direct, result.Outcome);
        Assert.True(result.ProtectedOverride);
        Assert.False(result.PrivateDefault);
        Assert.Equal(RuleAction.Direct, result.Action);
        Assert.Null(result.RuleAction);
        Assert.Null(result.RuleIndex);
        Assert.Null(result.Group);
        Assert.Null(result.ChosenNode);
        Assert.Null(result.Selection);
        Assert.Empty(result.Skipped);
    }

    [Fact]
    public void ProtectedDestination_DoesNotEvenRecordEarlierNoResolveSkips()
    {
        RuleEngine engine = TestEngines.Compile(
            "GROUP g type=manual nodes=n1 selected=n1\n" +
            "RULE IP-CIDR,10.0.0.0/8,PROXY(g),no-resolve\n" +
            "RULE MATCH,PROXY(g)\n");

        RuleMatchResult result = engine.Match(
            RuleMatchContext.FromIp(IPAddress.Parse("127.0.0.1"), port: 443),
            RoutingMode.Global,
            HealthyGroupRuntime("g"));

        Assert.Equal(MatchKind.ProtectedOverride, result.Kind);
        Assert.Equal(MatchOutcome.Direct, result.Outcome);
        Assert.Null(result.RuleIndex);
        Assert.Empty(result.Skipped);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.1.2.3")]
    [InlineData("::1")]
    public void DirectMode_BypassesRulesProtectionAndPrivateDefault(string address)
    {
        RuleEngine engine = TestEngines.Compile(GroupOnlyEngine);

        RuleMatchResult result = engine.Match(
            RuleMatchContext.FromIp(IPAddress.Parse(address)),
            RoutingMode.Direct,
            HealthyGroupRuntime("g"));

        Assert.Equal(RoutingMode.Direct, result.Mode);
        Assert.Equal(MatchKind.ModeDirect, result.Kind);
        Assert.Equal(MatchOutcome.Direct, result.Outcome);
        Assert.True(result.Available);
        Assert.Equal(RuleAction.Direct, result.Action);
        Assert.Null(result.RuleAction);
        Assert.Null(result.RuleIndex);
        Assert.Null(result.RawRule);
        Assert.Null(result.RuleType);
        Assert.Null(result.RuleValue);
        Assert.Null(result.Group);
        Assert.Null(result.ChosenNode);
        Assert.Null(result.Selection);
        Assert.Null(result.MatchedField);
        Assert.Null(result.MatchedValue);
        Assert.False(result.ProtectedOverride);
        Assert.False(result.PrivateDefault);
        Assert.Empty(result.Skipped);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
    }

    [Fact]
    public void DirectMode_DomainOnlyContext_UsesDirectKindAndUnknownScope()
    {
        RuleEngine engine = TestEngines.Compile(GroupedEngine);

        RuleMatchResult result = engine.Match(
            RuleMatchContext.FromDomain("example.test", port: 443, processName: "browser.exe"),
            RoutingMode.Direct,
            HealthyGroupRuntime("latency"));

        Assert.Equal(MatchKind.ModeDirect, result.Kind);
        Assert.Equal(MatchOutcome.Direct, result.Outcome);
        Assert.Equal(DestinationScope.Unknown, result.Scope);
        Assert.Null(result.RuleIndex);
        Assert.Null(result.Selection);
        Assert.True(result.Available);
    }

    // ----- DestinationClassifier: public/private/protected boundaries -----

    [Theory]
    [InlineData("127.0.0.1", DestinationScope.Protected, "127.0.0.0/8")]
    [InlineData("0.0.0.1", DestinationScope.Protected, "0.0.0.0/8")]
    [InlineData("169.254.10.20", DestinationScope.Protected, "169.254.0.0/16")]
    [InlineData("230.0.0.1", DestinationScope.Protected, "224.0.0.0/4")]
    [InlineData("255.255.255.255", DestinationScope.Protected, "255.255.255.255/32")]
    [InlineData("::", DestinationScope.Protected, "::/128")]
    [InlineData("::1", DestinationScope.Protected, "::1/128")]
    [InlineData("fe80::abcd", DestinationScope.Protected, "fe80::/10")]
    [InlineData("febf::1", DestinationScope.Protected, "fe80::/10")]
    [InlineData("ff02::1:2", DestinationScope.Protected, "ff00::/8")]
    [InlineData("::ffff:127.0.0.1", DestinationScope.Protected, "127.0.0.0/8")]
    [InlineData("::ffff:224.0.0.1", DestinationScope.Protected, "224.0.0.0/4")]
    [InlineData("10.0.0.0", DestinationScope.Private, null)]
    [InlineData("10.255.255.255", DestinationScope.Private, null)]
    [InlineData("172.16.0.0", DestinationScope.Private, null)]
    [InlineData("172.31.255.255", DestinationScope.Private, null)]
    [InlineData("192.168.0.0", DestinationScope.Private, null)]
    [InlineData("192.168.255.255", DestinationScope.Private, null)]
    [InlineData("100.64.0.0", DestinationScope.Private, null)]
    [InlineData("100.127.255.255", DestinationScope.Private, null)]
    [InlineData("fc00::1", DestinationScope.Private, null)]
    [InlineData("fdff:ffff:ffff:ffff:ffff:ffff:ffff:ffff", DestinationScope.Private, null)]
    [InlineData("::ffff:10.0.0.1", DestinationScope.Private, null)]
    [InlineData("9.255.255.255", DestinationScope.Public, null)]
    [InlineData("11.0.0.0", DestinationScope.Public, null)]
    [InlineData("172.15.255.255", DestinationScope.Public, null)]
    [InlineData("172.32.0.0", DestinationScope.Public, null)]
    [InlineData("192.167.255.255", DestinationScope.Public, null)]
    [InlineData("192.169.0.0", DestinationScope.Public, null)]
    [InlineData("100.63.255.255", DestinationScope.Public, null)]
    [InlineData("100.128.0.0", DestinationScope.Public, null)]
    [InlineData("169.253.255.255", DestinationScope.Public, null)]
    [InlineData("169.255.0.0", DestinationScope.Public, null)]
    [InlineData("223.255.255.255", DestinationScope.Public, null)]
    [InlineData("2001:db8::1", DestinationScope.Public, null)]
    [InlineData("fbff:ffff:ffff:ffff:ffff:ffff:ffff:ffff", DestinationScope.Public, null)]
    [InlineData("fe00::1", DestinationScope.Public, null)]
    [InlineData("::ffff:203.0.113.5", DestinationScope.Public, null)]
    public void Classifier_ReportsScopeBoundaries(string address, DestinationScope expectedScope, string? expectedRange)
    {
        IPAddress ip = IPAddress.Parse(address);

        Assert.Equal(expectedScope, DestinationClassifier.Classify(ip));
        Assert.Equal(expectedScope == DestinationScope.Protected, DestinationClassifier.IsProtected(ip));
        Assert.Equal(expectedScope == DestinationScope.Private, DestinationClassifier.IsPrivate(ip));
        Assert.Equal(expectedRange, DestinationClassifier.DescribeProtection(ip));
        if (expectedScope == DestinationScope.Protected && !address.Contains(':'))
        {
            Assert.Equal(expectedRange, DestinationClassifier.DescribeProtection(IPAddress.Parse("::ffff:" + address)));
        }
    }

    [Fact]
    public void Classifier_NullAddress_IsUnknownAndNotProtectedOrPrivate()
    {
        Assert.Equal(DestinationScope.Unknown, DestinationClassifier.Classify(null));
        Assert.False(DestinationClassifier.IsProtected(null));
        Assert.False(DestinationClassifier.IsPrivate(null));
        Assert.Null(DestinationClassifier.DescribeProtection(null));
    }

    [Fact]
    public void DomainOnlyLocalhost_IsNotSyntacticallyProtected_SoRulesApply()
    {
        RuleEngine engine = TestEngines.Compile(GroupOnlyEngine);

        RuleMatchResult result = engine.Match(RuleMatchContext.FromDomain("localhost"), RoutingMode.Rule, HealthyGroupRuntime("g"));

        Assert.Equal(DestinationScope.Unknown, result.Scope);
        Assert.Equal(MatchKind.Rule, result.Kind);
        Assert.Equal(MatchOutcome.Proxy, result.Outcome);
        Assert.False(result.ProtectedOverride);
        Assert.Equal("n1", result.ChosenNode);
    }

    // ----- Global mode -----

    [Fact]
    public void GlobalMode_IgnoresOrderedRules_AndUsesTheGlobalGroup()
    {
        RuleEngine engine = TestEngines.Compile(GroupedEngine);

        RuleMatchResult result = engine.Match(
            RuleMatchContext.FromIp(IPAddress.Parse("203.0.113.5"), port: 443),
            RoutingMode.Global,
            HealthyGroupRuntime("latency"));

        Assert.Equal(RoutingMode.Global, result.Mode);
        Assert.Equal(MatchKind.ModeGlobal, result.Kind);
        Assert.Equal(MatchOutcome.Proxy, result.Outcome);
        Assert.True(result.Available);
        Assert.Equal(DestinationScope.Public, result.Scope);
        Assert.Equal(RuleAction.Proxy("latency"), result.Action);
        Assert.Null(result.RuleAction);
        Assert.Null(result.RuleIndex);
        Assert.Null(result.RawRule);
        Assert.Null(result.RuleType);
        Assert.Null(result.RuleValue);
        Assert.Equal("latency", result.Group);
        Assert.Equal("fast", result.ChosenNode);
        Assert.NotNull(result.Selection);
        Assert.Equal("latency", result.Selection.GroupName);
        Assert.Equal(ProxyGroupType.Latency, result.Selection.GroupType);
        Assert.Equal(GroupSelectionStatus.Selected, result.Selection.Status);
        Assert.Equal("fast", result.Selection.ChosenNode);
        Assert.Null(result.MatchedField);
        Assert.Null(result.MatchedValue);
        Assert.Empty(result.Skipped);
        Assert.StartsWith("global mode: ", result.Reason);
        Assert.Contains("fast", result.Reason);
        Assert.False(result.ProtectedOverride);
        Assert.False(result.PrivateDefault);
    }

    [Fact]
    public void GlobalMode_WithManualGroup_UsesDefaultAndRuntimeOverride()
    {
        RuleEngine engine = TestEngines.Compile(GroupedEngine);
        RuleMatchContext context = RuleMatchContext.FromIp(IPAddress.Parse("203.0.113.5"));

        RuleMatchResult byDefault = engine.Match(context, RoutingMode.Global, HealthyGroupRuntime("manual"));
        Assert.Equal(MatchOutcome.Proxy, byDefault.Outcome);
        Assert.Equal("n1", byDefault.ChosenNode);
        Assert.Equal(RuleAction.Proxy("manual"), byDefault.Action);
        Assert.Equal(ProxyGroupType.Manual, byDefault.Selection!.GroupType);

        RuleMatchResult overridden = engine.Match(context, RoutingMode.Global, HealthyGroupRuntime("manual").WithManualSelection("manual", "n2"));
        Assert.Equal(MatchOutcome.Proxy, overridden.Outcome);
        Assert.Equal("n2", overridden.ChosenNode);
        Assert.Equal(RuleAction.Proxy("manual"), overridden.Action);
    }

    [Fact]
    public void GlobalMode_WithFallbackGroup_ChainsToFirstHealthyNode()
    {
        RuleEngine engine = TestEngines.Compile(GroupedEngine);

        RuleMatchResult result = engine.Match(
            RuleMatchContext.FromIp(IPAddress.Parse("203.0.113.5")),
            RoutingMode.Global,
            HealthyGroupRuntime("fallback"));

        Assert.Equal(MatchOutcome.Proxy, result.Outcome);
        Assert.Equal("fallback", result.Group);
        Assert.Equal("up", result.ChosenNode);
        Assert.Equal(ProxyGroupType.Fallback, result.Selection!.GroupType);
        Assert.Contains("first healthy", result.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GlobalMode_DomainOnlyFlow_IsUnknownScopeAndStillUsesTheGlobalGroup()
    {
        RuleEngine engine = TestEngines.Compile(GroupedEngine);

        RuleMatchResult result = engine.Match(
            RuleMatchContext.FromDomain("example.test", port: 443),
            RoutingMode.Global,
            HealthyGroupRuntime("latency"));

        Assert.Equal(DestinationScope.Unknown, result.Scope);
        Assert.Equal(MatchKind.ModeGlobal, result.Kind);
        Assert.Equal(MatchOutcome.Proxy, result.Outcome);
        Assert.Equal("fast", result.ChosenNode);
        Assert.False(result.PrivateDefault);
        Assert.Null(result.RuleIndex);
    }

    [Theory]
    [InlineData("10.0.0.1")]
    [InlineData("172.20.1.1")]
    [InlineData("192.168.1.20")]
    [InlineData("100.100.100.100")]
    [InlineData("fd12:3456::1")]
    [InlineData("::ffff:10.1.2.3")]
    public void GlobalMode_PrivateDestination_GoesDirectByDefaultWithoutConsultingTheGroup(string address)
    {
        RuleEngine engine = TestEngines.Compile(GroupedEngine);

        RuleMatchResult result = engine.Match(
            RuleMatchContext.FromIp(IPAddress.Parse(address), port: 443),
            RoutingMode.Global,
            HealthyGroupRuntime("latency"));

        string expectedIp = IPAddress.Parse(address).IsIPv4MappedToIPv6
            ? IPAddress.Parse(address).MapToIPv4().ToString()
            : IPAddress.Parse(address).ToString();
        Assert.Equal(RoutingMode.Global, result.Mode);
        Assert.Equal(MatchKind.PrivateDefault, result.Kind);
        Assert.Equal(MatchOutcome.Direct, result.Outcome);
        Assert.True(result.Available);
        Assert.True(result.PrivateDefault);
        Assert.False(result.ProtectedOverride);
        Assert.Equal(DestinationScope.Private, result.Scope);
        Assert.Equal(RuleAction.Direct, result.Action);
        Assert.Null(result.RuleAction);
        Assert.Null(result.RuleIndex);
        Assert.Null(result.RawRule);
        Assert.Null(result.RuleType);
        Assert.Null(result.RuleValue);
        Assert.Null(result.Group);
        Assert.Null(result.ChosenNode);
        Assert.Null(result.Selection);
        Assert.Equal(MatchField.IpAddress, result.MatchedField);
        Assert.Equal(expectedIp, result.MatchedValue);
        Assert.Empty(result.Skipped);
        Assert.Contains("private", result.Reason);
    }

    [Fact]
    public void GlobalMode_PrivateDestination_IsDirectEvenWhenNoGlobalGroupConfigured()
    {
        RuleEngine engine = TestEngines.Compile(GroupedEngine);

        RuleMatchResult result = engine.Match(RuleMatchContext.FromIp(IPAddress.Parse("10.1.2.3")), RoutingMode.Global);

        Assert.Equal(MatchKind.PrivateDefault, result.Kind);
        Assert.Equal(MatchOutcome.Direct, result.Outcome);
        Assert.True(result.PrivateDefault);
        Assert.False(result.ProtectedOverride);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void GlobalMode_WithoutConfiguredGlobalGroup_FailsClosedAsUnavailable(string? globalGroup)
    {
        RuleEngine engine = TestEngines.Compile(GroupedEngine);
        RuleRuntimeState runtime = HealthyGroupRuntime("latency").WithGlobalGroup(globalGroup);

        RuleMatchResult result = engine.Match(
            RuleMatchContext.FromIp(IPAddress.Parse("203.0.113.5")),
            RoutingMode.Global,
            runtime);

        Assert.Equal(RoutingMode.Global, result.Mode);
        Assert.Equal(MatchKind.ModeGlobal, result.Kind);
        Assert.Equal(MatchOutcome.Unavailable, result.Outcome);
        Assert.False(result.Available);
        Assert.Equal(DestinationScope.Public, result.Scope);
        Assert.Null(result.Action);
        Assert.Null(result.RuleAction);
        Assert.Null(result.Group);
        Assert.Null(result.ChosenNode);
        Assert.Null(result.Selection);
        Assert.Null(result.RuleIndex);
        Assert.Empty(result.Skipped);
        Assert.Contains("no global proxy group", result.Reason);
        Assert.Contains("fail closed", result.Reason);
    }

    [Fact]
    public void GlobalMode_UnknownGlobalGroup_FailsClosedAsUnavailable()
    {
        RuleEngine engine = TestEngines.Compile(GroupedEngine);

        RuleMatchResult result = engine.Match(
            RuleMatchContext.FromIp(IPAddress.Parse("203.0.113.5")),
            RoutingMode.Global,
            HealthyGroupRuntime("missing"));

        Assert.Equal(MatchKind.ModeGlobal, result.Kind);
        Assert.Equal(MatchOutcome.Unavailable, result.Outcome);
        Assert.False(result.Available);
        Assert.Equal(RuleAction.Proxy("missing"), result.Action);
        Assert.Null(result.RuleAction);
        Assert.Equal("missing", result.Group);
        Assert.Null(result.ChosenNode);
        Assert.Null(result.Selection);
        Assert.Null(result.RuleIndex);
        Assert.Contains("missing", result.Reason);
        Assert.Contains("not defined", result.Reason);
        Assert.Contains("fail closed", result.Reason);
    }

    [Fact]
    public void GlobalMode_GlobalGroupWithoutAvailableNode_FailsClosedAsUnavailable()
    {
        RuleEngine engine = TestEngines.Compile(GroupedEngine);
        RuleRuntimeState runtime = RuleRuntimeState.Empty.WithGlobalGroup("latency").WithNode("slow", true).WithNode("fast", false, Ms(1));

        RuleMatchResult result = engine.Match(RuleMatchContext.FromIp(IPAddress.Parse("203.0.113.5")), RoutingMode.Global, runtime);

        Assert.Equal(MatchKind.ModeGlobal, result.Kind);
        Assert.Equal(MatchOutcome.Unavailable, result.Outcome);
        Assert.False(result.Available);
        Assert.Equal(RuleAction.Proxy("latency"), result.Action);
        Assert.Null(result.RuleAction);
        Assert.Equal("latency", result.Group);
        Assert.Null(result.ChosenNode);
        Assert.NotNull(result.Selection);
        Assert.Equal(GroupSelectionStatus.Unavailable, result.Selection.Status);
        Assert.StartsWith("global mode: ", result.Reason);
        Assert.Contains("fail closed", result.Reason);
    }

    // ----- Rule mode + private default -----

    [Fact]
    public void RuleMode_ExplicitProxyRule_IsAllowedForPrivateDestination()
    {
        RuleEngine engine = TestEngines.Compile(
            "GROUP g type=manual nodes=n1 selected=n1\n" +
            "RULE IP-CIDR,10.0.0.0/8,PROXY(g)\n" +
            "RULE MATCH,PROXY(g)\n");

        RuleMatchResult result = engine.Match(RuleMatchContext.FromIp(IPAddress.Parse("10.1.2.3")), RoutingMode.Rule, HealthyGroupRuntime("g"));

        Assert.Equal(MatchKind.Rule, result.Kind);
        Assert.Equal(MatchOutcome.Proxy, result.Outcome);
        Assert.Equal(DestinationScope.Private, result.Scope);
        Assert.False(result.PrivateDefault);
        Assert.False(result.ProtectedOverride);
        Assert.Equal(0, result.RuleIndex);
        Assert.Equal("RULE IP-CIDR,10.0.0.0/8,PROXY(g)", result.RawRule);
        Assert.Equal(RuleType.IpCidr, result.RuleType);
        Assert.Equal("10.0.0.0/8", result.RuleValue);
        Assert.Equal(RuleAction.Proxy("g"), result.RuleAction);
        Assert.Equal(RuleAction.Proxy("g"), result.Action);
        Assert.Equal("g", result.Group);
        Assert.Equal("n1", result.ChosenNode);
        Assert.NotNull(result.Selection);
        Assert.Equal(MatchField.IpAddress, result.MatchedField);
        Assert.Equal("10.1.2.3", result.MatchedValue);
        Assert.Empty(result.Skipped);
        Assert.Contains("rule #0", result.Reason);
    }

    [Fact]
    public void RuleMode_ExplicitProxyRuleForPrivateDestination_FailsClosedWhenGroupUnavailable()
    {
        RuleEngine engine = TestEngines.Compile(
            "GROUP g type=latency nodes=n1,n2\n" +
            "RULE DST-PORT,443,PROXY(g)\n" +
            "RULE MATCH,PROXY(g)\n");

        RuleMatchResult result = engine.Match(RuleMatchContext.FromIp(IPAddress.Parse("10.1.2.3"), port: 443), RoutingMode.Rule);

        Assert.Equal(MatchKind.Rule, result.Kind);
        Assert.Equal(MatchOutcome.Unavailable, result.Outcome);
        Assert.False(result.Available);
        Assert.Equal(DestinationScope.Private, result.Scope);
        Assert.False(result.PrivateDefault);
        Assert.Equal(0, result.RuleIndex);
        Assert.Equal(RuleAction.Proxy("g"), result.RuleAction);
        Assert.Equal(RuleAction.Proxy("g"), result.Action);
        Assert.Equal("g", result.Group);
        Assert.Null(result.ChosenNode);
        Assert.NotNull(result.Selection);
        Assert.Equal(GroupSelectionStatus.Unavailable, result.Selection.Status);
        Assert.Contains("fail closed", result.Reason);
    }

    [Fact]
    public void RuleMode_FirstMatchingExplicitRuleWinsOverPrivateDefault()
    {
        RuleEngine engine = TestEngines.Compile(
            "GROUP g type=manual nodes=n1 selected=n1\n" +
            "RULE DST-PORT,443,PROXY(g)\n" +
            "RULE MATCH,PROXY(g)\n");
        RuleRuntimeState runtime = HealthyGroupRuntime("g");

        RuleMatchResult explicitHit = engine.Match(RuleMatchContext.FromIp(IPAddress.Parse("10.1.2.3"), port: 443), RoutingMode.Rule, runtime);
        Assert.Equal(MatchKind.Rule, explicitHit.Kind);
        Assert.Equal(MatchOutcome.Proxy, explicitHit.Outcome);
        Assert.Equal(0, explicitHit.RuleIndex);
        Assert.Equal(RuleType.DstPort, explicitHit.RuleType);
        Assert.Equal("443", explicitHit.RuleValue);
        Assert.Equal(MatchField.Port, explicitHit.MatchedField);
        Assert.Equal("443", explicitHit.MatchedValue);
        Assert.Equal("n1", explicitHit.ChosenNode);
        Assert.False(explicitHit.PrivateDefault);

        RuleMatchResult catchAll = engine.Match(RuleMatchContext.FromIp(IPAddress.Parse("10.1.2.3"), port: 80), RoutingMode.Rule, runtime);
        Assert.Equal(MatchKind.PrivateDefault, catchAll.Kind);
        Assert.Equal(MatchOutcome.Direct, catchAll.Outcome);
        Assert.True(catchAll.PrivateDefault);
        Assert.False(catchAll.ProtectedOverride);
        Assert.Equal(1, catchAll.RuleIndex);
        Assert.Equal("RULE MATCH,PROXY(g)", catchAll.RawRule);
        Assert.Equal(RuleType.Match, catchAll.RuleType);
        Assert.Equal(string.Empty, catchAll.RuleValue);
        Assert.Equal(RuleAction.Proxy("g"), catchAll.RuleAction);
        Assert.Equal(RuleAction.Direct, catchAll.Action);
        Assert.Null(catchAll.Group);
        Assert.Null(catchAll.ChosenNode);
        Assert.Null(catchAll.Selection);
        Assert.Null(catchAll.MatchedField);
        Assert.Null(catchAll.MatchedValue);
        Assert.Empty(catchAll.Skipped);
        Assert.Contains("private", catchAll.Reason);
        Assert.Contains("MATCH", catchAll.Reason);
    }

    [Fact]
    public void RuleMode_CatchAllProxy_ForPublicDestination_StillProxies()
    {
        RuleEngine engine = TestEngines.Compile(
            "GROUP g type=manual nodes=n1 selected=n1\n" +
            "RULE DST-PORT,443,PROXY(g)\n" +
            "RULE MATCH,PROXY(g)\n");

        RuleMatchResult result = engine.Match(RuleMatchContext.FromIp(IPAddress.Parse("203.0.113.5"), port: 80), RoutingMode.Rule, HealthyGroupRuntime("g"));

        Assert.Equal(MatchKind.Rule, result.Kind);
        Assert.Equal(MatchOutcome.Proxy, result.Outcome);
        Assert.False(result.PrivateDefault);
        Assert.Equal(DestinationScope.Public, result.Scope);
        Assert.Equal(1, result.RuleIndex);
        Assert.Equal(RuleAction.Proxy("g"), result.RuleAction);
        Assert.Equal(RuleAction.Proxy("g"), result.Action);
        Assert.Equal("g", result.Group);
        Assert.Equal("n1", result.ChosenNode);
        Assert.NotNull(result.Selection);
    }

    [Fact]
    public void RuleMode_CatchAllDirect_StaysExplicitRuleDirect_ForPrivateDestination()
    {
        RuleEngine engine = TestEngines.Compile("RULE MATCH,DIRECT\n");

        RuleMatchResult result = engine.Match(RuleMatchContext.FromIp(IPAddress.Parse("10.0.0.1")), RoutingMode.Rule, HealthyGroupRuntime("g"));

        Assert.Equal(MatchKind.Rule, result.Kind);
        Assert.Equal(MatchOutcome.Direct, result.Outcome);
        Assert.Equal(DestinationScope.Private, result.Scope);
        Assert.False(result.PrivateDefault);
        Assert.Equal(0, result.RuleIndex);
        Assert.Equal(RuleType.Match, result.RuleType);
        Assert.Equal(RuleAction.Direct, result.RuleAction);
        Assert.Equal(RuleAction.Direct, result.Action);
        Assert.Null(result.Group);
        Assert.Null(result.ChosenNode);
        Assert.Null(result.Selection);
    }

    [Fact]
    public void RuleMode_CatchAllReject_StaysExplicitRuleReject_ForPrivateAndPublicDestinations()
    {
        RuleEngine engine = TestEngines.Compile("RULE MATCH,REJECT\n");

        foreach (string address in new[] { "10.0.0.1", "203.0.113.5" })
        {
            RuleMatchResult result = engine.Match(RuleMatchContext.FromIp(IPAddress.Parse(address)), RoutingMode.Rule, HealthyGroupRuntime("g"));

            Assert.Equal(MatchKind.Rule, result.Kind);
            Assert.Equal(MatchOutcome.Reject, result.Outcome);
            Assert.True(result.Available);
            Assert.False(result.PrivateDefault);
            Assert.Equal(0, result.RuleIndex);
            Assert.Equal(RuleAction.Reject, result.RuleAction);
            Assert.Equal(RuleAction.Reject, result.Action);
            Assert.Null(result.Group);
            Assert.Null(result.ChosenNode);
            Assert.Null(result.Selection);
        }
    }

    [Fact]
    public void RuleMode_SkippedNoResolveRule_IsReportedInTheFinalExplanation()
    {
        RuleEngine engine = TestEngines.Compile(
            "GROUP g type=manual nodes=n1 selected=n1\n" +
            "RULE IP-CIDR,10.0.0.0/8,PROXY(g),no-resolve\n" +
            "RULE MATCH,PROXY(g)\n");

        RuleMatchResult result = engine.Match(
            RuleMatchContext.FromDomain("host.example.test"),
            RoutingMode.Rule,
            HealthyGroupRuntime("g"));

        Assert.Equal(MatchKind.Rule, result.Kind);
        Assert.Equal(MatchOutcome.Proxy, result.Outcome);
        Assert.Equal(1, result.RuleIndex);
        Assert.Equal("n1", result.ChosenNode);
        SkippedRule skipped = Assert.Single(result.Skipped);
        Assert.Equal(0, skipped.RuleIndex);
        Assert.Equal("RULE IP-CIDR,10.0.0.0/8,PROXY(g),no-resolve", skipped.RawRule);
        Assert.Equal(RuleType.IpCidr, skipped.RuleType);
        Assert.Equal("10.0.0.0/8", skipped.Value);
        Assert.StartsWith("no-resolve:", skipped.Reason);
    }

    [Fact]
    public void RuleMode_RulesAfterTheMatchingRule_AreNotEvaluatedOrReportedAsSkipped()
    {
        RuleEngine engine = TestEngines.Compile(
            "RULE DST-PORT,443,REJECT\n" +
            "RULE IP-CIDR,10.0.0.0/8,DIRECT,no-resolve\n" +
            "RULE MATCH,DIRECT\n");

        RuleMatchResult result = engine.Match(RuleMatchContext.FromIp(IPAddress.Parse("203.0.113.5"), port: 443), RoutingMode.Rule);

        Assert.Equal(MatchKind.Rule, result.Kind);
        Assert.Equal(MatchOutcome.Reject, result.Outcome);
        Assert.Equal(0, result.RuleIndex);
        Assert.Equal("443", result.MatchedValue);
        Assert.Equal("RULE DST-PORT,443,REJECT", result.RawRule);
        Assert.Empty(result.Skipped);
    }
}
