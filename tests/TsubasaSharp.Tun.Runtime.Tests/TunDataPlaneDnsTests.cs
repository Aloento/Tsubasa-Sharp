using TsubasaSharp.Dns;
using TsubasaSharp.Rules;

namespace TsubasaSharp.Tun.Runtime.Tests;

public sealed class TunDataPlaneDnsTests
{
    private static RuleEngine CompileRules(string source)
    {
        RuleCompileResult result = RuleEngine.Compile(source);
        Assert.True(result.Success, "Rule compile failed: " + string.Join(" | ", result.Diagnostics.Select(static d => d.ToString())));
        return result.Engine!;
    }

    [Fact]
    public async Task DnsQuery_IsInterceptedForwardedToLoopbackServer_AndReplyReturnsThroughPipeline()
    {
        const string name = "direct.example.test";
        IPAddress answerAddress = IPAddress.Parse("192.0.2.123");
        await using var dns = new LoopbackDnsServer(query =>
        {
            if (query.Questions.Count != 1 || query.Questions[0].Type != DnsType.A
                || !string.Equals(query.Questions[0].Name.TrimEnd('.'), name, StringComparison.OrdinalIgnoreCase))
                return null;
            return DnsMessage.CreateResponse(query, DnsRCode.NoError, [DnsResourceRecord.A(query.Questions[0].Name, 60, answerAddress)]);
        });
        var resolver = new DnsResolver(new DnsResolverOptions
        {
            FakeIpEnabled = false,
            DefaultPolicyAction = DnsPolicyAction.Direct,
            DirectTransports = [new UdpDnsTransport(new UdpDnsTransportOptions
            {
                Server = new IPEndPoint(IPAddress.Loopback, dns.Port),
                Timeout = TimeSpan.FromSeconds(2),
                MaxAttempts = 1,
            })],
            MaxQueryLogEntries = 0,
        });
        var device = new FakeTunDevice();
        RuleEngine engine = CompileRules("RULE MATCH,REJECT");
        await using var plane = new TunDataPlane(new TunDataPlaneOptions
        {
            Device = device,
            RuleEngine = engine,
            DnsResolver = resolver,
            EnableDirectUdpTransport = false,
        });
        await plane.StartAsync();

        byte[] request = DnsCodec.Serialize(DnsMessage.CreateQuery(name, DnsType.A, id: 0x1234));
        device.Enqueue(Packets.Udp(Packets.Client, 53000, Packets.DnsServer, 53, request));
        UdpObservation reply = await TestWire.ReadUdpAsync(device, o => o.Udp.SourcePort == 53 && o.Udp.DestinationPort == 53000);
        DnsMessage answer = DnsCodec.Parse(reply.Payload);
        Assert.True(answer.IsResponse);
        Assert.Equal((ushort)0x1234, answer.Id);
        Assert.Equal(DnsRCode.NoError, answer.RCode);
        DnsResourceRecord record = Assert.Single(answer.Answers);
        Assert.Equal(DnsType.A, record.Type);
        Assert.Equal(answerAddress, record.Address);
        Assert.Equal(60u, record.Ttl);
        Assert.Equal(answerAddress, Assert.Single(answer.GetAddresses(DnsType.A)));

        Assert.Equal(1, dns.Queries);
        Assert.Contains(dns.AskedNames, asked => string.Equals(asked.TrimEnd('.'), name, StringComparison.OrdinalIgnoreCase));
        await TestWait.UntilAsync(
            () => plane.GetSnapshot().Pipeline.DnsIntercepted == 1 && plane.GetSnapshot().Pipeline.DnsReplied == 1,
            "DNS interceptor and reply counters");
        TunDataPlaneSnapshot state = plane.GetSnapshot();
        Assert.Equal(0, state.Pipeline.Dropped);
        Assert.Equal(0, state.Pipeline.DnsFailed);
        Assert.Equal(0, state.Pipeline.DnsUnavailable);
        Assert.Equal(0, state.Pipeline.RouteRejected);
        Assert.Equal(0, state.Pipeline.NoTransport);
        Assert.Equal(0, state.TcpFlow.Handled);
        Assert.Equal(0, state.RunFailures);

        device.Close();
        await plane.Completion.WithTimeout(what: "DNS data plane completion");
        await plane.DisposeAsync();
        state = plane.GetSnapshot();
        Assert.True(state.Completed);
        Assert.True(state.Disposed);
        Assert.True(device.Disposed);
        Assert.Equal(0, state.CleanupFailures);
    }

    [Fact]
    public async Task FakeIpDnsQuery_UsesNoUpstream_AndRoutesTcpToProxyWithOriginalDomain()
    {
        const string name = "fake.example.test";
        var resolver = new DnsResolver(new DnsResolverOptions
        {
            FakeIpEnabled = true,
            DefaultPolicyAction = DnsPolicyAction.Proxy,
            MaxQueryLogEntries = 0,
        });
        var device = new FakeTunDevice();
        var proxy = new RecordingProxyTcpConnector((_, _, _) => ValueTask.FromResult<Stream>(new MemoryStream()));
        var direct = new RecordingDirectTcpConnector((_, _) => ValueTask.FromResult<Stream>(new MemoryStream()));
        RuleEngine engine = CompileRules(
            "GROUP proxy type=manual nodes=node-a selected=node-a\n" +
            "RULE DOMAIN-SUFFIX,fake.example.test,PROXY(proxy)\n" +
            "RULE MATCH,REJECT");
        await using var plane = new TunDataPlane(new TunDataPlaneOptions
        {
            Device = device,
            RuleEngine = engine,
            DnsResolver = resolver,
            ProxyTcpConnector = proxy,
            DirectTcpConnector = direct,
            EnableDirectUdpTransport = false,
        });
        await plane.StartAsync();

        byte[] request = DnsCodec.Serialize(DnsMessage.CreateQuery(name, DnsType.A, id: 0x2233));
        device.Enqueue(Packets.Udp(Packets.Client, 53001, Packets.DnsServer, 53, request));
        UdpObservation reply = await TestWire.ReadUdpAsync(device, o => o.Udp.SourcePort == 53 && o.Udp.DestinationPort == 53001);
        DnsMessage answer = DnsCodec.Parse(reply.Payload);
        Assert.Equal(DnsRCode.NoError, answer.RCode);
        IPAddress fakeIp = Assert.Single(answer.GetAddresses(DnsType.A));
        byte[] fakeBytes = fakeIp.GetAddressBytes();
        Assert.Equal(4, fakeBytes.Length);
        Assert.Equal(198, fakeBytes[0]);
        Assert.Equal(18, fakeBytes[1]);

        // The fake-IP range has no upstream transport configured: this reply proves the allocator answered locally.
        await TestWait.UntilAsync(
            () => plane.GetSnapshot().Pipeline.DnsIntercepted == 1 && plane.GetSnapshot().Pipeline.DnsReplied == 1,
            "fake-IP DNS counters");
        var fakeAddress = TsubasaSharp.Client.Net.IpAddress.Parse(fakeIp.ToString());
        await TestWire.CompleteHandshakeAsync(device, 40000, fakeAddress, 443);
        await TestWait.UntilAsync(
            () => plane.GetSnapshot().TcpFlow.ProxyConnected == 1,
            "proxy connector to accept the fake-IP flow");

        (string host, int port) = Assert.Single(proxy.Calls);
        Assert.Equal(name, host);
        Assert.Equal(443, port);
        Assert.Empty(direct.Calls);
        TunDataPlaneSnapshot state = plane.GetSnapshot();
        Assert.Equal(1, state.TcpFlow.Handled);
        Assert.Equal(1, state.TcpFlow.ProxyAttempts);
        Assert.Equal(1, state.TcpFlow.ProxyConnected);
        Assert.Equal(0, state.TcpFlow.ProxyFailed);
        Assert.Equal(0, state.TcpFlow.DirectAttempts);
        Assert.Equal(0, state.TcpFlow.DirectConnected);
        Assert.Equal(0, state.TcpFlow.PolicyRejected);
        Assert.Equal(0, state.Pipeline.Dropped);
        Assert.Equal(0, state.Pipeline.DnsFailed);

        device.Close();
        await plane.Completion.WithTimeout(what: "fake-IP data plane completion");
        await plane.DisposeAsync();
        state = plane.GetSnapshot();
        Assert.True(state.Completed);
        Assert.True(device.Disposed);
        Assert.Equal(0, state.CleanupFailures);
    }
}
