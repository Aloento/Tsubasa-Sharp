using TsubasaSharp.Client.Net;
using TsubasaSharp.Dns;
using TsubasaSharp.Rules;
using ClientIpAddress = TsubasaSharp.Client.Net.IpAddress;
using DnsIpAddress = System.Net.IPAddress;

namespace TsubasaSharp.Routing.Tests;

public sealed class FakeIpDomainLookupTests
{
    [Fact]
    public void Lookup_ReturnsMappedDomain_WithoutCreatingOrRetainingLeases()
    {
        FakeIpAllocator allocator = TestIp.Allocator();
        FakeIpLease lease = Assert.IsType<FakeIpLease>(allocator.TryAcquire("Api.Example.Test."));
        DnsIpAddress address = lease.Address;
        var lookup = new FakeIpDomainLookup(allocator);

        Assert.True(lookup.TryGetDomain(TestFlow.ClientIp(address), out string mapped));
        Assert.Equal("api.example.test", mapped);
        Assert.Equal(1, allocator.ReferenceCount("api.example.test"));

        lease.Dispose();
        Assert.Equal(0, allocator.ReferenceCount("api.example.test"));
        for (int i = 0; i < 3; i++)
        {
            Assert.True(lookup.TryGetDomain(TestFlow.ClientIp(address), out mapped));
            Assert.Equal("api.example.test", mapped);
        }

        Assert.Equal(0, allocator.ReferenceCount("api.example.test"));
        Assert.Equal(1, allocator.Count);
        Assert.False(lookup.TryGetDomain(ClientIpAddress.Parse("203.0.113.99"), out string missing));
        Assert.Equal(string.Empty, missing);
        Assert.Equal(1, allocator.Count);
    }

    [Fact]
    public void Lookup_HandlesIpv4MappedIpv6ClientAddress()
    {
        (FakeIpAllocator allocator, DnsIpAddress address) = TestIp.AllocatorWithMapping("mapped.example.test");
        ClientIpAddress mapped = ClientIpAddress.Parse("::ffff:" + address);
        var lookup = new FakeIpDomainLookup(allocator);

        Assert.True(mapped.IsIPv4MappedToIPv6);
        Assert.True(lookup.TryGetDomain(mapped, out string domain));
        Assert.Equal("mapped.example.test", domain);
        Assert.Equal(0, allocator.ReferenceCount("mapped.example.test"));
        Assert.Equal(1, allocator.Count);
    }

    [Fact]
    public async Task Lookup_FromResolver_SharesTheResolverAllocator()
    {
        var resolver = new DnsResolver(new DnsResolverOptions
        {
            FakeIpEnabled = true,
            MaxQueryLogEntries = 0,
        });
        DnsResolution resolution = await resolver.ResolveAsync(
            TestDns.Query("shared.example.test", DnsType.A, id: 0xCAFE));

        Assert.Equal(DnsQueryOutcome.Success, resolution.Outcome);
        Assert.Equal(DnsQuerySource.FakeIp, resolution.Source);
        DnsResourceRecord answer = Assert.IsType<DnsResourceRecord>(resolution.Response.FirstAnswer(DnsType.A));
        Assert.NotNull(answer.Address);
        var lookup = new FakeIpDomainLookup(resolver);

        Assert.Same(resolver.Allocator, lookup.Allocator);
        Assert.True(lookup.TryGetDomain(TestFlow.ClientIp(answer.Address!), out string domain));
        Assert.Equal("shared.example.test", domain);
        Assert.Equal(0, resolver.Allocator.ReferenceCount("shared.example.test"));
        Assert.Equal(1, resolver.Allocator.Count);
    }

    [Fact]
    public async Task EndToEnd_FakeIpDnsAnswer_RestoresDomainForRouterRejectRule()
    {
        RuleEngine engine = TestRules.Compile(TestRules.Lines(
            TestRules.ProxyGroup,
            "RULE DOMAIN,secret.example.test,REJECT",
            "RULE IP-CIDR,198.18.0.0/16,DIRECT,no-resolve",
            "RULE MATCH,PROXY(proxy)"));
        var resolver = new DnsResolver(new DnsResolverOptions
        {
            FakeIpEnabled = true,
            MaxQueryLogEntries = 0,
        });
        var interceptor = new ResolverDnsInterceptor(resolver);
        DnsMessage query = TestDns.Query("secret.example.test", DnsType.A, id: 0x4242);
        DnsMessage dnsResponse = TestDns.Response(await interceptor.InterceptAsync(TestDns.Request(query)));
        DnsResourceRecord answer = Assert.IsType<DnsResourceRecord>(dnsResponse.FirstAnswer(DnsType.A));
        Assert.NotNull(answer.Address);
        var router = new RuleFlowRouter(engine, new FakeIpDomainLookup(interceptor.Resolver));

        FlowDecision decision = router.Decide(TestFlow.Flow(TestFlow.ClientIp(answer.Address!)), null);

        Assert.Equal(FlowAction.Reject, decision.Action);
        Assert.Contains("fake-IP", decision.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("RuleEngine=REJECT", decision.Reason, StringComparison.Ordinal);
        Assert.Contains("Domain", decision.Reason, StringComparison.Ordinal);
        Assert.Equal(0, resolver.Allocator.ReferenceCount("secret.example.test"));
        Assert.Equal(1, resolver.Allocator.Count);
    }
}
