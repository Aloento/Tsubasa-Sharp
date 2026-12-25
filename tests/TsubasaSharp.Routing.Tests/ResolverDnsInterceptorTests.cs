using TsubasaSharp.Dns;
using TsubasaSharp.Routing;
using DnsIpAddress = System.Net.IPAddress;

namespace TsubasaSharp.Routing.Tests;

public sealed class ResolverDnsInterceptorTests
{
    private static DnsResolver CreateResolver(
        bool fakeIpEnabled = true,
        bool ipv6Enabled = false,
        DnsPolicyRule[]? rules = null,
        IDnsTransport[]? direct = null,
        IDnsTransport[]? proxy = null,
        DnsPolicyAction defaultAction = DnsPolicyAction.Proxy)
        => new(new DnsResolverOptions
        {
            FakeIpEnabled = fakeIpEnabled,
            Ipv6Enabled = ipv6Enabled,
            DefaultPolicyAction = defaultAction,
            PolicyRules = rules ?? Array.Empty<DnsPolicyRule>(),
            DirectTransports = direct ?? Array.Empty<IDnsTransport>(),
            ProxyTransports = proxy ?? Array.Empty<IDnsTransport>(),
            MaxQueryLogEntries = 0,
        });

    [Fact]
    public async Task MalformedPayloads_AreDropped_WithoutCallingTransports()
    {
        var direct = new FakeDnsTransport("direct", DnsTransportTier.Direct, query => TestDns.AnswerA(query, "203.0.113.50"));
        var proxy = new FakeDnsTransport("proxy", DnsTransportTier.Proxy, query => TestDns.AnswerA(query, "203.0.113.51"));
        var interceptor = new ResolverDnsInterceptor(CreateResolver(direct: [direct], proxy: [proxy]));
        byte[] valid = DnsCodec.Serialize(TestDns.Query("malformed.example.test"));
        byte[][] payloads =
        [
            Array.Empty<byte>(),
            new byte[5],
            valid[..^1],
            new byte[12] { 0x12, 0x34, 0x01, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 },
        ];

        foreach (byte[] payload in payloads)
        {
            ReadOnlyMemory<byte>? response = await interceptor.InterceptAsync(TestDns.Request(payload));
            Assert.False(response.HasValue);
        }

        Assert.True(DnsCodec.TryParse(valid, out _, out _));
        Assert.Equal(0, direct.CallCount);
        Assert.Equal(0, proxy.CallCount);
    }

    [Fact]
    public async Task ProxyAQuery_ReturnsFakeIp_WithIdQuestionAndEdnsPreserved()
    {
        var direct = new FakeDnsTransport("direct", DnsTransportTier.Direct, query => TestDns.AnswerA(query, "203.0.113.50"));
        var proxy = new FakeDnsTransport("proxy", DnsTransportTier.Proxy, query => TestDns.AnswerA(query, "203.0.113.51"));
        DnsResolver resolver = CreateResolver(direct: [direct], proxy: [proxy]);
        var interceptor = new ResolverDnsInterceptor(resolver);
        DnsMessage query = TestDns.Query("api.example.test", DnsType.A, id: 0xBEEF, edns: true);

        DnsMessage response = TestDns.Response(await interceptor.InterceptAsync(TestDns.Request(query)));

        Assert.Equal((ushort)0xBEEF, response.Id);
        Assert.True(response.IsResponse);
        Assert.Equal(DnsRCode.NoError, response.RCode);
        DnsQuestion question = Assert.Single(response.Questions);
        Assert.Equal(query.Questions[0].Name, question.Name);
        Assert.Equal(DnsType.A, question.Type);
        Assert.Equal(DnsClass.IN, question.Class);
        Assert.NotNull(response.FindOpt());
        DnsResourceRecord answer = Assert.IsType<DnsResourceRecord>(response.FirstAnswer(DnsType.A));
        Assert.NotNull(answer.Address);
        Assert.True(resolver.Allocator.TryGetDomain(answer.Address!, out string restored));
        Assert.Equal("api.example.test", restored);
        Assert.Equal(0, resolver.Allocator.ReferenceCount("api.example.test"));
        Assert.Equal(1, resolver.Allocator.Count);
        Assert.Equal(0, direct.CallCount);
        Assert.Equal(0, proxy.CallCount);
    }

    [Fact]
    public async Task DirectDomain_UsesDirectTransport_AndReturnsTheRealAddress()
    {
        var direct = new FakeDnsTransport("direct", DnsTransportTier.Direct, query => TestDns.AnswerA(query, "203.0.113.50", 120));
        var proxy = new FakeDnsTransport("proxy", DnsTransportTier.Proxy, query => TestDns.AnswerA(query, "203.0.113.51"));
        DnsResolver resolver = CreateResolver(
            rules: [new DnsPolicyRule("direct.example.test", DnsPolicyAction.Direct)],
            direct: [direct],
            proxy: [proxy]);
        var interceptor = new ResolverDnsInterceptor(resolver);
        DnsMessage query = TestDns.Query("www.direct.example.test", DnsType.A, id: 0x0A0B, edns: true);

        DnsMessage response = TestDns.Response(await interceptor.InterceptAsync(TestDns.Request(query)));

        Assert.Equal((ushort)0x0A0B, response.Id);
        Assert.True(response.IsResponse);
        Assert.Equal(DnsRCode.NoError, response.RCode);
        Assert.Equal(query.Questions[0].Name, Assert.Single(response.Questions).Name);
        DnsResourceRecord answer = Assert.IsType<DnsResourceRecord>(response.FirstAnswer(DnsType.A));
        Assert.Equal(DnsIpAddress.Parse("203.0.113.50"), answer.Address);
        Assert.Equal(120u, answer.Ttl);
        Assert.Equal(1, direct.CallCount);
        Assert.Equal(0, proxy.CallCount);
        Assert.Equal(0, resolver.Allocator.Count);
    }

    [Fact]
    public async Task ProxyAaaaQuery_WithFakeIpEnabled_ReturnsEmpty_WithoutCallingTransports()
    {
        var direct = new FakeDnsTransport("direct", DnsTransportTier.Direct, query => TestDns.AnswerAaaa(query, "2001:db8::50"));
        var proxy = new FakeDnsTransport("proxy", DnsTransportTier.Proxy, query => TestDns.AnswerAaaa(query, "2001:db8::51"));
        DnsResolver resolver = CreateResolver(ipv6Enabled: false, direct: [direct], proxy: [proxy]);
        var interceptor = new ResolverDnsInterceptor(resolver);
        DnsMessage query = TestDns.Query("unknown.example.test", DnsType.AAAA, id: 0xA66A);

        DnsMessage response = TestDns.Response(await interceptor.InterceptAsync(TestDns.Request(query)));

        Assert.Equal((ushort)0xA66A, response.Id);
        Assert.True(response.IsResponse);
        Assert.Equal(DnsRCode.NoError, response.RCode);
        Assert.Empty(response.Answers);
        Assert.Equal(query.Questions[0].Name, Assert.Single(response.Questions).Name);
        Assert.Equal(DnsType.AAAA, response.Questions[0].Type);
        Assert.Equal(0, direct.CallCount);
        Assert.Equal(0, proxy.CallCount);
        Assert.Equal(0, resolver.Allocator.Count);
    }

    [Fact]
    public void FakeIpEnabled_CannotBeCombinedWithIpv6Enabled()
    {
        ArgumentException error = Assert.Throws<ArgumentException>(() => CreateResolver(fakeIpEnabled: true, ipv6Enabled: true));
        Assert.Equal("options", error.ParamName);
        Assert.Contains("FakeIpEnabled cannot be combined with Ipv6Enabled", error.Message);
    }

    [Fact]
    public async Task ProxyAaaaQuery_WithRealIpv6AndFakeIpDisabled_ReturnsRealAaaa()
    {
        var direct = new FakeDnsTransport("direct", DnsTransportTier.Direct, query => TestDns.AnswerAaaa(query, "2001:db8::50"));
        var proxy = new FakeDnsTransport("proxy", DnsTransportTier.Proxy, query => TestDns.AnswerAaaa(query, "2001:db8::51"));
        DnsResolver resolver = CreateResolver(fakeIpEnabled: false, ipv6Enabled: true, direct: [direct], proxy: [proxy]);
        var interceptor = new ResolverDnsInterceptor(resolver);
        DnsMessage query = TestDns.Query("unknown.example.test", DnsType.AAAA, id: 0xA66B);

        DnsMessage response = TestDns.Response(await interceptor.InterceptAsync(TestDns.Request(query)));

        Assert.Equal((ushort)0xA66B, response.Id);
        Assert.True(response.IsResponse);
        Assert.Equal(DnsRCode.NoError, response.RCode);
        DnsResourceRecord answer = Assert.IsType<DnsResourceRecord>(response.FirstAnswer(DnsType.AAAA));
        Assert.Equal(DnsIpAddress.Parse("2001:db8::51"), answer.Address);
        Assert.Equal(1, proxy.CallCount);
        Assert.Equal(0, direct.CallCount);
        Assert.Equal(0, resolver.Allocator.Count);
    }

    [Fact]
    public async Task UnreachableProxyTransport_ReturnsServerFailure_WithoutDirectFallback()
    {
        var direct = new FakeDnsTransport("direct", DnsTransportTier.Direct, query => TestDns.AnswerA(query, "203.0.113.50"));
        var proxy = new FakeDnsTransport("proxy", DnsTransportTier.Proxy, query =>
            throw new DnsTransportException(DnsTransportError.ConnectionFailed, "offline fake proxy transport"));
        DnsResolver resolver = CreateResolver(fakeIpEnabled: false, direct: [direct], proxy: [proxy]);
        var interceptor = new ResolverDnsInterceptor(resolver);
        DnsMessage query = TestDns.Query("unknown.example.test", DnsType.A, id: 0x7777, edns: true);

        DnsMessage response = TestDns.Response(await interceptor.InterceptAsync(TestDns.Request(query)));

        Assert.Equal((ushort)0x7777, response.Id);
        Assert.True(response.IsResponse);
        Assert.Equal(DnsRCode.ServerFailure, response.RCode);
        Assert.Empty(response.Answers);
        DnsQuestion question = Assert.Single(response.Questions);
        Assert.Equal(query.Questions[0].Name, question.Name);
        Assert.Equal(DnsType.A, question.Type);
        Assert.True(proxy.CallCount >= 1);
        Assert.Equal(0, direct.CallCount);
    }

    [Fact]
    public async Task UnreachableDirectTransport_ReturnsServerFailure_WithoutProxyFallback()
    {
        var direct = new FakeDnsTransport("direct", DnsTransportTier.Direct, query =>
            throw new DnsTransportException(DnsTransportError.ConnectionFailed, "offline fake direct transport"));
        var proxy = new FakeDnsTransport("proxy", DnsTransportTier.Proxy, query => TestDns.AnswerA(query, "203.0.113.51"));
        DnsResolver resolver = CreateResolver(
            rules: [new DnsPolicyRule("direct.example.test", DnsPolicyAction.Direct)],
            direct: [direct],
            proxy: [proxy]);
        var interceptor = new ResolverDnsInterceptor(resolver);
        DnsMessage query = TestDns.Query("www.direct.example.test", DnsType.A, id: 0x8888);

        DnsMessage response = TestDns.Response(await interceptor.InterceptAsync(TestDns.Request(query)));

        Assert.Equal((ushort)0x8888, response.Id);
        Assert.True(response.IsResponse);
        Assert.Equal(DnsRCode.ServerFailure, response.RCode);
        Assert.Empty(response.Answers);
        Assert.Equal(query.Questions[0].Name, Assert.Single(response.Questions).Name);
        Assert.True(direct.CallCount >= 1);
        Assert.Equal(0, proxy.CallCount);
        Assert.Equal(0, resolver.Allocator.Count);
    }

    [Fact]
    public async Task UnexpectedResolverException_BecomesServerFailure_WithOriginalIdAndQuestion()
    {
        var direct = new FakeDnsTransport("direct", DnsTransportTier.Direct, query =>
            throw new InvalidOperationException("resolver-secret-internal-detail"));
        DnsResolver resolver = CreateResolver(
            rules: [new DnsPolicyRule("direct.example.test", DnsPolicyAction.Direct)],
            direct: [direct]);
        var interceptor = new ResolverDnsInterceptor(resolver);
        DnsMessage query = TestDns.Query("www.direct.example.test", DnsType.A, id: 0x9999);

        DnsMessage response = TestDns.Response(await interceptor.InterceptAsync(TestDns.Request(query)));

        Assert.Equal((ushort)0x9999, response.Id);
        Assert.True(response.IsResponse);
        Assert.Equal(DnsRCode.ServerFailure, response.RCode);
        Assert.Empty(response.Answers);
        DnsQuestion question = Assert.Single(response.Questions);
        Assert.Equal(query.Questions[0].Name, question.Name);
        Assert.Equal(DnsType.A, question.Type);
        Assert.Equal(1, direct.CallCount);
    }

    [Fact]
    public async Task CallerCancellation_DuringResolution_Propagates()
    {
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var proxy = new FakeDnsTransport("proxy", DnsTransportTier.Proxy, async (query, cancellationToken) =>
        {
            entered.TrySetResult(true);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return query;
        });
        DnsResolver resolver = CreateResolver(fakeIpEnabled: false, proxy: [proxy]);
        var interceptor = new ResolverDnsInterceptor(resolver);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        ValueTask<ReadOnlyMemory<byte>?> pending = interceptor.InterceptAsync(
            TestDns.Request(TestDns.Query("slow.example.test")), cancellation.Token);

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { await pending; });
        Assert.Equal(1, proxy.CallCount);
    }

    [Fact]
    public async Task CancelledToken_PropagatesBeforeMalformedPayloadCanBeDropped()
    {
        var proxy = new FakeDnsTransport("proxy", DnsTransportTier.Proxy, query => TestDns.AnswerA(query, "203.0.113.51"));
        var interceptor = new ResolverDnsInterceptor(CreateResolver(proxy: [proxy]));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await interceptor.InterceptAsync(TestDns.Request(new byte[] { 1, 2, 3 }), cancellation.Token);
        });
        Assert.Equal(0, proxy.CallCount);
    }

    [Fact]
    public async Task BlockedDomain_ReturnsConfiguredRCode_WithoutCallingTransports()
    {
        var direct = new FakeDnsTransport("direct", DnsTransportTier.Direct, query => TestDns.AnswerA(query, "203.0.113.50"));
        var proxy = new FakeDnsTransport("proxy", DnsTransportTier.Proxy, query => TestDns.AnswerA(query, "203.0.113.51"));
        DnsResolver resolver = CreateResolver(
            rules: [new DnsPolicyRule("blocked.example.test", DnsPolicyAction.Block)],
            direct: [direct],
            proxy: [proxy]);
        var interceptor = new ResolverDnsInterceptor(resolver);
        DnsMessage query = TestDns.Query("blocked.example.test", DnsType.A, id: 0xBBBB);

        DnsMessage response = TestDns.Response(await interceptor.InterceptAsync(TestDns.Request(query)));

        Assert.Equal((ushort)0xBBBB, response.Id);
        Assert.True(response.IsResponse);
        Assert.Equal(DnsRCode.Refused, response.RCode);
        Assert.Empty(response.Answers);
        Assert.Equal(query.Questions[0].Name, Assert.Single(response.Questions).Name);
        Assert.Equal(0, direct.CallCount);
        Assert.Equal(0, proxy.CallCount);
        Assert.Equal(0, resolver.Allocator.Count);
    }
}
