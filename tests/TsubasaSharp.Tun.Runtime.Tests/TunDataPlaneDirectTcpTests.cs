using System.Text;
using TsubasaSharp.Dns;
using TsubasaSharp.Rules;
using TsubasaSharp.Routing;
using TsubasaSharp.TcpStack;

namespace TsubasaSharp.Tun.Runtime.Tests;

public sealed class TunDataPlaneDirectTcpTests
{
    private static RuleEngine CompileRules(string source)
    {
        RuleCompileResult result = RuleEngine.Compile(source);
        Assert.True(result.Success, "Rule compile failed: " + string.Join(" | ", result.Diagnostics.Select(static d => d.ToString())));
        Assert.Empty(result.Diagnostics);
        return result.Engine!;
    }

    [Fact]
    public async Task DirectTcp_RealLoopbackEcho_RoundTripsThroughFullPipeline()
    {
        const int clientPort = 40000;
        const int destinationPort = 443;
        byte[] request = Encoding.UTF8.GetBytes("hello through the composed TUN data plane");
        var device = new FakeTunDevice();
        await using LoopbackTcpEchoServer echo = new();
        int protectCalls = 0;
        var protector = new DelegateSocketProtector(socket =>
        {
            Assert.NotNull(socket);
            Interlocked.Increment(ref protectCalls);
        });
        var connector = new RedirectingDirectTcpConnector(new ProtectedDirectTcpConnector(protector), echo.Port);
        RuleEngine engine = CompileRules("RULE IP-CIDR,203.0.113.0/24,DIRECT,no-resolve\nRULE MATCH,REJECT");
        var options = new TunDataPlaneOptions
        {
            Device = device,
            RuleEngine = engine,
            DirectTcpConnector = connector,
            EnableDirectUdpTransport = false,
        };

        await using var plane = new TunDataPlane(options);
        await plane.StartAsync();
        Assert.True(plane.GetSnapshot().Started);
        Assert.False(plane.GetSnapshot().Completed);

        (uint clientNext, uint serverNext) = await TestWire.CompleteHandshakeAsync(device, clientPort, Packets.Server, destinationPort);
        await TestWait.UntilAsync(
            () => plane.TcpHandler.Counters.GetSnapshot().DirectConnected == 1,
            "the direct connector to return the loopback stream");
        Assert.Single(connector.Requested);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("203.0.113.10"), destinationPort), connector.Requested[0]);
        Assert.Equal(1, Volatile.Read(ref protectCalls));

        device.Enqueue(Packets.Tcp(Packets.Client, clientPort, Packets.Server, destinationPort, TcpFlags.Psh | TcpFlags.Ack, clientNext, serverNext, request));
        uint clientNextAfterRequest = clientNext + (uint)request.Length;
        byte[] echoed = await TestWire.ReadTcpPayloadAsync(device, destinationPort, clientPort, request.Length);
        Assert.Equal(request, echoed);
        Assert.True(echo.Accepted >= 1);
        Assert.Equal(1, Volatile.Read(ref protectCalls));

        await TestWait.UntilAsync(
            () =>
            {
                TunDataPlaneSnapshot snapshot = plane.GetSnapshot();
                return snapshot.TcpTerminator.AcceptedConnections == 1
                    && snapshot.TcpTerminator.BytesClientToUpstream == request.Length
                    && snapshot.TcpTerminator.BytesUpstreamToClient == request.Length;
            },
            "the TCP terminator to relay the request and echoed response");

        TunDataPlaneSnapshot state = plane.GetSnapshot();
        Assert.Equal(1, state.TcpFlow.Handled);
        Assert.Equal(1, state.TcpFlow.DirectAttempts);
        Assert.Equal(1, state.TcpFlow.DirectConnected);
        Assert.Equal(0, state.TcpFlow.DirectFailed);
        Assert.Equal(0, state.TcpFlow.ProxyAttempts);
        Assert.Equal(0, state.TcpFlow.ProxyConnected);
        Assert.Equal(0, state.TcpFlow.PolicyRejected);
        Assert.Equal(0, state.TcpTerminator.HandlerExceptions);
        Assert.Equal(0, state.TcpTerminator.RelayErrors);
        Assert.Equal(0, state.RunFailures);
        Assert.Equal(0, state.CleanupFailures);
        Assert.Equal(0, state.Pipeline.Dropped);
        Assert.True(state.Pipeline.PacketsOut > 0);
        Assert.Equal(0, state.DirectUdp.ActiveSessions);
        Assert.False(plane.Completion.IsCompleted);

        // Closing the in-memory device ends the one-shot loop and tears everything down in order.
        device.Close();
        await plane.Completion.WithTimeout(what: "data plane completion after device close");
        state = plane.GetSnapshot();
        Assert.True(state.Completed);
        Assert.True(device.Disposed);
        Assert.Equal(0, state.CleanupFailures);
        Assert.Equal(0, state.RunFailures);
        Assert.Equal(clientNextAfterRequest, clientNext + (uint)request.Length);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await plane.RunAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await plane.StartAsync());

        await plane.DisposeAsync();
        await plane.DisposeAsync();
        state = plane.GetSnapshot();
        Assert.True(state.Disposed);
        Assert.Equal(0, state.CleanupFailures);
        Assert.True(device.Disposed);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await plane.StartAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await plane.RunAsync());
    }

    [Fact]
    public async Task DirectConnectorFailure_ClosesOnlyThatFlow_AndDataPlaneContinues()
    {
        var device = new FakeTunDevice();
        var direct = new RecordingDirectTcpConnector((_, _) => ValueTask.FromException<Stream>(new IOException("simulated direct connect failure")));
        var proxy = new RecordingProxyTcpConnector();
        RuleEngine engine = CompileRules("RULE IP-CIDR,203.0.113.0/24,DIRECT,no-resolve\nRULE MATCH,REJECT");
        await using var plane = new TunDataPlane(new TunDataPlaneOptions
        {
            Device = device,
            RuleEngine = engine,
            DirectTcpConnector = direct,
            ProxyTcpConnector = proxy,
            EnableDirectUdpTransport = false,
        });
        await plane.StartAsync();

        await TestWire.CompleteHandshakeAsync(device, 40100, Packets.Server, 443);
        await TestWait.UntilAsync(
            () => plane.GetSnapshot().TcpFlow.DirectFailed == 1 && plane.GetSnapshot().TcpTerminator.HandlerExceptions == 1,
            "the first failed direct flow to be counted");
        Assert.False(plane.Completion.IsCompleted);
        Assert.Null(device.DisposeException);

        await TestWire.CompleteHandshakeAsync(device, 40101, Packets.Server, 443, clientInitialSequence: 2000);
        await TestWait.UntilAsync(
            () => plane.GetSnapshot().TcpFlow.DirectFailed == 2 && plane.GetSnapshot().TcpTerminator.HandlerExceptions == 2,
            "the second failed direct flow to be counted");

        TunDataPlaneSnapshot state = plane.GetSnapshot();
        Assert.Equal(2, state.TcpFlow.DirectAttempts);
        Assert.Equal(0, state.TcpFlow.DirectConnected);
        Assert.Equal(2, state.TcpFlow.DirectFailed);
        Assert.Equal(0, state.TcpFlow.ProxyAttempts);
        Assert.Equal(0, state.RunFailures);
        Assert.False(state.Completed);
        Assert.Equal(2, direct.Calls.Length);
        Assert.Empty(proxy.Calls);

        await plane.DisposeAsync();
        state = plane.GetSnapshot();
        Assert.True(state.Completed);
        Assert.True(device.Disposed);
        Assert.Equal(1, direct.DisposeCalls);
        Assert.Equal(1, proxy.DisposeCalls);
        Assert.Equal(0, state.CleanupFailures);
    }

    [Fact]
    public async Task DefaultComposition_WiresResolverAndTerminator_AndDisposesDevice()
    {
        var device = new FakeTunDevice();
        RuleEngine engine = CompileRules("RULE MATCH,REJECT");
        var resolver = new DnsResolver(new DnsResolverOptions { FakeIpEnabled = true, MaxQueryLogEntries = 0 });
        var plane = new TunDataPlane(new TunDataPlaneOptions
        {
            Device = device,
            RuleEngine = engine,
            DnsResolver = resolver,
        });
        Assert.IsType<RuleFlowRouter>(plane.Router);
        Assert.IsType<ResolverDnsInterceptor>(plane.DnsInterceptor);
        Assert.IsType<VpnHoodTcpTerminator>(plane.Pipeline.TcpTerminator);
        Assert.NotNull(plane.TcpHandler);
        Assert.False(plane.IsDisposed);
        Assert.True(plane.Completion.IsCompleted);

        await plane.DisposeAsync();
        await plane.DisposeAsync();
        Assert.True(plane.IsDisposed);
        Assert.True(device.Disposed);
        Assert.Equal(0, device.ReadCalls);
        TunDataPlaneSnapshot state = plane.GetSnapshot();
        Assert.False(state.Started);
        Assert.False(state.Completed);
        Assert.True(state.Disposed);
        Assert.Equal(0, state.CleanupFailures);
    }

    [Fact]
    public async Task Options_MissingRouterAndEngine_OrConnectorAndRelayFactory_AreRejected()
    {
        var device = new FakeTunDevice();
        var missing = Assert.Throws<ArgumentException>(() => new TunDataPlane(new TunDataPlaneOptions { Device = device }));
        Assert.Contains("Router or RuleEngine", missing.Message, StringComparison.Ordinal);
        await device.DisposeAsync();
        Assert.True(device.Disposed);

        var conflictDevice = new FakeTunDevice();
        RuleEngine engine = CompileRules("RULE MATCH,REJECT");
        var conflict = Assert.Throws<ArgumentException>(() => new TunDataPlane(new TunDataPlaneOptions
        {
            Device = conflictDevice,
            RuleEngine = engine,
            ProxyTcpConnector = new RecordingProxyTcpConnector(),
            RelayClientFactory = static _ => ValueTask.FromResult<TsubasaSharp.Client.Relay.RelayStreamClient>(null!),
        }));
        Assert.Contains("mutually exclusive", conflict.Message, StringComparison.Ordinal);
        await conflictDevice.DisposeAsync();
        Assert.True(conflictDevice.Disposed);
    }
}
