using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TsubasaSharp.Socks5.Tests;

public sealed class ProxyConnectionTelemetryTests
{
    [Fact]
    public async Task MixedLoopbackFlowsReportOpenThenClosedRowsAndConservedBytes()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        await using var echo = EchoTarget.Start();
        var responseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var httpTarget = HttpProbeTarget.Start(responseGate: responseGate.Task);
        Socks5Connector connector = (requested, connectorCt) => TcpSocks5Connection.ConnectAsync(
            new Socks5Target(0x01, "127.0.0.1", requested.Port), connectorCt);
        var counters = new Socks5Counters();
        var observer = new RecordingObserver();
        await using var host = await MixedTestServer.StartAsync(connector, counters: counters, connectionObserver: observer);

        byte[] socksPayload = TestAssertions.CreatePayload(512, 3);
        long socksId;
        await using (var socks = await Socks5TestClient.ConnectAsync(host.EndPoint, ct))
        {
            Socks5Reply reply = await socks.ConnectViaSocksAsync(
                Socks5Wire.Ipv4Request(0x01, IPAddress.Loopback, echo.Port), ct);
            Assert.Equal(Socks5Reply.Success, reply);
            await socks.SendAsync(socksPayload, ct);
            byte[] echoed = new byte[socksPayload.Length];
            await socks.ReceiveExactAsync(echoed, ct);
            Assert.Equal(socksPayload, echoed);

            await WaitForAsync(observer, rows => rows.Any(row =>
                row.Protocol == ProxyConnectionProtocol.Socks5 &&
                row.State == ProxyConnectionState.Open &&
                row.TargetHost == "127.0.0.1" && row.TargetPort == echo.Port &&
                row.BytesUp >= socksPayload.Length && row.BytesDown >= socksPayload.Length), ct);
            ProxyConnectionInfo open = observer.Latest.Single(row => row.Protocol == ProxyConnectionProtocol.Socks5);
            Assert.Null(open.ClosedAtMs);
            Assert.Null(open.Error);
            Assert.True(open.ConnectedAtMs > 0);
            socksId = open.Id;
            socks.ShutdownSend();
            var one = new byte[1];
            Assert.Equal(0, await socks.ReceiveAsync(one, ct));
        }

        await WaitForAsync(observer, rows => rows.Any(row =>
            row.Id == socksId && row.State == ProxyConnectionState.Closed && row.ClosedAtMs is not null), ct);
        ProxyConnectionInfo closedSocks = observer.Latest.Single(row => row.Id == socksId);
        Assert.Null(closedSocks.Error);
        Assert.True(closedSocks.ClosedAtMs >= closedSocks.ConnectedAtMs);
        Assert.Equal(socksPayload.Length, closedSocks.BytesUp);
        Assert.Equal(socksPayload.Length, closedSocks.BytesDown);

        byte[] connectPayload = TestAssertions.CreatePayload(384, 7);
        await using (var tunnel = await RawProxyClient.ConnectAsync(host.EndPoint, ct))
        {
            await tunnel.SendAsync(
                $"CONNECT 127.0.0.1:{echo.Port} HTTP/1.1\r\nHost: 127.0.0.1:{echo.Port}\r\n\r\n", ct);
            Assert.Equal("HTTP/1.1 200 Connection Established\r\n\r\n", await tunnel.ReadHeadAsync(ct));
            await tunnel.SendAsync(connectPayload, ct);
            byte[] echoed = new byte[connectPayload.Length];
            await TestIo.ReceiveExactAsync(tunnel.Socket, echoed, ct);
            Assert.Equal(connectPayload, echoed);

            await WaitForAsync(observer, rows => rows.Any(row =>
                row.Protocol == ProxyConnectionProtocol.HttpConnect &&
                row.State == ProxyConnectionState.Open &&
                row.TargetHost == "127.0.0.1" && row.TargetPort == echo.Port &&
                row.BytesUp >= connectPayload.Length && row.BytesDown >= connectPayload.Length), ct);
            ProxyConnectionInfo open = observer.Latest.Single(row => row.Protocol == ProxyConnectionProtocol.HttpConnect);
            Assert.Null(open.ClosedAtMs);
            Assert.Null(open.Error);
        }

        await WaitForAsync(observer, rows => rows.Any(row =>
            row.Protocol == ProxyConnectionProtocol.HttpConnect &&
            row.State == ProxyConnectionState.Closed && row.ClosedAtMs is not null), ct);
        ProxyConnectionInfo closedConnect = observer.Latest.Single(row => row.Protocol == ProxyConnectionProtocol.HttpConnect);
        Assert.Equal(connectPayload.Length, closedConnect.BytesUp);
        Assert.Equal(connectPayload.Length, closedConnect.BytesDown);
        Assert.Null(closedConnect.Error);

        await using (var http = await RawProxyClient.ConnectAsync(host.EndPoint, ct))
        {
            await http.SendAsync(
                $"GET http://127.0.0.1:{httpTarget.Port}/not-recorded?token=not-recorded HTTP/1.1\r\n" +
                $"Host: 127.0.0.1:{httpTarget.Port}\r\n" +
                "Proxy-Authorization: Basic c2VjcmV0\r\nConnection: close\r\n\r\n", ct);
            ReceivedHttpRequest received = await httpTarget.ReadRequestAsync(ct);
            Assert.StartsWith("GET /not-recorded?token=not-recorded HTTP/1.1\r\n", received.Head);
            Assert.DoesNotContain("Proxy-Authorization", received.Head, StringComparison.OrdinalIgnoreCase);

            await WaitForAsync(observer, rows => rows.Any(row =>
                row.Protocol == ProxyConnectionProtocol.HttpPlain &&
                row.State == ProxyConnectionState.Open &&
                row.TargetHost == "127.0.0.1" && row.TargetPort == httpTarget.Port &&
                row.BytesUp > 0 && row.BytesDown == 0), ct);
            ProxyConnectionInfo open = observer.Latest.Single(row => row.Protocol == ProxyConnectionProtocol.HttpPlain);
            Assert.Null(open.ClosedAtMs);
            Assert.Null(open.Error);

            responseGate.TrySetResult();
            byte[] response = await http.ReadToEofAsync(ct);
            Assert.StartsWith("HTTP/1.1 200 OK\r\n", Encoding.Latin1.GetString(response));
            Assert.EndsWith("hello", Encoding.Latin1.GetString(response));
        }

        await WaitForAsync(observer, rows => rows.Any(row =>
            row.Protocol == ProxyConnectionProtocol.HttpPlain &&
            row.State == ProxyConnectionState.Closed && row.ClosedAtMs is not null), ct);
        ProxyConnectionInfo closedPlain = observer.Latest.Single(row => row.Protocol == ProxyConnectionProtocol.HttpPlain);
        Assert.True(closedPlain.BytesDown >= 5);
        Assert.True(closedPlain.BytesUp > 0);
        Assert.Null(closedPlain.Error);

        await WaitForAsync(observer, rows =>
            rows.Length == 3 && rows.All(row => row.State == ProxyConnectionState.Closed) &&
            counters.Snapshot().ActiveConnections == 0, ct);
        ProxyConnectionInfo[] finalRows = observer.Latest;
        Socks5Statistics countersSnapshot = counters.Snapshot();
        Assert.Equal(3, countersSnapshot.TotalConnections);
        Assert.Equal(3, finalRows.Length);
        Assert.Equal(3, finalRows.Select(row => row.Id).Distinct().Count());
        Assert.Equal(finalRows.Sum(row => row.BytesUp), countersSnapshot.BytesUp);
        Assert.Equal(finalRows.Sum(row => row.BytesDown), countersSnapshot.BytesDown);
        Assert.All(finalRows, row =>
        {
            Assert.True(row.Id > 0);
            Assert.True(row.ClosedAtMs >= row.ConnectedAtMs);
            Assert.True(row.BytesUp > 0);
            Assert.True(row.BytesDown > 0);
            Assert.Null(row.Error);
        });
    }

    [Fact]
    public async Task RejectedAndFailedFlowsKeepNullTargetsAndSafeErrors()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        int calls = 0;
        Socks5Connector connector = (_, _) =>
        {
            Interlocked.Increment(ref calls);
            throw new IOException("dial failed for test");
        };
        var counters = new Socks5Counters();
        var observer = new RecordingObserver();
        await using var host = await MixedTestServer.StartAsync(connector, counters: counters, connectionObserver: observer);

        await using (var socks = await Socks5TestClient.ConnectAsync(host.EndPoint, ct))
        {
            byte[] greeting = await socks.GreetAsync(new byte[] { 0x00 }, ct);
            Assert.Equal(new byte[] { 0x05, 0x00 }, greeting);
            Socks5Reply reply = await socks.RequestAsync(
                Socks5Wire.DomainRequest(0x02, "example.com", 80), ct);
            Assert.Equal((byte)0x07, reply.ReplyCode);
        }

        await WaitForAsync(observer, rows => rows.Any(row =>
            row.Protocol == ProxyConnectionProtocol.Socks5 && row.State == ProxyConnectionState.Rejected), ct);
        ProxyConnectionInfo rejectedSocks = observer.Latest.Single(row => row.Protocol == ProxyConnectionProtocol.Socks5);
        Assert.Equal("example.com", rejectedSocks.TargetHost);
        Assert.Equal(80, rejectedSocks.TargetPort);
        Assert.NotNull(rejectedSocks.Error);
        Assert.NotNull(rejectedSocks.ClosedAtMs);
        Assert.Equal(0, rejectedSocks.BytesUp);
        Assert.Equal(0, rejectedSocks.BytesDown);

        await using (var raw = await RawProxyClient.ConnectAsync(host.EndPoint, ct))
        {
            await raw.SendAsync("GET /only-origin HTTP/1.1\r\nHost: example.test\r\n\r\n", ct);
            raw.ShutdownSend();
            string response = Encoding.Latin1.GetString(await raw.ReadToEofAsync(ct));
            Assert.StartsWith("HTTP/1.1 400 Bad Request", response);
        }

        await WaitForAsync(observer, rows => rows.Any(row =>
            row.Protocol == ProxyConnectionProtocol.Unknown && row.State == ProxyConnectionState.Rejected), ct);
        ProxyConnectionInfo rejectedHttp = observer.Latest.Single(row => row.Protocol == ProxyConnectionProtocol.Unknown);
        Assert.Null(rejectedHttp.TargetHost);
        Assert.Null(rejectedHttp.TargetPort);
        Assert.NotNull(rejectedHttp.Error);
        Assert.NotNull(rejectedHttp.ClosedAtMs);
        Assert.Equal(0, rejectedHttp.BytesUp);
        Assert.Equal(0, rejectedHttp.BytesDown);

        await using (var raw = await RawProxyClient.ConnectAsync(host.EndPoint, ct))
        {
            await raw.SendAsync(
                "CONNECT 127.0.0.1:65000 HTTP/1.1\r\nHost: 127.0.0.1:65000\r\n\r\n", ct);
            string response = Encoding.Latin1.GetString(await raw.ReadToEofAsync(ct));
            Assert.StartsWith("HTTP/1.1 502 Bad Gateway", response);
        }

        await WaitForAsync(observer, rows => rows.Any(row =>
            row.Protocol == ProxyConnectionProtocol.HttpConnect && row.State == ProxyConnectionState.Failed), ct);
        ProxyConnectionInfo failedHttp = observer.Latest.Single(row => row.Protocol == ProxyConnectionProtocol.HttpConnect);
        Assert.Equal("127.0.0.1", failedHttp.TargetHost);
        Assert.Equal(65000, failedHttp.TargetPort);
        Assert.NotNull(failedHttp.Error);
        Assert.DoesNotContain("example.test", failedHttp.Error, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(failedHttp.ClosedAtMs);
        Assert.Equal(0, failedHttp.BytesUp);
        Assert.Equal(0, failedHttp.BytesDown);

        Assert.Equal(1, calls);
        await WaitForAsync(observer, rows =>
            rows.Length == 3 && rows.All(row => row.State != ProxyConnectionState.Open) &&
            counters.Snapshot().ActiveConnections == 0, ct);
        Assert.Equal(3, observer.Latest.Select(row => row.Id).Distinct().Count());
        Assert.Equal(3, counters.Snapshot().TotalConnections);
        Assert.Equal(0, counters.Snapshot().BytesUp);
        Assert.Equal(0, counters.Snapshot().BytesDown);
    }

    [Fact]
    public async Task ConcurrentMixedFlowsGetDistinctIdsAndConservedTotals()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        await using var echo = EchoTarget.Start();
        await using var httpTarget = HttpProbeTarget.Start();
        Socks5Connector connector = (requested, connectorCt) => TcpSocks5Connection.ConnectAsync(
            new Socks5Target(0x01, "127.0.0.1", requested.Port), connectorCt);
        var counters = new Socks5Counters();
        var observer = new RecordingObserver();
        await using var host = await MixedTestServer.StartAsync(connector, counters: counters, connectionObserver: observer);

        var tasks = new List<Task>();
        for (int i = 0; i < 4; i++)
        {
            int index = i;
            tasks.Add(Task.Run(async () =>
            {
                await using var socks = await Socks5TestClient.ConnectAsync(host.EndPoint, ct);
                Socks5Reply reply = await socks.ConnectViaSocksAsync(
                    Socks5Wire.Ipv4Request(0x01, IPAddress.Loopback, echo.Port), ct);
                Assert.Equal(Socks5Reply.Success, reply);
                byte[] payload = TestAssertions.CreatePayload(2048, 50 + index);
                await socks.SendAsync(payload, ct);
                byte[] echoed = new byte[payload.Length];
                await socks.ReceiveExactAsync(echoed, ct);
                Assert.Equal(payload, echoed);
                socks.ShutdownSend();
                var one = new byte[1];
                Assert.Equal(0, await socks.ReceiveAsync(one, ct));
            }));
        }

        for (int i = 0; i < 2; i++)
        {
            int index = i;
            tasks.Add(Task.Run(async () =>
            {
                await using var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct);
                await client.SendAsync(
                    $"GET http://127.0.0.1:{httpTarget.Port}/concurrent/{index} HTTP/1.1\r\n" +
                    $"Host: 127.0.0.1:{httpTarget.Port}\r\nConnection: close\r\n\r\n", ct);
                string response = Encoding.Latin1.GetString(await client.ReadToEofAsync(ct));
                Assert.StartsWith("HTTP/1.1 200 OK\r\n", response);
                Assert.EndsWith("hello", response);
            }));
        }

        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(25), ct);
        await WaitForAsync(observer, rows =>
            rows.Length == 6 && rows.All(row => row.State == ProxyConnectionState.Closed) &&
            counters.Snapshot().ActiveConnections == 0, ct);
        ProxyConnectionInfo[] rows = observer.Latest;
        Socks5Statistics snapshot = counters.Snapshot();
        Assert.Equal(6, snapshot.TotalConnections);
        Assert.Equal(0, snapshot.ActiveConnections);
        Assert.Equal(6, rows.Select(row => row.Id).Distinct().Count());
        Assert.All(rows, row => Assert.True(row.Id > 0));
        ProxyConnectionInfo[] socksRows = rows.Where(row => row.Protocol == ProxyConnectionProtocol.Socks5).ToArray();
        Assert.Equal(4, socksRows.Length);
        Assert.All(socksRows, row =>
        {
            Assert.Equal("127.0.0.1", row.TargetHost);
            Assert.Equal(echo.Port, row.TargetPort);
            Assert.True(row.BytesUp >= 2048);
            Assert.True(row.BytesDown >= 2048);
            Assert.Null(row.Error);
        });
        ProxyConnectionInfo[] plainRows = rows.Where(row => row.Protocol == ProxyConnectionProtocol.HttpPlain).ToArray();
        Assert.Equal(2, plainRows.Length);
        Assert.All(plainRows, row =>
        {
            Assert.Equal("127.0.0.1", row.TargetHost);
            Assert.Equal(httpTarget.Port, row.TargetPort);
            Assert.True(row.BytesUp > 0);
            Assert.True(row.BytesDown >= 5);
            Assert.Null(row.Error);
        });
        Assert.Equal(rows.Sum(row => row.BytesUp), snapshot.BytesUp);
        Assert.Equal(rows.Sum(row => row.BytesDown), snapshot.BytesDown);
    }

    [Fact]
    public async Task ThrowingObserverCannotBreakProxyRelay()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        await using var echo = EchoTarget.Start();
        var observer = new RecordingObserver
        {
            OnChanged = _ => throw new InvalidOperationException("observer failure"),
        };
        var counters = new Socks5Counters();
        await using var host = await MixedTestServer.StartAsync(TcpSocks5Connection.ConnectAsync, counters: counters, connectionObserver: observer);

        byte[] payload = TestAssertions.CreatePayload(256, 13);
        await using (var socks = await Socks5TestClient.ConnectAsync(host.EndPoint, ct))
        {
            Socks5Reply reply = await socks.ConnectViaSocksAsync(
                Socks5Wire.Ipv4Request(0x01, IPAddress.Loopback, echo.Port), ct);
            Assert.Equal(Socks5Reply.Success, reply);
            await socks.SendAsync(payload, ct);
            byte[] echoed = new byte[payload.Length];
            await socks.ReceiveExactAsync(echoed, ct);
            Assert.Equal(payload, echoed);
            socks.ShutdownSend();
            var one = new byte[1];
            Assert.Equal(0, await socks.ReceiveAsync(one, ct));
        }

        await WaitForAsync(observer, rows =>
            rows.Length == 1 && rows[0].State == ProxyConnectionState.Closed &&
            counters.Snapshot().ActiveConnections == 0, ct);
        Assert.Equal(echo.Port, observer.Latest[0].TargetPort);
        Assert.Equal(payload.Length, observer.Latest[0].BytesUp);
        Assert.Equal(payload.Length, observer.Latest[0].BytesDown);
        Assert.Equal(1, counters.Snapshot().TotalConnections);
    }

    private static Task WaitForAsync(RecordingObserver observer, Func<ProxyConnectionInfo[], bool> predicate, CancellationToken ct)
        => MixedTestWait.UntilAsync(() => predicate(observer.Latest), ct);

    private sealed class RecordingObserver : IProxyConnectionObserver
    {
        private readonly ConcurrentDictionary<long, ProxyConnectionInfo> _latest = new();

        public Action<ProxyConnectionInfo>? OnChanged { get; init; }

        public ProxyConnectionInfo[] Latest => _latest.Values.OrderBy(row => row.Id).ToArray();

        public void OnConnectionChanged(ProxyConnectionInfo connection)
        {
            _latest[connection.Id] = connection;
            OnChanged?.Invoke(connection);
        }
    }
}
