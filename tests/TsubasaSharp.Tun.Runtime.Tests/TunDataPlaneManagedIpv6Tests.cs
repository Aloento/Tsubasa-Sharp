using System.Buffers.Binary;
using System.Net;
using System.Text;
using TsubasaSharp.Client.Relay;
using TsubasaSharp.Dns;
using TsubasaSharp.Rules;
using TsubasaSharp.Routing;

namespace TsubasaSharp.Tun.Runtime.Tests;

public sealed class TunDataPlaneManagedIpv6Tests
{
    private static readonly IpAddress V6Server = IpAddress.Parse("2001:db8::10");
    private static readonly IpAddress V6Client = IpAddress.Parse("fd00::2");
    private static readonly IpAddress V6Dns = IpAddress.Parse("2606:4700:4700::1111");

    private static RuleEngine CompileRules(string source)
    {
        RuleCompileResult compiled = RuleEngine.Compile(source);
        Assert.True(compiled.Success, "Rule compile failed: " + string.Join(" | ", compiled.Diagnostics.Select(static d => d.ToString())));
        Assert.Empty(compiled.Diagnostics);
        return compiled.Engine!;
    }

    private static async Task<(uint ClientNext, uint ServerNext)> CompleteIpv6HandshakeAsync(
        FakeTunDevice device, int clientPort, int destinationPort)
    {
        device.Enqueue(IpPacketWriter.BuildTcp(IpVersion.IPv6, V6Client, clientPort, V6Server, destinationPort, 1000, 0, TcpFlags.Syn));
        TcpObservation synAck = await TestWire.ReadTcpAsync(device, observation =>
            observation.Ip.Version == IpVersion.IPv6
            && observation.Tcp.SourcePort == destinationPort
            && observation.Tcp.DestinationPort == clientPort
            && (observation.Tcp.Flags & (TcpFlags.Syn | TcpFlags.Ack)) == (TcpFlags.Syn | TcpFlags.Ack));
        Assert.Equal(1001u, synAck.Tcp.AcknowledgmentNumber);
        uint clientNext = 1001;
        uint serverNext = synAck.Tcp.SequenceNumber + 1;
        device.Enqueue(IpPacketWriter.BuildTcp(IpVersion.IPv6, V6Client, clientPort, V6Server, destinationPort,
            clientNext, serverNext, TcpFlags.Ack));
        return (clientNext, serverNext);
    }

    [Fact]
    public async Task ManagedTcp_Ipv6RoundTrip_WhenIpv6Allowed()
    {
        const int clientPort = 44000;
        const int destinationPort = 8443;
        byte[] request = Encoding.UTF8.GetBytes("managed ipv6");
        var device = new FakeTunDevice();
        await using LoopbackTcpEchoServer echo = new();
        var protector = new DelegateSocketProtector(static _ => { });
        var connector = new RedirectingDirectTcpConnector(new ProtectedDirectTcpConnector(protector), echo.Port);
        RuleEngine engine = CompileRules("RULE IP-CIDR6,2001:db8::/32,DIRECT,no-resolve\nRULE MATCH,REJECT");
        var options = new TunDataPlaneOptions
        {
            Device = device,
            RuleEngine = engine,
            DirectTcpConnector = connector,
            EnableDirectUdpTransport = false,
            PipelineOptions = new TunPipelineOptions { AllowIpv6 = true },
        };
        await using var plane = new TunDataPlane(options);
        await plane.StartAsync();

        (uint clientNext, uint serverNext) = await CompleteIpv6HandshakeAsync(device, clientPort, destinationPort);
        await TestWait.UntilAsync(() => plane.TcpHandler.Counters.GetSnapshot().DirectConnected == 1, "the IPv6 managed flow to reach the direct connector");
        Assert.Equal(new IPEndPoint(IPAddress.Parse("2001:db8::10"), destinationPort), Assert.Single(connector.Requested));

        device.Enqueue(IpPacketWriter.BuildTcp(IpVersion.IPv6, V6Client, clientPort, V6Server, destinationPort,
            clientNext, serverNext, TcpFlags.Psh | TcpFlags.Ack, payload: request));
        byte[] echoed = await TestWire.ReadTcpPayloadAsync(device, destinationPort, clientPort, request.Length, timeoutMs: 3000);
        Assert.Equal(request, echoed);

        TunDataPlaneSnapshot state = plane.GetSnapshot();
        Assert.Equal(1, state.TcpFlow.DirectConnected);
        Assert.Equal(0, state.TcpFlow.InvalidFlows);
        Assert.Equal(0, state.Pipeline.Ipv6Disabled);
        Assert.Equal(0, state.RunFailures);

        device.Close();
        await plane.Completion.WithTimeout(what: "managed IPv6 data plane completion");
        Assert.Equal(0, plane.GetSnapshot().CleanupFailures);
    }

    [Fact]
    public async Task ManagedTcp_Ipv6Proxy_ThroughRealRelayClient_ForwardsByDestinationLiteral()
    {
        const int clientPort = 44100;
        const int destinationPort = 8443;
        byte[] request = Encoding.UTF8.GetBytes("ipv6 through an authenticated relay");
        byte[] psk = RelayTestData.NewPsk();
        await using var relay = new LoopbackRelay(psk);
        var device = new FakeTunDevice();
        RuleEngine engine = CompileRules(
            "GROUP proxy type=manual nodes=node-a selected=node-a\n" +
            "RULE MATCH,PROXY(proxy)");
        await using var plane = new TunDataPlane(new TunDataPlaneOptions
        {
            Device = device,
            RuleEngine = engine,
            RelayClientFactory = ct => RelayStreamClient.ConnectAsync(
                relay.EndPoint, psk,
                options: new RelayStreamClientOptions { HandshakeTimeout = TimeSpan.FromSeconds(10) },
                ct: ct),
            EnableDirectUdpTransport = false,
            PipelineOptions = new TunPipelineOptions { AllowIpv6 = true },
        });
        await plane.StartAsync();

        (uint clientNext, uint serverNext) = await CompleteIpv6HandshakeAsync(device, clientPort, destinationPort);
        await TestWait.UntilAsync(() => plane.GetSnapshot().TcpFlow.ProxyConnected == 1, "the IPv6 relay TCP stream to open");
        await TestWait.UntilAsync(() => relay.AcceptedTargets.Contains(("2001:db8::10", destinationPort)), "the relay to accept the IPv6 destination literal");
        Assert.Contains(("2001:db8::10", destinationPort), relay.AcceptedTargets);

        device.Enqueue(IpPacketWriter.BuildTcp(IpVersion.IPv6, V6Client, clientPort, V6Server, destinationPort,
            clientNext, serverNext, TcpFlags.Psh | TcpFlags.Ack, payload: request));
        byte[] echoed = await TestWire.ReadTcpPayloadAsync(device, destinationPort, clientPort, request.Length, timeoutMs: 3000);
        Assert.Equal(request, echoed);

        TunDataPlaneSnapshot state = plane.GetSnapshot();
        Assert.Equal(1, state.TcpFlow.ProxyConnected);
        Assert.Equal(0, state.TcpFlow.DirectAttempts);
        Assert.Equal(0, state.Pipeline.Ipv6Disabled);
        Assert.Equal(0, state.TcpTerminator.HandlerExceptions);
        Assert.Equal(0, state.RunFailures);

        device.Close();
        await plane.Completion.WithTimeout(what: "managed IPv6 proxy data plane completion");
        await plane.DisposeAsync();
        Assert.Equal(0, plane.GetSnapshot().CleanupFailures);
    }

    [Fact]
    public async Task RealAddressIpv6Dns_ThroughProxyTcpTransport_ReturnsAaaaThroughIpv6Pipeline()
    {
        const string name = "ipv6.example.test";
        const int clientPort = 53500;
        IPAddress answerAddress = IPAddress.Parse("2001:db8::99");
        DnsMessage query = DnsMessage.CreateQuery(name, DnsType.AAAA, id: 0x4242);
        byte[] queryBytes = DnsCodec.Serialize(query);
        byte[] responseBytes = DnsCodec.Serialize(DnsMessage.CreateResponse(
            query, DnsRCode.NoError, [DnsResourceRecord.Aaaa(name, 60, answerAddress)]));
        byte[] framed = new byte[2 + responseBytes.Length];
        BinaryPrimitives.WriteUInt16BigEndian(framed, (ushort)responseBytes.Length);
        responseBytes.CopyTo(framed, 2);

        IPEndPoint? observedServer = null;
        int calls = 0;
        var transport = new TcpDnsTransport(new TcpDnsTransportOptions
        {
            Server = new IPEndPoint(IPAddress.Parse("2606:4700:4700::1111"), 53),
            Tier = DnsTransportTier.Proxy,
            Name = "relay-tcp-dns",
            Timeout = TimeSpan.FromSeconds(2),
            MaxAttempts = 1,
        }, (endpoint, _) =>
        {
            observedServer = endpoint;
            Interlocked.Increment(ref calls);
            return ValueTask.FromResult<Stream>(new FixedResponseStream(framed));
        });
        var resolver = new DnsResolver(new DnsResolverOptions
        {
            FakeIpEnabled = false,
            Ipv6Enabled = true,
            DefaultPolicyAction = DnsPolicyAction.Proxy,
            ProxyTransports = [transport],
            MaxQueryLogEntries = 0,
        });
        RuleEngine engine = CompileRules(
            "GROUP proxy type=manual nodes=node-a selected=node-a\n" +
            "RULE MATCH,PROXY(proxy)");
        var device = new FakeTunDevice();
        await using var plane = new TunDataPlane(new TunDataPlaneOptions
        {
            Device = device,
            RuleEngine = engine,
            DnsResolver = resolver,
            EnableDirectUdpTransport = false,
            PipelineOptions = new TunPipelineOptions { AllowIpv6 = true },
        });
        await plane.StartAsync();

        device.Enqueue(IpPacketWriter.BuildUdp(IpVersion.IPv6, V6Client, clientPort, V6Dns, 53, queryBytes));
        UdpObservation reply = await TestWire.ReadUdpAsync(device, observation =>
            observation.Ip.Version == IpVersion.IPv6
            && observation.Udp.SourcePort == 53
            && observation.Udp.DestinationPort == clientPort);
        DnsMessage answer = DnsCodec.Parse(reply.Payload);
        Assert.True(answer.IsResponse);
        Assert.Equal(DnsRCode.NoError, answer.RCode);
        Assert.Equal(answerAddress, Assert.Single(answer.GetAddresses(DnsType.AAAA)));
        Assert.Equal(1, calls);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("2606:4700:4700::1111"), 53), observedServer);

        await TestWait.UntilAsync(
            () => plane.GetSnapshot().Pipeline.DnsIntercepted == 1 && plane.GetSnapshot().Pipeline.DnsReplied == 1,
            "the IPv6 DNS interceptor and reply counters");
        TunDataPlaneSnapshot state = plane.GetSnapshot();
        Assert.Equal(0, state.Pipeline.Ipv6Disabled);
        Assert.Equal(0, state.Pipeline.DnsFailed);
        Assert.Equal(0, state.Pipeline.Dropped);
        Assert.Equal(0, state.RunFailures);

        device.Close();
        await plane.Completion.WithTimeout(what: "IPv6 DNS data plane completion");
        Assert.Equal(0, plane.GetSnapshot().CleanupFailures);
    }

    [Fact]
    public async Task ManagedUdp_Ipv6Proxy_ForwardsDestinationLiteralThroughInjectedTransport()
    {
        const int clientPort = 44200;
        const int destinationPort = 5353;
        IpAddress v6Destination = IpAddress.Parse("2001:db8::20");
        byte[] request = Encoding.UTF8.GetBytes("ipv6 udp through a proxy transport");
        var proxyUdp = new FakeDatagramTransport();
        int echoed = 0;
        proxyUdp.OnSend = (sender, sent) =>
        {
            Interlocked.Increment(ref echoed);
            sender.PushData(sent.LocalPort, sent.Remote, sent.Payload);
        };
        var device = new FakeTunDevice();
        RuleEngine engine = CompileRules(
            "GROUP proxy type=manual nodes=node-a selected=node-a\n" +
            "RULE MATCH,PROXY(proxy)");
        await using var plane = new TunDataPlane(new TunDataPlaneOptions
        {
            Device = device,
            RuleEngine = engine,
            ProxyUdpTransport = proxyUdp,
            EnableDirectTcp = false,
            EnableDirectUdpTransport = false,
            PipelineOptions = new TunPipelineOptions { AllowIpv6 = true },
        });
        await plane.StartAsync();

        device.Enqueue(IpPacketWriter.BuildUdp(IpVersion.IPv6, V6Client, clientPort, v6Destination, destinationPort, request));
        UdpObservation reply = await TestWire.ReadUdpAsync(device, observation =>
            observation.Ip.Version == IpVersion.IPv6
            && observation.Udp.SourcePort == destinationPort
            && observation.Udp.DestinationPort == clientPort);
        Assert.Equal(request, reply.Payload);
        Assert.Equal(v6Destination, reply.Ip.Source);
        Assert.Equal(V6Client, reply.Ip.Destination);
        SentDatagram sent = Assert.Single(proxyUdp.Sent);
        Assert.Equal(v6Destination, sent.Remote.Address);
        Assert.Equal(destinationPort, sent.Remote.Port);
        Assert.Equal(request, sent.Payload);
        Assert.Equal(1, echoed);

        await TestWait.UntilAsync(() => plane.GetSnapshot().Pipeline.UdpForwarded >= 1, "the IPv6 proxy UDP forwarded counter");
        TunDataPlaneSnapshot state = plane.GetSnapshot();
        Assert.Equal(0, state.Pipeline.Ipv6Disabled);
        Assert.Equal(0, state.Pipeline.NoTransport);
        Assert.Equal(0, state.Pipeline.Dropped);
        Assert.Equal(0, state.RunFailures);

        device.Close();
        await plane.Completion.WithTimeout(what: "managed IPv6 UDP proxy data plane completion");
        await plane.DisposeAsync();
        Assert.True(proxyUdp.Disposed);
        Assert.Equal(0, plane.GetSnapshot().CleanupFailures);
    }

    private sealed class FixedResponseStream(byte[] response) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int count = Math.Min(buffer.Length, response.Length - _position);
            response.AsSpan(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(buffer.Span));

        public override void Write(byte[] buffer, int offset, int count)
        {
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
