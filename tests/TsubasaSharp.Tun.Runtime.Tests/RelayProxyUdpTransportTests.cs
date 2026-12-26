using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using TsubasaSharp.Carrier;
using TsubasaSharp.Client.Relay;
using TsubasaSharp.Crypto;
using TsubasaSharp.Protocol;
using TsubasaSharp.Rules;
using TsubasaSharp.Streams;

namespace TsubasaSharp.Tun.Runtime.Tests;

public sealed class RelayProxyUdpTransportTests
{
    private static readonly byte[] Psk = RelayTestData.NewPsk();

    private static DatagramEndpoint Loopback(int port) =>
        new(TsubasaSharp.Client.Net.IpAddress.Parse("127.0.0.1"), port);

    private static RuleEngine CompileRules(string source)
    {
        RuleCompileResult result = RuleEngine.Compile(source);
        Assert.True(result.Success, "Rule compile failed: " + string.Join(" | ", result.Diagnostics.Select(static d => d.ToString())));
        return result.Engine!;
    }

    private static async Task<UpstreamDatagram> ReceiveTestAsync(RelayProxyUdpTransport transport, int timeoutMs = 5000)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(timeoutMs));
        UpstreamDatagram? datagram = await transport.ReceiveAsync(timeout.Token);
        Assert.True(datagram.HasValue, "Expected a relay UDP reply within the timeout");
        return datagram.GetValueOrDefault();
    }

    [Fact]
    public async Task RelayProxyUdpTransport_EchoesThroughAuthenticatedRelay_ReusesFlowPerLocalPort_AndReleasesOnDispose()
    {
        await using LoopbackUdpEchoServer echo = new();
        await using var relay = new UdpTestRelay();
        RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, Psk);
        var transport = new RelayProxyUdpTransport(client, new RelayProxyUdpTransportOptions { OpenTimeout = TimeSpan.FromSeconds(5) });
        DatagramEndpoint remote = Loopback(echo.Port);

        await transport.SendAsync(41001, remote, Encoding.UTF8.GetBytes("alpha"));
        UpstreamDatagram first = await ReceiveTestAsync(transport);
        Assert.Equal(41001, first.LocalPort);
        Assert.Equal(remote, first.Remote);
        Assert.Equal(DatagramStatus.Data, first.Status);
        Assert.Equal("alpha", Encoding.UTF8.GetString(first.Payload.Span));
        Assert.Equal(1, echo.Received);

        await transport.SendAsync(41001, remote, Encoding.UTF8.GetBytes("beta"));
        UpstreamDatagram second = await ReceiveTestAsync(transport);
        Assert.Equal(41001, second.LocalPort);
        Assert.Equal("beta", Encoding.UTF8.GetString(second.Payload.Span));
        RelayProxyUdpTransportSnapshot reused = transport.GetSnapshot();
        Assert.Equal(1, reused.ActiveFlows);
        Assert.Equal(1, reused.FlowsOpened);
        Assert.Equal(2, reused.SendSuccesses);
        Assert.Equal(1, relay.UdpSnapshot.FlowsOpened);

        await transport.SendAsync(41002, remote, Encoding.UTF8.GetBytes("gamma"));
        UpstreamDatagram third = await ReceiveTestAsync(transport);
        Assert.Equal(41002, third.LocalPort);
        Assert.Equal(remote, third.Remote);
        Assert.Equal("gamma", Encoding.UTF8.GetString(third.Payload.Span));
        Assert.Equal(3, echo.Received);
        await TestWait.UntilAsync(() => relay.UdpSnapshot.DatagramsToClient >= 3, "the relay to count all three UDP replies");

        RelayProxyUdpTransportSnapshot busy = transport.GetSnapshot();
        Assert.Equal(2, busy.ActiveFlows);
        Assert.Equal(2, busy.PeakFlows);
        Assert.Equal(2, busy.FlowsOpened);
        Assert.Equal(0, busy.FlowsClosed);
        Assert.Equal(0, busy.OpenFailures);
        Assert.Equal(0, busy.FlowsRejected);
        Assert.Equal(3, busy.SendRequests);
        Assert.Equal(3, busy.SendSuccesses);
        Assert.Equal(0, busy.SendFailures);
        Assert.Equal(3, busy.ReceiveDatagrams);
        Assert.Equal(5 + 4 + 5, busy.ReceiveBytes);
        Assert.Equal(0, busy.ReceiveDropped);
        Assert.Equal(0, busy.ReceiveErrors);
        Assert.Equal(0, busy.UnreachableReported);
        Assert.Equal(2, relay.UdpSnapshot.ActiveFlows);
        Assert.Equal(3, relay.UdpSnapshot.DatagramsToClient);

        await transport.DisposeAsync();
        await transport.DisposeAsync();
        RelayProxyUdpTransportSnapshot closed = transport.GetSnapshot();
        Assert.Equal(0, closed.ActiveFlows);
        Assert.Equal(2, closed.FlowsClosed);
        Assert.Null(await transport.ReceiveAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await transport.SendAsync(41001, remote, new byte[] { 1 }));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await client.OpenUdpAsync("127.0.0.1", echo.Port));
        await TestWait.UntilAsync(() => relay.UdpSnapshot.ActiveFlows == 0, "relay UDP flows to close after client disposal");
    }

    [Fact]
    public async Task RelayProxyUdpTransport_IsolatesMultipleTargets_AndHonorsBoundedReceiveQueue()
    {
        await using LoopbackUdpEchoServer echoOne = new();
        await using LoopbackUdpEchoServer echoTwo = new();
        await using var relay = new UdpTestRelay();
        RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, Psk);
        await using var transport = new RelayProxyUdpTransport(client, new RelayProxyUdpTransportOptions { MaxPendingDatagrams = 2, OpenTimeout = TimeSpan.FromSeconds(5) });
        DatagramEndpoint remoteOne = Loopback(echoOne.Port);
        DatagramEndpoint remoteTwo = Loopback(echoTwo.Port);

        await transport.SendAsync(42001, remoteOne, Encoding.UTF8.GetBytes("to-one"));
        await transport.SendAsync(42002, remoteTwo, Encoding.UTF8.GetBytes("to-two"));
        var received = new Dictionary<int, string>();
        for (int i = 0; i < 2; i++)
        {
            UpstreamDatagram reply = await ReceiveTestAsync(transport);
            received.Add(reply.LocalPort, Encoding.UTF8.GetString(reply.Payload.Span));
            Assert.Equal(reply.LocalPort == 42001 ? remoteOne : remoteTwo, reply.Remote);
        }
        Assert.Equal("to-one", received[42001]);
        Assert.Equal("to-two", received[42002]);
        Assert.Equal(1, echoOne.Received);
        Assert.Equal(1, echoTwo.Received);

        await transport.SendAsync(42001, remoteOne, Encoding.UTF8.GetBytes("q1"));
        await transport.SendAsync(42001, remoteOne, Encoding.UTF8.GetBytes("q2"));
        await transport.SendAsync(42001, remoteOne, Encoding.UTF8.GetBytes("q3"));
        await TestWait.UntilAsync(() => transport.GetSnapshot().ReceiveDropped >= 1, "the bounded relay UDP receive queue to drop a reply");
        UpstreamDatagram queuedOne = await ReceiveTestAsync(transport);
        UpstreamDatagram queuedTwo = await ReceiveTestAsync(transport);
        Assert.Equal("q1", Encoding.UTF8.GetString(queuedOne.Payload.Span));
        Assert.Equal("q2", Encoding.UTF8.GetString(queuedTwo.Payload.Span));
        Assert.Equal(42001, queuedOne.LocalPort);

        RelayProxyUdpTransportSnapshot state = transport.GetSnapshot();
        Assert.Equal(2, state.ActiveFlows);
        Assert.Equal(2, state.FlowsOpened);
        Assert.Equal(1, state.ReceiveDropped);
        Assert.Equal(5, state.SendSuccesses);
        Assert.Equal(0, state.ReceiveErrors);
    }

    [Fact]
    public async Task RelayProxyUdpTransport_ReleaseClosesFlowAndRestoresCapacity()
    {
        await using LoopbackUdpEchoServer echo = new();
        await using var relay = new UdpTestRelay();
        RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, Psk);
        var transport = new RelayProxyUdpTransport(client, new RelayProxyUdpTransportOptions { MaxFlows = 2, OpenTimeout = TimeSpan.FromSeconds(5) });
        DatagramEndpoint remote = Loopback(echo.Port);

        await transport.SendAsync(44001, remote, Encoding.UTF8.GetBytes("one"));
        Assert.Equal("one", Encoding.UTF8.GetString((await ReceiveTestAsync(transport)).Payload.Span));
        await transport.SendAsync(44002, remote, Encoding.UTF8.GetBytes("two"));
        Assert.Equal("two", Encoding.UTF8.GetString((await ReceiveTestAsync(transport)).Payload.Span));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await transport.SendAsync(44003, remote, Encoding.UTF8.GetBytes("three")));

        transport.Release(44001);
        await TestWait.UntilAsync(() =>
        {
            RelayProxyUdpTransportSnapshot released = transport.GetSnapshot();
            return released.ActiveFlows == 1 && released.FlowsClosed == 1 && relay.UdpSnapshot.ActiveFlows == 1;
        }, "Release to close the first relay flow");
        transport.Release(44001); // idempotent
        transport.Release(49999); // unknown port is a no-op
        Assert.Equal(1, transport.GetSnapshot().FlowsClosed);

        // The capacity freed by Release must be usable by a new local port without waiting for flow-leak expiry.
        await transport.SendAsync(44003, remote, Encoding.UTF8.GetBytes("three"));
        UpstreamDatagram third = await ReceiveTestAsync(transport);
        Assert.Equal(44003, third.LocalPort);
        Assert.Equal("three", Encoding.UTF8.GetString(third.Payload.Span));
        RelayProxyUdpTransportSnapshot state = transport.GetSnapshot();
        Assert.Equal(2, state.ActiveFlows);
        Assert.Equal(3, state.FlowsOpened);
        Assert.Equal(1, state.FlowsClosed);
        await transport.DisposeAsync();
        await TestWait.UntilAsync(() => relay.UdpSnapshot.ActiveFlows == 0, "relay UDP flows to close after disposal");
    }

    [Fact]
    public async Task RelayProxyUdpTransport_RejectsOversizeInvalidPortsConflictingRemote_AndEnforcesFlowLimit()
    {
        await using LoopbackUdpEchoServer echo = new();
        await using LoopbackUdpEchoServer otherEcho = new();
        await using var relay = new UdpTestRelay();
        RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, Psk);
        await using var transport = new RelayProxyUdpTransport(client, new RelayProxyUdpTransportOptions { MaxFlows = 2, OpenTimeout = TimeSpan.FromSeconds(5) });
        DatagramEndpoint remote = Loopback(echo.Port);
        DatagramEndpoint otherRemote = Loopback(otherEcho.Port);

        await transport.SendAsync(43001, remote, Encoding.UTF8.GetBytes("ok"));
        UpstreamDatagram first = await ReceiveTestAsync(transport);
        Assert.Equal("ok", Encoding.UTF8.GetString(first.Payload.Span));

        await Assert.ThrowsAsync<ArgumentException>(async () => await transport.SendAsync(43999, remote, new byte[RelayDatagramProtocol.MaxDatagramPayload + 1]));
        RelayProxyUdpTransportSnapshot afterOversize = transport.GetSnapshot();
        Assert.Equal(1, afterOversize.ActiveFlows);
        Assert.Equal(1, afterOversize.FlowsOpened);
        Assert.Equal(1, afterOversize.SendFailures);
        Assert.Equal(2, afterOversize.SendRequests);

        await transport.SendAsync(43002, otherRemote, Encoding.UTF8.GetBytes("two"));
        UpstreamDatagram second = await ReceiveTestAsync(transport);
        Assert.Equal(43002, second.LocalPort);
        Assert.Equal(otherRemote, second.Remote);
        Assert.Equal("two", Encoding.UTF8.GetString(second.Payload.Span));

        InvalidOperationException limit = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await transport.SendAsync(43003, remote, Encoding.UTF8.GetBytes("third")));
        Assert.Contains("limit", limit.Message, StringComparison.OrdinalIgnoreCase);
        RelayProxyUdpTransportSnapshot saturated = transport.GetSnapshot();
        Assert.Equal(1, saturated.FlowsRejected);
        Assert.Equal(2, saturated.SendFailures);
        Assert.Equal(2, saturated.ActiveFlows);
        Assert.Equal(2, saturated.FlowsOpened);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await transport.SendAsync(43001, otherRemote, Encoding.UTF8.GetBytes("conflict")));
        Assert.Equal(3, transport.GetSnapshot().SendFailures);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await transport.SendAsync(-1, remote, new byte[] { 1 }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await transport.SendAsync(65536, remote, new byte[] { 1 }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await transport.SendAsync(43001, Loopback(0), new byte[] { 1 }));
        Assert.Equal(3, transport.GetSnapshot().SendFailures);
        Assert.Equal(2, transport.GetSnapshot().ActiveFlows);

        await Assert.ThrowsAsync<ArgumentException>(async () => await transport.SendAsync(43001, remote, new byte[RelayDatagramProtocol.MaxDatagramPayload + 1]));
        await transport.SendAsync(43001, remote, Encoding.UTF8.GetBytes("still"));
        UpstreamDatagram third = await ReceiveTestAsync(transport);
        Assert.Equal("still", Encoding.UTF8.GetString(third.Payload.Span));
        RelayProxyUdpTransportSnapshot recovered = transport.GetSnapshot();
        Assert.Equal(2, recovered.ActiveFlows);
        Assert.Equal(2, recovered.FlowsOpened);
        Assert.Equal(3, recovered.SendSuccesses);
        Assert.Equal(4, recovered.SendFailures);
        Assert.Equal(1, echo.Received + otherEcho.Received - 2);
    }

    [Fact]
    public async Task RelayProxyUdpTransport_OpenTimeout_RemovesFailedBinding_AndRetrySucceeds()
    {
        await using LoopbackUdpEchoServer echo = new();
        await using var relay = new UdpTestRelay(dropUdpOpens: true);
        RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, Psk);
        await using var transport = new RelayProxyUdpTransport(client, new RelayProxyUdpTransportOptions { OpenTimeout = TimeSpan.FromMilliseconds(300) });
        DatagramEndpoint remote = Loopback(echo.Port);

        await Assert.ThrowsAsync<TimeoutException>(async () => await transport.SendAsync(44001, remote, Encoding.UTF8.GetBytes("lost")));
        RelayProxyUdpTransportSnapshot failed = transport.GetSnapshot();
        Assert.Equal(0, failed.ActiveFlows);
        Assert.Equal(0, failed.FlowsOpened);
        Assert.Equal(1, failed.OpenFailures);
        Assert.Equal(1, failed.SendFailures);
        Assert.Equal(0, failed.SendSuccesses);
        Assert.True(relay.UdpOpenAttempts >= 1, "The relay should have observed at least one UDP OPEN before timing out.");
        Assert.Equal(0, relay.UdpSnapshot.ActiveFlows);

        relay.DropUdpOpens = false;
        await transport.SendAsync(44001, remote, Encoding.UTF8.GetBytes("retry"));
        UpstreamDatagram reply = await ReceiveTestAsync(transport);
        Assert.Equal(44001, reply.LocalPort);
        Assert.Equal("retry", Encoding.UTF8.GetString(reply.Payload.Span));
        RelayProxyUdpTransportSnapshot recovered = transport.GetSnapshot();
        Assert.Equal(1, recovered.ActiveFlows);
        Assert.Equal(1, recovered.FlowsOpened);
        Assert.Equal(1, recovered.OpenFailures);
        Assert.Equal(1, recovered.SendFailures);
        Assert.Equal(1, recovered.SendSuccesses);
    }

    [Fact]
    public async Task RelayProxyUdpTransport_OpenError_RemovesFailedBinding_AndReportsTargetNotAllowed()
    {
        await using LoopbackUdpEchoServer echo = new();
        await using var relay = new UdpTestRelay(allowLoopbackTargets: false);
        RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, Psk);
        await using var transport = new RelayProxyUdpTransport(client, new RelayProxyUdpTransportOptions { OpenTimeout = TimeSpan.FromSeconds(5) });
        DatagramEndpoint remote = Loopback(echo.Port);

        RelayUdpOpenException first = await Assert.ThrowsAsync<RelayUdpOpenException>(
            async () => await transport.SendAsync(45001, remote, Encoding.UTF8.GetBytes("denied")));
        Assert.Equal(RelayDatagramOpenError.TargetNotAllowed, first.Error);
        Assert.Equal("127.0.0.1", first.TargetHost);
        Assert.Equal(echo.Port, first.TargetPort);
        RelayProxyUdpTransportSnapshot failed = transport.GetSnapshot();
        Assert.Equal(0, failed.ActiveFlows);
        Assert.Equal(0, failed.FlowsOpened);
        Assert.Equal(1, failed.OpenFailures);
        Assert.Equal(1, failed.SendFailures);
        Assert.Equal(0, echo.Received);

        RelayUdpOpenException second = await Assert.ThrowsAsync<RelayUdpOpenException>(
            async () => await transport.SendAsync(45001, remote, Encoding.UTF8.GetBytes("denied-again")));
        Assert.Equal(RelayDatagramOpenError.TargetNotAllowed, second.Error);
        Assert.Equal(2, transport.GetSnapshot().OpenFailures);
        Assert.Equal(2, transport.GetSnapshot().SendFailures);
        Assert.Equal(0, transport.GetSnapshot().ActiveFlows);
        Assert.Equal(0, echo.Received);
    }

    [Fact]
    public async Task RelayProxyUdpTransport_FromRelayClient_IsLazy_InvokesFactoryOnce_AndOwnsClient()
    {
        await using LoopbackUdpEchoServer echo = new();
        await using var relay = new UdpTestRelay();
        int calls = 0;
        RelayStreamClient? created = null;
        var transport = RelayProxyUdpTransport.FromRelayClient(
            async ct =>
            {
                Interlocked.Increment(ref calls);
                created = await RelayStreamClient.ConnectAsync(
                    relay.EndPoint,
                    Psk,
                    options: new RelayStreamClientOptions { UdpOptions = new RelayUdpOptions { OpenTimeout = TimeSpan.FromSeconds(5) } },
                    ct: ct);
                return created;
            },
            new RelayProxyUdpTransportOptions { OpenTimeout = TimeSpan.FromSeconds(5) });
        DatagramEndpoint remote = Loopback(echo.Port);

        Assert.Equal(0, calls);
        Assert.Null(created);
        await transport.SendAsync(46001, remote, Encoding.UTF8.GetBytes("lazy"));
        UpstreamDatagram first = await ReceiveTestAsync(transport);
        Assert.Equal("lazy", Encoding.UTF8.GetString(first.Payload.Span));
        Assert.Equal(1, calls);
        Assert.NotNull(created);

        await transport.SendAsync(46002, remote, Encoding.UTF8.GetBytes("lazy-two"));
        UpstreamDatagram second = await ReceiveTestAsync(transport);
        Assert.Equal(46002, second.LocalPort);
        Assert.Equal("lazy-two", Encoding.UTF8.GetString(second.Payload.Span));
        Assert.Equal(1, calls);
        Assert.Equal(2, transport.GetSnapshot().FlowsOpened);

        await transport.DisposeAsync();
        await transport.DisposeAsync();
        Assert.Equal(0, transport.GetSnapshot().ActiveFlows);
        Assert.Equal(1, calls);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await created!.OpenUdpAsync("127.0.0.1", echo.Port));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await transport.SendAsync(46001, remote, new byte[] { 1 }));
        Assert.Equal(1, calls);
        Assert.Null(await transport.ReceiveAsync());
    }

    [Fact]
    public async Task RelayProxyUdpTransport_WithoutClientOwnership_LeavesRelayClientUsableAfterDispose()
    {
        await using LoopbackUdpEchoServer echo = new();
        await using var relay = new UdpTestRelay();
        RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, Psk);
        await using var transport = new RelayProxyUdpTransport(client, new RelayProxyUdpTransportOptions { OpenTimeout = TimeSpan.FromSeconds(5) }, ownsClient: false);
        DatagramEndpoint remote = Loopback(echo.Port);

        await transport.SendAsync(47001, remote, Encoding.UTF8.GetBytes("shared-client"));
        UpstreamDatagram reply = await ReceiveTestAsync(transport);
        Assert.Equal("shared-client", Encoding.UTF8.GetString(reply.Payload.Span));
        await transport.DisposeAsync();
        Assert.Equal(0, transport.GetSnapshot().ActiveFlows);
        Assert.Null(await transport.ReceiveAsync());

        await using RelayUdpFlow flow = await client.OpenUdpAsync("127.0.0.1", echo.Port);
        await flow.SendAsync(Encoding.UTF8.GetBytes("direct-after-dispose"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        RelayUdpDatagram? direct = await flow.ReceiveAsync(timeout.Token);
        Assert.True(direct.HasValue, "The relay client should still work after a non-owning transport is disposed");
        Assert.Equal("direct-after-dispose", Encoding.UTF8.GetString(direct.GetValueOrDefault().Payload.Span));
        await flow.DisposeAsync();
        await client.DisposeAsync();
    }

    [Fact]
    public async Task RelayProxyUdpTransport_DisposeWhileOpening_CancelsPendingSend_AndCompletesReceiveWithNull()
    {
        await using LoopbackUdpEchoServer echo = new();
        await using var relay = new UdpTestRelay(dropUdpOpens: true);
        int calls = 0;
        var transport = RelayProxyUdpTransport.FromRelayClient(
            async ct =>
            {
                Interlocked.Increment(ref calls);
                return await RelayStreamClient.ConnectAsync(relay.EndPoint, Psk, ct: ct);
            },
            new RelayProxyUdpTransportOptions { OpenTimeout = TimeSpan.FromSeconds(30) });
        DatagramEndpoint remote = Loopback(echo.Port);

        Task pendingSend = transport.SendAsync(48001, remote, Encoding.UTF8.GetBytes("pending")).AsTask();
        await TestWait.UntilAsync(() => relay.UdpOpenAttempts >= 1, "the relay to observe a pending UDP OPEN");
        Task<UpstreamDatagram?> pendingReceive = transport.ReceiveAsync().AsTask();
        await transport.DisposeAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pendingSend);
        Assert.Null(await pendingReceive);
        RelayProxyUdpTransportSnapshot state = transport.GetSnapshot();
        Assert.Equal(0, state.ActiveFlows);
        Assert.Equal(0, state.FlowsOpened);
        Assert.Equal(1, state.OpenFailures);
        Assert.Equal(1, state.SendFailures);
        Assert.Equal(0, state.FlowsClosed);
        Assert.Equal(1, calls);
        Assert.Equal(0, echo.Received);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await transport.SendAsync(48001, remote, new byte[] { 1 }));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task RelayProxyUdpTransport_RemoteIdleClose_RemovesBinding_AndNextSendReopens()
    {
        await using LoopbackUdpEchoServer echo = new();
        await using var relay = new UdpTestRelay(flowIdleTimeout: TimeSpan.FromMilliseconds(250));
        RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, Psk);
        await using var transport = new RelayProxyUdpTransport(client, new RelayProxyUdpTransportOptions { OpenTimeout = TimeSpan.FromSeconds(5) });
        DatagramEndpoint remote = Loopback(echo.Port);

        await transport.SendAsync(49001, remote, Encoding.UTF8.GetBytes("idle-one"));
        UpstreamDatagram first = await ReceiveTestAsync(transport);
        Assert.Equal("idle-one", Encoding.UTF8.GetString(first.Payload.Span));
        await TestWait.UntilAsync(
            () => transport.GetSnapshot().ActiveFlows == 0 && transport.GetSnapshot().FlowsClosed == 1 && relay.UdpSnapshot.ActiveFlows == 0,
            "the relay idle timeout to close the UDP flow and release the adapter binding");
        RelayProxyUdpTransportSnapshot idle = transport.GetSnapshot();
        Assert.Equal(1, idle.FlowsOpened);
        Assert.Equal(1, idle.FlowsClosed);
        Assert.Equal(0, idle.ActiveFlows);
        Assert.Equal(0, idle.ReceiveErrors);
        Assert.Equal(0, idle.UnreachableReported);

        await transport.SendAsync(49001, remote, Encoding.UTF8.GetBytes("idle-two"));
        UpstreamDatagram second = await ReceiveTestAsync(transport);
        Assert.Equal(49001, second.LocalPort);
        Assert.Equal("idle-two", Encoding.UTF8.GetString(second.Payload.Span));
        RelayProxyUdpTransportSnapshot reopened = transport.GetSnapshot();
        Assert.Equal(2, reopened.FlowsOpened);
        Assert.Equal(1, reopened.FlowsClosed);
        Assert.Equal(1, reopened.ActiveFlows);
        Assert.Equal(2, reopened.SendSuccesses);
    }

    [Fact]
    public async Task Pipeline_UdpProxy_RealRelayEcho_WithRelayProxyUdpTransport_ReturnsRepliesThroughNat()
    {
        // TunPipeline refuses loopback/link-local destinations before routing, so this end-to-end test
        // uses a non-loopback IPv4 address discovered on the local machine and an echo socket bound to it.
        IPAddress? localAddress = FindLocalIPv4();
        if (localAddress is null) return;
        byte[] octets = localAddress.GetAddressBytes();
        IPAddress network = new(new byte[] { octets[0], octets[1], octets[2], 0 });
        TsubasaSharp.Client.Net.IpAddress tunDestination = TsubasaSharp.Client.Net.IpAddress.Parse(localAddress.ToString());
        await using BoundUdpEchoServer echoOne = new(localAddress);
        await using BoundUdpEchoServer echoTwo = new(localAddress);
        await using var relay = new UdpTestRelay();
        var transport = RelayProxyUdpTransport.FromRelayClient(
            async ct => await RelayStreamClient.ConnectAsync(
                relay.EndPoint,
                Psk,
                options: new RelayStreamClientOptions { UdpOptions = new RelayUdpOptions { OpenTimeout = TimeSpan.FromSeconds(5) } },
                ct: ct),
            new RelayProxyUdpTransportOptions { OpenTimeout = TimeSpan.FromSeconds(5) });
        byte[] firstRequest = Encoding.UTF8.GetBytes("proxy udp request one");
        byte[] secondRequest = Encoding.UTF8.GetBytes("proxy udp request two");
        var device = new FakeTunDevice();
        RuleEngine engine = CompileRules(
            "GROUP proxy type=manual nodes=node-a selected=node-a\n" +
            "RULE IP-CIDR," + network + "/24,PROXY(proxy),no-resolve\n" +
            "RULE MATCH,REJECT");
        await using var plane = new TunDataPlane(new TunDataPlaneOptions
        {
            Device = device,
            RuleEngine = engine,
            ProxyUdpTransport = transport,
            EnableDirectUdpTransport = false,
            EnableDirectTcp = false,
        });
        await plane.StartAsync();

        device.Enqueue(Packets.Udp(Packets.Client, 50000, tunDestination, echoOne.Port, firstRequest));
        await TestWait.UntilAsync(() => transport.GetSnapshot().SendSuccesses >= 1, "the NAT to send the first proxy UDP datagram");
        UdpObservation firstReply = await TestWire.ReadUdpAsync(device, o => o.Udp.SourcePort == echoOne.Port && o.Udp.DestinationPort == 50000);
        Assert.Equal(firstRequest, firstReply.Payload);
        Assert.Equal(tunDestination, firstReply.Ip.Source);
        Assert.Equal(Packets.Client, firstReply.Ip.Destination);

        device.Enqueue(Packets.Udp(Packets.Client, 50001, tunDestination, echoTwo.Port, secondRequest));
        await TestWait.UntilAsync(() => transport.GetSnapshot().SendSuccesses >= 2, "the NAT to send the second proxy UDP datagram");
        UdpObservation secondReply = await TestWire.ReadUdpAsync(device, o => o.Udp.SourcePort == echoTwo.Port && o.Udp.DestinationPort == 50001);
        Assert.Equal(secondRequest, secondReply.Payload);
        await TestWait.UntilAsync(() => plane.GetSnapshot().Pipeline.UdpForwarded >= 2, "the proxy UDP forwarded counter");

        TunDataPlaneSnapshot state = plane.GetSnapshot();
        Assert.Equal(0, state.Pipeline.NoTransport);
        Assert.Equal(0, state.Pipeline.Dropped);
        Assert.Equal(0, state.Pipeline.RouteRejected);
        Assert.Equal(0, state.RunFailures);
        Assert.Equal(1, echoOne.Received);
        Assert.Equal(1, echoTwo.Received);

        device.Close();
        await plane.Completion.WithTimeout(what: "UDP proxy data plane completion");
        await plane.DisposeAsync();
        RelayProxyUdpTransportSnapshot closed = transport.GetSnapshot();
        Assert.Equal(0, closed.ActiveFlows);
        Assert.Equal(closed.FlowsOpened, closed.FlowsClosed);
        Assert.Equal(2, closed.FlowsOpened);
        Assert.Equal(2, closed.SendSuccesses);
        Assert.Equal(0, closed.ReceiveErrors);
        Assert.Equal(0, plane.GetSnapshot().CleanupFailures);
    }

    private static IPAddress? FindLocalIPv4()
    {
        foreach (NetworkInterface candidate in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (candidate.OperationalStatus != OperationalStatus.Up || candidate.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            try
            {
                foreach (UnicastIPAddressInformation unicast in candidate.GetIPProperties().UnicastAddresses)
                {
                    IPAddress address = unicast.Address;
                    if (address.AddressFamily != AddressFamily.InterNetwork) continue;
                    byte[] bytes = address.GetAddressBytes();
                    if (bytes[0] == 127 || bytes[0] == 0 || (bytes[0] == 169 && bytes[1] == 254)) continue;
                    return address;
                }
            }
            catch (NetworkInformationException)
            {
            }
            catch (PlatformNotSupportedException)
            {
            }
        }
        return null;
    }

    [Fact]
    public async Task Release_WhileFlowOpenIsBlockedInCarrierSend_DoesNotHoldTransportLock()
    {
        using var wire = new BlockingRelayWire();
        byte[] key = RelayTestData.NewPsk();
        ulong capabilities = ProtocolV2.CapTsm | RelayDatagramProtocol.Capability;
        Session session = Session.CreateFromKeys(0x52, initiator: true, version: 2, capabilities, capabilities, key, key);
        var muxOptions = new StreamMuxOptions
        {
            TickInterval = TimeSpan.FromMinutes(10),
            RetransmitTimeout = TimeSpan.FromMinutes(10),
            MaxRetransmitTimeout = TimeSpan.FromMinutes(10),
            OpenTimeout = TimeSpan.FromMinutes(10),
        };
        var client = new RelayStreamClient(
            wire,
            session,
            obfs: null,
            muxOptions,
            new IPEndPoint(IPAddress.Loopback, 4444),
            new RelayUdpOptions { OpenTimeout = TimeSpan.FromMilliseconds(300), OpenRetryInterval = TimeSpan.FromMilliseconds(50) },
            TimeProvider.System);
        var transport = new RelayProxyUdpTransport(client, new RelayProxyUdpTransportOptions { OpenTimeout = TimeSpan.FromSeconds(5) });
        using var sendCts = new CancellationTokenSource();
        Task? sendTask = null;
        try
        {
            sendTask = Task.Run(async () => await transport.SendAsync(45000, Loopback(5353), new byte[] { 1, 2, 3 }, sendCts.Token));
            Assert.True(wire.WaitForBlockedSend(TimeSpan.FromSeconds(5)), "opening the flow should reach the blocked carrier send");

            Task releaseTask = Task.Run(() => transport.Release(45000));
            bool releasedBeforeUnblock = false;
            try
            {
                await releaseTask.WaitAsync(TimeSpan.FromSeconds(2));
                releasedBeforeUnblock = true;
            }
            catch (TimeoutException)
            {
            }
            Assert.True(releasedBeforeUnblock, "Release must not wait for an OPEN send blocked behind a full carrier window");
        }
        finally
        {
            sendCts.Cancel();
            wire.UnblockAll();
            if (sendTask is not null)
            {
                try { await sendTask.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (Exception) { }
            }
            await transport.DisposeAsync();
        }
    }

    private sealed class BlockingRelayWire : IRelayWireTransport
    {
        private readonly ManualResetEventSlim _blockedSend = new(false);
        private readonly ManualResetEventSlim _release = new(false);
        private int _blockFirstSend = 1;
        private int _closed;

        public CarrierKind Carrier => CarrierKind.FakeTcp;

        public bool WaitForBlockedSend(TimeSpan timeout) => _blockedSend.Wait(timeout);

        public void UnblockAll()
        {
            Volatile.Write(ref _closed, 1);
            _release.Set();
        }

        public void Send(ReadOnlySpan<byte> data)
        {
            if (Volatile.Read(ref _closed) != 0) throw new ObjectDisposedException(nameof(BlockingRelayWire));
            if (Interlocked.Exchange(ref _blockFirstSend, 0) != 0)
            {
                _blockedSend.Set();
                if (!_release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("test carrier send was never released");
                throw new ObjectDisposedException(nameof(BlockingRelayWire));
            }
            throw new IOException("the test carrier refuses further sends");
        }

        public ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken ct) =>
            ValueTask.FromException<int>(new NotSupportedException("the transport test does not start a receive loop"));

        public void Dispose()
        {
            Volatile.Write(ref _closed, 1);
            _release.Set();
        }
    }
}

/// <summary>Real UDP echo bound to a specific local IPv4 address (used where the pipeline refuses loopback destinations).</summary>
internal sealed class BoundUdpEchoServer : IAsyncDisposable
{
    private readonly UdpClient _client;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private int _received;

    public BoundUdpEchoServer(IPAddress address)
    {
        _client = new UdpClient(new IPEndPoint(address, 0));
        Port = ((IPEndPoint)_client.Client.LocalEndPoint!).Port;
        _loop = LoopAsync();
    }

    public int Port { get; }

    public int Received => Volatile.Read(ref _received);

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            UdpReceiveResult received;
            try
            {
                received = await _client.ReceiveAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException) when (_cts.IsCancellationRequested)
            {
                break;
            }
            catch (SocketException) when (_cts.IsCancellationRequested)
            {
                break;
            }
            Interlocked.Increment(ref _received);
            try
            {
                await _client.SendAsync(received.Buffer, received.RemoteEndPoint, _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException) when (_cts.IsCancellationRequested)
            {
                break;
            }
            catch (SocketException) when (_cts.IsCancellationRequested)
            {
                break;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        _client.Dispose();
        try { await _loop.ConfigureAwait(false); } catch (Exception) { }
        _cts.Dispose();
    }
}

/// <summary>
/// Minimal real loopback relay for UDP adapter tests: v2 handshake responder plus a real
/// <see cref="RelayDatagramServerSession"/> per authenticated session. TCP muxing is intentionally absent here.
/// </summary>
internal sealed class UdpTestRelay : IAsyncDisposable
{
    private readonly Socket _socket;
    private readonly byte[] _psk;
    private readonly HandshakeResponder _responder;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private readonly Dictionary<uint, UdpPeer> _peers = new();
    private readonly object _sendGate = new();
    private readonly object _disposeGate = new();
    private readonly Task _loop;
    private RelayDatagramServerOptions _options;
    private UdpPeer? _lastPeer;
    private readonly ConcurrentQueue<(string Host, int Port)> _udpOpenTargets = new();
    private Task? _disposeTask;
    private int _udpOpenAttempts;
    private volatile bool _dropUdpOpens;

    public UdpTestRelay(
        byte[]? psk = null,
        ulong capabilities = ProtocolV2.CapTsm | ProtocolV2.Cap312 | RelayDatagramProtocol.Capability,
        bool allowLoopbackTargets = true,
        TimeSpan? flowIdleTimeout = null,
        bool dropUdpOpens = false)
    {
        _psk = (psk ?? RelayTestData.NewPsk()).ToArray();
        _responder = new HandshakeResponder(_psk, ProtocolConstants.Version, ProtocolConstants.Version, capabilities);
        _dropUdpOpens = dropUdpOpens;
        _options = new RelayDatagramServerOptions
        {
            AllowLoopbackTargets = allowLoopbackTargets,
            FlowIdleTimeout = flowIdleTimeout ?? TimeSpan.FromMinutes(2),
            SweepInterval = flowIdleTimeout is null ? TimeSpan.FromSeconds(5) : TimeSpan.FromMilliseconds(50),
        };
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        EndPoint = (IPEndPoint)_socket.LocalEndPoint!;
        _loop = Task.Run(ReceiveLoopAsync);
    }

    public IPEndPoint EndPoint { get; }

    public int UdpOpenAttempts => Volatile.Read(ref _udpOpenAttempts);
    public (string Host, int Port)[] UdpOpenTargets => _udpOpenTargets.ToArray();

    public bool DropUdpOpens { get => _dropUdpOpens; set => _dropUdpOpens = value; }

    public RelayDatagramServerSnapshot UdpSnapshot => Volatile.Read(ref _lastPeer)?.Snapshot ?? default;

    public bool TrySendWire(byte[] wire, IPEndPoint endpoint)
    {
        try
        {
            lock (_sendGate) _socket.SendTo(wire, endpoint);
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private async Task ReceiveLoopAsync()
    {
        var buffer = new byte[65535];
        while (!_cts.IsCancellationRequested)
        {
            SocketReceiveFromResult received;
            try
            {
                received = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
                break;
            }
            catch (SocketException) when (_cts.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException) when (_cts.IsCancellationRequested)
            {
                break;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
            {
                continue;
            }
            var remote = (IPEndPoint)received.RemoteEndPoint;
            ReadOnlySpan<byte> datagram = buffer.AsSpan(0, received.ReceivedBytes);
            if (datagram.Length < 4) continue;
            uint first = BinaryPrimitives.ReadUInt32BigEndian(datagram);
            if (first == 0)
            {
                HandshakeAcceptResult accepted;
                try
                {
                    accepted = _responder.Accept(datagram);
                }
                catch (Exception)
                {
                    continue;
                }
                if (accepted.Response is { } response) TrySendWire(response, remote);
                if (accepted.Succeeded && accepted.Session is { } session)
                {
                    var peer = new UdpPeer(this, session, remote, _options);
                    lock (_gate)
                    {
                        if (_peers.ContainsKey(session.SessionId))
                        {
                            session.Dispose();
                            continue;
                        }
                        _peers.Add(session.SessionId, peer);
                    }
                    Volatile.Write(ref _lastPeer, peer);
                }
            }
            else
            {
                UdpPeer? peer;
                lock (_gate) _peers.TryGetValue(first, out peer);
                peer?.HandleDatagram(datagram);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task? existing;
        lock (_disposeGate)
        {
            if (_disposeTask is null) _disposeTask = DisposeCoreAsync();
            existing = _disposeTask;
        }
        await existing.ConfigureAwait(false);
    }

    private async Task DisposeCoreAsync()
    {
        try
        {
            _cts.Cancel();
            UdpPeer[] peers;
            lock (_gate) peers = _peers.Values.ToArray();
            foreach (UdpPeer peer in peers)
            {
                try { await peer.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
            }
            try { _socket.Dispose(); } catch (ObjectDisposedException) { }
            try { await _loop.ConfigureAwait(false); } catch (Exception) { }
        }
        catch (Exception)
        {
        }
        finally
        {
            _cts.Dispose();
        }
    }

    private sealed class UdpPeer : IAsyncDisposable
    {
        private readonly UdpTestRelay _relay;
        private readonly Session _session;
        private readonly RelayDatagramServerSession _udp;

        public UdpPeer(UdpTestRelay relay, Session session, IPEndPoint remote, RelayDatagramServerOptions options)
        {
            _relay = relay;
            _session = session;
            _udp = new RelayDatagramServerSession(session, remote, SendWire, options);
        }

        public RelayDatagramServerSnapshot Snapshot => _udp.GetSnapshot();

        private void SendWire(byte[] wire, IPEndPoint endpoint) => _relay.TrySendWire(wire, endpoint);

        public void HandleDatagram(ReadOnlySpan<byte> datagram)
        {
            try
            {
                SessionOpenResult opened = _session.Open(datagram);
                if (opened.Status != SessionOpenStatus.Ok || opened.Plaintext is null) return;
                ParsedPlaintext parsed = TunnelFrameCodec.ParsePlaintext(opened.Plaintext);
                if (!parsed.Success || parsed.Split is null) return;
                byte[] frame = parsed.Split.FrameBytes;
                if (!RelayDatagramProtocol.IsDatagramFrame(frame)) return;
                if (RelayDatagramProtocol.TryParseFrame(frame, out RelayDatagramPacket packet)
                    && packet.Type == RelayDatagramPacketType.Open)
                {
                    _relay._udpOpenTargets.Enqueue((packet.Host ?? string.Empty, packet.Port));
                    if (_relay.DropUdpOpens)
                    {
                        Interlocked.Increment(ref _relay._udpOpenAttempts);
                        return;
                    }
                }
                _udp.HandleFrame(frame);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            try { await _udp.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
            _session.Dispose();
        }
    }
}
