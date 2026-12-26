using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using TsubasaSharp.Crypto;
using TsubasaSharp.Obfs;
using TsubasaSharp.Protocol;
using Xunit;

namespace TsubasaSharp.Client.Relay.Tests;

public sealed class RelayUdpClientTests
{
    private const ulong BothCapabilities = ProtocolV2.CapTsm | RelayDatagramProtocol.Capability;

    [Fact]
    public async Task OpenUdpAsync_NegotiatesExtension_EchoesBothDirections_AndReleasesFlow()
    {
        byte[] psk = RelayTestData.NewPsk(0x41);
        await using TestUdpEchoServer echo = TestUdpEchoServer.Start();
        await using var relay = new LoopbackRelay(psk, capabilities: BothCapabilities);
        await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, psk);

        Assert.True(client.SupportsRelayDatagram);
        Assert.Equal(BothCapabilities, client.NegotiatedCapabilities);
        Assert.Equal(0x100UL, RelayDatagramProtocol.Capability);
        Assert.Equal(0x10, RelayDatagramProtocol.FrameType);

        RelayUdpFlow flow = await client.OpenUdpAsync("127.0.0.1", echo.EndPoint.Port);
        Assert.NotEqual(0u, flow.FlowId);
        Assert.Equal("127.0.0.1", flow.TargetHost);
        Assert.Equal(echo.EndPoint.Port, flow.TargetPort);
        Assert.False(flow.IsClosed);
        Assert.False(flow.IsDisposed);
        Assert.Equal(65000, RelayUdpFlow.MaxDatagramPayload);

        byte[] first = "first"u8.ToArray();
        await flow.SendAsync(first);
        Assert.Equal(first, await ReceiveAsync(flow));
        byte[] second = Encoding.ASCII.GetBytes("second datagram");
        await flow.SendAsync(second);
        Assert.Equal(second, await ReceiveAsync(flow));
        Assert.Equal(2, flow.SentDatagrams);
        Assert.Equal(2, flow.ReceivedDatagrams);
        Assert.Equal(0, flow.DroppedDatagrams);
        Assert.Equal(2, echo.Received);

        await RelayTestData.UntilAsync(() => relay.LastUdpSnapshot.ActiveFlows == 1, "server flow active");
        Assert.True(relay.LastUdpSnapshot.FlowsOpened >= 1);
        Assert.True(relay.LastUdpSnapshot.DatagramsFromClient >= 2);
        Assert.True(relay.LastUdpSnapshot.DatagramsToClient >= 2);

        await flow.DisposeAsync();
        await flow.DisposeAsync();
        Assert.True(flow.IsDisposed);
        Assert.True(flow.IsClosed);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => flow.SendAsync("later"u8.ToArray()).AsTask());
        Assert.Null(await flow.ReceiveAsync(TimeSpan.FromMilliseconds(100)));
        await RelayTestData.UntilAsync(() => relay.LastUdpSnapshot.ActiveFlows == 0, "server flows released");
        Assert.True(client.IsAlive);
    }

    [Fact]
    public async Task MultipleTargets_AndMultipleFlows_AreIsolated()
    {
        byte[] psk = RelayTestData.NewPsk(0x42);
        await using TestUdpEchoServer echoA = TestUdpEchoServer.Start();
        await using TestUdpEchoServer echoB = TestUdpEchoServer.Start();
        await using var relay = new LoopbackRelay(psk, capabilities: BothCapabilities);
        await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, psk);

        RelayUdpFlow a1 = await client.OpenUdpAsync("127.0.0.1", echoA.EndPoint.Port);
        RelayUdpFlow a2 = await client.OpenUdpAsync("127.0.0.1", echoA.EndPoint.Port);
        RelayUdpFlow b = await client.OpenUdpAsync("127.0.0.1", echoB.EndPoint.Port);
        Assert.Equal(3, new[] { a1.FlowId, a2.FlowId, b.FlowId }.Distinct().Count());
        Assert.Equal(echoA.EndPoint.Port, a1.TargetPort);
        Assert.Equal(echoA.EndPoint.Port, a2.TargetPort);
        Assert.Equal(echoB.EndPoint.Port, b.TargetPort);

        await a1.SendAsync("a1"u8.ToArray());
        await a2.SendAsync("a2"u8.ToArray());
        await b.SendAsync("b"u8.ToArray());
        Assert.Equal("a1"u8.ToArray(), await ReceiveAsync(a1));
        Assert.Equal("a2"u8.ToArray(), await ReceiveAsync(a2));
        Assert.Equal("b"u8.ToArray(), await ReceiveAsync(b));
        await RelayTestData.UntilAsync(() => relay.LastUdpSnapshot.ActiveFlows == 3, "three server flows active");

        await a1.DisposeAsync();
        await RelayTestData.UntilAsync(() => relay.LastUdpSnapshot.ActiveFlows == 2, "two server flows after one dispose");
        await b.SendAsync("b2"u8.ToArray());
        Assert.Equal("b2"u8.ToArray(), await ReceiveAsync(b));
        await a2.SendAsync("a2b"u8.ToArray());
        Assert.Equal("a2b"u8.ToArray(), await ReceiveAsync(a2));

        await a2.DisposeAsync();
        await b.DisposeAsync();
        await RelayTestData.UntilAsync(() => relay.LastUdpSnapshot.ActiveFlows == 0, "all server flows released");
    }

    [Fact]
    public async Task MaxPayload_65000_Echoes_And_65001_IsRejectedBeforeSending()
    {
        byte[] psk = RelayTestData.NewPsk(0x43);
        await using TestUdpEchoServer echo = TestUdpEchoServer.Start();
        await using var relay = new LoopbackRelay(psk, capabilities: BothCapabilities);
        await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, psk);
        RelayUdpFlow flow = await client.OpenUdpAsync("127.0.0.1", echo.EndPoint.Port);

        byte[] maximum = new byte[RelayUdpProtocolMaximum];
        new Random(7).NextBytes(maximum);
        await flow.SendAsync(maximum);
        byte[] echoed = await ReceiveAsync(flow);
        Assert.Equal(maximum, echoed);
        Assert.Equal(1, flow.SentDatagrams);
        Assert.Equal(1, flow.ReceivedDatagrams);

        await Assert.ThrowsAsync<ArgumentException>(() => flow.SendAsync(new byte[RelayUdpProtocolMaximum + 1]).AsTask());
        Assert.Equal(1, flow.SentDatagrams);
        Assert.Equal(1, echo.Received);
        await flow.SendAsync("still works"u8.ToArray());
        Assert.Equal("still works"u8.ToArray(), await ReceiveAsync(flow));
        await flow.DisposeAsync();
        await RelayTestData.UntilAsync(() => relay.LastUdpSnapshot.ActiveFlows == 0, "server flow released");
    }

    private const int RelayUdpProtocolMaximum = 65000;

    [Fact]
    public async Task TargetReplyAboveMaximum_IsDropped_AndFlowRemainsUsable()
    {
        byte[] psk = RelayTestData.NewPsk(0x44);
        await using TestUdpEchoServer echo = TestUdpEchoServer.Start();
        await using var relay = new LoopbackRelay(psk, capabilities: BothCapabilities);
        await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, psk);
        RelayUdpFlow flow = await client.OpenUdpAsync("127.0.0.1", echo.EndPoint.Port);

        await flow.SendAsync("ping"u8.ToArray());
        Assert.Equal("ping"u8.ToArray(), await ReceiveAsync(flow));
        IPEndPoint targetSide = Assert.IsType<IPEndPoint>(echo.LastRemote);
        byte[] oversized = new byte[65001];
        new Random(11).NextBytes(oversized);
        await echo.SendToAsync(oversized, targetSide);
        await RelayTestData.UntilAsync(() => relay.LastUdpSnapshot.OversizeDropped >= 1, "oversize target reply dropped");
        await Assert.ThrowsAsync<TimeoutException>(() => flow.ReceiveAsync(TimeSpan.FromMilliseconds(150)).AsTask());
        await flow.SendAsync("ping2"u8.ToArray());
        Assert.Equal("ping2"u8.ToArray(), await ReceiveAsync(flow));
        Assert.False(flow.IsClosed);
        await flow.DisposeAsync();
        await RelayTestData.UntilAsync(() => relay.LastUdpSnapshot.ActiveFlows == 0, "server flow released");
    }

    [Fact]
    public async Task DisallowedTarget_IsRejectedWithOpenError_AndClientStaysAlive()
    {
        byte[] psk = RelayTestData.NewPsk(0x45);
        await using var relay = new LoopbackRelay(psk, capabilities: BothCapabilities);
        await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, psk);

        RelayUdpOpenException error = await Assert.ThrowsAsync<RelayUdpOpenException>(() => client.OpenUdpAsync("255.255.255.255", 9999).AsTask());
        Assert.Equal(RelayDatagramOpenError.TargetNotAllowed, error.Error);
        Assert.Equal("255.255.255.255", error.TargetHost);
        Assert.Equal(9999, error.TargetPort);
        Assert.NotEqual(0u, error.FlowId);
        Assert.True(client.IsAlive);
        await RelayTestData.UntilAsync(() => relay.LastUdpSnapshot.ActiveFlows == 0, "rejected server flow released");
        Assert.True(relay.LastUdpSnapshot.FlowsRejected >= 1);

        await using TestUdpEchoServer echo = TestUdpEchoServer.Start();
        RelayUdpFlow flow = await client.OpenUdpAsync("127.0.0.1", echo.EndPoint.Port);
        await flow.SendAsync("alive"u8.ToArray());
        Assert.Equal("alive"u8.ToArray(), await ReceiveAsync(flow));
        await flow.DisposeAsync();
    }

    [Fact]
    public async Task TcpOnlyRelay_NegotiatesOnlyStream_AndRejectsUdp_WhileTcpStillWorks()
    {
        byte[] psk = RelayTestData.NewPsk(0x46);
        await using TestUdpEchoServer echo = TestUdpEchoServer.Start();
        await using var relay = new LoopbackRelay(psk);
        await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, psk);

        Assert.False(client.SupportsRelayDatagram);
        Assert.Equal(ProtocolV2.CapTsm, client.NegotiatedCapabilities);
        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.OpenUdpAsync("127.0.0.1", echo.EndPoint.Port).AsTask());
        Assert.Contains("capability", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, echo.Received);
        Assert.True(client.IsAlive);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using TsubasaSharp.Streams.MuxStream stream = await client.OpenTcpAsync("tcp-only.relay.invalid", 80, cts.Token);
        byte[] hello = "tcp still works"u8.ToArray();
        await stream.WriteAsync(hello, cts.Token);
        byte[] received = await ReadExactlyAsync(stream, hello.Length, cts.Token);
        Assert.Equal(hello, received);
        Assert.Contains(("tcp-only.relay.invalid", 80), relay.AcceptedTargets);
    }

    [Fact]
    public async Task OpenRetry_AfterDroppedOpen_EventuallyOpens()
    {
        byte[] psk = RelayTestData.NewPsk(0x47);
        await using TestUdpEchoServer echo = TestUdpEchoServer.Start();
        await using var relay = new LoopbackRelay(psk, capabilities: BothCapabilities, dropUdpOpens: 1);
        await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, psk, options: new RelayStreamClientOptions
        {
            UdpOptions = new RelayUdpOptions { OpenRetryInterval = TimeSpan.FromMilliseconds(40), OpenTimeout = TimeSpan.FromSeconds(3) },
        });
        RelayUdpFlow flow = await client.OpenUdpAsync("127.0.0.1", echo.EndPoint.Port);
        await flow.SendAsync("retried"u8.ToArray());
        Assert.Equal("retried"u8.ToArray(), await ReceiveAsync(flow));
        await flow.DisposeAsync();
        await RelayTestData.UntilAsync(() => relay.LastUdpSnapshot.ActiveFlows == 0, "server flow released");
    }

    [Fact]
    public async Task OpenTimeout_WhenRelayNeverAnswersOpen_ThrowsTimeout_AndCancellationCancels()
    {
        byte[] psk = RelayTestData.NewPsk(0x48);
        await using TestUdpEchoServer echo = TestUdpEchoServer.Start();
        await using var relay = new LoopbackRelay(psk, capabilities: BothCapabilities, dropUdpOpens: int.MaxValue);
        await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, psk, options: new RelayStreamClientOptions
        {
            UdpOptions = new RelayUdpOptions { OpenRetryInterval = TimeSpan.FromMilliseconds(25), OpenTimeout = TimeSpan.FromMilliseconds(200) },
        });
        await Assert.ThrowsAsync<TimeoutException>(() => client.OpenUdpAsync("127.0.0.1", echo.EndPoint.Port).AsTask());
        Assert.True(client.IsAlive);
        Assert.Equal(0, relay.LastUdpSnapshot.ActiveFlows);

        await using RelayStreamClient cancelClient = await RelayStreamClient.ConnectAsync(relay.EndPoint, psk, options: new RelayStreamClientOptions
        {
            UdpOptions = new RelayUdpOptions { OpenRetryInterval = TimeSpan.FromMilliseconds(25), OpenTimeout = Timeout.InfiniteTimeSpan },
        });
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelClient.OpenUdpAsync("127.0.0.1", echo.EndPoint.Port, cancel.Token).AsTask());
        Assert.True(cancelClient.IsAlive);
        Assert.Equal(BothCapabilities, cancelClient.NegotiatedCapabilities);
    }

    [Fact]
    public async Task ClientDispose_FailsPendingReceiveWithNull_AndServerCleansFlows()
    {
        byte[] psk = RelayTestData.NewPsk(0x49);
        await using TestUdpEchoServer echo = TestUdpEchoServer.Start();
        await using var relay = new LoopbackRelay(psk, capabilities: BothCapabilities);
        RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, psk);
        RelayUdpFlow flow = await client.OpenUdpAsync("127.0.0.1", echo.EndPoint.Port);
        await flow.SendAsync("before"u8.ToArray());
        Assert.Equal("before"u8.ToArray(), await ReceiveAsync(flow));
        await RelayTestData.UntilAsync(() => relay.LastUdpSnapshot.ActiveFlows == 1, "server flow active");
        ValueTask<RelayUdpDatagram?> pending = flow.ReceiveAsync();
        await client.DisposeAsync();
        await client.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(flow.IsClosed);
        await Assert.ThrowsAsync<InvalidOperationException>(() => flow.SendAsync("after"u8.ToArray()).AsTask());
        await RelayTestData.UntilAsync(() => relay.LastUdpSnapshot.ActiveFlows == 0, "server flow released after client dispose");
    }

    [Fact]
    public async Task ServerIdleTimeout_ClosesFlow_AndClientReceiveReturnsNull()
    {
        byte[] psk = RelayTestData.NewPsk(0x4A);
        await using TestUdpEchoServer echo = TestUdpEchoServer.Start();
        await using var relay = new LoopbackRelay(psk, capabilities: BothCapabilities, udpOptions: new RelayDatagramServerOptions
        {
            FlowIdleTimeout = TimeSpan.FromMilliseconds(200),
            SweepInterval = TimeSpan.FromMilliseconds(40),
        });
        await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, psk);
        RelayUdpFlow flow = await client.OpenUdpAsync("127.0.0.1", echo.EndPoint.Port);
        await flow.SendAsync("idle"u8.ToArray());
        Assert.Equal("idle"u8.ToArray(), await ReceiveAsync(flow));
        Assert.Null(await flow.ReceiveAsync(TimeSpan.FromSeconds(5)));
        Assert.True(flow.IsClosed);
        Assert.False(flow.IsDisposed);
        await Assert.ThrowsAsync<InvalidOperationException>(() => flow.SendAsync("closed"u8.ToArray()).AsTask());
        await RelayTestData.UntilAsync(() => relay.LastUdpSnapshot.ActiveFlows == 0, "idle server flow released");
    }

    [Fact]
    public async Task BoundedReceiveQueue_DropsNewest_AndCountsDrops()
    {
        byte[] psk = RelayTestData.NewPsk(0x4B);
        await using TestUdpEchoServer echo = TestUdpEchoServer.Start();
        await using var relay = new LoopbackRelay(psk, capabilities: BothCapabilities);
        await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, psk, options: new RelayStreamClientOptions
        {
            UdpOptions = new RelayUdpOptions { MaxQueuedDatagrams = 2 },
        });
        RelayUdpFlow flow = await client.OpenUdpAsync("127.0.0.1", echo.EndPoint.Port);
        for (int i = 0; i < 5; i++) await flow.SendAsync(Encoding.ASCII.GetBytes($"msg{i}"));
        await RelayTestData.UntilAsync(() => flow.DroppedDatagrams == 3 && flow.ReceivedDatagrams == 2,
            $"2 queued and 3 dropped (got recv={flow.ReceivedDatagrams} dropped={flow.DroppedDatagrams})");
        Assert.Equal("msg0"u8.ToArray(), await ReceiveAsync(flow));
        Assert.Equal("msg1"u8.ToArray(), await ReceiveAsync(flow));
        await Assert.ThrowsAsync<TimeoutException>(() => flow.ReceiveAsync(TimeSpan.FromMilliseconds(150)).AsTask());
        await flow.SendAsync("after"u8.ToArray());
        Assert.Equal("after"u8.ToArray(), await ReceiveAsync(flow));
        await flow.DisposeAsync();
        await RelayTestData.UntilAsync(() => relay.LastUdpSnapshot.ActiveFlows == 0, "server flow released");
    }

    [Fact]
    public async Task UnknownFlow_And_MalformedFrames_AreIgnored_AndNeverForwarded()
    {
        byte[] psk = RelayTestData.NewPsk(0x4C);
        await using TestUdpEchoServer echo = TestUdpEchoServer.Start();
        await using var relay = new LoopbackRelay(psk, capabilities: BothCapabilities);
        await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, psk);
        RelayUdpFlow flow = await client.OpenUdpAsync("127.0.0.1", echo.EndPoint.Port);
        await flow.SendAsync("hello"u8.ToArray());
        Assert.Equal("hello"u8.ToArray(), await ReceiveAsync(flow));
        Assert.Equal(1, echo.Received);

        // Server side: an authenticated DATA frame for an unknown flow id must never reach the target.
        RelayDatagramServerSession serverSession = Assert.IsType<RelayDatagramServerSession>(relay.LastUdp);
        long fromClient = serverSession.GetSnapshot().DatagramsFromClient;
        serverSession.HandleFrame(RelayDatagramProtocol.BuildDataFrame(flow.FlowId + 2000, "leak"u8));
        serverSession.HandleFrame(new byte[] { RelayDatagramProtocol.FrameType, 0, 4, 0, 0, 0, 0, 1, 4, 0, 0, 0, 1 });
        await Task.Delay(100);
        Assert.Equal(1, echo.Received);
        Assert.Equal(fromClient, serverSession.GetSnapshot().DatagramsFromClient);
        Assert.True(serverSession.GetSnapshot().UnknownFlowDropped >= 1);
        Assert.True(serverSession.GetSnapshot().InvalidFrames >= 1);
        Assert.Equal(1, relay.LastUdpSnapshot.ActiveFlows);

        // Client side: relay-sealed frames for unknown flow ids or with malformed inner headers are ignored.
        byte[] unknownInner = RelayDatagramProtocol.BuildDataFrame(flow.FlowId + 1000, "bogus"u8).AsSpan(7).ToArray();
        relay.InjectOuterFrame(RelayDatagramProtocol.FrameType, unknownInner);
        byte[] badVersion = RelayDatagramProtocol.BuildDataFrame(flow.FlowId, "bad"u8).AsSpan(7).ToArray();
        badVersion[0] = 2;
        relay.InjectOuterFrame(RelayDatagramProtocol.FrameType, badVersion);
        // Too short for the six-byte inner header: rejected before reading any payload.
        relay.InjectOuterFrame(RelayDatagramProtocol.FrameType, new byte[] { 1, 4, 0, 0 });

        await flow.SendAsync("next"u8.ToArray());
        Assert.Equal("next"u8.ToArray(), await ReceiveAsync(flow));
        Assert.False(flow.IsClosed);
        Assert.Equal(2, flow.ReceivedDatagrams);
        await flow.DisposeAsync();
        await RelayTestData.UntilAsync(() => relay.LastUdpSnapshot.ActiveFlows == 0, "server flow released");
    }

    [Fact]
    public async Task FlowLimit_IsEnforced_AndSlotIsReusableAfterDispose()
    {
        byte[] psk = RelayTestData.NewPsk(0x4D);
        await using TestUdpEchoServer echo = TestUdpEchoServer.Start();
        await using var relay = new LoopbackRelay(psk, capabilities: BothCapabilities);
        await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, psk, options: new RelayStreamClientOptions
        {
            UdpOptions = new RelayUdpOptions { MaxFlows = 1 },
        });
        RelayUdpFlow first = await client.OpenUdpAsync("127.0.0.1", echo.EndPoint.Port);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.OpenUdpAsync("127.0.0.1", echo.EndPoint.Port).AsTask());
        await first.DisposeAsync();
        RelayUdpFlow second = await client.OpenUdpAsync("127.0.0.1", echo.EndPoint.Port);
        await second.SendAsync("reused"u8.ToArray());
        Assert.Equal("reused"u8.ToArray(), await ReceiveAsync(second));
        await second.DisposeAsync();
        await RelayTestData.UntilAsync(() => relay.LastUdpSnapshot.ActiveFlows == 0, "server flow released");
    }

    [Fact]
    public async Task InvalidTargets_AndInvalidOptions_AreRejectedBeforeSending()
    {
        byte[] psk = RelayTestData.NewPsk(0x4E);
        await using var relay = new LoopbackRelay(psk, capabilities: BothCapabilities);
        await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, psk);

        await Assert.ThrowsAsync<ArgumentNullException>(() => client.OpenUdpAsync(null!, 53).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => client.OpenUdpAsync("", 53).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => client.OpenUdpAsync("bad host", 53).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => client.OpenUdpAsync("bad\u0001host", 53).AsTask());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.OpenUdpAsync("127.0.0.1", 0).AsTask());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.OpenUdpAsync("127.0.0.1", 65536).AsTask());
        Assert.Equal(0, relay.LastUdpSnapshot.FlowsOpened);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => RelayStreamClient.ConnectAsync(relay.EndPoint, psk,
            options: new RelayStreamClientOptions { UdpOptions = new RelayUdpOptions { MaxFlows = 0 } }).AsTask());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => RelayStreamClient.ConnectAsync(relay.EndPoint, psk,
            options: new RelayStreamClientOptions { UdpOptions = new RelayUdpOptions { OpenRetryInterval = TimeSpan.Zero } }).AsTask());
    }

    [Fact]
    public async Task ObfsMode_RelayUdpEchoStillWorks()
    {
        byte[] psk = RelayTestData.NewPsk(0x4F);
        using var clientObfs = new ObfsCodec(psk, ObfsPrefixStyle.TlsRecord);
        using var relayObfs = new ObfsCodec(psk, ObfsPrefixStyle.TlsRecord);
        await using TestUdpEchoServer echo = TestUdpEchoServer.Start();
        await using var relay = new LoopbackRelay(psk, capabilities: BothCapabilities, obfs: relayObfs);
        await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, psk, clientObfs);
        RelayUdpFlow flow = await client.OpenUdpAsync("127.0.0.1", echo.EndPoint.Port);
        byte[] payload = Encoding.ASCII.GetBytes("obfuscated datagram");
        await flow.SendAsync(payload);
        Assert.Equal(payload, await ReceiveAsync(flow));
        await flow.DisposeAsync();
        await RelayTestData.UntilAsync(() => relay.LastUdpSnapshot.ActiveFlows == 0, "server flow released");
    }

    [Fact]
    public async Task IPv6LoopbackTarget_EchoesThroughRelay()
    {
        byte[] psk = RelayTestData.NewPsk(0x50);
        await using TestUdpEchoServer echo = TestUdpEchoServer.Start(AddressFamily.InterNetworkV6);
        await using var relay = new LoopbackRelay(psk, capabilities: BothCapabilities);
        await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, psk);
        RelayUdpFlow flow = await client.OpenUdpAsync("::1", echo.EndPoint.Port);
        Assert.Equal("::1", flow.TargetHost);
        await flow.SendAsync("v6"u8.ToArray());
        Assert.Equal("v6"u8.ToArray(), await ReceiveAsync(flow));
        await flow.DisposeAsync();
        await RelayTestData.UntilAsync(() => relay.LastUdpSnapshot.ActiveFlows == 0, "server flow released");
    }

    private static async Task<byte[]> ReceiveAsync(RelayUdpFlow flow, int timeoutMs = 5000)
    {
        RelayUdpDatagram? datagram = await flow.ReceiveAsync(TimeSpan.FromMilliseconds(timeoutMs));
        Assert.True(datagram.HasValue, "Timed out waiting for a relay UDP datagram.");
        return datagram.Value.Payload.ToArray();
    }

    private static async Task<byte[]> ReadExactlyAsync(Stream stream, int count, CancellationToken ct)
    {
        var data = new byte[count];
        int offset = 0;
        while (offset < count)
        {
            int n = await stream.ReadAsync(data.AsMemory(offset, count - offset), ct);
            if (n == 0) throw new EndOfStreamException();
            offset += n;
        }
        return data;
    }
}

/// <summary>Real loopback UDP echo target. Echoes every received datagram back to its source and remembers the source endpoint.</summary>
internal sealed class TestUdpEchoServer : IAsyncDisposable
{
    private readonly Socket _socket;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private readonly ConcurrentQueue<byte[]> _payloads = new();
    private IPEndPoint? _lastRemote;
    private int _received;

    private TestUdpEchoServer(Socket socket)
    {
        _socket = socket;
        EndPoint = (IPEndPoint)socket.LocalEndPoint!;
        _loop = Task.Run(LoopAsync);
    }

    public static TestUdpEchoServer Start(AddressFamily family = AddressFamily.InterNetwork)
    {
        var socket = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Loopback : IPAddress.Loopback, 0));
        return new TestUdpEchoServer(socket);
    }

    public IPEndPoint EndPoint { get; }
    public int Received => Volatile.Read(ref _received);
    public IPEndPoint? LastRemote => Volatile.Read(ref _lastRemote);
    public byte[][] ReceivedPayloads => _payloads.ToArray();

    public async ValueTask<int> SendToAsync(byte[] payload, IPEndPoint remote)
    {
        return await _socket.SendToAsync(payload, SocketFlags.None, remote, _cts.Token).ConfigureAwait(false);
    }

    private async Task LoopAsync()
    {
        var buffer = new byte[65535];
        EndPoint any = _socket.AddressFamily == AddressFamily.InterNetworkV6
            ? new IPEndPoint(IPAddress.IPv6Any, 0)
            : new IPEndPoint(IPAddress.Any, 0);
        while (!_cts.IsCancellationRequested)
        {
            SocketReceiveFromResult received;
            try
            {
                received = await _socket.ReceiveFromAsync(buffer.AsMemory(), SocketFlags.None, any, _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { break; }
            catch (SocketException) when (_cts.IsCancellationRequested) { break; }
            catch (ObjectDisposedException) when (_cts.IsCancellationRequested) { break; }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset) { continue; }
            Volatile.Write(ref _lastRemote, (IPEndPoint)received.RemoteEndPoint);
            Interlocked.Increment(ref _received);
            _payloads.Enqueue(buffer.AsSpan(0, received.ReceivedBytes).ToArray());
            try
            {
                await _socket.SendToAsync(buffer.AsMemory(0, received.ReceivedBytes), SocketFlags.None, received.RemoteEndPoint, _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { break; }
            catch (SocketException) { }
            catch (ObjectDisposedException) when (_cts.IsCancellationRequested) { break; }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _socket.Dispose();
        try { await _loop.ConfigureAwait(false); } catch (Exception) { }
        _cts.Dispose();
    }
}
