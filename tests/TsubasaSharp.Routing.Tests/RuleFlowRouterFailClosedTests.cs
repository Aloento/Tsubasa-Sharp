using TsubasaSharp.Client.Net;
using TsubasaSharp.Dns;
using TsubasaSharp.Rules;
using DnsIpAddress = System.Net.IPAddress;

namespace TsubasaSharp.Routing.Tests;

public sealed class RuleFlowRouterFailClosedTests
{
    [Fact]
    public void DirectMode_FromSnapshotProvider_IsInvokedOncePerDecision()
    {
        int calls = 0;
        var router = new RuleFlowRouter(
            TestRules.Compile(TestRules.BaseRoutingRules),
            stateProvider: () =>
            {
                Interlocked.Increment(ref calls);
                return new FlowRoutingSnapshot(RoutingMode.Direct);
            });

        FlowDecision decision = router.Decide(TestFlow.V4("192.0.2.10"), "reject.example.test");

        Assert.Equal(FlowAction.Direct, decision.Action);
        Assert.Contains("Direct mode bypassed", decision.Reason, StringComparison.Ordinal);
        Assert.Contains("RuleEngine=DIRECT", decision.Reason, StringComparison.Ordinal);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void FixedGlobalMode_UsesTheSnapshotRuntimeGlobalGroup()
    {
        RuleEngine engine = TestRules.Compile(TestRules.Lines(
            TestRules.ProxyGroup,
            "GROUP alt type=manual nodes=node-b selected=node-b",
            "RULE DOMAIN,blocked.example.test,REJECT",
            "RULE MATCH,DIRECT"));
        RuleRuntimeState runtime = RuleRuntimeState.Empty.WithGlobalGroup("alt");
        var router = new RuleFlowRouter(engine, RoutingMode.Global, runtime);

        FlowDecision decision = router.Decide(TestFlow.V4("192.0.2.10"), "blocked.example.test");

        Assert.Equal(FlowAction.Proxy, decision.Action);
        Assert.Contains("RuleEngine=PROXY", decision.Reason, StringComparison.Ordinal);
        Assert.Contains("Global mode", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void GlobalMode_WithMissingGroup_FailsClosedToProxy()
    {
        var router = new RuleFlowRouter(
            TestRules.Compile(TestRules.BaseRoutingRules),
            RoutingMode.Global,
            RuleRuntimeState.Empty.WithGlobalGroup("missing"));

        FlowDecision decision = router.Decide(TestFlow.V4("192.0.2.10"), "cn.example.test");

        Assert.Equal(FlowAction.Proxy, decision.Action);
        Assert.Contains("RuleEngine=UNAVAILABLE", decision.Reason, StringComparison.Ordinal);
        Assert.Contains("fail closed=PROXY", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void LatencyGroup_UnavailableAndHealthy_AreDistinguishedBySafeReason()
    {
        RuleEngine engine = TestRules.Compile(TestRules.Lines(
            TestRules.LatencyGroup,
            "RULE MATCH,PROXY(latency)"));
        var defaultRouter = new RuleFlowRouter(engine);
        FlowDecision unavailable = defaultRouter.Decide(TestFlow.V4("192.0.2.10"), "unknown.example.test");
        string unavailableReason = unavailable.Reason ?? string.Empty;

        Assert.Equal(FlowAction.Proxy, unavailable.Action);
        Assert.Contains("RuleEngine=UNAVAILABLE", unavailableReason, StringComparison.Ordinal);
        Assert.Contains("fail closed=PROXY", unavailableReason, StringComparison.Ordinal);
        Assert.DoesNotContain("latency", unavailableReason, StringComparison.OrdinalIgnoreCase);

        RuleRuntimeState healthy = RuleRuntimeState.Empty.WithNode("lat-1", healthy: true, TimeSpan.FromMilliseconds(10));
        var healthyRouter = new RuleFlowRouter(engine, RoutingMode.Rule, healthy);
        FlowDecision available = healthyRouter.Decide(TestFlow.V4("192.0.2.10"), "unknown.example.test");
        string availableReason = available.Reason ?? string.Empty;

        Assert.Equal(FlowAction.Proxy, available.Action);
        Assert.Contains("RuleEngine=PROXY", availableReason, StringComparison.Ordinal);
        Assert.DoesNotContain("UNAVAILABLE", availableReason, StringComparison.Ordinal);
        Assert.DoesNotContain("lat-1", availableReason, StringComparison.Ordinal);
    }

    [Fact]
    public void SnapshotProvider_ChangesModeAndRuntimeBetweenDecisions()
    {
        RuleEngine engine = TestRules.Compile(TestRules.Lines(
            TestRules.ProxyGroup,
            "RULE DOMAIN,reject.example.test,REJECT",
            "RULE MATCH,PROXY(proxy)"));
        FlowRoutingSnapshot current = new(RoutingMode.Global, RuleRuntimeState.Empty.WithGlobalGroup("missing"));
        int calls = 0;
        var router = new RuleFlowRouter(engine, stateProvider: () =>
        {
            Interlocked.Increment(ref calls);
            return Volatile.Read(ref current);
        });
        FlowKey flow = TestFlow.V4("192.0.2.10");

        FlowDecision first = router.Decide(flow, "reject.example.test");
        Assert.Equal(FlowAction.Proxy, first.Action);
        Assert.Contains("RuleEngine=UNAVAILABLE", first.Reason, StringComparison.Ordinal);

        Volatile.Write(ref current, new FlowRoutingSnapshot(RoutingMode.Global, RuleRuntimeState.Empty.WithGlobalGroup("proxy")));
        FlowDecision second = router.Decide(flow, "reject.example.test");
        Assert.Equal(FlowAction.Proxy, second.Action);
        Assert.Contains("Global mode selected an available proxy group", second.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("UNAVAILABLE", second.Reason, StringComparison.Ordinal);

        Volatile.Write(ref current, new FlowRoutingSnapshot(RoutingMode.Direct));
        FlowDecision third = router.Decide(flow, "reject.example.test");
        Assert.Equal(FlowAction.Direct, third.Action);
        Assert.Contains("Direct mode bypassed", third.Reason, StringComparison.Ordinal);
        Assert.Equal(3, calls);
    }

    [Fact]
    public void SnapshotProviderException_FailsClosedWithoutLeakingDetails()
    {
        const string SampleDetail = "provider-detail-token-7f3a";
        int calls = 0;
        var router = new RuleFlowRouter(
            TestRules.Compile(TestRules.BaseRoutingRules),
            stateProvider: () =>
            {
                Interlocked.Increment(ref calls);
                throw new InvalidOperationException(SampleDetail);
            });

        FlowDecision decision = router.Decide(TestFlow.V4("192.0.2.10"), "www.cn.example.test");
        string reason = decision.Reason ?? string.Empty;

        Assert.Equal(FlowAction.Proxy, decision.Action);
        Assert.Contains("state provider failed", reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("fail closed=PROXY", reason, StringComparison.Ordinal);
        Assert.DoesNotContain(SampleDetail, reason, StringComparison.Ordinal);
        Assert.DoesNotContain("www.cn.example.test", reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void NullSnapshot_FailsClosedToProxy()
    {
        Func<FlowRoutingSnapshot> provider = static () => null!;
        var router = new RuleFlowRouter(TestRules.Compile(TestRules.BaseRoutingRules), stateProvider: provider);

        FlowDecision decision = router.Decide(TestFlow.V4("192.0.2.10"), "www.cn.example.test");

        Assert.Equal(FlowAction.Proxy, decision.Action);
        Assert.Contains("no snapshot", decision.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("fail closed=PROXY", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void InvalidRoutingMode_FailsClosedToProxy_WithoutThrowing()
    {
        FlowRoutingSnapshot invalid = new FlowRoutingSnapshot(RoutingMode.Rule) with { Mode = (RoutingMode)42 };
        var router = new RuleFlowRouter(
            TestRules.Compile(TestRules.BaseRoutingRules),
            stateProvider: () => invalid);

        FlowDecision decision = router.Decide(TestFlow.V4("192.0.2.10"), "www.cn.example.test");

        Assert.Equal(FlowAction.Proxy, decision.Action);
        Assert.Contains("Rules engine failed", decision.Reason, StringComparison.Ordinal);
        Assert.Contains("fail closed=PROXY", decision.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("42", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void DestinationPortZero_FailsClosedBeforeProviderOrLookup()
    {
        int providerCalls = 0;
        var lookup = new DelegateDomainLookup(_ => "www.cn.example.test");
        var router = new RuleFlowRouter(
            TestRules.Compile(TestRules.BaseRoutingRules),
            lookup,
            () =>
            {
                Interlocked.Increment(ref providerCalls);
                return FlowRoutingSnapshot.Default;
            });

        FlowDecision decision = router.Decide(TestFlow.V4("192.0.2.10", destinationPort: 0), null);

        Assert.Equal(FlowAction.Proxy, decision.Action);
        Assert.Contains("port", decision.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, providerCalls);
        Assert.Equal(0, lookup.Calls);
    }

    [Fact]
    public void ReverseLookupException_FailsClosedWithoutLeakingDetails()
    {
        const string SampleDetail = "lookup-detail-token-91b2";
        var lookup = new DelegateDomainLookup(_ => throw new InvalidOperationException(SampleDetail));
        var router = new RuleFlowRouter(TestRules.Compile(TestRules.BaseRoutingRules), lookup);

        FlowDecision decision = router.Decide(TestFlow.V4("198.18.0.5"), null);
        string reason = decision.Reason ?? string.Empty;

        Assert.Equal(FlowAction.Proxy, decision.Action);
        Assert.Contains("reverse lookup failed", reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("fail closed=PROXY", reason, StringComparison.Ordinal);
        Assert.DoesNotContain(SampleDetail, reason, StringComparison.Ordinal);
        Assert.DoesNotContain("198.18.0.5", reason, StringComparison.Ordinal);
        Assert.Equal(1, lookup.Calls);
    }

    [Fact]
    public void ReverseLookupMiss_StillAppliesIpRules_WithoutCreatingMappings()
    {
        RuleEngine engine = TestRules.Compile(TestRules.Lines(
            TestRules.ProxyGroup,
            "RULE IP-CIDR,203.0.113.0/24,REJECT,no-resolve",
            "RULE MATCH,PROXY(proxy)"));
        FakeIpAllocator allocator = TestIp.Allocator();
        var router = new RuleFlowRouter(engine, new FakeIpDomainLookup(allocator));

        FlowDecision matched = router.Decide(TestFlow.V4("203.0.113.9"), null);
        FlowDecision unmatched = router.Decide(TestFlow.V4("192.0.2.10"), null);

        Assert.Equal(FlowAction.Reject, matched.Action);
        Assert.Contains("No domain available", matched.Reason, StringComparison.Ordinal);
        Assert.Contains("IpCidr", matched.Reason, StringComparison.Ordinal);
        Assert.Equal(FlowAction.Proxy, unmatched.Action);
        Assert.Contains("No domain available", unmatched.Reason, StringComparison.Ordinal);
        Assert.Equal(0, allocator.Count);
    }

    [Fact]
    public void Ipv6Destination_MatchesIpv6CidrRule()
    {
        RuleEngine engine = TestRules.Compile(TestRules.Lines(
            TestRules.ProxyGroup,
            "RULE IP-CIDR6,2001:DB8:ABCD::/48,DIRECT,no-resolve",
            "RULE MATCH,PROXY(proxy)"));
        var router = new RuleFlowRouter(engine);

        FlowDecision decision = router.Decide(TestFlow.V6("2001:db8:abcd::1234"), null);

        Assert.Equal(FlowAction.Direct, decision.Action);
        Assert.Contains("IpCidr6", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Ipv4MappedIpv6Destination_IsUnwrappedByRulesEngine()
    {
        RuleEngine engine = TestRules.Compile(TestRules.Lines(
            TestRules.ProxyGroup,
            "RULE IP-CIDR,203.0.113.0/24,DIRECT,no-resolve",
            "RULE MATCH,PROXY(proxy)"));
        var router = new RuleFlowRouter(engine);

        FlowDecision decision = router.Decide(TestFlow.V6("::ffff:203.0.113.9"), null);

        Assert.Equal(FlowAction.Direct, decision.Action);
        Assert.Contains("IpCidr", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ConcurrentDecisions_WithSharedLookup_AreStable()
    {
        (FakeIpAllocator allocator, DnsIpAddress fakeAddress) = TestIp.AllocatorWithMapping("proxied.example.test");
        var router = new RuleFlowRouter(
            TestRules.Compile(TestRules.BaseRoutingRules),
            new FakeIpDomainLookup(allocator),
            () => FlowRoutingSnapshot.Default);
        FlowKey fakeFlow = TestFlow.Flow(TestFlow.ClientIp(fakeAddress));
        FlowKey directFlow = TestFlow.V4("203.0.113.9");
        FlowKey rejectFlow = TestFlow.V4("192.0.2.10");
        int proxies = 0, directs = 0, rejects = 0;

        Parallel.For(0, 300, index =>
        {
            FlowDecision decision = (index % 3) switch
            {
                0 => router.Decide(fakeFlow, null),
                1 => router.Decide(directFlow, null),
                _ => router.Decide(rejectFlow, "reject.example.test"),
            };
            switch (decision.Action)
            {
                case FlowAction.Proxy:
                    Interlocked.Increment(ref proxies);
                    break;
                case FlowAction.Direct:
                    Interlocked.Increment(ref directs);
                    break;
                case FlowAction.Reject:
                    Interlocked.Increment(ref rejects);
                    break;
                default:
                    throw new InvalidOperationException("Unexpected flow action.");
            }
        });

        Assert.Equal(100, proxies);
        Assert.Equal(100, directs);
        Assert.Equal(100, rejects);
        Assert.Equal(0, allocator.ReferenceCount("proxied.example.test"));
        Assert.Equal(1, allocator.Count);
    }
}
