using TsubasaSharp.Client.Net;
using TsubasaSharp.Dns;
using TsubasaSharp.Rules;
using ClientIpAddress = TsubasaSharp.Client.Net.IpAddress;
using DnsIpAddress = System.Net.IPAddress;

namespace TsubasaSharp.Routing.Tests;

internal static class TestRules
{
    public const string ProxyGroup = "GROUP proxy type=manual nodes=node-a selected=node-a";
    public const string LatencyGroup = "GROUP latency type=latency nodes=lat-1,lat-2";

    public const string BaseRoutingRules = ProxyGroup + "\n" +
        "RULE DOMAIN-SUFFIX,cn.example.test,DIRECT\n" +
        "RULE DOMAIN,reject.example.test,REJECT\n" +
        "RULE DOMAIN-SUFFIX,proxied.example.test,PROXY(proxy)\n" +
        "RULE IP-CIDR,203.0.113.0/24,DIRECT,no-resolve\n" +
        "RULE DST-PORT,8443,REJECT\n" +
        "RULE MATCH,PROXY(proxy)";

    public static RuleEngine Compile(string source)
    {
        RuleCompileResult result = RuleEngine.Compile(source);
        Assert.True(
            result.Success,
            "Unexpected rule compile failure: " + string.Join(" | ", result.Diagnostics.Select(static diagnostic => diagnostic.ToString())));
        Assert.Empty(result.Diagnostics);
        return result.Engine!;
    }

    public static string Lines(params string[] lines) => string.Join("\n", lines);
}

internal static class TestFlow
{
    public static FlowKey V4(string destination, int destinationPort = 443, string? sourceIp = null, int sourcePort = 50000)
        => Flow(ClientIpAddress.Parse(destination), destinationPort, sourceIp, sourcePort);

    public static FlowKey V6(string destination, int destinationPort = 443, string? sourceIp = null, int sourcePort = 50000)
        => Flow(ClientIpAddress.Parse(destination), destinationPort, sourceIp, sourcePort);

    public static FlowKey Flow(ClientIpAddress destination, int destinationPort = 443, string? sourceIp = null, int sourcePort = 50000, byte protocol = 6)
    {
        string sourceText = sourceIp ?? (destination.IsIPv6 ? "2001:db8::20" : "192.0.2.10");
        ClientIpAddress source = ClientIpAddress.Parse(sourceText);
        return new FlowKey(destination.Family, protocol, source, sourcePort, destination, destinationPort);
    }

    public static FlowKey DnsFlow()
        => Flow(ClientIpAddress.Parse("203.0.113.53"), 53, sourceIp: "192.0.2.100", sourcePort: 53000, protocol: 17);

    public static ClientIpAddress ClientIp(DnsIpAddress address) => ClientIpAddress.Parse(address.ToString());
}

internal static class TestIp
{
    public static FakeIpAllocator Allocator() => new(new FakeIpOptions
    {
        Ttl = TimeSpan.FromHours(1),
        GracePeriod = TimeSpan.FromHours(1),
    });

    public static (FakeIpAllocator Allocator, DnsIpAddress Address) AllocatorWithMapping(string domain)
    {
        FakeIpAllocator allocator = Allocator();
        FakeIpLease lease = Assert.IsType<FakeIpLease>(allocator.TryAcquire(domain));
        DnsIpAddress address = lease.Address;
        lease.Dispose();
        return (allocator, address);
    }
}

internal static class TestDns
{
    public const ushort QueryId = 0xBEEF;

    public static DnsMessage Query(string name, DnsType type = DnsType.A, ushort id = QueryId, bool edns = false)
        => DnsMessage.CreateQuery(name, type, DnsClass.IN, id, recursionDesired: true, ednsUdpSize: edns ? (ushort)1232 : null);

    public static DnsInterceptRequest Request(DnsMessage query) => Request(DnsCodec.Serialize(query));

    public static DnsInterceptRequest Request(byte[] payload) => new(TestFlow.DnsFlow(), payload);

    public static DnsMessage Response(ReadOnlyMemory<byte>? payload)
    {
        Assert.True(payload.HasValue, "The interceptor dropped the DNS response.");
        return DnsCodec.Parse(payload.Value.Span);
    }

    public static DnsMessage AnswerA(DnsMessage query, string address, uint ttl = 60) =>
        DnsMessage.CreateResponse(
            query, DnsRCode.NoError,
            [DnsResourceRecord.A(query.Questions[0].Name, ttl, DnsIpAddress.Parse(address))]);

    public static DnsMessage AnswerAaaa(DnsMessage query, string address, uint ttl = 60) =>
        DnsMessage.CreateResponse(
            query, DnsRCode.NoError,
            [DnsResourceRecord.Aaaa(query.Questions[0].Name, ttl, DnsIpAddress.Parse(address))]);
}

internal sealed class DelegateDomainLookup : IFakeIpDomainLookup
{
    private int _calls;

    public DelegateDomainLookup(Func<ClientIpAddress, string?>? handler = null)
    {
        Handler = handler ?? (static _ => null);
    }

    public Func<ClientIpAddress, string?> Handler { get; set; }

    public int Calls => Volatile.Read(ref _calls);

    public bool TryGetDomain(ClientIpAddress address, out string domain)
    {
        Interlocked.Increment(ref _calls);
        string? mapped = Handler(address);
        domain = mapped ?? string.Empty;
        return mapped is not null;
    }
}

internal sealed class FakeDnsTransport : IDnsTransport
{
    private readonly Func<DnsMessage, CancellationToken, ValueTask<DnsMessage>> _handler;
    private readonly object _gate = new();
    private readonly List<DnsMessage> _queries = new();

    public FakeDnsTransport(
        string name, DnsTransportTier tier, Func<DnsMessage, DnsMessage> handler,
        DnsTransportProtocol protocol = DnsTransportProtocol.Udp)
        : this(name, tier, (query, _) => ValueTask.FromResult(handler(query)), protocol)
    {
    }

    public FakeDnsTransport(
        string name, DnsTransportTier tier, Func<DnsMessage, CancellationToken, ValueTask<DnsMessage>> handler,
        DnsTransportProtocol protocol = DnsTransportProtocol.Udp)
    {
        Name = name;
        Tier = tier;
        Protocol = protocol;
        _handler = handler;
    }

    public string Name { get; }
    public DnsTransportTier Tier { get; }
    public DnsTransportProtocol Protocol { get; }

    public int CallCount
    {
        get { lock (_gate) return _queries.Count; }
    }

    public DnsMessage[] Queries
    {
        get { lock (_gate) return _queries.ToArray(); }
    }

    public ValueTask<DnsMessage> SendAsync(DnsMessage query, CancellationToken cancellationToken = default)
    {
        lock (_gate) _queries.Add(query);
        return _handler(query, cancellationToken);
    }
}
