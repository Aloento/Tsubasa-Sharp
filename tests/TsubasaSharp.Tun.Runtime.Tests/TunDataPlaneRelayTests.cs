using System.Text;
using TsubasaSharp.Client.Relay;
using TsubasaSharp.Dns;
using TsubasaSharp.Rules;

namespace TsubasaSharp.Tun.Runtime.Tests;

public sealed class TunDataPlaneRelayTests
{
    private static RuleEngine CompileRules(string source)
    {
        RuleCompileResult result = RuleEngine.Compile(source);
        Assert.True(result.Success, "Rule compile failed: " + string.Join(" | ", result.Diagnostics.Select(static d => d.ToString())));
        return result.Engine!;
    }

    [Fact]
    public async Task ProxyTcp_ThroughRealRelayClientAndMuxStream_ForwardsRestoredDomain_WithoutDirectFallback()
    {
        const string name = "proxied.relay.invalid";
        const int clientPort = 40000;
        const int clientDnsPort = 53500;
        byte[] psk = RelayTestData.NewPsk();
        await using var relay = new LoopbackRelay(psk);
        var resolver = new DnsResolver(new DnsResolverOptions
        {
            FakeIpEnabled = true,
            DefaultPolicyAction = DnsPolicyAction.Proxy,
            MaxQueryLogEntries = 0,
        });
        var device = new FakeTunDevice();
        RuleEngine engine = CompileRules(
            "GROUP proxy type=manual nodes=node-a selected=node-a\n" +
            "RULE DOMAIN-SUFFIX,proxied.relay.invalid,PROXY(proxy)\n" +
            "RULE MATCH,REJECT");
        await using var plane = new TunDataPlane(new TunDataPlaneOptions
        {
            Device = device,
            RuleEngine = engine,
            DnsResolver = resolver,
            RelayClientFactory = ct => RelayStreamClient.ConnectAsync(
                relay.EndPoint, psk,
                options: new RelayStreamClientOptions { HandshakeTimeout = TimeSpan.FromSeconds(10) },
                ct: ct),
            EnableDirectUdpTransport = false,
        });
        await plane.StartAsync();

        // 1. DNS is intercepted: policy Proxy + fake-IP answers locally, with no upstream DNS transport configured.
        byte[] dnsQuery = DnsCodec.Serialize(DnsMessage.CreateQuery(name, DnsType.A, id: 0x3344));
        device.Enqueue(Packets.Udp(Packets.Client, clientDnsPort, Packets.DnsServer, 53, dnsQuery));
        UdpObservation dnsReply = await TestWire.ReadUdpAsync(device, o => o.Udp.SourcePort == 53 && o.Udp.DestinationPort == clientDnsPort);
        DnsMessage answer = DnsCodec.Parse(dnsReply.Payload);
        Assert.Equal(DnsRCode.NoError, answer.RCode);
        IPAddress fakeIp = Assert.Single(answer.GetAddresses(DnsType.A));
        byte[] fakeBytes = fakeIp.GetAddressBytes();
        Assert.Equal(198, fakeBytes[0]);
        Assert.Equal(18, fakeBytes[1]);
        var fakeAddress = TsubasaSharp.Client.Net.IpAddress.Parse(fakeIp.ToString());

        // 2. The TCP handshake targets the fake IP. The .invalid domain can only come from FakeIpDomainLookup.
        (uint clientNext, uint serverNext) = await TestWire.CompleteHandshakeAsync(device, clientPort, fakeAddress, 443);
        await TestWait.UntilAsync(
            () => plane.GetSnapshot().TcpFlow.ProxyConnected == 1,
            "the relay TCP stream to be opened through RelayStreamClient");
        await TestWait.UntilAsync(
            () => relay.AcceptedTargets.Contains((name, 443)),
            "the loopback relay to accept the original target hostname");
        Assert.Contains((name, 443), relay.AcceptedTargets);
        Assert.All(relay.AcceptedTargets, target => Assert.Equal(name, target.Host));
        Assert.True(relay.HandshakeAttempts >= 1);

        // 3. Payload round trip through MuxStream -> relay echo -> terminator -> TUN device.
        byte[] request = Encoding.UTF8.GetBytes("proxied over an authenticated relay mux stream");
        device.Enqueue(Packets.Tcp(Packets.Client, clientPort, fakeAddress, 443, TcpFlags.Psh | TcpFlags.Ack, clientNext, serverNext, request));
        byte[] echoed = await TestWire.ReadTcpPayloadAsync(device, 443, clientPort, request.Length);
        Assert.Equal(request, echoed);
        await TestWait.UntilAsync(
            () =>
            {
                TunDataPlaneSnapshot current = plane.GetSnapshot();
                return current.TcpTerminator.BytesClientToUpstream == request.Length
                    && current.TcpTerminator.BytesUpstreamToClient == request.Length;
            },
            "the terminator byte counters for the relayed payload");

        TunDataPlaneSnapshot state = plane.GetSnapshot();
        Assert.Equal(1, state.TcpFlow.Handled);
        Assert.Equal(1, state.TcpFlow.ProxyAttempts);
        Assert.Equal(1, state.TcpFlow.ProxyConnected);
        Assert.Equal(0, state.TcpFlow.ProxyFailed);
        Assert.Equal(0, state.TcpFlow.ProxyUnavailable);
        Assert.Equal(0, state.TcpFlow.DirectAttempts);
        Assert.Equal(0, state.TcpFlow.DirectConnected);
        Assert.Equal(0, state.TcpFlow.PolicyRejected);
        Assert.Equal(1, state.TcpTerminator.AcceptedConnections);
        Assert.Equal(0, state.TcpTerminator.HandlerExceptions);
        Assert.Equal(0, state.TcpTerminator.RelayErrors);
        Assert.Equal(0, state.Pipeline.Dropped);
        Assert.Equal(1, state.Pipeline.DnsIntercepted);
        Assert.Equal(1, state.Pipeline.DnsReplied);
        Assert.Equal(0, state.RunFailures);
        Assert.False(plane.Completion.IsCompleted);

        device.Close();
        await plane.Completion.WithTimeout(what: "relay data plane completion");
        await plane.DisposeAsync();
        await TestWait.UntilAsync(() => relay.ActiveHandlers == 0, "the relay mux handler to observe the closed stream after client shutdown");
        state = plane.GetSnapshot();
        Assert.True(state.Completed);
        Assert.True(state.Disposed);
        Assert.True(device.Disposed);
        Assert.Equal(0, state.CleanupFailures);
        Assert.Equal(0, state.RunFailures);
    }

    [Fact]
    public async Task ProxyTcp_WhenRelayHandshakeTimesOut_FailsClosed_AndNeverFallsBackToDirect()
    {
        const int clientPort = 40200;
        byte[] psk = RelayTestData.NewPsk();
        await using var silentRelay = new LoopbackRelay(psk, silent: true);
        var device = new FakeTunDevice();
        var direct = new RecordingDirectTcpConnector((_, _) => ValueTask.FromResult<Stream>(new MemoryStream()));
        RuleEngine engine = CompileRules(
            "GROUP proxy type=manual nodes=node-a selected=node-a\n" +
            "RULE MATCH,PROXY(proxy)");
        await using var plane = new TunDataPlane(new TunDataPlaneOptions
        {
            Device = device,
            RuleEngine = engine,
            DirectTcpConnector = direct,
            RelayClientFactory = ct => RelayStreamClient.ConnectAsync(
                silentRelay.EndPoint, psk,
                options: new RelayStreamClientOptions
                {
                    HandshakeInitialTimeout = TimeSpan.FromMilliseconds(100),
                    HandshakeMaxTimeout = TimeSpan.FromMilliseconds(200),
                    HandshakeTimeout = TimeSpan.FromMilliseconds(1200),
                },
                ct: ct),
            EnableDirectUdpTransport = false,
        });
        await plane.StartAsync();

        await TestWire.CompleteHandshakeAsync(device, clientPort, Packets.Server, 443);
        await TestWait.UntilAsync(
            () => plane.GetSnapshot().TcpFlow.ProxyFailed == 1 && plane.GetSnapshot().TcpTerminator.HandlerExceptions == 1,
            "the timed-out relay handshake to close only this flow");

        TunDataPlaneSnapshot state = plane.GetSnapshot();
        Assert.Equal(1, state.TcpFlow.ProxyAttempts);
        Assert.Equal(0, state.TcpFlow.ProxyConnected);
        Assert.Equal(1, state.TcpFlow.ProxyFailed);
        Assert.Equal(0, state.TcpFlow.ProxyUnavailable);
        Assert.Equal(0, state.TcpFlow.DirectAttempts);
        Assert.Equal(0, state.TcpFlow.DirectConnected);
        Assert.Empty(direct.Calls);
        Assert.True(silentRelay.HandshakeAttempts >= 1);
        Assert.False(plane.Completion.IsCompleted);
        Assert.False(device.Disposed);
        Assert.Equal(0, state.RunFailures);

        await plane.DisposeAsync();
        state = plane.GetSnapshot();
        Assert.True(state.Completed);
        Assert.True(device.Disposed);
        Assert.Equal(1, direct.DisposeCalls);
        Assert.Equal(0, state.CleanupFailures);
    }
}
