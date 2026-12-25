using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TsubasaSharp.Socks5.Tests;

public sealed class MixedProxyLifecycleTests
{
    [Fact]
    public async Task CountersTrackMixedTrafficAndDrainToZero()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        await using var echo = EchoTarget.Start();
        await using var target = HttpProbeTarget.Start();
        Socks5Connector connector = (requested, connectorCt) => TcpSocks5Connection.ConnectAsync(
            new Socks5Target(0x01, "127.0.0.1", requested.Port), connectorCt);
        var counters = new Socks5Counters();
        await using var host = await MixedTestServer.StartAsync(connector, counters: counters);

        await using (var http = await RawProxyClient.ConnectAsync(host.EndPoint, ct))
        {
            await http.SendAsync(
                $"GET http://127.0.0.1:{target.Port}/count HTTP/1.1\r\nHost: 127.0.0.1:{target.Port}\r\n\r\n", ct);
            byte[] response = await http.ReadToEofAsync(ct);
            Assert.EndsWith("hello", Encoding.Latin1.GetString(response));
        }

        await MixedTestWait.UntilAsync(() => counters.Snapshot().ActiveConnections == 0, ct);
        Socks5Statistics afterHttp = counters.Snapshot();
        Assert.Equal(1, afterHttp.TotalConnections);
        Assert.Equal(0, afterHttp.ActiveConnections);
        Assert.True(afterHttp.BytesUp > 0);
        Assert.True(afterHttp.BytesDown >= 5);

        byte[] payload = TestAssertions.CreatePayload(24 * 1024, 4);
        await using (var socks = await Socks5TestClient.ConnectAsync(host.EndPoint, ct))
        {
            Socks5Reply reply = await socks.ConnectViaSocksAsync(
                Socks5Wire.Ipv4Request(0x01, IPAddress.Parse("127.0.0.1"), echo.Port), ct);
            Assert.Equal(Socks5Reply.Success, reply);
            Assert.Equal(1, counters.Snapshot().ActiveConnections);

            await socks.SendAsync(payload, ct);
            byte[] echoed = new byte[payload.Length];
            await socks.ReceiveExactAsync(echoed, ct);
            Assert.Equal(payload, echoed);
            socks.ShutdownSend();
            var one = new byte[1];
            Assert.Equal(0, await socks.ReceiveAsync(one, ct));
        }

        await MixedTestWait.UntilAsync(() => counters.Snapshot().ActiveConnections == 0, ct);
        Socks5Statistics afterSocks = counters.Snapshot();
        Assert.Equal(2, afterSocks.TotalConnections);
        Assert.Equal(0, afterSocks.ActiveConnections);
        Assert.True(afterSocks.BytesUp >= afterHttp.BytesUp + payload.Length);
        Assert.True(afterSocks.BytesDown >= afterHttp.BytesDown + payload.Length);
    }

    [Fact]
    public async Task ConcurrentMixedRequestsAllCompleteAndCountConnections()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        const int httpClients = 8;
        const int socksClients = 8;
        await using var echo = EchoTarget.Start();
        await using var target = HttpProbeTarget.Start();
        Socks5Connector connector = (requested, connectorCt) => TcpSocks5Connection.ConnectAsync(
            new Socks5Target(0x01, "127.0.0.1", requested.Port), connectorCt);
        var counters = new Socks5Counters();
        await using var host = await MixedTestServer.StartAsync(connector, counters: counters);

        var tasks = new List<Task>();
        for (int i = 0; i < httpClients; i++)
        {
            int index = i;
            tasks.Add(Task.Run(async () =>
            {
                await using var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct);
                await client.SendAsync(
                    $"GET http://127.0.0.1:{target.Port}/concurrent/{index} HTTP/1.1\r\n" +
                    $"Host: 127.0.0.1:{target.Port}\r\n\r\n", ct);
                string response = Encoding.Latin1.GetString(await client.ReadToEofAsync(ct));
                Assert.StartsWith("HTTP/1.1 200 OK\r\n", response);
                Assert.EndsWith("hello", response);
            }));
        }

        for (int i = 0; i < socksClients; i++)
        {
            int index = i;
            tasks.Add(Task.Run(async () =>
            {
                await using var client = await Socks5TestClient.ConnectAsync(host.EndPoint, ct);
                Socks5Reply reply = await client.ConnectViaSocksAsync(
                    Socks5Wire.Ipv4Request(0x01, IPAddress.Parse("127.0.0.1"), echo.Port), ct);
                Assert.Equal(Socks5Reply.Success, reply);
                byte[] payload = TestAssertions.CreatePayload(4096, index + 100);
                Task<byte[]> readTask = TestIo.ReceiveExactlyThenEofAsync(client.Socket, payload.Length, ct);
                await client.SendAsync(payload, ct);
                client.ShutdownSend();
                Assert.Equal(payload, await readTask);
            }));
        }

        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(30), ct);
        await MixedTestWait.UntilAsync(() => counters.Snapshot().ActiveConnections == 0, ct);
        Socks5Statistics snapshot = counters.Snapshot();
        Assert.Equal(httpClients + socksClients, snapshot.TotalConnections);
        Assert.Equal(0, snapshot.ActiveConnections);
        Assert.True(snapshot.BytesUp >= socksClients * 4096);
        Assert.True(snapshot.BytesDown >= socksClients * 4096);
    }

    [Fact]
    public async Task DisposeStopsListenerAbortsActiveConnectionsAndDrains()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        await using var echo = EchoTarget.Start();
        var counters = new Socks5Counters();
        var host = await MixedTestServer.StartAsync(TcpSocks5Connection.ConnectAsync, counters: counters);
        IPEndPoint endpoint = host.EndPoint;
        try
        {
            await using var tunnel = await RawProxyClient.ConnectAsync(endpoint, ct);
            await tunnel.SendAsync(
                $"CONNECT 127.0.0.1:{echo.Port} HTTP/1.1\r\nHost: 127.0.0.1:{echo.Port}\r\n\r\n", ct);
            Assert.Equal("HTTP/1.1 200 Connection Established\r\n\r\n", await tunnel.ReadHeadAsync(ct));
            await tunnel.SendAsync(Encoding.ASCII.GetBytes("ping"), ct);
            byte[] echoed = new byte[4];
            await TestIo.ReceiveExactAsync(tunnel.Socket, echoed, ct);
            Assert.Equal("ping", Encoding.ASCII.GetString(echoed));

            await using var idle = await RawProxyClient.ConnectAsync(endpoint, ct);
            await MixedTestWait.UntilAsync(() => counters.Snapshot().ActiveConnections == 2, ct);

            ValueTask first = host.Server.DisposeAsync();
            ValueTask second = host.Server.DisposeAsync();
            await Task.WhenAll(first.AsTask(), second.AsTask()).WaitAsync(TimeSpan.FromSeconds(10), ct);
            await host.Server.DisposeAsync();

            Socks5Statistics snapshot = counters.Snapshot();
            Assert.Equal(0, snapshot.ActiveConnections);
            Assert.Equal(2, snapshot.TotalConnections);

            var one = new byte[1];
            try
            {
                Assert.Equal(0, await tunnel.Socket.ReceiveAsync(one, SocketFlags.None, ct));
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted)
            {
            }

            try
            {
                Assert.Equal(0, await idle.Socket.ReceiveAsync(one, SocketFlags.None, ct));
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted)
            {
            }

            await TestAssertions.AssertConnectionRefusedAsync(endpoint, ct);
            await Assert.ThrowsAsync<ObjectDisposedException>(async () => await host.Server.StartAsync());
        }
        finally
        {
            await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
    }

    [Fact]
    public async Task StartAsyncLifetimeCancellationStopsListenerAndInFlightConnections()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        var counters = new Socks5Counters();
        var server = new MixedProxyServer(new IPEndPoint(IPAddress.Loopback, 0), TestConnectors.Throw, counters: counters);
        using var lifetime = new CancellationTokenSource();
        await server.StartAsync(lifetime.Token);
        IPEndPoint endpoint = server.BoundEndPoint;
        try
        {
            await using var inFlight = await RawProxyClient.ConnectAsync(endpoint, ct);
            await inFlight.SendAsync("GET http://example.test:8080/ HTTP/1.1\r\n", ct);
            await MixedTestWait.UntilAsync(() => counters.Snapshot().ActiveConnections == 1, ct);

            lifetime.Cancel();

            var one = new byte[1];
            try
            {
                Assert.Equal(0, await inFlight.Socket.ReceiveAsync(one, SocketFlags.None, ct));
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted)
            {
            }

            await TestAssertions.AssertConnectionRefusedAsync(endpoint, ct);
            await server.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Equal(0, counters.Snapshot().ActiveConnections);
        }
        finally
        {
            await server.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
    }

    [Fact]
    public async Task DisposeCancelsActiveHttpExchangeAndDisposesUpstream()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var target = HttpProbeTarget.Start(responseGate: gate.Task);
        var counters = new Socks5Counters();
        var host = await MixedTestServer.StartAsync(TcpSocks5Connection.ConnectAsync, counters: counters);
        try
        {
            await using var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct);
            await client.SendAsync(
                $"GET http://127.0.0.1:{target.Port}/hold HTTP/1.1\r\nHost: 127.0.0.1:{target.Port}\r\n\r\n", ct);
            await target.ReadRequestAsync(ct);
            await MixedTestWait.UntilAsync(() => counters.Snapshot().ActiveConnections == 1, ct);

            await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Equal(0, counters.Snapshot().ActiveConnections);

            var one = new byte[1];
            try
            {
                Assert.Equal(0, await client.Socket.ReceiveAsync(one, SocketFlags.None, ct));
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted)
            {
            }
        }
        finally
        {
            gate.TrySetResult(true);
            await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
    }

    [Fact]
    public async Task StartValidatesOptionsAndCanOnlyStartOnce()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        var invalidTimeout = new MixedProxyServer(
            new IPEndPoint(IPAddress.Loopback, 0), TestConnectors.Throw) { HandshakeTimeout = TimeSpan.Zero };
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => invalidTimeout.StartAsync());
        await invalidTimeout.DisposeAsync();

        var invalidHeaderLimit = new MixedProxyServer(
            new IPEndPoint(IPAddress.Loopback, 0), TestConnectors.Throw) { MaxHeaderBytes = 0 };
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => invalidHeaderLimit.StartAsync());
        await invalidHeaderLimit.DisposeAsync();

        var server = new MixedProxyServer(
            new IPEndPoint(IPAddress.Loopback, 0), TestConnectors.Throw) { MaxHeaderBytes = 1024 };
        Assert.Equal(TimeSpan.FromSeconds(30), server.HandshakeTimeout);
        await server.StartAsync(ct);
        Assert.True(server.BoundEndPoint.Port > 0);
        await Assert.ThrowsAsync<InvalidOperationException>(() => server.StartAsync(ct));
        await server.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => server.StartAsync(ct));
    }
    [Fact]
    public async Task DisposeWhileHttpConnectorPendingCancelsWithoutReply()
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

        var server = new MixedProxyServer(new IPEndPoint(IPAddress.Loopback, 0), Connector)
        {
            HandshakeTimeout = TimeSpan.FromSeconds(30),
        };
        await server.StartAsync();
        try
        {
            await using var client = await RawProxyClient.ConnectAsync(server.BoundEndPoint, ct);
            await client.SendAsync(
                "GET http://pending.example.test:8080/ HTTP/1.1\r\nHost: pending.example.test:8080\r\n\r\n", ct);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            await server.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Empty(await client.ReadToEofAsync(ct));
            await canceled.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            await TestAssertions.AssertConnectionRefusedAsync(server.BoundEndPoint, ct);
        }
        finally
        {
            await server.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
    }

    [Fact]
    public async Task DisposeReleasesHttpConnectRemoteConnection()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        var connector = new RecordingConnector();
        var host = await MixedTestServer.StartAsync(connector.Connector);
        try
        {
            await using var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct);
            await client.SendAsync(
                "CONNECT plain.example.test:443 HTTP/1.1\r\nHost: plain.example.test:443\r\n\r\n", ct);
            Assert.Equal("HTTP/1.1 200 Connection Established\r\n\r\n", await client.ReadHeadAsync(ct));
            TestRemoteConnection remote = Assert.Single(connector.Remotes);

            await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
            await remote.Disposed.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Equal(1, remote.DisposeCalls);
        }
        finally
        {
            await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
    }

}
