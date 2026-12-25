using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.Socks5.Tests;

public sealed class LifecycleTests
{
    [Fact]
    public async Task DisposeStopsListenerClosesIdleClientsAndIsIdempotent()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        var connector = new RecordingConnector();
        var server = new Socks5Server(new IPEndPoint(IPAddress.Loopback, 0), connector.Connector);
        Assert.Equal(TimeSpan.FromSeconds(30), server.HandshakeTimeout);
        await server.StartAsync();
        IPEndPoint endpoint = server.BoundEndPoint;
        Assert.True(endpoint.Port > 0);
        Assert.Equal(AddressFamily.InterNetwork, endpoint.AddressFamily);
        await using var client = await Socks5TestClient.ConnectAsync(endpoint, ct);

        ValueTask first = server.DisposeAsync();
        ValueTask second = server.DisposeAsync();
        await Task.WhenAll(first.AsTask(), second.AsTask()).WaitAsync(TimeSpan.FromSeconds(10), ct);
        await server.DisposeAsync();

        await AssertPeerClosedAsync(client, ct);
        Assert.Equal(0, connector.Calls);
        await TestAssertions.AssertConnectionRefusedAsync(endpoint, ct);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
        {
            await server.StartAsync();
        });
    }

    [Fact]
    public async Task StartAsyncCancellationTokenStopsListenerAndInFlightConnections()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        var connector = new RecordingConnector();
        var server = new Socks5Server(new IPEndPoint(IPAddress.Loopback, 0), connector.Connector);
        using var lifetime = new CancellationTokenSource();
        await server.StartAsync(lifetime.Token);
        IPEndPoint endpoint = server.BoundEndPoint;
        await using var client = await Socks5TestClient.ConnectAsync(endpoint, ct);
        byte[] greetingResponse = await client.GreetAsync(new byte[] { 0x00 }, ct);
        Assert.Equal(new byte[] { 0x05, 0x00 }, greetingResponse);

        lifetime.Cancel();

        await AssertPeerClosedAsync(client, ct);
        Assert.Equal(0, connector.Calls);
        await TestAssertions.AssertConnectionRefusedAsync(endpoint, ct);
        await server.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
    }

    [Fact]
    public async Task DisposeCancelsActiveRelayAndDisposesRemote()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        var connector = new RecordingConnector();
        var host = await TestServer.StartAsync(connector.Connector);
        try
        {
            await using var client = await Socks5TestClient.ConnectAsync(host.EndPoint, ct);
            Socks5Reply reply = await client.ConnectViaSocksAsync(
                Socks5Wire.Ipv4Request(0x01, IPAddress.Parse("192.0.2.55"), 80), ct);
            Assert.Equal(Socks5Reply.Success, reply);
            TestRemoteConnection remote = Assert.Single(connector.Remotes);
            await client.SendAsync(new byte[] { 0x01, 0x02, 0x03, 0x04 }, ct);

            await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
            await remote.Disposed.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Equal(1, remote.DisposeCalls);

            var oneByte = new byte[1];
            try
            {
                Assert.Equal(0, await client.ReceiveAsync(oneByte, ct));
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
            {
                // DisposeAsync aborts an active relay. Linux sends RST when unread client bytes remain;
                // both a graceful EOF and a reset are valid closed outcomes for this abortive dispose.
            }
        }
        finally
        {
            await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
    }

    [Fact]
    public async Task DisposeWhileConnectorPendingCancelsWithoutReplyAndCompletes()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        async ValueTask<ISocks5Connection> Connector(Socks5Target _, CancellationToken connectorCt)
        {
            started.TrySetResult(true);
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, connectorCt).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                canceled.TrySetResult(true);
                throw;
            }

            return new TestRemoteConnection();
        }

        var server = new Socks5Server(new IPEndPoint(IPAddress.Loopback, 0), Connector)
        {
            HandshakeTimeout = TimeSpan.FromSeconds(30),
        };
        await server.StartAsync();
        try
        {
            await using var client = await Socks5TestClient.ConnectAsync(server.BoundEndPoint, ct);
            byte[] greetingResponse = await client.GreetAsync(new byte[] { 0x00 }, ct);
            Assert.Equal(new byte[] { 0x05, 0x00 }, greetingResponse);
            await client.SendAsync(Socks5Wire.Ipv4Request(0x01, IPAddress.Parse("127.0.0.1"), 80), ct);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            await server.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
            await AssertPeerClosedAsync(client, ct);
            await canceled.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            await TestAssertions.AssertConnectionRefusedAsync(server.BoundEndPoint, ct);
        }
        finally
        {
            await server.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
    }

    private static async Task AssertPeerClosedAsync(Socks5TestClient client, CancellationToken ct)
    {
        var oneByte = new byte[1];
        try
        {
            Assert.Equal(0, await client.ReceiveAsync(oneByte, ct));
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted)
        {
            // Closing the listener can abort a socket still in its accept queue; reset is a valid closed outcome.
        }
    }
}
