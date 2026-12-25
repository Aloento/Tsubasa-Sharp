using System.Net;
using Xunit;

namespace TsubasaSharp.Dns.Tests;

public sealed class DnsResolverTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    private static DnsResolver NewResolver(DnsResolverOptions options, DnsCache? cache = null, FakeIpAllocator? allocator = null) =>
        new(options, cache, allocator, () => FixedNow);

    private static FakeDnsTransport Direct(string name, Func<DnsMessage, DnsMessage> handler, DnsTransportProtocol protocol = DnsTransportProtocol.Udp) =>
        new(name, DnsTransportTier.Direct, handler, protocol);

    private static FakeDnsTransport Proxy(string name, Func<DnsMessage, DnsMessage> handler, DnsTransportProtocol protocol = DnsTransportProtocol.DnsOverHttp) =>
        new(name, DnsTransportTier.Proxy, handler, protocol);

    private static Func<DnsMessage, DnsMessage> Throwing(string message) => _ => throw new InvalidOperationException(message);

    [Fact]
    public async Task FakeIpProxyAnswer_IsLocalAndNeverInvokesEitherTransportTier()
    {
        var direct = Direct("direct", Throwing("direct transport must not be called"));
        var proxy = Proxy("proxy", Throwing("proxy transport must not be called"));
        var allocator = new FakeIpAllocator(new FakeIpOptions { Cidr = "198.18.0.0/16" });
        var resolver = NewResolver(
            new DnsResolverOptions { DirectTransports = [direct], ProxyTransports = [proxy] }, allocator: allocator);

        DnsMessage query = DnsTestData.Query("Fake.Example.TEST", DnsType.A, 0x3131);
        DnsResolution first = await resolver.ResolveAsync(query);
        Assert.Equal(DnsQueryOutcome.Success, first.Outcome);
        Assert.Equal(DnsQuerySource.FakeIp, first.Source);
        Assert.Equal(DnsRCode.NoError, first.RCode);
        Assert.False(first.IsFailure);
        Assert.False(first.IsBlocked);
        Assert.Equal(0x3131, first.Response.Id);
        Assert.True(first.Response.IsResponse);
        Assert.True(first.Response.RecursionDesired);
        Assert.True(first.Response.RecursionAvailable);
        Assert.Equal("fake.example.test.", first.Response.Questions[0].Name);

        DnsResourceRecord answer = Assert.Single(first.Response.Answers);
        Assert.Equal(DnsType.A, answer.Type);
        Assert.Equal("fake.example.test.", answer.Name);
        Assert.Equal(allocator.Options.AnswerTtlSeconds, answer.Ttl);
        Assert.NotNull(answer.Address);
        Assert.True(Ipv4Cidr.Parse("198.18.0.0/16").Contains(answer.Address!));
        Assert.True(allocator.TryGetDomain(answer.Address!, out string mapped));
        Assert.Equal("fake.example.test", mapped);
        Assert.Equal(0, allocator.ReferenceCount("fake.example.test"));
        Assert.Equal(0, direct.CallCount);
        Assert.Equal(0, proxy.CallCount);

        DnsResolverStatistics stats = resolver.GetStatistics();
        Assert.Equal(1, stats.Queries);
        Assert.Equal(1, stats.FakeIpAnswers);
        Assert.Equal(0, stats.DirectAnswers);
        Assert.Equal(0, stats.ProxyAnswers);
        Assert.Equal(0, stats.CacheHits);
        Assert.Equal(0, stats.Blocked);
        Assert.Equal(0, stats.EmptyAnswers);
        Assert.Equal(0, stats.Failures);
        Assert.Null(stats.LastProxyDnsFailure);
        Assert.Equal(
            new DnsQueryLogEntry(FixedNow, "fake.example.test.", DnsType.A, DnsQueryOutcome.Success, DnsQuerySource.FakeIp),
            Assert.Single(resolver.GetQueryLog()));

        DnsResolution second = await resolver.ResolveAsync(DnsTestData.Query("fake.example.test.", DnsType.A, 0x3132));
        Assert.Equal(DnsQueryOutcome.Success, second.Outcome);
        Assert.Equal(DnsQuerySource.FakeIp, second.Source);
        Assert.Equal(answer.Address, second.Response.FirstAnswer(DnsType.A)!.Address);
        Assert.Equal(0x3132, second.Response.Id);
        Assert.Equal(1, allocator.Count);
        Assert.Equal(0, direct.CallCount);
        Assert.Equal(0, proxy.CallCount);
        Assert.Equal(2, resolver.GetStatistics().FakeIpAnswers);
        Assert.Equal(2, resolver.GetStatistics().Queries);
    }

    [Fact]
    public async Task RealIpMode_ProxyDomainResolvesThroughProxyOnly_ThenServesFromCache()
    {
        var direct = Direct("direct", Throwing("direct transport must not be called for a proxy question"));
        var proxy = Proxy("proxy", q => DnsTestData.AResponse(q, 60, "203.0.113.5"));
        var resolver = NewResolver(new DnsResolverOptions
        {
            FakeIpEnabled = false,
            DirectTransports = [direct],
            ProxyTransports = [proxy],
        });

        DnsResolution first = await resolver.ResolveAsync(DnsTestData.Query("real.example.test", DnsType.A, 0x4100));
        Assert.Equal(DnsQueryOutcome.Success, first.Outcome);
        Assert.Equal(DnsQuerySource.Proxy, first.Source);
        Assert.Equal(DnsRCode.NoError, first.RCode);
        Assert.False(first.IsFailure);
        Assert.True(first.Response.IsResponse);
        Assert.True(first.Response.RecursionAvailable);
        Assert.Equal(0x4100, first.Response.Id);
        Assert.Equal("real.example.test.", first.Response.Questions[0].Name);
        Assert.Equal(IPAddress.Parse("203.0.113.5"), Assert.Single(first.Response.GetAddresses()));
        Assert.Equal(60u, first.Response.FirstAnswer(DnsType.A)!.Ttl);
        Assert.Equal(1, proxy.CallCount);
        Assert.Equal(0, direct.CallCount);
        Assert.Equal(0x4100, proxy.Calls[0].Id);
        Assert.Equal("real.example.test.", proxy.Calls[0].Questions[0].Name);
        Assert.Equal(1, resolver.Cache.Count);

        DnsResolution cached = await resolver.ResolveAsync(DnsTestData.Query("real.example.test", DnsType.A, 0x4101));
        Assert.Equal(DnsQueryOutcome.Success, cached.Outcome);
        Assert.Equal(DnsQuerySource.Cache, cached.Source);
        Assert.Equal(0x4101, cached.Response.Id);
        Assert.Equal(IPAddress.Parse("203.0.113.5"), Assert.Single(cached.Response.GetAddresses()));
        Assert.Equal(60u, cached.Response.FirstAnswer(DnsType.A)!.Ttl);
        Assert.Equal(1, proxy.CallCount);
        Assert.Equal(0, direct.CallCount);

        DnsResolverStatistics stats = resolver.GetStatistics();
        Assert.Equal(2, stats.Queries);
        Assert.Equal(1, stats.ProxyAnswers);
        Assert.Equal(1, stats.CacheHits);
        Assert.Equal(0, stats.DirectAnswers);
        Assert.Equal(0, stats.FakeIpAnswers);
        Assert.Equal(0, stats.Failures);
        Assert.Null(stats.LastProxyDnsFailure);
    }

    // SVCB and HTTPS are IANA RR types 64 and 65; DnsType currently names only a subset of RR types.
    private const ushort SvcbTypeCode = 64;
    private const ushort HttpsTypeCode = 65;

    private static DnsMessage NonAddressProxyResponse(DnsMessage query)
    {
        DnsQuestion question = query.Questions[0];
        DnsResourceRecord answer = question.Type switch
        {
            DnsType.AAAA => DnsResourceRecord.Aaaa(question.Name, 60, IPAddress.Parse("2001:db8::5")),
            DnsType.TXT => DnsResourceRecord.Txt(question.Name, 60, "hello"),
            DnsType.SRV => DnsResourceRecord.Srv(question.Name, 60, 1, 5, 443, "target.example.test."),
            (DnsType)SvcbTypeCode or (DnsType)HttpsTypeCode => new DnsResourceRecord
            {
                Name = question.Name,
                Type = question.Type,
                Ttl = 60,
                // Valid SVCB/HTTPS RDATA: priority 1, root target name, no parameters.
                RawRData = [0, 1, 0],
            },
            _ => throw new InvalidOperationException("Unexpected non-address query type in test."),
        };
        return DnsMessage.CreateResponse(query, DnsRCode.NoError, [answer]);
    }

    [Theory]
    [InlineData((ushort)DnsType.TXT)]
    [InlineData((ushort)DnsType.SRV)]
    [InlineData(SvcbTypeCode)]
    [InlineData(HttpsTypeCode)]
    public async Task FakeIpMode_NonAddressQuery_UsesConfiguredProxyTransportAndCaches(ushort rawType)
    {
        DnsType type = (DnsType)rawType;
        var direct = Direct("direct", Throwing("direct transport must not be called"));
        var proxy = Proxy("proxy", NonAddressProxyResponse);
        var allocator = new FakeIpAllocator(new FakeIpOptions { Cidr = "198.18.0.0/16" });
        var resolver = NewResolver(
            new DnsResolverOptions
            {
                Ipv6Enabled = true,
                DirectTransports = [direct],
                ProxyTransports = [proxy],
            }, allocator: allocator);

        DnsResolution first = await resolver.ResolveAsync(DnsTestData.Query("metadata.example.test", type, 0x4200));
        Assert.Equal(DnsQueryOutcome.Success, first.Outcome);
        Assert.Equal(DnsQuerySource.Proxy, first.Source);
        Assert.Equal(DnsRCode.NoError, first.RCode);
        Assert.False(first.IsFailure);
        Assert.Equal(0x4200, first.Response.Id);
        Assert.Equal(type, Assert.Single(first.Response.Questions).Type);
        DnsResourceRecord answer = Assert.Single(first.Response.Answers);
        Assert.Equal(type, answer.Type);
        Assert.Equal("metadata.example.test.", answer.Name);
        Assert.Equal(60u, answer.Ttl);
        if (type == DnsType.TXT)
            Assert.Equal("hello", System.Text.Encoding.UTF8.GetString(Assert.Single(answer.TxtChunks!)));
        else if (type == DnsType.SRV)
        {
            DnsSrvData srv = Assert.IsType<DnsSrvData>(answer.SrvData);
            Assert.Equal((ushort)1, srv.Priority);
            Assert.Equal((ushort)5, srv.Weight);
            Assert.Equal((ushort)443, srv.Port);
            Assert.Equal("target.example.test.", srv.Target);
        }
        else
            Assert.Equal(new byte[] { 0, 1, 0 }, answer.RawRData);
        Assert.Equal(1, proxy.CallCount);
        Assert.Equal(0x4200, proxy.Calls[0].Id);
        Assert.Equal(0, direct.CallCount);
        Assert.Equal(0, allocator.Count);
        Assert.Equal(1, resolver.Cache.Count);

        // A completed proxy answer follows the normal cache path.
        DnsResolution second = await resolver.ResolveAsync(DnsTestData.Query("metadata.example.test", type, 0x4201));
        Assert.Equal(DnsQueryOutcome.Success, second.Outcome);
        Assert.Equal(DnsQuerySource.Cache, second.Source);
        Assert.Equal(0x4201, second.Response.Id);
        Assert.Equal(1, proxy.CallCount);
        Assert.Equal(0, direct.CallCount);
        Assert.Equal(0, allocator.Count);

        DnsResolution a = await resolver.ResolveAsync(DnsTestData.Query("a.example.test", DnsType.A, 0x4202));
        Assert.Equal(DnsQueryOutcome.Success, a.Outcome);
        Assert.Equal(DnsQuerySource.FakeIp, a.Source);
        Assert.Equal("198.18.0.1", a.Response.FirstAnswer(DnsType.A)!.Address!.ToString());
        Assert.Equal(1, proxy.CallCount);
        Assert.Equal(0, direct.CallCount);
        Assert.Equal(1, allocator.Count);

        DnsResolverStatistics stats = resolver.GetStatistics();
        Assert.Equal(3, stats.Queries);
        Assert.Equal(0, stats.EmptyAnswers);
        Assert.Equal(1, stats.FakeIpAnswers);
        Assert.Equal(1, stats.ProxyAnswers);
        Assert.Equal(1, stats.CacheHits);
        Assert.Equal(0, stats.Failures);
        Assert.Null(stats.LastProxyDnsFailure);
        Assert.Equal(
            new DnsQueryLogEntry(FixedNow, "metadata.example.test.", type, DnsQueryOutcome.Success, DnsQuerySource.Proxy),
            resolver.GetQueryLog()[0]);
    }

    [Theory]
    [InlineData((ushort)DnsType.TXT)]
    [InlineData(SvcbTypeCode)]
    [InlineData(HttpsTypeCode)]
    public async Task FakeIpMode_ProxyResponse_StripsRealAddressesFromAllSectionsAndHints(ushort rawType)
    {
        DnsType type = (DnsType)rawType;
        const string name = "metadata.example.test.";
        // SVCB/HTTPS service priority 1, root target, alpn=h2, ipv4hint=203.0.113.5, ipv6hint=2001:db8::5.
        byte[] withHints = [
            0, 1, 0,
            0, 1, 0, 3, 2, 0x68, 0x32,
            0, 4, 0, 4, 203, 0, 113, 5,
            0, 6, 0, 16, 0x20, 0x01, 0x0d, 0xb8, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 5,
        ];
        byte[] withoutHints = [0, 1, 0, 0, 1, 0, 3, 2, 0x68, 0x32];
        var direct = Direct("direct", Throwing("direct transport must not be called"));
        var proxy = Proxy("proxy", q => DnsMessage.CreateResponse(
            q, DnsRCode.NoError,
            answers:
            [
                type == DnsType.TXT ? DnsResourceRecord.Txt(name, 60, "hello") : DnsResourceRecord.Raw(name, type, 60, withHints),
                DnsResourceRecord.A(name, 60, IPAddress.Parse("203.0.113.10")),
                DnsResourceRecord.Aaaa(name, 60, IPAddress.Parse("2001:db8::10")),
            ],
            authorities:
            [
                DnsResourceRecord.Ns(name, 300, "ns.example.test."),
                DnsResourceRecord.A("ns.example.test.", 300, IPAddress.Parse("203.0.113.53")),
                DnsResourceRecord.Aaaa("ns.example.test.", 300, IPAddress.Parse("2001:db8::53")),
            ],
            additionals:
            [
                DnsResourceRecord.Txt("meta.example.test.", 60, "keep"),
                DnsResourceRecord.A("meta.example.test.", 60, IPAddress.Parse("203.0.113.54")),
                DnsResourceRecord.Aaaa("meta.example.test.", 60, IPAddress.Parse("2001:db8::54")),
            ],
            includeEdns: false));
        var allocator = new FakeIpAllocator(new FakeIpOptions { Cidr = "198.18.0.0/16" });
        var resolver = NewResolver(new DnsResolverOptions
        {
            Ipv6Enabled = true,
            DirectTransports = [direct],
            ProxyTransports = [proxy],
        }, allocator: allocator);

        DnsResolution first = await resolver.ResolveAsync(DnsTestData.Query("metadata.example.test", type, 0x4210));

        Assert.Equal(DnsQueryOutcome.Success, first.Outcome);
        Assert.Equal(DnsQuerySource.Proxy, first.Source);
        Assert.Equal(DnsRCode.NoError, first.RCode);
        DnsResourceRecord answer = Assert.Single(first.Response.Answers);
        Assert.Equal(type, answer.Type);
        Assert.Equal(name, answer.Name);
        if (type == DnsType.TXT)
            Assert.Equal("hello", System.Text.Encoding.UTF8.GetString(Assert.Single(answer.TxtChunks!)));
        else
            Assert.Equal(withoutHints, answer.RawRData);
        DnsResourceRecord authority = Assert.Single(first.Response.Authorities);
        Assert.Equal(DnsType.NS, authority.Type);
        Assert.Equal("ns.example.test.", authority.DomainName);
        DnsResourceRecord additional = Assert.Single(first.Response.Additionals);
        Assert.Equal(DnsType.TXT, additional.Type);
        Assert.Equal("keep", System.Text.Encoding.UTF8.GetString(Assert.Single(additional.TxtChunks!)));
        Assert.DoesNotContain(
            first.Response.Answers.Concat(first.Response.Authorities).Concat(first.Response.Additionals),
            record => record.Type is DnsType.A or DnsType.AAAA);
        Assert.Equal(1, proxy.CallCount);
        Assert.Equal(0, direct.CallCount);
        Assert.Equal(0, allocator.Count);
        Assert.Equal(1, resolver.Cache.Count);

        // The cache must contain and return only the sanitized answer.
        DnsResolution second = await resolver.ResolveAsync(DnsTestData.Query("metadata.example.test", type, 0x4211));
        Assert.Equal(DnsQueryOutcome.Success, second.Outcome);
        Assert.Equal(DnsQuerySource.Cache, second.Source);
        Assert.Equal(0x4211, second.Response.Id);
        DnsResourceRecord cached = Assert.Single(second.Response.Answers);
        if (type == DnsType.TXT)
            Assert.Equal("hello", System.Text.Encoding.UTF8.GetString(Assert.Single(cached.TxtChunks!)));
        else
            Assert.Equal(withoutHints, cached.RawRData);
        Assert.Equal(DnsType.NS, Assert.Single(second.Response.Authorities).Type);
        Assert.Equal(DnsType.TXT, Assert.Single(second.Response.Additionals).Type);
        Assert.Equal(1, proxy.CallCount);
        Assert.Equal(0, direct.CallCount);
        DnsResolverStatistics stats = resolver.GetStatistics();
        Assert.Equal(2, stats.Queries);
        Assert.Equal(0, stats.EmptyAnswers);
        Assert.Equal(1, stats.ProxyAnswers);
        Assert.Equal(1, stats.CacheHits);
        Assert.Equal(0, stats.DirectAnswers);
        Assert.Equal(0, stats.Failures);
        Assert.Equal(0, allocator.Count);
    }

    [Fact]
    public async Task FakeIpMode_ProxyAaaaAnswer_IsStrippedToEmptyAndNotCached()
    {
        const string name = "ipv6.example.test.";
        var direct = Direct("direct", Throwing("direct transport must not be called"));
        var proxy = Proxy("proxy", q => DnsMessage.CreateResponse(
            q, DnsRCode.NoError,
            answers: [DnsResourceRecord.Aaaa(name, 60, IPAddress.Parse("2001:db8::5"))],
            additionals: [DnsResourceRecord.A(name, 60, IPAddress.Parse("203.0.113.5"))],
            includeEdns: false));
        var allocator = new FakeIpAllocator(new FakeIpOptions { Cidr = "198.18.0.0/16" });
        var resolver = NewResolver(new DnsResolverOptions
        {
            Ipv6Enabled = true,
            DirectTransports = [direct],
            ProxyTransports = [proxy],
        }, allocator: allocator);

        DnsResolution result = await resolver.ResolveAsync(DnsTestData.Query("ipv6.example.test", DnsType.AAAA, 0x4220));

        Assert.Equal(DnsQueryOutcome.Empty, result.Outcome);
        Assert.Equal(DnsQuerySource.Proxy, result.Source);
        Assert.Equal(DnsRCode.NoError, result.RCode);
        Assert.Equal(0x4220, result.Response.Id);
        Assert.Equal(DnsType.AAAA, Assert.Single(result.Response.Questions).Type);
        Assert.Empty(result.Response.Answers);
        Assert.Empty(result.Response.Additionals);
        Assert.Equal(1, proxy.CallCount);
        Assert.Equal(0, direct.CallCount);
        Assert.Equal(0, allocator.Count);
        Assert.Equal(0, resolver.Cache.Count);
        DnsResolverStatistics stats = resolver.GetStatistics();
        Assert.Equal(1, stats.Queries);
        Assert.Equal(1, stats.EmptyAnswers);
        Assert.Equal(1, stats.ProxyAnswers);
        Assert.Equal(0, stats.FakeIpAnswers);
        Assert.Equal(0, stats.DirectAnswers);
        Assert.Equal(0, stats.Failures);
        Assert.Equal(
            new DnsQueryLogEntry(FixedNow, name, DnsType.AAAA, DnsQueryOutcome.Empty, DnsQuerySource.Proxy),
            Assert.Single(resolver.GetQueryLog()));
    }

    [Theory]
    [InlineData((ushort)DnsType.AAAA)]
    [InlineData((ushort)DnsType.TXT)]
    [InlineData((ushort)DnsType.SRV)]
    [InlineData(SvcbTypeCode)]
    [InlineData(HttpsTypeCode)]
    public async Task FakeIpProxy_NonAddressQueryWithoutTransports_ReturnsNoErrorEmpty(ushort rawType)
    {
        DnsType type = (DnsType)rawType;
        const ushort id = 0x4A00;
        var direct = Direct("direct", Throwing("direct transport must not be called"));
        var resolver = NewResolver(new DnsResolverOptions
        {
            FakeIpEnabled = true,
            Ipv6Enabled = true,
            DirectTransports = [direct],
        });
        DnsMessage query = DnsTestData.Query("metadata.example.test", type, id);

        DnsResolution result = await resolver.ResolveAsync(query);

        Assert.Equal(DnsQueryOutcome.Empty, result.Outcome);
        Assert.Equal(DnsQuerySource.FakeIp, result.Source);
        Assert.Equal(DnsRCode.NoError, result.RCode);
        Assert.False(result.IsFailure);
        Assert.False(result.IsBlocked);
        Assert.Empty(result.Response.Answers);
        Assert.Empty(result.Response.Authorities);
        Assert.Equal(id, result.Response.Id);
        Assert.True(result.Response.IsResponse);
        Assert.True(result.Response.RecursionDesired);
        Assert.True(result.Response.RecursionAvailable);
        Assert.Equal(query.Questions[0], Assert.Single(result.Response.Questions));

        DnsResolverStatistics stats = resolver.GetStatistics();
        Assert.Equal(1, stats.Queries);
        Assert.Equal(1, stats.EmptyAnswers);
        Assert.Equal(0, stats.Failures);
        Assert.Equal(0, stats.FakeIpAnswers);
        Assert.Equal(0, stats.ProxyAnswers);
        Assert.Equal(0, stats.DirectAnswers);
        Assert.Equal(0, stats.CacheHits);
        Assert.Null(stats.LastProxyDnsFailure);
        Assert.Equal(0, direct.CallCount);
        Assert.Equal(0, resolver.Allocator.Count);
        Assert.Equal(0, resolver.Cache.Count);
        Assert.Equal(
            new DnsQueryLogEntry(FixedNow, "metadata.example.test.", type, DnsQueryOutcome.Empty, DnsQuerySource.FakeIp),
            Assert.Single(resolver.GetQueryLog()));
    }

    [Theory]
    [InlineData((ushort)DnsType.AAAA)]
    [InlineData((ushort)DnsType.TXT)]
    [InlineData((ushort)DnsType.SRV)]
    [InlineData(SvcbTypeCode)]
    [InlineData(HttpsTypeCode)]
    public async Task FakeIpProxy_NonAddressQueryWithoutTransports_BypassesSeededCacheAndLeavesItIntact(ushort rawType)
    {
        DnsType type = (DnsType)rawType;
        var direct = Direct("direct", Throwing("direct transport must not be called"));
        var resolver = NewResolver(new DnsResolverOptions
        {
            FakeIpEnabled = true,
            Ipv6Enabled = true,
            DirectTransports = [direct],
        });
        DnsMessage seedQuery = DnsTestData.Query("metadata.example.test", type, 0x4A80);
        DnsMessage seedResponse = NonAddressProxyResponse(seedQuery);
        Assert.True(resolver.Cache.TryStore("metadata.example.test", type, seedResponse));
        Assert.True(resolver.Cache.TryGet(new DnsCacheKey("metadata.example.test", type), out _));

        DnsMessage query = DnsTestData.Query("metadata.example.test", type, 0x4A81);
        DnsResolution result = await resolver.ResolveAsync(query);

        // An affirmative non-address answer in the cache must not be served in fake-IP mode when no
        // proxy tier is configured: this is a local NODATA answer, not a cache hit.
        Assert.Equal(DnsQueryOutcome.Empty, result.Outcome);
        Assert.Equal(DnsQuerySource.FakeIp, result.Source);
        Assert.Equal(DnsRCode.NoError, result.RCode);
        Assert.Empty(result.Response.Answers);
        Assert.Equal(0x4A81, result.Response.Id);
        DnsResolverStatistics stats = resolver.GetStatistics();
        Assert.Equal(1, stats.Queries);
        Assert.Equal(1, stats.EmptyAnswers);
        Assert.Equal(0, stats.CacheHits);
        Assert.Equal(0, stats.ProxyAnswers);
        Assert.Equal(0, stats.Failures);
        Assert.Equal(0, direct.CallCount);
        Assert.True(resolver.Cache.TryGet(new DnsCacheKey("metadata.example.test", type), out _));
    }

    [Theory]
    [InlineData((ushort)DnsType.AAAA)]
    [InlineData((ushort)DnsType.TXT)]
    [InlineData((ushort)DnsType.SRV)]
    [InlineData(SvcbTypeCode)]
    [InlineData(HttpsTypeCode)]
    public async Task NonFakeIpProxy_NonAddressQueryWithoutTransports_FailsClosedWithServfail(ushort rawType)
    {
        DnsType type = (DnsType)rawType;
        const ushort id = 0x4B00;
        var resolver = NewResolver(new DnsResolverOptions { FakeIpEnabled = false, Ipv6Enabled = true });
        DnsMessage query = DnsTestData.Query("metadata.example.test", type, id);

        DnsResolution result = await resolver.ResolveAsync(query);

        Assert.Equal(DnsQueryOutcome.Failure, result.Outcome);
        Assert.Equal(DnsQuerySource.Proxy, result.Source);
        Assert.Equal(DnsRCode.ServerFailure, result.RCode);
        Assert.True(result.IsFailure);
        Assert.Empty(result.Response.Answers);
        Assert.Equal(id, result.Response.Id);
        Assert.Equal(query.Questions[0], Assert.Single(result.Response.Questions));

        DnsResolverStatistics stats = resolver.GetStatistics();
        Assert.Equal(1, stats.Queries);
        Assert.Equal(1, stats.Failures);
        Assert.Equal(0, stats.EmptyAnswers);
        Assert.Equal(0, stats.ProxyAnswers);
        Assert.Equal(0, stats.FakeIpAnswers);
        Assert.Equal(0, resolver.Cache.Count);
        DnsProxyDnsFailure failure = Assert.IsType<DnsProxyDnsFailure>(stats.LastProxyDnsFailure);
        Assert.Equal("metadata.example.test.", failure.Domain);
        Assert.Equal(type, failure.Type);
        Assert.Null(failure.Transport);
        Assert.Null(failure.Error);
        Assert.Null(failure.RCode);
        Assert.Equal("No DNS transports are configured for this tier", failure.Detail);
        Assert.Equal(
            new DnsQueryLogEntry(FixedNow, "metadata.example.test.", type, DnsQueryOutcome.Failure, DnsQuerySource.Proxy),
            Assert.Single(resolver.GetQueryLog()));
    }

    [Theory]
    [InlineData((ushort)DnsType.AAAA)]
    [InlineData((ushort)DnsType.TXT)]
    [InlineData((ushort)DnsType.SRV)]
    [InlineData(SvcbTypeCode)]
    [InlineData(HttpsTypeCode)]
    public async Task NonFakeIpProxy_NonAddressQueryWithoutFakeIp_StillUsesProxyTransport(ushort rawType)
    {
        DnsType type = (DnsType)rawType;
        var direct = Direct("direct", Throwing("direct transport must not be called"));
        var proxy = Proxy("proxy", q => DnsMessage.CreateResponse(q, DnsRCode.NoError));
        var resolver = NewResolver(new DnsResolverOptions
        {
            FakeIpEnabled = false,
            Ipv6Enabled = true,
            DirectTransports = [direct],
            ProxyTransports = [proxy],
        });

        DnsResolution result = await resolver.ResolveAsync(DnsTestData.Query("metadata.example.test", type, 0x4C00));

        Assert.Equal(DnsQueryOutcome.Empty, result.Outcome);
        Assert.Equal(DnsQuerySource.Proxy, result.Source);
        Assert.Equal(DnsRCode.NoError, result.RCode);
        Assert.Empty(result.Response.Answers);
        Assert.Equal(1, proxy.CallCount);
        Assert.Equal(0, direct.CallCount);
        DnsResolverStatistics stats = resolver.GetStatistics();
        Assert.Equal(1, stats.ProxyAnswers);
        Assert.Equal(1, stats.EmptyAnswers);
        Assert.Equal(0, stats.Failures);
        Assert.Equal(0, stats.FakeIpAnswers);
        Assert.Null(stats.LastProxyDnsFailure);
    }

    [Theory]
    [InlineData((ushort)DnsType.AAAA)]
    [InlineData((ushort)DnsType.TXT)]
    [InlineData(HttpsTypeCode)]
    public async Task FakeIpMode_NonAddressQueryWithThrowingProxyTransport_FailsClosedWithoutDirectFallback(ushort rawType)
    {
        DnsType type = (DnsType)rawType;
        const ushort id = 0x4D00;
        var direct = Direct("direct", Throwing("direct transport must not be called"));
        var proxy = Proxy("proxy", q => throw new DnsTransportException(DnsTransportError.ConnectionFailed, "simulated proxy failure"));
        var resolver = NewResolver(new DnsResolverOptions
        {
            FakeIpEnabled = true,
            Ipv6Enabled = true,
            DirectTransports = [direct],
            ProxyTransports = [proxy],
        });

        DnsResolution result = await resolver.ResolveAsync(DnsTestData.Query("metadata.example.test", type, id));

        Assert.Equal(DnsQueryOutcome.Failure, result.Outcome);
        Assert.Equal(DnsQuerySource.Proxy, result.Source);
        Assert.Equal(DnsRCode.ServerFailure, result.RCode);
        Assert.True(result.IsFailure);
        Assert.Empty(result.Response.Answers);
        Assert.Equal(id, result.Response.Id);
        Assert.Equal(type, Assert.Single(result.Response.Questions).Type);
        Assert.Equal(1, proxy.CallCount);
        Assert.Equal(0, direct.CallCount);
        Assert.Equal(0, resolver.Allocator.Count);
        Assert.Equal(0, resolver.Cache.Count);
        DnsResolverStatistics stats = resolver.GetStatistics();
        Assert.Equal(1, stats.Queries);
        Assert.Equal(1, stats.Failures);
        Assert.Equal(0, stats.EmptyAnswers);
        Assert.Equal(0, stats.ProxyAnswers);
        Assert.Equal(0, stats.FakeIpAnswers);
        DnsProxyDnsFailure failure = Assert.IsType<DnsProxyDnsFailure>(stats.LastProxyDnsFailure);
        Assert.Equal("metadata.example.test.", failure.Domain);
        Assert.Equal(type, failure.Type);
        Assert.Equal("proxy", failure.Transport);
        Assert.Equal(DnsTransportError.ConnectionFailed, failure.Error);
        Assert.Null(failure.RCode);
        Assert.Equal("DNS transport connection failed", failure.Detail);
        Assert.Equal(
            new DnsQueryLogEntry(FixedNow, "metadata.example.test.", type, DnsQueryOutcome.Failure, DnsQuerySource.Proxy),
            Assert.Single(resolver.GetQueryLog()));
    }

    [Fact]
    public async Task DirectRule_UsesOnlyDirectTransport_AndCachesItsAnswer()
    {
        var direct = Direct("direct", q => DnsTestData.AResponse(q, 90,
            q.Questions[0].Name.StartsWith("sub.", StringComparison.Ordinal) ? "192.0.2.46" : "192.0.2.44"));
        var proxy = Proxy("proxy", Throwing("proxy transport must not be called for a direct question"));
        var allocator = new FakeIpAllocator(new FakeIpOptions { Cidr = "198.18.0.0/16" });
        var resolver = NewResolver(new DnsResolverOptions
        {
            PolicyRules = [new DnsPolicyRule("direct.example.test", DnsPolicyAction.Direct)],
            DirectTransports = [direct],
            ProxyTransports = [proxy],
        }, allocator: allocator);

        DnsResolution first = await resolver.ResolveAsync(DnsTestData.Query("direct.example.test", DnsType.A, 0x4300));
        Assert.Equal(DnsQueryOutcome.Success, first.Outcome);
        Assert.Equal(DnsQuerySource.Direct, first.Source);
        Assert.Equal(IPAddress.Parse("192.0.2.44"), Assert.Single(first.Response.GetAddresses()));
        Assert.Equal(90u, first.Response.FirstAnswer(DnsType.A)!.Ttl);
        Assert.Equal(1, direct.CallCount);
        Assert.Equal(0, proxy.CallCount);
        Assert.Equal(0, allocator.Count);

        DnsResolution cached = await resolver.ResolveAsync(DnsTestData.Query("direct.example.test", DnsType.A, 0x4301));
        Assert.Equal(DnsQueryOutcome.Success, cached.Outcome);
        Assert.Equal(DnsQuerySource.Cache, cached.Source);
        Assert.Equal(IPAddress.Parse("192.0.2.44"), Assert.Single(cached.Response.GetAddresses()));
        Assert.Equal(1, direct.CallCount);
        Assert.Equal(0, proxy.CallCount);

        DnsResolution sub = await resolver.ResolveAsync(DnsTestData.Query("sub.direct.example.test", DnsType.A, 0x4302));
        Assert.Equal(DnsQueryOutcome.Success, sub.Outcome);
        Assert.Equal(DnsQuerySource.Direct, sub.Source);
        Assert.Equal(IPAddress.Parse("192.0.2.46"), Assert.Single(sub.Response.GetAddresses()));
        Assert.Equal(2, direct.CallCount);
        Assert.Equal(0, proxy.CallCount);
        Assert.Equal(0, allocator.Count);

        DnsResolverStatistics stats = resolver.GetStatistics();
        Assert.Equal(3, stats.Queries);
        Assert.Equal(2, stats.DirectAnswers);
        Assert.Equal(1, stats.CacheHits);
        Assert.Equal(0, stats.ProxyAnswers);
        Assert.Equal(0, stats.FakeIpAnswers);
        Assert.Equal(0, stats.Failures);
    }

    [Fact]
    public async Task BlockRule_ReturnsExplicitFailure_WithoutFakeIpOrTransport()
    {
        var direct = Direct("direct", Throwing("direct transport must not be called"));
        var proxy = Proxy("proxy", Throwing("proxy transport must not be called"));
        var allocator = new FakeIpAllocator(new FakeIpOptions { Cidr = "198.18.0.0/16" });
        var resolver = NewResolver(new DnsResolverOptions
        {
            PolicyRules = [new DnsPolicyRule("ads.example.test", DnsPolicyAction.Block)],
            DirectTransports = [direct],
            ProxyTransports = [proxy],
        }, allocator: allocator);

        DnsResolution blocked = await resolver.ResolveAsync(DnsTestData.Query("X.ADS.example.test", DnsType.A, 0x4400));
        Assert.Equal(DnsQueryOutcome.Blocked, blocked.Outcome);
        Assert.Equal(DnsQuerySource.Blocked, blocked.Source);
        Assert.True(blocked.IsBlocked);
        Assert.True(blocked.IsFailure);
        Assert.Equal(DnsRCode.Refused, blocked.RCode);
        Assert.Equal(0x4400, blocked.Response.Id);
        Assert.True(blocked.Response.IsResponse);
        Assert.Empty(blocked.Response.Answers);
        Assert.Equal(0, direct.CallCount);
        Assert.Equal(0, proxy.CallCount);
        Assert.Equal(0, allocator.Count);
        Assert.Equal(0, resolver.Cache.Count);
        Assert.Equal(
            new DnsQueryLogEntry(FixedNow, "x.ads.example.test.", DnsType.A, DnsQueryOutcome.Blocked, DnsQuerySource.Blocked),
            Assert.Single(resolver.GetQueryLog()));

        DnsResolverStatistics stats = resolver.GetStatistics();
        Assert.Equal(1, stats.Queries);
        Assert.Equal(1, stats.Blocked);
        // Blocked queries are counted separately from transport/local failures.
        Assert.Equal(0, stats.Failures);
        Assert.Equal(0, stats.FakeIpAnswers);
        Assert.Null(stats.LastProxyDnsFailure);

        var nameErrorResolver = NewResolver(new DnsResolverOptions
        {
            BlockedRCode = DnsRCode.NameError,
            PolicyRules = [new DnsPolicyRule("ads.example.test", DnsPolicyAction.Block)],
            DirectTransports = [direct],
            ProxyTransports = [proxy],
        }, allocator: new FakeIpAllocator());
        DnsResolution nx = await nameErrorResolver.ResolveAsync(DnsTestData.Query("ads.example.test", DnsType.A, 0x4401));
        Assert.Equal(DnsQueryOutcome.Blocked, nx.Outcome);
        Assert.Equal(DnsQuerySource.Blocked, nx.Source);
        Assert.Equal(DnsRCode.NameError, nx.RCode);
        Assert.True(nx.IsBlocked);
        Assert.True(nx.IsFailure);
        Assert.Empty(nx.Response.Answers);
        Assert.Equal(0, nameErrorResolver.GetStatistics().FakeIpAnswers);
        Assert.Equal(1, nameErrorResolver.GetStatistics().Blocked);
        Assert.Null(nameErrorResolver.GetStatistics().LastProxyDnsFailure);
    }

    [Fact]
    public async Task StaticHosts_AreAnsweredBeforePolicy_MergeDuplicates_AndNeverQueryUpstream()
    {
        var direct = Direct("direct", Throwing("direct transport must not be called"));
        var proxy = Proxy("proxy", Throwing("proxy transport must not be called"));
        var allocator = new FakeIpAllocator(new FakeIpOptions { Cidr = "198.18.0.0/16" });
        DnsResolverOptions options = new()
        {
            Hosts =
            [
                new DnsHostEntry("Example.TEST", [IPAddress.Parse("192.0.2.44")]),
                new DnsHostEntry("example.test.", [IPAddress.Parse("192.0.2.45"), IPAddress.Parse("2001:db8::44"), IPAddress.Parse("192.0.2.44")]),
                new DnsHostEntry("v4only.example.test", [IPAddress.Parse("192.0.2.50")]),
                new DnsHostEntry("empty.example.test", []),
            ],
            HostTtlSeconds = 77,
            PolicyRules = [new DnsPolicyRule("example.test", DnsPolicyAction.Block), new DnsPolicyRule("v4only.example.test", DnsPolicyAction.Block)],
            DirectTransports = [direct],
            ProxyTransports = [proxy],
        };
        var resolver = NewResolver(options, allocator: allocator);

        DnsResolution a = await resolver.ResolveAsync(DnsTestData.Query("example.test", DnsType.A, 0x4500));
        Assert.Equal(DnsQueryOutcome.Success, a.Outcome);
        Assert.Equal(DnsQuerySource.Hosts, a.Source);
        Assert.True(a.Response.AuthoritativeAnswer);
        Assert.Equal(0x4500, a.Response.Id);
        Assert.Equal(2, a.Response.Answers.Count);
        Assert.All(a.Response.Answers, record =>
        {
            Assert.Equal(DnsType.A, record.Type);
            Assert.Equal("example.test.", record.Name);
            Assert.Equal(77u, record.Ttl);
        });
        Assert.Equal([IPAddress.Parse("192.0.2.44"), IPAddress.Parse("192.0.2.45")], a.Response.GetAddresses());
        Assert.Equal(0, direct.CallCount);
        Assert.Equal(0, proxy.CallCount);
        Assert.Equal(0, allocator.Count);
        Assert.Equal(0, resolver.Cache.Count);

        DnsResolution again = await resolver.ResolveAsync(DnsTestData.Query("example.test", DnsType.A, 0x4501));
        Assert.Equal(DnsQuerySource.Hosts, again.Source);
        Assert.Equal(2, again.Response.Answers.Count);
        Assert.Equal(0, direct.CallCount);
        Assert.Equal(0, proxy.CallCount);

        // IPv6 is off: the AAAA gate runs before hosts, policy, or any transport.
        DnsResolution filtered = await resolver.ResolveAsync(DnsTestData.Query("example.test", DnsType.AAAA, 0x4502));
        Assert.Equal(DnsQueryOutcome.Empty, filtered.Outcome);
        Assert.Equal(DnsQuerySource.Local, filtered.Source);
        Assert.Equal(DnsRCode.NoError, filtered.RCode);
        Assert.Empty(filtered.Response.Answers);
        Assert.False(filtered.Response.AuthoritativeAnswer);
        Assert.Equal(0, direct.CallCount);
        Assert.Equal(0, proxy.CallCount);
        Assert.Equal(0, allocator.Count);

        // A host entry for another record type is an explicit NODATA answer from hosts.
        DnsResolution txt = await resolver.ResolveAsync(DnsTestData.Query("example.test", DnsType.TXT, 0x4503));
        Assert.Equal(DnsQueryOutcome.Empty, txt.Outcome);
        Assert.Equal(DnsQuerySource.Hosts, txt.Source);
        Assert.Equal(DnsRCode.NoError, txt.RCode);
        Assert.True(txt.Response.AuthoritativeAnswer);
        Assert.Empty(txt.Response.Answers);
        Assert.Equal(0, direct.CallCount);
        Assert.Equal(0, proxy.CallCount);

        DnsResolverStatistics stats = resolver.GetStatistics();
        Assert.Equal(4, stats.Queries);
        Assert.Equal(3, stats.HostAnswers);
        Assert.Equal(2, stats.EmptyAnswers);
        Assert.Equal(0, stats.Blocked);
        Assert.Equal(0, stats.FakeIpAnswers);
        Assert.Equal(0, stats.DirectAnswers);
        Assert.Equal(0, stats.ProxyAnswers);
        Assert.Equal(0, stats.Failures);

        var v6Resolver = NewResolver(options with { Ipv6Enabled = true }, allocator: new FakeIpAllocator());
        DnsResolution aaaa = await v6Resolver.ResolveAsync(DnsTestData.Query("example.test", DnsType.AAAA, 0x4510));
        Assert.Equal(DnsQueryOutcome.Success, aaaa.Outcome);
        Assert.Equal(DnsQuerySource.Hosts, aaaa.Source);
        Assert.True(aaaa.Response.AuthoritativeAnswer);
        DnsResourceRecord only = Assert.Single(aaaa.Response.Answers);
        Assert.Equal(DnsType.AAAA, only.Type);
        Assert.Equal(IPAddress.Parse("2001:db8::44"), only.Address);
        Assert.Equal(77u, only.Ttl);
        Assert.Null(v6Resolver.GetStatistics().LastProxyDnsFailure);

        DnsResolution noV6 = await v6Resolver.ResolveAsync(DnsTestData.Query("v4only.example.test", DnsType.AAAA, 0x4511));
        Assert.Equal(DnsQueryOutcome.Empty, noV6.Outcome);
        Assert.Equal(DnsQuerySource.Hosts, noV6.Source);
        Assert.True(noV6.Response.AuthoritativeAnswer);
        Assert.Empty(noV6.Response.Answers);

        DnsResolution empty = await v6Resolver.ResolveAsync(DnsTestData.Query("empty.example.test", DnsType.A, 0x4512));
        Assert.Equal(DnsQueryOutcome.Empty, empty.Outcome);
        Assert.Equal(DnsQuerySource.Hosts, empty.Source);
        Assert.True(empty.Response.AuthoritativeAnswer);
        Assert.Empty(empty.Response.Answers);

        DnsResolverStatistics v6Stats = v6Resolver.GetStatistics();
        Assert.Equal(3, v6Stats.Queries);
        Assert.Equal(3, v6Stats.HostAnswers);
        Assert.Equal(2, v6Stats.EmptyAnswers);
        Assert.Equal(0, v6Stats.Blocked);
        Assert.Equal(0, direct.CallCount);
        Assert.Equal(0, proxy.CallCount);
    }

    [Fact]
    public async Task Ipv6Disabled_FiltersAaaaBeforePolicyOrHosts()
    {
        var direct = Direct("direct", Throwing("direct transport must not be called"));
        var proxy = Proxy("proxy", Throwing("proxy transport must not be called"));
        var resolver = NewResolver(new DnsResolverOptions
        {
            PolicyRules = [new DnsPolicyRule("blocked-aaaa.example.test", DnsPolicyAction.Block)],
            DirectTransports = [direct],
            ProxyTransports = [proxy],
        });

        DnsResolution filtered = await resolver.ResolveAsync(DnsTestData.Query("blocked-aaaa.example.test", DnsType.AAAA, 0x4600));
        Assert.Equal(DnsQueryOutcome.Empty, filtered.Outcome);
        Assert.Equal(DnsQuerySource.Local, filtered.Source);
        Assert.Equal(DnsRCode.NoError, filtered.RCode);
        Assert.False(filtered.IsFailure);
        Assert.False(filtered.IsBlocked);
        Assert.Equal(0x4600, filtered.Response.Id);
        Assert.True(filtered.Response.IsResponse);
        Assert.Empty(filtered.Response.Answers);
        Assert.Equal(0, direct.CallCount);
        Assert.Equal(0, proxy.CallCount);
        Assert.Equal(0, resolver.Allocator.Count);
        Assert.Equal(0, resolver.Cache.Count);
        Assert.Equal(
            new DnsQueryLogEntry(FixedNow, "blocked-aaaa.example.test.", DnsType.AAAA, DnsQueryOutcome.Empty, DnsQuerySource.Local),
            Assert.Single(resolver.GetQueryLog()));
        DnsResolverStatistics stats = resolver.GetStatistics();
        Assert.Equal(1, stats.Queries);
        Assert.Equal(1, stats.EmptyAnswers);
        Assert.Equal(0, stats.Blocked);
        Assert.Equal(0, stats.FakeIpAnswers);
        Assert.Equal(0, stats.Failures);
    }

    [Fact]
    public async Task Ipv6Enabled_FakeIpProxyAaaaIsStripped_WhileDirectAndRealProxyAaaaResolve()
    {
        var direct = Direct("direct", q => DnsTestData.AaaaResponse(q, 120, "2001:db8::77"));
        var proxy = Proxy("proxy", q => DnsTestData.AaaaResponse(q, 60, "2001:db8::5"));
        var allocator = new FakeIpAllocator(new FakeIpOptions { Cidr = "198.18.0.0/16" });
        var fakeResolver = NewResolver(new DnsResolverOptions
        {
            Ipv6Enabled = true,
            FakeIpEnabled = true,
            PolicyRules = [new DnsPolicyRule("direct.example.test", DnsPolicyAction.Direct)],
            DirectTransports = [direct],
            ProxyTransports = [proxy],
        }, allocator: allocator);

        DnsResolution proxyAaaa = await fakeResolver.ResolveAsync(DnsTestData.Query("proxy.example.test", DnsType.AAAA, 0x4700));
        Assert.Equal(DnsQueryOutcome.Empty, proxyAaaa.Outcome);
        Assert.Equal(DnsQuerySource.Proxy, proxyAaaa.Source);
        Assert.Equal(DnsRCode.NoError, proxyAaaa.RCode);
        Assert.Empty(proxyAaaa.Response.Answers);
        Assert.Equal(0, direct.CallCount);
        Assert.Equal(1, proxy.CallCount);
        Assert.Equal(0, allocator.Count);
        Assert.Equal(0, fakeResolver.Cache.Count);
        DnsQueryLogEntry proxyLog = Assert.Single(fakeResolver.GetQueryLog());
        Assert.Equal(DnsQuerySource.Proxy, proxyLog.Source);
        Assert.Equal(DnsQueryOutcome.Empty, proxyLog.Outcome);
        Assert.Equal(1, fakeResolver.GetStatistics().ProxyAnswers);
        Assert.Equal(1, fakeResolver.GetStatistics().EmptyAnswers);
        Assert.Equal(0, fakeResolver.GetStatistics().FakeIpAnswers);

        DnsResolution directAaaa = await fakeResolver.ResolveAsync(DnsTestData.Query("direct.example.test", DnsType.AAAA, 0x4701));
        Assert.Equal(DnsQueryOutcome.Success, directAaaa.Outcome);
        Assert.Equal(DnsQuerySource.Direct, directAaaa.Source);
        Assert.Equal(IPAddress.Parse("2001:db8::77"), Assert.Single(directAaaa.Response.GetAddresses(DnsType.AAAA)));
        Assert.Equal(120u, directAaaa.Response.FirstAnswer(DnsType.AAAA)!.Ttl);
        Assert.Equal(1, direct.CallCount);
        Assert.Equal(1, proxy.CallCount);
        Assert.Equal(0, allocator.Count);

        var realResolver = NewResolver(new DnsResolverOptions
        {
            Ipv6Enabled = true,
            FakeIpEnabled = false,
            DirectTransports = [direct],
            ProxyTransports = [proxy],
        });
        DnsResolution realProxyAaaa = await realResolver.ResolveAsync(DnsTestData.Query("proxy.example.test", DnsType.AAAA, 0x4702));
        Assert.Equal(DnsQueryOutcome.Success, realProxyAaaa.Outcome);
        Assert.Equal(DnsQuerySource.Proxy, realProxyAaaa.Source);
        Assert.Equal(IPAddress.Parse("2001:db8::5"), Assert.Single(realProxyAaaa.Response.GetAddresses(DnsType.AAAA)));
        Assert.Equal(60u, realProxyAaaa.Response.FirstAnswer(DnsType.AAAA)!.Ttl);
        Assert.Equal(1, direct.CallCount);
        Assert.Equal(2, proxy.CallCount);
        Assert.Equal(1, realResolver.GetStatistics().ProxyAnswers);
        Assert.Equal(0, realResolver.GetStatistics().DirectAnswers);
    }

    [Fact]
    public async Task ProxyFailure_ReturnsExplicitFailure_AndNeverQueriesDirectTier()
    {
        var direct = Direct("direct", q => DnsTestData.AResponse(q, 60, "192.0.2.9"));
        var proxy = Proxy("proxy-1", q => DnsMessage.CreateResponse(q, DnsRCode.ServerFailure));
        var resolver = NewResolver(new DnsResolverOptions
        {
            FakeIpEnabled = false,
            DirectTransports = [direct],
            ProxyTransports = [proxy],
        });

        DnsResolution failed = await resolver.ResolveAsync(DnsTestData.Query("blocked-by-policy.example.test", DnsType.A, 0x5001));
        Assert.Equal(DnsQueryOutcome.Failure, failed.Outcome);
        Assert.Equal(DnsQuerySource.Proxy, failed.Source);
        Assert.Equal(DnsRCode.ServerFailure, failed.RCode);
        Assert.True(failed.IsFailure);
        Assert.False(failed.IsBlocked);
        Assert.Equal(0x5001, failed.Response.Id);
        Assert.True(failed.Response.IsResponse);
        Assert.Empty(failed.Response.Answers);
        Assert.Equal(0, direct.CallCount);
        Assert.Equal(1, proxy.CallCount);
        Assert.Equal(0, resolver.Cache.Count);

        DnsResolverStatistics stats = resolver.GetStatistics();
        Assert.Equal(1, stats.Queries);
        Assert.Equal(1, stats.Failures);
        Assert.Equal(0, stats.ProxyAnswers);
        Assert.Equal(0, stats.DirectAnswers);
        Assert.Equal(0, stats.EmptyAnswers);
        Assert.Equal(0, stats.CacheHits);
        DnsProxyDnsFailure failure = stats.LastProxyDnsFailure!;
        Assert.NotNull(failure);
        Assert.Equal(FixedNow, failure.Timestamp);
        Assert.Equal("blocked-by-policy.example.test.", failure.Domain);
        Assert.Equal(DnsType.A, failure.Type);
        Assert.Equal("proxy-1", failure.Transport);
        Assert.Null(failure.Error);
        Assert.Equal(DnsRCode.ServerFailure, failure.RCode);
        Assert.Equal("Upstream DNS server returned RCODE 2", failure.Detail);
        Assert.Equal(
            new DnsQueryLogEntry(FixedNow, "blocked-by-policy.example.test.", DnsType.A, DnsQueryOutcome.Failure, DnsQuerySource.Proxy),
            Assert.Single(resolver.GetQueryLog()));

        // Failures are not cached and never route to the direct tier on a later attempt.
        DnsResolution again = await resolver.ResolveAsync(DnsTestData.Query("blocked-by-policy.example.test", DnsType.A, 0x5002));
        Assert.Equal(DnsQueryOutcome.Failure, again.Outcome);
        Assert.Equal(DnsQuerySource.Proxy, again.Source);
        Assert.Equal(2, proxy.CallCount);
        Assert.Equal(0, direct.CallCount);
        Assert.Equal(2, resolver.GetStatistics().Failures);
        Assert.Equal(0, resolver.Cache.Count);

        DnsResolution other = await resolver.ResolveAsync(DnsTestData.Query("other.example.test", DnsType.TXT, 0x5003));
        Assert.Equal(DnsQueryOutcome.Failure, other.Outcome);
        Assert.Equal(DnsQuerySource.Proxy, other.Source);
        Assert.Equal(3, proxy.CallCount);
        Assert.Equal(0, direct.CallCount);
        Assert.Equal(3, resolver.GetStatistics().Failures);
    }

    [Fact]
    public async Task ProxyTierWithoutTransports_IsFailClosed_AndExceptionDetailsAreSanitized()
    {
        var direct = Direct("direct", Throwing("direct transport must not be called"));
        var resolver = NewResolver(new DnsResolverOptions { FakeIpEnabled = false, DirectTransports = [direct] });
        DnsResolution none = await resolver.ResolveAsync(DnsTestData.Query("zero.example.test", DnsType.A, 0x5100));
        Assert.Equal(DnsQueryOutcome.Failure, none.Outcome);
        Assert.Equal(DnsQuerySource.Proxy, none.Source);
        Assert.Equal(DnsRCode.ServerFailure, none.RCode);
        Assert.True(none.IsFailure);
        Assert.Empty(none.Response.Answers);
        Assert.Equal(0, direct.CallCount);
        DnsProxyDnsFailure noTransportFailure = resolver.GetStatistics().LastProxyDnsFailure!;
        Assert.Equal(FixedNow, noTransportFailure.Timestamp);
        Assert.Equal("zero.example.test.", noTransportFailure.Domain);
        Assert.Equal(DnsType.A, noTransportFailure.Type);
        Assert.Null(noTransportFailure.Transport);
        Assert.Null(noTransportFailure.Error);
        Assert.Null(noTransportFailure.RCode);
        Assert.Equal("No DNS transports are configured for this tier", noTransportFailure.Detail);
        Assert.Equal(1, resolver.GetStatistics().Failures);

        var throwingProxy = Proxy("proxy-throws", _ =>
            throw new DnsTransportException(DnsTransportError.Timeout, "internal detail that must never be surfaced"));
        var throwingResolver = NewResolver(new DnsResolverOptions
        {
            FakeIpEnabled = false,
            DirectTransports = [direct],
            ProxyTransports = [throwingProxy],
        });
        DnsResolution timedOut = await throwingResolver.ResolveAsync(DnsTestData.Query("err.example.test", DnsType.TXT, 0x5101));
        Assert.Equal(DnsQueryOutcome.Failure, timedOut.Outcome);
        Assert.Equal(DnsQuerySource.Proxy, timedOut.Source);
        Assert.Equal(DnsRCode.ServerFailure, timedOut.RCode);
        Assert.Equal(0, direct.CallCount);
        Assert.Equal(1, throwingProxy.CallCount);
        DnsProxyDnsFailure exceptionFailure = throwingResolver.GetStatistics().LastProxyDnsFailure!;
        Assert.Equal("proxy-throws", exceptionFailure.Transport);
        Assert.Equal(DnsTransportError.Timeout, exceptionFailure.Error);
        Assert.Null(exceptionFailure.RCode);
        Assert.Equal("DNS transport timed out", exceptionFailure.Detail);
        Assert.DoesNotContain("internal detail", exceptionFailure.Detail, StringComparison.Ordinal);
        Assert.Equal(DnsType.TXT, exceptionFailure.Type);
        Assert.Equal("err.example.test.", exceptionFailure.Domain);
        Assert.Equal(FixedNow, exceptionFailure.Timestamp);
        Assert.Equal(1, throwingResolver.GetStatistics().Failures);

        // A failure in the direct tier is reported as such and does not populate the proxy failure field.
        var failingDirect = Direct("direct-1", _ => throw new DnsTransportException(DnsTransportError.ConnectionFailed, "connection lost"));
        var unusedProxy = Proxy("proxy-unused", Throwing("proxy transport must not be called for a direct question"));
        var directResolver = NewResolver(new DnsResolverOptions
        {
            PolicyRules = [new DnsPolicyRule("direct.example.test", DnsPolicyAction.Direct)],
            DirectTransports = [failingDirect],
            ProxyTransports = [unusedProxy],
        });
        DnsResolution directFailed = await directResolver.ResolveAsync(DnsTestData.Query("direct.example.test", DnsType.A, 0x5102));
        Assert.Equal(DnsQueryOutcome.Failure, directFailed.Outcome);
        Assert.Equal(DnsQuerySource.Direct, directFailed.Source);
        Assert.Equal(DnsRCode.ServerFailure, directFailed.RCode);
        Assert.Equal(1, failingDirect.CallCount);
        Assert.Equal(0, unusedProxy.CallCount);
        Assert.Null(directResolver.GetStatistics().LastProxyDnsFailure);
        Assert.Equal(1, directResolver.GetStatistics().Failures);
        Assert.Equal(
            new DnsQueryLogEntry(FixedNow, "direct.example.test.", DnsType.A, DnsQueryOutcome.Failure, DnsQuerySource.Direct),
            Assert.Single(directResolver.GetQueryLog()));
    }

    [Fact]
    public async Task ProxyFallback_TriesOnlySameTierTransports_InOrder_AndStopsOnFirstSuccess()
    {
        var direct = Direct("direct", Throwing("direct transport must never be tried for a proxy question"));
        var first = Proxy("proxy-1", q => DnsMessage.CreateResponse(q, DnsRCode.ServerFailure));
        var second = Proxy("proxy-2", _ => throw new DnsTransportException(DnsTransportError.Timeout, "deadline"));
        var third = Proxy("proxy-3", q => DnsTestData.AResponse(q, 45, "203.0.113.9"));
        var resolver = NewResolver(new DnsResolverOptions
        {
            FakeIpEnabled = false,
            DirectTransports = [direct],
            ProxyTransports = [first, second, third],
        });

        DnsResolution success = await resolver.ResolveAsync(DnsTestData.Query("fallback.example.test", DnsType.A, 0x5200));
        Assert.Equal(DnsQueryOutcome.Success, success.Outcome);
        Assert.Equal(DnsQuerySource.Proxy, success.Source);
        Assert.Equal(DnsRCode.NoError, success.RCode);
        Assert.Equal(IPAddress.Parse("203.0.113.9"), Assert.Single(success.Response.GetAddresses()));
        Assert.Equal(45u, success.Response.FirstAnswer(DnsType.A)!.Ttl);
        Assert.Equal(1, first.CallCount);
        Assert.Equal(1, second.CallCount);
        Assert.Equal(1, third.CallCount);
        Assert.Equal(0, direct.CallCount);
        DnsResolverStatistics stats = resolver.GetStatistics();
        Assert.Equal(1, stats.ProxyAnswers);
        Assert.Equal(0, stats.Failures);
        Assert.Null(stats.LastProxyDnsFailure);
        Assert.Equal(0, stats.DirectAnswers);

        // Exhausting the proxy tier is a failure even though the direct tier has a working transport.
        var q1 = Proxy("proxy-1", q => DnsMessage.CreateResponse(q, DnsRCode.ServerFailure));
        var q2 = Proxy("proxy-2", _ => throw new DnsTransportException(DnsTransportError.ConnectionFailed, "refused connection"));
        var q3 = Proxy("proxy-3", q => DnsTestData.TruncatedResponse(q));
        var direct2 = Direct("direct", Throwing("direct transport must never be tried"));
        var failingResolver = NewResolver(new DnsResolverOptions
        {
            FakeIpEnabled = false,
            DirectTransports = [direct2],
            ProxyTransports = [q1, q2, q3],
        });
        DnsResolution failed = await failingResolver.ResolveAsync(DnsTestData.Query("fallback.example.test", DnsType.A, 0x5201));
        Assert.Equal(DnsQueryOutcome.Failure, failed.Outcome);
        Assert.Equal(DnsQuerySource.Proxy, failed.Source);
        Assert.Equal(DnsRCode.ServerFailure, failed.RCode);
        Assert.Equal(1, q1.CallCount);
        Assert.Equal(1, q2.CallCount);
        Assert.Equal(1, q3.CallCount);
        Assert.Equal(0, direct2.CallCount);
        Assert.Equal(0, failingResolver.Cache.Count);
        DnsResolverStatistics failedStats = failingResolver.GetStatistics();
        Assert.Equal(1, failedStats.Failures);
        Assert.Equal(0, failedStats.ProxyAnswers);
        DnsProxyDnsFailure lastFailure = failedStats.LastProxyDnsFailure!;
        Assert.Equal("proxy-3", lastFailure.Transport);
        Assert.Equal(DnsTransportError.Protocol, lastFailure.Error);
        Assert.Null(lastFailure.RCode);
        Assert.Equal("Upstream response is truncated (TC set) and no stream transport followed", lastFailure.Detail);
    }

    [Fact]
    public async Task DirectTier_TruncatedUdpFallsBackToTcp_AndExhaustionIsFailure()
    {
        var udp = Direct("udp-1", q => DnsTestData.TruncatedResponse(q), DnsTransportProtocol.Udp);
        var tcp = Direct("tcp-1", q => DnsTestData.AResponse(q, 60, "192.0.2.60"), DnsTransportProtocol.Tcp);
        var proxy = Proxy("proxy", Throwing("proxy transport must not be called for a direct question"));
        var resolver = NewResolver(new DnsResolverOptions
        {
            PolicyRules = [new DnsPolicyRule("direct.example.test", DnsPolicyAction.Direct)],
            DirectTransports = [udp, tcp],
            ProxyTransports = [proxy],
        });

        DnsResolution success = await resolver.ResolveAsync(DnsTestData.Query("direct.example.test", DnsType.A, 0x5300));
        Assert.Equal(DnsQueryOutcome.Success, success.Outcome);
        Assert.Equal(DnsQuerySource.Direct, success.Source);
        Assert.Equal(IPAddress.Parse("192.0.2.60"), Assert.Single(success.Response.GetAddresses()));
        Assert.Equal(1, udp.CallCount);
        Assert.Equal(1, tcp.CallCount);
        Assert.Equal(0, proxy.CallCount);
        Assert.Equal(1, resolver.GetStatistics().DirectAnswers);
        Assert.Equal(0, resolver.GetStatistics().Failures);

        var truncatedOnly = NewResolver(new DnsResolverOptions
        {
            PolicyRules = [new DnsPolicyRule("direct.example.test", DnsPolicyAction.Direct)],
            DirectTransports = [udp],
            ProxyTransports = [proxy],
        });
        DnsResolution failed = await truncatedOnly.ResolveAsync(DnsTestData.Query("direct.example.test", DnsType.A, 0x5301));
        Assert.Equal(DnsQueryOutcome.Failure, failed.Outcome);
        Assert.Equal(DnsQuerySource.Direct, failed.Source);
        Assert.Equal(DnsRCode.ServerFailure, failed.RCode);
        Assert.Equal(2, udp.CallCount);
        Assert.Equal(0, proxy.CallCount);
        Assert.Null(truncatedOnly.GetStatistics().LastProxyDnsFailure);
        Assert.Equal(1, truncatedOnly.GetStatistics().Failures);
        Assert.Equal(
            new DnsQueryLogEntry(FixedNow, "direct.example.test.", DnsType.A, DnsQueryOutcome.Failure, DnsQuerySource.Direct),
            Assert.Single(truncatedOnly.GetQueryLog()));
    }

    [Fact]
    public async Task Cache_ServesDecrementedPositiveAndNegativeUpstreamAnswers()
    {
        var clock = new ManualClock();
        var cache = new DnsCache(clock: clock.Now);
        var proxy = Proxy("proxy-1", q => q.Questions[0].Name switch
        {
            "positive.example.test." => DnsTestData.AResponse(q, 30, "203.0.113.20"),
            "negative.example.test." => DnsTestData.Negative(q, DnsRCode.NameError, 900, 60),
            "nodata.example.test." => DnsTestData.Negative(q, DnsRCode.NoError, 300, 120),
            _ => throw new InvalidOperationException("Unexpected question " + q.Questions[0].Name),
        });
        var resolver = NewResolver(new DnsResolverOptions { FakeIpEnabled = false, ProxyTransports = [proxy] }, cache);
        int Calls(string name) => proxy.Calls.Count(call => call.Questions[0].Name == name);

        // Positive answer: served from proxy, then cache with decremented TTL, then re-fetched after expiry.
        DnsResolution positive = await resolver.ResolveAsync(DnsTestData.Query("positive.example.test", DnsType.A, 0x5400));
        Assert.Equal(DnsQueryOutcome.Success, positive.Outcome);
        Assert.Equal(DnsQuerySource.Proxy, positive.Source);
        Assert.Equal(30u, positive.Response.Answers[0].Ttl);
        Assert.Equal(1, Calls("positive.example.test."));
        clock.NowMs = 10_000;
        DnsResolution positiveCached = await resolver.ResolveAsync(DnsTestData.Query("positive.example.test", DnsType.A, 0x5401));
        Assert.Equal(DnsQueryOutcome.Success, positiveCached.Outcome);
        Assert.Equal(DnsQuerySource.Cache, positiveCached.Source);
        Assert.Equal(0x5401, positiveCached.Response.Id);
        Assert.Equal(20u, positiveCached.Response.Answers[0].Ttl);
        Assert.Equal(1, Calls("positive.example.test."));
        clock.NowMs = 30_000;
        DnsResolution positiveRefetched = await resolver.ResolveAsync(DnsTestData.Query("positive.example.test", DnsType.A, 0x5402));
        Assert.Equal(DnsQueryOutcome.Success, positiveRefetched.Outcome);
        Assert.Equal(DnsQuerySource.Proxy, positiveRefetched.Source);
        Assert.Equal(30u, positiveRefetched.Response.Answers[0].Ttl);
        Assert.Equal(2, Calls("positive.example.test."));

        // NXDOMAIN with an SOA is negatively cached using min(SOA TTL, SOA MINIMUM).
        DnsResolution nx = await resolver.ResolveAsync(DnsTestData.Query("negative.example.test", DnsType.A, 0x5403));
        Assert.Equal(DnsQueryOutcome.NameError, nx.Outcome);
        Assert.Equal(DnsQuerySource.Proxy, nx.Source);
        Assert.Equal(DnsRCode.NameError, nx.RCode);
        Assert.Empty(nx.Response.Answers);
        // The first answer is the upstream response verbatim; its SOA TTL is not rewritten (only cache hits are decremented).
        Assert.Equal(900u, nx.Response.Authorities[0].Ttl);
        Assert.Equal(1, Calls("negative.example.test."));
        clock.NowMs = 40_000;
        DnsResolution nxCached = await resolver.ResolveAsync(DnsTestData.Query("negative.example.test", DnsType.A, 0x5404));
        Assert.Equal(DnsQueryOutcome.NameError, nxCached.Outcome);
        Assert.Equal(DnsQuerySource.Cache, nxCached.Source);
        Assert.Equal(DnsRCode.NameError, nxCached.RCode);
        Assert.Equal(50u, nxCached.Response.Authorities[0].Ttl);
        Assert.Equal(0x5404, nxCached.Response.Id);
        Assert.Equal(1, Calls("negative.example.test."));
        clock.NowMs = 90_000;
        DnsResolution nxRefetched = await resolver.ResolveAsync(DnsTestData.Query("negative.example.test", DnsType.A, 0x5405));
        Assert.Equal(DnsQueryOutcome.NameError, nxRefetched.Outcome);
        Assert.Equal(DnsQuerySource.Proxy, nxRefetched.Source);
        Assert.Equal(2, Calls("negative.example.test."));

        // NOERROR/NODATA with an SOA is negatively cached as well.
        DnsResolution noData = await resolver.ResolveAsync(DnsTestData.Query("nodata.example.test", DnsType.A, 0x5406));
        Assert.Equal(DnsQueryOutcome.Empty, noData.Outcome);
        Assert.Equal(DnsQuerySource.Proxy, noData.Source);
        Assert.Equal(DnsRCode.NoError, noData.RCode);
        Assert.Empty(noData.Response.Answers);
        Assert.Equal(300u, noData.Response.Authorities[0].Ttl);
        Assert.Equal(1, Calls("nodata.example.test."));
        clock.NowMs = 95_000;
        DnsResolution noDataCached = await resolver.ResolveAsync(DnsTestData.Query("nodata.example.test", DnsType.A, 0x5407));
        Assert.Equal(DnsQueryOutcome.Empty, noDataCached.Outcome);
        Assert.Equal(DnsQuerySource.Cache, noDataCached.Source);
        Assert.Equal(DnsRCode.NoError, noDataCached.RCode);
        Assert.Equal(115u, noDataCached.Response.Authorities[0].Ttl);
        Assert.Equal(1, Calls("nodata.example.test."));
        clock.NowMs = 210_000;
        DnsResolution noDataRefetched = await resolver.ResolveAsync(DnsTestData.Query("nodata.example.test", DnsType.A, 0x5408));
        Assert.Equal(DnsQueryOutcome.Empty, noDataRefetched.Outcome);
        Assert.Equal(DnsQuerySource.Proxy, noDataRefetched.Source);
        Assert.Equal(300u, noDataRefetched.Response.Authorities[0].Ttl);
        Assert.Equal(2, Calls("nodata.example.test."));

        DnsResolverStatistics stats = resolver.GetStatistics();
        Assert.Equal(9, stats.Queries);
        Assert.Equal(3, stats.CacheHits);
        Assert.Equal(6, stats.ProxyAnswers);
        Assert.Equal(3, stats.EmptyAnswers);
        Assert.Equal(0, stats.Failures);
        Assert.Equal(0, stats.DirectAnswers);
        Assert.Equal(0, stats.FakeIpAnswers);
        Assert.Equal(0, stats.Blocked);
        Assert.Null(stats.LastProxyDnsFailure);
    }

    [Fact]
    public async Task QueryLog_IsBoundedMetadataOnly_AndClearKeepsCounters()
    {
        var allocator = new FakeIpAllocator(new FakeIpOptions { Cidr = "198.18.0.0/16" });
        var resolver = NewResolver(new DnsResolverOptions { MaxQueryLogEntries = 3 }, allocator: allocator);
        for (int i = 0; i < 5; i++)
        {
            DnsResolution resolution = await resolver.ResolveAsync(DnsTestData.Query("h" + i + ".example.test", DnsType.A, (ushort)(0x5500 + i)));
            Assert.Equal(DnsQueryOutcome.Success, resolution.Outcome);
            Assert.Equal(DnsQuerySource.FakeIp, resolution.Source);
        }

        IReadOnlyList<DnsQueryLogEntry> log = resolver.GetQueryLog();
        Assert.Equal(3, log.Count);
        Assert.Equal(["h2.example.test.", "h3.example.test.", "h4.example.test."], log.Select(entry => entry.Domain).ToArray());
        Assert.All(log, entry =>
        {
            Assert.Equal(FixedNow, entry.Timestamp);
            Assert.Equal(DnsType.A, entry.Type);
            Assert.Equal(DnsQueryOutcome.Success, entry.Outcome);
            Assert.Equal(DnsQuerySource.FakeIp, entry.Source);
        });
        DnsResolverStatistics before = resolver.GetStatistics();
        Assert.Equal(5, before.Queries);
        Assert.Equal(5, before.FakeIpAnswers);

        resolver.ClearQueryLog();
        Assert.Empty(resolver.GetQueryLog());
        DnsResolverStatistics afterClear = resolver.GetStatistics();
        Assert.Equal(5, afterClear.Queries);
        Assert.Equal(5, afterClear.FakeIpAnswers);
        await resolver.ResolveAsync(DnsTestData.Query("h5.example.test", DnsType.A, 0x5510));
        Assert.Equal("h5.example.test.", Assert.Single(resolver.GetQueryLog()).Domain);

        var noLogResolver = NewResolver(new DnsResolverOptions { MaxQueryLogEntries = 0 }, allocator: new FakeIpAllocator());
        DnsResolution noLog = await noLogResolver.ResolveAsync(DnsTestData.Query("nolog.example.test", DnsType.A, 0x5520));
        Assert.Equal(DnsQueryOutcome.Success, noLog.Outcome);
        Assert.Empty(noLogResolver.GetQueryLog());
        noLogResolver.ClearQueryLog();
        Assert.Equal(1, noLogResolver.GetStatistics().Queries);
        Assert.Equal(1, noLogResolver.GetStatistics().FakeIpAnswers);

        Assert.Throws<ArgumentOutOfRangeException>(() => NewResolver(new DnsResolverOptions { MaxQueryLogEntries = -1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => NewResolver(new DnsResolverOptions { MaxQueryLogEntries = 1_000_001 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => NewResolver(new DnsResolverOptions { MaxCnameHops = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => NewResolver(new DnsResolverOptions { MaxCnameHops = 65 }));
    }

    [Fact]
    public async Task ConcurrentFakeIpResolves_GetDistinctAddresses_WithBoundedLogAndConsistentStats()
    {
        var allocator = new FakeIpAllocator(new FakeIpOptions { Cidr = "198.18.0.0/24", MaxEntries = 500 });
        var resolver = NewResolver(new DnsResolverOptions { MaxQueryLogEntries = 256 }, allocator: allocator);
        Task<DnsResolution>[] tasks = Enumerable.Range(0, 100)
            .Select(i => resolver.ResolveAsync(DnsTestData.Query("c" + i + ".example.test", DnsType.A, (ushort)(0x5600 + i))))
            .ToArray();
        DnsResolution[] results = await Task.WhenAll(tasks);
        Assert.All(results, resolution =>
        {
            Assert.Equal(DnsQueryOutcome.Success, resolution.Outcome);
            Assert.Equal(DnsQuerySource.FakeIp, resolution.Source);
            Assert.Single(resolution.Response.Answers);
        });
        Assert.Equal(100, results.Select(r => r.Response.Answers[0].Address!.ToString()).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(100, allocator.Count);
        DnsResolverStatistics stats = resolver.GetStatistics();
        Assert.Equal(100, stats.Queries);
        Assert.Equal(100, stats.FakeIpAnswers);
        Assert.Equal(0, stats.Failures);
        Assert.Equal(100, resolver.GetQueryLog().Count);
    }

    [Fact]
    public async Task UpstreamCnameLoop_IsRejected_NotCached_AndTriesTheNextProxyTransport()
    {
        var direct = Direct("direct", Throwing("direct transport must never be tried"));
        var loop = Proxy("proxy-loop", q => DnsTestData.CnameLoopResponse(q));
        var healthy = Proxy("proxy-healthy", q => DnsTestData.AResponse(q, 60, "203.0.113.6"));
        var resolver = NewResolver(new DnsResolverOptions
        {
            FakeIpEnabled = false,
            DirectTransports = [direct],
            ProxyTransports = [loop, healthy],
        });
        DnsResolution viaSecond = await resolver.ResolveAsync(DnsTestData.Query("loop.example.test", DnsType.A, 0x5700));
        Assert.Equal(DnsQueryOutcome.Success, viaSecond.Outcome);
        Assert.Equal(DnsQuerySource.Proxy, viaSecond.Source);
        Assert.Equal(IPAddress.Parse("203.0.113.6"), Assert.Single(viaSecond.Response.GetAddresses()));
        Assert.Equal(1, loop.CallCount);
        Assert.Equal(1, healthy.CallCount);
        Assert.Equal(0, direct.CallCount);

        var cache = new DnsCache();
        var loopOnly = Proxy("proxy-loop", q => DnsTestData.CnameLoopResponse(q));
        var failingResolver = NewResolver(new DnsResolverOptions
        {
            FakeIpEnabled = false,
            DirectTransports = [direct],
            ProxyTransports = [loopOnly],
        }, cache);
        DnsResolution failed = await failingResolver.ResolveAsync(DnsTestData.Query("loop.example.test", DnsType.A, 0x5701));
        Assert.Equal(DnsQueryOutcome.Failure, failed.Outcome);
        Assert.Equal(DnsQuerySource.Proxy, failed.Source);
        Assert.Equal(DnsRCode.ServerFailure, failed.RCode);
        Assert.Empty(failed.Response.Answers);
        Assert.Equal(0, direct.CallCount);
        Assert.Equal(1, loopOnly.CallCount);
        Assert.Equal(0, cache.Count);
        Assert.Equal(0, failingResolver.Cache.Count);
        DnsProxyDnsFailure failure = failingResolver.GetStatistics().LastProxyDnsFailure!;
        Assert.Equal("proxy-loop", failure.Transport);
        Assert.Equal(DnsTransportError.Protocol, failure.Error);
        Assert.Null(failure.RCode);
        Assert.Equal("Upstream answer contains a CNAME loop", failure.Detail);
        Assert.Equal("loop.example.test.", failure.Domain);
        Assert.Equal(DnsType.A, failure.Type);
        Assert.Equal(1, failingResolver.GetStatistics().Failures);

        DnsResolution failedAgain = await failingResolver.ResolveAsync(DnsTestData.Query("loop.example.test", DnsType.A, 0x5702));
        Assert.Equal(DnsQueryOutcome.Failure, failedAgain.Outcome);
        Assert.Equal(2, loopOnly.CallCount);
        Assert.Equal(0, cache.Count);
        Assert.Equal(2, failingResolver.GetStatistics().Failures);
    }

    [Fact]
    public async Task UpstreamResponseWithWrongId_IsProtocolFailure_NotCached_AndNoDirectFallback()
    {
        var direct = Direct("direct", Throwing("direct transport must never be tried"));
        var badId = Proxy("proxy-bad-id", q => DnsTestData.AResponse(q, 60, "203.0.113.7") with { Id = (ushort)(q.Id + 1) });
        var cache = new DnsCache();
        var resolver = NewResolver(new DnsResolverOptions
        {
            FakeIpEnabled = false,
            DirectTransports = [direct],
            ProxyTransports = [badId],
        }, cache);
        DnsResolution failed = await resolver.ResolveAsync(DnsTestData.Query("bad-id.example.test", DnsType.A, 0x5800));
        Assert.Equal(DnsQueryOutcome.Failure, failed.Outcome);
        Assert.Equal(DnsQuerySource.Proxy, failed.Source);
        Assert.Equal(DnsRCode.ServerFailure, failed.RCode);
        Assert.Empty(failed.Response.Answers);
        Assert.Equal(0, direct.CallCount);
        Assert.Equal(1, badId.CallCount);
        Assert.Equal(0, cache.Count);
        DnsResolverStatistics stats = resolver.GetStatistics();
        Assert.Equal(1, stats.Failures);
        DnsProxyDnsFailure failure = stats.LastProxyDnsFailure!;
        Assert.Equal(FixedNow, failure.Timestamp);
        Assert.Equal("bad-id.example.test.", failure.Domain);
        Assert.Equal(DnsType.A, failure.Type);
        Assert.Equal("proxy-bad-id", failure.Transport);
        Assert.Equal(DnsTransportError.Protocol, failure.Error);
        Assert.Null(failure.RCode);
        Assert.Equal("DNS transport protocol error", failure.Detail);
    }

    [Fact]
    public async Task FakeIpCapacityExhaustion_IsExplicitFailure_AndRecoversAfterLeaseRelease()
    {
        var allocatorClock = new ManualClock();
        var allocator = new FakeIpAllocator(new FakeIpOptions
        {
            Cidr = "198.18.0.0/24",
            MaxEntries = 1,
            Ttl = TimeSpan.FromSeconds(10),
            GracePeriod = TimeSpan.FromSeconds(1),
        }, allocatorClock.Now);
        FakeIpLease pinned = allocator.Acquire("pinned.test");
        Assert.Equal("198.18.0.1", pinned.Address.ToString());
        var proxy = Proxy("proxy", Throwing("proxy transport must not be called for a fake-IP answer"));
        var direct = Direct("direct", Throwing("direct transport must not be called for a proxy question"));
        var resolver = NewResolver(
            new DnsResolverOptions { DirectTransports = [direct], ProxyTransports = [proxy] }, allocator: allocator);

        DnsResolution exhausted = await resolver.ResolveAsync(DnsTestData.Query("new.example.test", DnsType.A, 0x5900));
        Assert.Equal(DnsQueryOutcome.Failure, exhausted.Outcome);
        Assert.Equal(DnsQuerySource.FakeIp, exhausted.Source);
        Assert.Equal(DnsRCode.ServerFailure, exhausted.RCode);
        Assert.True(exhausted.IsFailure);
        Assert.False(exhausted.IsBlocked);
        Assert.Empty(exhausted.Response.Answers);
        Assert.Equal(0x5900, exhausted.Response.Id);
        Assert.Equal(0, proxy.CallCount);
        Assert.Equal(0, direct.CallCount);
        Assert.Equal(1, allocator.Count);
        Assert.True(allocator.TryGetAddress("pinned.test", out IPAddress? stillPinned));
        Assert.Equal(pinned.Address, stillPinned);
        DnsResolverStatistics failedStats = resolver.GetStatistics();
        Assert.Equal(1, failedStats.Queries);
        Assert.Equal(1, failedStats.Failures);
        Assert.Equal(0, failedStats.FakeIpAnswers);
        Assert.Equal(0, failedStats.ProxyAnswers);
        DnsProxyDnsFailure failure = failedStats.LastProxyDnsFailure!;
        Assert.Equal(FixedNow, failure.Timestamp);
        Assert.Equal("new.example.test.", failure.Domain);
        Assert.Equal(DnsType.A, failure.Type);
        Assert.Null(failure.Transport);
        Assert.Null(failure.Error);
        Assert.Equal(DnsRCode.ServerFailure, failure.RCode);
        Assert.Equal("fake-IP capacity exhausted", failure.Detail);
        Assert.Equal(
            new DnsQueryLogEntry(FixedNow, "new.example.test.", DnsType.A, DnsQueryOutcome.Failure, DnsQuerySource.FakeIp),
            Assert.Single(resolver.GetQueryLog()));

        pinned.Dispose();
        allocatorClock.NowMs += 1_000;
        DnsResolution recovered = await resolver.ResolveAsync(DnsTestData.Query("new.example.test", DnsType.A, 0x5901));
        Assert.Equal(DnsQueryOutcome.Success, recovered.Outcome);
        Assert.Equal(DnsQuerySource.FakeIp, recovered.Source);
        DnsResourceRecord answer = Assert.Single(recovered.Response.Answers);
        Assert.Equal("198.18.0.2", answer.Address!.ToString());
        Assert.Equal(10u, answer.Ttl);
        Assert.Equal(1, allocator.Count);
        Assert.False(allocator.TryGetAddress("pinned.test", out _));
        Assert.True(allocator.TryGetDomain(answer.Address!, out string mapped));
        Assert.Equal("new.example.test", mapped);
        Assert.Equal(0, proxy.CallCount);
        Assert.Equal(0, direct.CallCount);
        DnsResolverStatistics recoveredStats = resolver.GetStatistics();
        Assert.Equal(2, recoveredStats.Queries);
        Assert.Equal(1, recoveredStats.FakeIpAnswers);
        Assert.Equal(1, recoveredStats.Failures);
        Assert.NotNull(recoveredStats.LastProxyDnsFailure);
        Assert.Equal(2, resolver.GetQueryLog().Count);
        Assert.Equal(DnsQueryOutcome.Failure, resolver.GetQueryLog()[0].Outcome);
        Assert.Equal(DnsQueryOutcome.Success, resolver.GetQueryLog()[1].Outcome);
    }

    [Fact]
    public void Construction_ValidatesOptionsHostsAndTransportTiers()
    {
        var direct = Direct("direct", q => DnsTestData.AResponse(q, 60, "192.0.2.1"));
        var proxy = Proxy("proxy", q => DnsTestData.AResponse(q, 60, "203.0.113.1"));
        Assert.Throws<ArgumentNullException>(() => new DnsResolver(null!));
        Assert.Throws<ArgumentException>(() => NewResolver(new DnsResolverOptions { DirectTransports = [proxy] }));
        Assert.Throws<ArgumentException>(() => NewResolver(new DnsResolverOptions { ProxyTransports = [direct] }));
        Assert.Throws<ArgumentException>(() => NewResolver(new DnsResolverOptions { DirectTransports = [null!] }));
        Assert.Throws<ArgumentException>(() => NewResolver(new DnsResolverOptions { ProxyTransports = [null!] }));
        Assert.Throws<ArgumentException>(() => NewResolver(new DnsResolverOptions { Hosts = [new DnsHostEntry("bad..name", [IPAddress.Parse("192.0.2.1")])] }));
        Assert.Throws<ArgumentException>(() => NewResolver(new DnsResolverOptions { Hosts = [new DnsHostEntry("x.test", null!)] }));
        Assert.Throws<ArgumentException>(() => NewResolver(new DnsResolverOptions { Hosts = [new DnsHostEntry("x.test", [null!])] }));
        Assert.Throws<ArgumentException>(() => NewResolver(new DnsResolverOptions { Hosts = [new DnsHostEntry(".", [IPAddress.Parse("192.0.2.1")])] }));
        Assert.Throws<ArgumentOutOfRangeException>(() => NewResolver(new DnsResolverOptions { BlockedRCode = DnsRCode.NoError }));
        Assert.Throws<ArgumentOutOfRangeException>(() => NewResolver(new DnsResolverOptions { BlockedRCode = DnsRCode.ServerFailure }));
        Assert.Throws<ArgumentOutOfRangeException>(() => NewResolver(new DnsResolverOptions { BlockedRCode = DnsRCode.FormatError }));
        Assert.Throws<ArgumentOutOfRangeException>(() => NewResolver(new DnsResolverOptions { BlockedRCode = DnsRCode.NotImplemented }));

        var defaults = new DnsResolverOptions();
        Assert.True(defaults.FakeIpEnabled);
        Assert.False(defaults.Ipv6Enabled);
        Assert.Equal(DnsPolicyAction.Proxy, defaults.DefaultPolicyAction);
        Assert.Equal(60u, defaults.HostTtlSeconds);
        Assert.Equal(256, defaults.MaxQueryLogEntries);
        Assert.Equal(DnsRCode.Refused, defaults.BlockedRCode);
        Assert.Equal(16, defaults.MaxCnameHops);
        Assert.Empty(defaults.PolicyRules);
        Assert.Empty(defaults.Hosts);
        Assert.Empty(defaults.DirectTransports);
        Assert.Empty(defaults.ProxyTransports);

        var resolver = NewResolver(defaults);
        Assert.Equal(DnsPolicyAction.Proxy, resolver.Policy.DefaultAction);
        Assert.Equal("198.18.0.0/16", resolver.Allocator.Options.Cidr);
        Assert.Equal(1024, resolver.Cache.Options.MaxEntries);
        Assert.Null(resolver.GetStatistics().LastProxyDnsFailure);
        Assert.Empty(resolver.GetQueryLog());
    }

    [Fact]
    public async Task MalformedAndUnsupportedQueries_FailLocally_WithoutTransportCalls()
    {
        var direct = Direct("direct", Throwing("direct transport must not be called"));
        var proxy = Proxy("proxy", Throwing("proxy transport must not be called"));
        var resolver = NewResolver(new DnsResolverOptions { DirectTransports = [direct], ProxyTransports = [proxy] });
        DnsMessage[] queries =
        [
            new DnsMessage { Id = 1, Questions = [] },
            new DnsMessage { Id = 2, Questions = [new DnsQuestion("a.example.test.", DnsType.A), new DnsQuestion("b.example.test.", DnsType.A)] },
            new DnsMessage { Id = 3, Questions = [new DnsQuestion("bad..name", DnsType.A)] },
            DnsMessage.CreateQuery("example.test", DnsType.A, DnsClass.CH, 4),
            DnsMessage.CreateResponse(DnsTestData.Query("example.test", DnsType.A, 5), DnsRCode.NoError),
            DnsTestData.Query("example.test", DnsType.A, 6) with { OpCode = DnsOpCode.Update },
        ];
        DnsRCode[] expectedCodes =
        [
            DnsRCode.FormatError,
            DnsRCode.FormatError,
            DnsRCode.FormatError,
            DnsRCode.NotImplemented,
            DnsRCode.NotImplemented,
            DnsRCode.NotImplemented,
        ];

        for (int i = 0; i < queries.Length; i++)
        {
            DnsResolution resolution = await resolver.ResolveAsync(queries[i]);
            Assert.Equal(DnsQueryOutcome.Failure, resolution.Outcome);
            Assert.Equal(DnsQuerySource.Local, resolution.Source);
            Assert.Equal(expectedCodes[i], resolution.RCode);
            Assert.True(resolution.IsFailure);
            Assert.False(resolution.IsBlocked);
            Assert.Equal(queries[i].Id, resolution.Response.Id);
            Assert.True(resolution.Response.IsResponse);
            Assert.Empty(resolution.Response.Answers);
        }

        Assert.Equal(0, direct.CallCount);
        Assert.Equal(0, proxy.CallCount);
        Assert.Equal(0, resolver.Allocator.Count);
        Assert.Equal(0, resolver.Cache.Count);
        DnsResolverStatistics stats = resolver.GetStatistics();
        Assert.Equal(6, stats.Queries);
        Assert.Equal(6, stats.Failures);
        Assert.Equal(0, stats.EmptyAnswers);
        Assert.Equal(0, stats.Blocked);
        Assert.Equal(0, stats.FakeIpAnswers);
        Assert.Equal(0, stats.ProxyAnswers);
        Assert.Equal(0, stats.DirectAnswers);
        Assert.Equal(0, stats.CacheHits);
        Assert.Null(stats.LastProxyDnsFailure);

        IReadOnlyList<DnsQueryLogEntry> log = resolver.GetQueryLog();
        Assert.Equal(6, log.Count);
        Assert.Equal("", log[0].Domain);
        Assert.Equal("a.example.test.", log[1].Domain);
        Assert.Equal("bad..name", log[2].Domain);
        Assert.Equal("example.test.", log[3].Domain);
        Assert.Equal("", log[4].Domain);
        Assert.Equal("", log[5].Domain);
        Assert.All(log, entry =>
        {
            Assert.Equal(FixedNow, entry.Timestamp);
            Assert.Equal(DnsQueryOutcome.Failure, entry.Outcome);
            Assert.Equal(DnsQuerySource.Local, entry.Source);
            Assert.Equal(DnsType.A, entry.Type);
        });
    }

    [Fact]
    public async Task ResolveOverloads_BuildNormalizedQueries_AndHonorClassRules()
    {
        var resolver = NewResolver(new DnsResolverOptions());
        DnsResolution viaQuestion = await resolver.ResolveAsync(new DnsQuestion("Overload.Example.TEST", DnsType.A));
        Assert.Equal(DnsQueryOutcome.Success, viaQuestion.Outcome);
        Assert.Equal(DnsQuerySource.FakeIp, viaQuestion.Source);
        Assert.True(viaQuestion.Response.IsResponse);
        Assert.Equal("overload.example.test.", viaQuestion.Response.Questions[0].Name);
        Assert.Equal(DnsType.A, viaQuestion.Response.Answers[0].Type);

        DnsResolution viaName = await resolver.ResolveAsync("second.example.test", DnsType.A);
        Assert.Equal(DnsQueryOutcome.Success, viaName.Outcome);
        Assert.Equal(DnsQuerySource.FakeIp, viaName.Source);
        Assert.Equal("second.example.test.", viaName.Response.Questions[0].Name);
        Assert.Equal(DnsType.A, viaName.Response.Answers[0].Type);
        Assert.NotEqual(viaQuestion.Response.Answers[0].Address, viaName.Response.Answers[0].Address);

        DnsResolution unsupported = await resolver.ResolveAsync(new DnsQuestion("overload.example.test", DnsType.A, DnsClass.CH));
        Assert.Equal(DnsQueryOutcome.Failure, unsupported.Outcome);
        Assert.Equal(DnsQuerySource.Local, unsupported.Source);
        Assert.Equal(DnsRCode.NotImplemented, unsupported.RCode);
        Assert.Equal("overload.example.test.", unsupported.Response.Questions[0].Name);
        DnsResolverStatistics stats = resolver.GetStatistics();
        Assert.Equal(3, stats.Queries);
        Assert.Equal(2, stats.FakeIpAnswers);
        Assert.Equal(1, stats.Failures);
    }

    [Fact]
    public async Task Clear_DropsCacheAndFakeIpMappings_ButKeepsStatisticsAndQueryLog()
    {
        var clock = new ManualClock { NowMs = 10_000 };
        var cache = new DnsCache(clock: clock.Now);
        var allocator = new FakeIpAllocator(clockMilliseconds: clock.Now);
        var direct = new FakeDnsTransport("direct", DnsTransportTier.Direct, q => DnsTestData.AResponse(q, 120, "203.0.113.81"));
        var resolver = new DnsResolver(new DnsResolverOptions
        {
            PolicyRules =
            [
                new DnsPolicyRule("clear-direct.example.test", DnsPolicyAction.Direct),
                new DnsPolicyRule("clear-proxy.example.test", DnsPolicyAction.Proxy),
            ],
            DirectTransports = [direct],
        }, cache, allocator, () => FixedNow);

        DnsResolution fake = await resolver.ResolveAsync("clear-proxy.example.test", DnsType.A);
        DnsResolution real = await resolver.ResolveAsync("clear-direct.example.test", DnsType.A);
        Assert.Equal(DnsQueryOutcome.Success, fake.Outcome);
        Assert.Equal(DnsQuerySource.FakeIp, fake.Source);
        Assert.Equal(DnsQueryOutcome.Success, real.Outcome);
        Assert.Equal(DnsQuerySource.Direct, real.Source);
        FakeIpLease outstanding = allocator.Acquire("pinned.example.test")!;
        Assert.Equal(2, allocator.Count);
        Assert.Equal(1, cache.Count);
        Assert.Equal(2, resolver.GetQueryLog().Count);
        DnsResolverStatistics before = resolver.GetStatistics();

        resolver.Clear();

        Assert.Equal(0, allocator.Count);
        Assert.Equal(0, cache.Count);
        Assert.Null(allocator.FindDomain(fake.Response.GetAddresses()[0]));
        Assert.False(allocator.TryGetDomain(outstanding.Address, out _));
        outstanding.Dispose();
        DnsResolution realAgain = await resolver.ResolveAsync("clear-direct.example.test", DnsType.A);
        Assert.Equal(DnsQuerySource.Direct, realAgain.Source);
        Assert.Equal(2, direct.CallCount);
        Assert.Equal(DnsQuerySource.FakeIp, (await resolver.ResolveAsync("clear-proxy.example.test", DnsType.A)).Source);
        Assert.Equal(4, resolver.GetQueryLog().Count);
        Assert.Equal(before.Queries + 2, resolver.GetStatistics().Queries);
        Assert.Equal(before.FakeIpAnswers + 1, resolver.GetStatistics().FakeIpAnswers);
        Assert.Equal(before.DirectAnswers + 1, resolver.GetStatistics().DirectAnswers);
    }
}
