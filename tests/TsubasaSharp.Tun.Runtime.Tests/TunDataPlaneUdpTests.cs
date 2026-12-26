using System.Text;
using TsubasaSharp.Rules;

namespace TsubasaSharp.Tun.Runtime.Tests;

public sealed class TunDataPlaneUdpTests
{
    private static RuleEngine CompileRules(string source)
    {
        RuleCompileResult result = RuleEngine.Compile(source);
        Assert.True(result.Success, "Rule compile failed: " + string.Join(" | ", result.Diagnostics.Select(static d => d.ToString())));
        return result.Engine!;
    }

    [Fact]
    public async Task DirectUdpDatagramTransport_RealLoopbackEcho_RoutesByLocalPort_AndEnforcesBounds()
    {
        await using LoopbackUdpEchoServer echo = new();
        int protectCalls = 0;
        var protector = new DelegateSocketProtector(socket =>
        {
            Assert.NotNull(socket);
            Interlocked.Increment(ref protectCalls);
        });
        var transport = new DirectUdpDatagramTransport(new DirectUdpTransportOptions { MaxSessions = 2, MaxPendingDatagrams = 8 }, protector);
        var remote = new DatagramEndpoint(TsubasaSharp.Client.Net.IpAddress.Parse("127.0.0.1"), echo.Port);
        byte[] payload = Encoding.UTF8.GetBytes("udp echo payload");

        await transport.SendAsync(40001, remote, payload);
        using (var firstTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            UpstreamDatagram? first = await transport.ReceiveAsync(firstTimeout.Token);
            Assert.True(first.HasValue, "Expected the loopback echo reply for local port 40001");
            UpstreamDatagram received = first.GetValueOrDefault();
            Assert.Equal(40001, received.LocalPort);
            Assert.Equal(remote, received.Remote);
            Assert.Equal(DatagramStatus.Data, received.Status);
            Assert.Equal(payload, received.Payload.ToArray());
        }
        DirectUdpTransportSnapshot afterFirst = transport.GetSnapshot();
        Assert.Equal(1, afterFirst.ActiveSessions);
        Assert.Equal(1, afterFirst.PeakSessions);
        Assert.Equal(1, afterFirst.SessionsCreated);
        Assert.Equal(1, afterFirst.SendSuccesses);
        Assert.Equal(payload.Length, afterFirst.SendBytes);
        Assert.Equal(1, afterFirst.ReceiveDatagrams);
        Assert.Equal(payload.Length, afterFirst.ReceiveBytes);
        Assert.True(echo.Received >= 1);
        Assert.Equal(1, Volatile.Read(ref protectCalls));

        await transport.SendAsync(40002, remote, payload);
        using (var secondTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            UpstreamDatagram? second = await transport.ReceiveAsync(secondTimeout.Token);
            Assert.True(second.HasValue, "Expected the loopback echo reply for local port 40002");
            Assert.Equal(40002, second.GetValueOrDefault().LocalPort);
            Assert.Equal(payload, second.GetValueOrDefault().Payload.ToArray());
        }
        DirectUdpTransportSnapshot afterSecond = transport.GetSnapshot();
        Assert.Equal(2, afterSecond.ActiveSessions);
        Assert.Equal(2, afterSecond.PeakSessions);
        Assert.Equal(2, afterSecond.SessionsCreated);
        Assert.Equal(2, afterSecond.SendSuccesses);
        Assert.Equal(2, Volatile.Read(ref protectCalls));

        InvalidOperationException limit = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await transport.SendAsync(40003, remote, payload));
        Assert.Contains("limit", limit.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, transport.GetSnapshot().ActiveSessions);
        Assert.Equal(1, transport.GetSnapshot().SessionsRejected);
        Assert.Equal(0, transport.GetSnapshot().SessionsCreated - 2);

        var conflictingRemote = new DatagramEndpoint(remote.Address, remote.Port == 9 ? 10 : 9);
        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await transport.SendAsync(40002, conflictingRemote, payload));
        DirectUdpTransportSnapshot bounded = transport.GetSnapshot();
        Assert.Equal(2, bounded.ActiveSessions);
        Assert.Equal(2, bounded.SendFailures);
        Assert.Equal(2, bounded.SendSuccesses);

        await transport.DisposeAsync();
        await transport.DisposeAsync();
        DirectUdpTransportSnapshot closed = transport.GetSnapshot();
        Assert.Equal(0, closed.ActiveSessions);
        Assert.Equal(closed.SessionsCreated, closed.SessionsClosed);
        Assert.Equal(0, closed.CleanupFailures);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await transport.SendAsync(40001, remote, payload));
        Assert.Null(await transport.ReceiveAsync());
    }

    [Fact]
    public async Task DirectUdpTransport_ProtectorFailure_AbortsSessionCreation_AndIsCounted()
    {
        var protector = new DelegateSocketProtector(_ => throw new InvalidOperationException("protect failure for test"));
        var transport = new DirectUdpDatagramTransport(protector: protector);
        var remote = new DatagramEndpoint(TsubasaSharp.Client.Net.IpAddress.Parse("127.0.0.1"), 9);

        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await transport.SendAsync(40001, remote, new byte[] { 1, 2, 3 }));
        DirectUdpTransportSnapshot state = transport.GetSnapshot();
        Assert.Equal(0, state.ActiveSessions);
        Assert.Equal(0, state.SessionsCreated);
        Assert.Equal(0, state.SessionsClosed);
        Assert.Equal(1, state.SendFailures);
        Assert.Equal(0, state.SendSuccesses);
        await transport.DisposeAsync();
        Assert.Equal(0, transport.GetSnapshot().CleanupFailures);
    }

    [Fact]
    public async Task UdpNat_ExpiryAndCapacityEviction_ReleaseDirectSocketsAndReuseCapacity()
    {
        await using LoopbackUdpEchoServer echo = new();
        var clock = new FakeClock();
        var transport = new DirectUdpDatagramTransport(new DirectUdpTransportOptions { MaxSessions = 2, MaxPendingDatagrams = 8 });
        await using var nat = new UdpNat(new UdpNatOptions
        {
            MaxSessions = 2,
            IdleTimeout = TimeSpan.FromSeconds(10),
            FirstLocalPort = 40000,
            LastLocalPort = 40016,
        }, new NullPacketWriter(), transport, clock: clock);
        IpAddress remoteAddress = IpAddress.Parse("127.0.0.1");
        var remote = new DatagramEndpoint(remoteAddress, echo.Port);
        IpAddress clientAddress = IpAddress.Parse("192.0.2.10");
        FlowKey Flow(int sourcePort) => new(AddressFamily.InterNetwork, IpProtocol.Udp, clientAddress, sourcePort, remoteAddress, remote.Port);
        FlowKey a = Flow(41000), b = Flow(41001), c = Flow(41002), d = Flow(41003), e = Flow(41004);

        Assert.Equal(UdpNatSendStatus.Sent, await nat.SendAsync(a, FlowAction.Direct, "a"u8.ToArray()));
        Assert.Equal(UdpNatSendStatus.Sent, await nat.SendAsync(b, FlowAction.Direct, "b"u8.ToArray()));
        Assert.Equal(2, transport.GetSnapshot().ActiveSessions);

        // Idle expiry must close both direct sockets or the transport cap permanently rejects every new flow.
        clock.AdvanceMs(10_001);
        Assert.Equal(2, nat.SweepExpired());
        Assert.Equal(0, transport.GetSnapshot().ActiveSessions);
        Assert.Equal(2, transport.GetSnapshot().SessionsClosed);
        Assert.Equal(UdpNatSendStatus.Sent, await nat.SendAsync(c, FlowAction.Direct, "c"u8.ToArray()));
        Assert.Equal(1, transport.GetSnapshot().ActiveSessions);
        Assert.Equal(UdpNatSendStatus.Sent, await nat.SendAsync(d, FlowAction.Direct, "d"u8.ToArray()));
        Assert.Equal(2, transport.GetSnapshot().ActiveSessions);

        // At the NAT cap the LRU victim's socket is released before the replacement flow binds.
        clock.AdvanceMs(1);
        Assert.Equal(UdpNatSendStatus.Sent, await nat.SendAsync(e, FlowAction.Direct, "e"u8.ToArray()));
        Assert.Equal(1, nat.GetSnapshot().SessionsEvictedCapacity);
        Assert.Equal(2, nat.GetSnapshot().ActiveSessions);
        Assert.Equal(2, transport.GetSnapshot().ActiveSessions);
        Assert.Equal(0, transport.GetSnapshot().SessionsRejected);
        Assert.Equal(0, transport.GetSnapshot().SendFailures);
    }

    [Fact]
    public async Task Pipeline_UdpDirect_RoutesReplyBackThroughNat()
    {
        byte[] request = Encoding.UTF8.GetBytes("direct udp request");
        byte[] response = Encoding.UTF8.GetBytes("direct udp response");
        var device = new FakeTunDevice();
        var upstream = new FakeDatagramTransport();
        RuleEngine engine = CompileRules("RULE IP-CIDR,192.0.2.0/24,DIRECT,no-resolve\nRULE MATCH,REJECT");
        await using var plane = new TunDataPlane(new TunDataPlaneOptions
        {
            Device = device,
            RuleEngine = engine,
            DirectUdpTransport = upstream,
            EnableDirectUdpTransport = false,
            EnableDirectTcp = false,
        });
        await plane.StartAsync();

        device.Enqueue(Packets.Udp(Packets.Client, 50000, Packets.PublicV4, 9000, request));
        await TestWait.UntilAsync(() => upstream.SentCount == 1, "the UDP NAT to forward the direct datagram");
        SentDatagram sent = Assert.Single(upstream.Sent);
        Assert.Equal(9000, sent.Remote.Port);
        Assert.Equal(Packets.PublicV4, sent.Remote.Address);
        Assert.Equal(request, sent.Payload);
        Assert.InRange(sent.LocalPort, 1, 65535);

        upstream.PushData(sent.LocalPort, sent.Remote, response);
        UdpObservation reply = await TestWire.ReadUdpAsync(device, o => o.Udp.SourcePort == 9000 && o.Udp.DestinationPort == 50000);
        Assert.Equal(response, reply.Payload);
        await TestWait.UntilAsync(() => plane.GetSnapshot().Pipeline.UdpForwarded >= 1, "the direct UDP forward counter");
        TunDataPlaneSnapshot state = plane.GetSnapshot();
        Assert.Equal(0, state.Pipeline.Dropped);
        Assert.Equal(0, state.Pipeline.NoTransport);
        Assert.Equal(0, state.Pipeline.RouteRejected);
        Assert.Equal(0, state.TcpFlow.Handled);
        Assert.Equal(0, state.RunFailures);

        device.Close();
        await plane.Completion.WithTimeout(what: "UDP direct data plane completion");
        await plane.DisposeAsync();
        state = plane.GetSnapshot();
        Assert.True(state.Completed);
        Assert.True(device.Disposed);
        Assert.True(upstream.Disposed);
        Assert.Equal(0, state.CleanupFailures);
    }

    [Fact]
    public async Task Pipeline_UdpProxy_WithoutProxyTransport_FailsClosed_AndNeverUsesDirect()
    {
        byte[] request = Encoding.UTF8.GetBytes("proxy udp request");
        var device = new FakeTunDevice();
        var direct = new FakeDatagramTransport();
        RuleEngine engine = CompileRules(
            "GROUP proxy type=manual nodes=node-a selected=node-a\n" +
            "RULE IP-CIDR,192.0.2.0/24,PROXY(proxy),no-resolve\n" +
            "RULE MATCH,REJECT");
        await using var plane = new TunDataPlane(new TunDataPlaneOptions
        {
            Device = device,
            RuleEngine = engine,
            DirectUdpTransport = direct,
            ProxyUdpTransport = null,
            EnableDirectUdpTransport = false,
            EnableDirectTcp = false,
        });
        await plane.StartAsync();

        device.Enqueue(Packets.Udp(Packets.Client, 50001, Packets.PublicV4, 9001, request));
        await TestWait.UntilAsync(() => plane.GetSnapshot().Pipeline.NoTransport >= 1, "the missing proxy UDP transport to be counted");
        Assert.Empty(direct.Sent);
        TunDataPlaneSnapshot state = plane.GetSnapshot();
        Assert.Equal(1, state.Pipeline.NoTransport);
        Assert.Equal(0, state.Pipeline.UdpForwarded);
        Assert.True(state.Pipeline.Dropped >= 1);
        Assert.Equal(0, state.Pipeline.TransportFailed);
        Assert.False(plane.Completion.IsCompleted);

        device.Close();
        await plane.Completion.WithTimeout(what: "UDP proxy fail-closed completion");
        await plane.DisposeAsync();
        state = plane.GetSnapshot();
        Assert.True(state.Completed);
        Assert.True(direct.Disposed);
        Assert.Empty(direct.Sent);
        Assert.Equal(0, state.CleanupFailures);
    }

    [Fact]
    public async Task Pipeline_UdpDirect_TransportSendFailure_IsCounted_AndPlaneContinues()
    {
        byte[] request = Encoding.UTF8.GetBytes("udp send fails once");
        byte[] secondRequest = Encoding.UTF8.GetBytes("udp send recovers");
        var device = new FakeTunDevice();
        var upstream = new FakeDatagramTransport { SendException = new IOException("simulated upstream send failure") };
        RuleEngine engine = CompileRules("RULE IP-CIDR,192.0.2.0/24,DIRECT,no-resolve\nRULE MATCH,REJECT");
        await using var plane = new TunDataPlane(new TunDataPlaneOptions
        {
            Device = device,
            RuleEngine = engine,
            DirectUdpTransport = upstream,
            EnableDirectUdpTransport = false,
            EnableDirectTcp = false,
        });
        await plane.StartAsync();

        device.Enqueue(Packets.Udp(Packets.Client, 50002, Packets.PublicV4, 9002, request));
        await TestWait.UntilAsync(() => plane.GetSnapshot().Pipeline.TransportFailed >= 1, "the upstream send failure to be counted");
        TunDataPlaneSnapshot state = plane.GetSnapshot();
        Assert.True(state.Pipeline.Dropped >= 1);
        Assert.Equal(0, state.Pipeline.UdpForwarded);
        Assert.False(plane.Completion.IsCompleted);
        Assert.False(device.Disposed);
        Assert.Equal(0, state.RunFailures);
        Assert.Empty(upstream.Sent);

        // The plane keeps running: a later datagram succeeds once the transport recovers.
        upstream.SendException = null;
        device.Enqueue(Packets.Udp(Packets.Client, 50002, Packets.PublicV4, 9002, secondRequest));
        await TestWait.UntilAsync(() => upstream.SentCount == 1, "the datagram retry after the transport recovers");
        SentDatagram sent = Assert.Single(upstream.Sent);
        Assert.Equal(secondRequest, sent.Payload);
        upstream.PushData(sent.LocalPort, sent.Remote, secondRequest);
        UdpObservation reply = await TestWire.ReadUdpAsync(device, o => o.Udp.SourcePort == 9002 && o.Udp.DestinationPort == 50002);
        Assert.Equal(secondRequest, reply.Payload);

        device.Close();
        await plane.Completion.WithTimeout(what: "UDP send-failure plane completion");
        await plane.DisposeAsync();
        state = plane.GetSnapshot();
        Assert.Equal(0, state.RunFailures);
        Assert.Equal(0, state.CleanupFailures);
        Assert.True(state.Completed);
        Assert.True(upstream.Disposed);
    }
}
