using TsubasaSharp.Client.Net;
using TsubasaSharp.Dns;
using TsubasaSharp.Rules;
using DnsIpAddress = System.Net.IPAddress;

namespace TsubasaSharp.Routing.Tests;

public sealed class RuleFlowRouterTests
{
    private static RuleEngine BaseEngine() => TestRules.Compile(TestRules.BaseRoutingRules);

    [Fact]
    public void FakeIpRestoredDomain_SelectsDomainRule_WithoutTakingALease()
    {
        (FakeIpAllocator allocator, DnsIpAddress fakeAddress) = TestIp.AllocatorWithMapping("proxied.example.test");
        var lookup = new FakeIpDomainLookup(allocator);
        var router = new RuleFlowRouter(BaseEngine(), lookup);

        FlowDecision decision = router.Decide(TestFlow.Flow(TestFlow.ClientIp(fakeAddress)), null);

        Assert.Equal(FlowAction.Proxy, decision.Action);
        Assert.Contains("fake-IP", decision.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("RuleEngine=PROXY", decision.Reason, StringComparison.Ordinal);
        Assert.Contains("DomainSuffix", decision.Reason, StringComparison.Ordinal);
        Assert.Equal(0, allocator.ReferenceCount("proxied.example.test"));
        Assert.Equal(1, allocator.Count);
    }

    [Fact]
    public void FakeIpDestination_IsStillVisibleToIpCidrRule()
    {
        RuleEngine engine = TestRules.Compile(TestRules.Lines(
            TestRules.ProxyGroup,
            "RULE IP-CIDR,198.18.0.0/16,REJECT,no-resolve",
            "RULE DOMAIN,proxied.example.test,DIRECT",
            "RULE MATCH,PROXY(proxy)"));
        (FakeIpAllocator allocator, DnsIpAddress fakeAddress) = TestIp.AllocatorWithMapping("proxied.example.test");
        var router = new RuleFlowRouter(engine, new FakeIpDomainLookup(allocator));

        FlowDecision decision = router.Decide(TestFlow.Flow(TestFlow.ClientIp(fakeAddress)), null);

        Assert.Equal(FlowAction.Reject, decision.Action);
        Assert.Contains("RuleEngine=REJECT", decision.Reason, StringComparison.Ordinal);
        Assert.Contains("IpCidr", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ExplicitDomain_WinsOverFakeIpMapping_AndSkipsReverseLookup()
    {
        var lookup = new DelegateDomainLookup(_ => "proxied.example.test");
        var router = new RuleFlowRouter(BaseEngine(), lookup);

        FlowDecision decision = router.Decide(TestFlow.V4("198.18.0.1"), "www.cn.example.test");

        Assert.Equal(FlowAction.Direct, decision.Action);
        Assert.Equal(0, lookup.Calls);
        Assert.Contains("Domain from caller", decision.Reason, StringComparison.Ordinal);
        Assert.Contains("RuleEngine=DIRECT", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void SuppliedDomain_IsNormalizedByRuleEngine()
    {
        var router = new RuleFlowRouter(BaseEngine());

        FlowDecision decision = router.Decide(TestFlow.V4("192.0.2.10"), "  WWW.CN.EXAMPLE.TEST.  ");

        Assert.Equal(FlowAction.Direct, decision.Action);
        Assert.Contains("RuleEngine=DIRECT", decision.Reason, StringComparison.Ordinal);
        Assert.Contains("DomainSuffix", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void IpCidrRule_MatchesDestination_WhenNoDomainIsAvailable()
    {
        RuleEngine engine = TestRules.Compile(TestRules.Lines(
            TestRules.ProxyGroup,
            "RULE IP-CIDR,203.0.113.0/24,DIRECT,no-resolve",
            "RULE MATCH,PROXY(proxy)"));
        FakeIpAllocator allocator = TestIp.Allocator();
        var router = new RuleFlowRouter(engine, new FakeIpDomainLookup(allocator));

        FlowDecision decision = router.Decide(TestFlow.V4("203.0.113.9"), null);

        Assert.Equal(FlowAction.Direct, decision.Action);
        Assert.Contains("No domain available", decision.Reason, StringComparison.Ordinal);
        Assert.Contains("IpCidr", decision.Reason, StringComparison.Ordinal);
        Assert.Equal(0, allocator.Count);
    }

    [Fact]
    public void IpCidrRule_UsesDestinationAddress_NotSourceAddress()
    {
        RuleEngine engine = TestRules.Compile(TestRules.Lines(
            TestRules.ProxyGroup,
            "RULE IP-CIDR,203.0.113.0/24,DIRECT,no-resolve",
            "RULE MATCH,PROXY(proxy)"));
        var router = new RuleFlowRouter(engine);

        FlowDecision decision = router.Decide(TestFlow.V4("192.0.2.10", sourceIp: "203.0.113.9"), null);

        Assert.Equal(FlowAction.Proxy, decision.Action);
        Assert.Contains("RuleEngine=PROXY", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void PortRule_UsesDestinationPort_NotSourcePort()
    {
        var router = new RuleFlowRouter(BaseEngine());

        FlowDecision destinationMatch = router.Decide(
            TestFlow.V4("192.0.2.10", destinationPort: 8443, sourcePort: 443),
            "other.example.test");
        FlowDecision sourceOnly = router.Decide(
            TestFlow.V4("192.0.2.10", destinationPort: 443, sourcePort: 8443),
            "other.example.test");

        Assert.Equal(FlowAction.Reject, destinationMatch.Action);
        Assert.Contains("DstPort", destinationMatch.Reason, StringComparison.Ordinal);
        Assert.Equal(FlowAction.Proxy, sourceOnly.Action);
        Assert.Contains("RuleEngine=PROXY", sourceOnly.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void DomainRejectRule_ReturnsReject()
    {
        var router = new RuleFlowRouter(BaseEngine());

        FlowDecision decision = router.Decide(TestFlow.V4("192.0.2.10"), "reject.example.test");

        Assert.Equal(FlowAction.Reject, decision.Action);
        Assert.Contains("RuleEngine=REJECT", decision.Reason, StringComparison.Ordinal);
        Assert.Contains("Domain", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void UnknownDomain_WithMatchProxy_FailsClosedToProxy()
    {
        var router = new RuleFlowRouter(BaseEngine());

        FlowDecision decision = router.Decide(TestFlow.V4("192.0.2.10"), "unlisted.example.test");

        Assert.Equal(FlowAction.Proxy, decision.Action);
        Assert.Contains("RuleEngine=PROXY", decision.Reason, StringComparison.Ordinal);
        Assert.Contains("Match", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ExplicitMatchDirect_IsPreserved()
    {
        RuleEngine engine = TestRules.Compile(TestRules.Lines(
            TestRules.ProxyGroup,
            "RULE DOMAIN,keep-proxy.example.test,PROXY(proxy)",
            "RULE MATCH,DIRECT"));
        var router = new RuleFlowRouter(engine);

        FlowDecision decision = router.Decide(TestFlow.V4("192.0.2.10"), "unknown.example.test");

        Assert.Equal(FlowAction.Direct, decision.Action);
        Assert.Contains("RuleEngine=DIRECT", decision.Reason, StringComparison.Ordinal);
        Assert.Contains("Match", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void PrivateDestination_WithMatchProxy_KeepsEngineDirectDowngrade()
    {
        RuleEngine engine = TestRules.Compile(TestRules.Lines(
            TestRules.ProxyGroup,
            "RULE MATCH,PROXY(proxy)"));
        var router = new RuleFlowRouter(engine);

        FlowDecision decision = router.Decide(TestFlow.V4("10.0.0.8"), "anything.example.test");

        Assert.Equal(FlowAction.Direct, decision.Action);
        Assert.Contains("private destination default", decision.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ExplicitProxyRule_ForPrivateDestination_IsPreserved()
    {
        RuleEngine engine = TestRules.Compile(TestRules.Lines(
            TestRules.ProxyGroup,
            "RULE DOMAIN,lan.example.test,PROXY(proxy)",
            "RULE MATCH,PROXY(proxy)"));
        var router = new RuleFlowRouter(engine);

        FlowDecision decision = router.Decide(TestFlow.V4("10.0.0.8"), "lan.example.test");

        Assert.Equal(FlowAction.Proxy, decision.Action);
        Assert.Contains("RuleEngine=PROXY", decision.Reason, StringComparison.Ordinal);
        Assert.Contains("matched", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ProtectedDestination_KeepsEngineDirectOverride()
    {
        var router = new RuleFlowRouter(BaseEngine());

        FlowDecision decision = router.Decide(TestFlow.V4("127.0.0.1"), "reject.example.test");

        Assert.Equal(FlowAction.Direct, decision.Action);
        Assert.Contains("protected destination override", decision.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("RuleEngine=DIRECT", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void DecisionReason_DoesNotLeakDomainsAddressesRulesOrGroups()
    {
        const string secretDomain = "very-secret-host.example.test";
        const string groupName = "sensitive-group-name";
        const string nodeName = "sensitive-node-name";
        RuleEngine engine = TestRules.Compile(TestRules.Lines(
            "GROUP " + groupName + " type=manual nodes=" + nodeName + " selected=" + nodeName,
            "RULE DOMAIN," + secretDomain + ",REJECT",
            "RULE IP-CIDR,203.0.113.0/24,PROXY(" + groupName + "),no-resolve",
            "RULE MATCH,PROXY(" + groupName + ")"));
        var router = new RuleFlowRouter(engine);

        FlowDecision decision = router.Decide(TestFlow.V4("203.0.113.9"), secretDomain);
        string reason = decision.Reason ?? string.Empty;

        Assert.Equal(FlowAction.Reject, decision.Action);
        Assert.Contains("RuleEngine=REJECT", reason, StringComparison.Ordinal);
        Assert.DoesNotContain(secretDomain, reason, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("203.0.113.9", reason, StringComparison.Ordinal);
        Assert.DoesNotContain(groupName, reason, StringComparison.Ordinal);
        Assert.DoesNotContain(nodeName, reason, StringComparison.Ordinal);
        Assert.DoesNotContain("RULE ", reason, StringComparison.Ordinal);
    }
}
