using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TsubasaSharp.Socks5.Tests;

public sealed class MixedHttpProxyCorrectnessTests
{
    private const string KeepAliveResponse = "HTTP/1.1 200 OK\r\nContent-Length: 5\r\n\r\nhello";

    private static byte[] Latin1(string text) => Encoding.Latin1.GetBytes(text);

    private static string Text(byte[] bytes) => Encoding.Latin1.GetString(bytes);

    [Fact]
    public async Task KeepAliveServesMultipleSequentialRequestsAndReconnectsUpstream()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        await using var target = HttpProbeTarget.Start(Latin1(KeepAliveResponse));
        var connector = new RecordingTcpConnector(target.EndPoint);
        await using var host = await MixedTestServer.StartAsync(connector.Connector);
        await using var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct);
        var reader = new BufferedSocketReader(client.Socket);

        await client.SendAsync(
            "GET http://example.test:8080/one HTTP/1.1\r\nHost: example.test\r\n" +
            "Connection: keep-alive, X-Hop\r\nX-Hop: remove-me\r\nProxy-Authorization: Basic abc\r\n\r\n",
            ct);
        string firstHead = Text(await reader.ReadHeadAsync(ct));
        Assert.StartsWith("HTTP/1.1 200 OK\r\n", firstHead);
        Assert.Equal("hello", Text(await reader.ReadExactAsync(5, ct)));

        await client.SendAsync(
            "POST http://example.test:8080/two HTTP/1.1\r\nHost: example.test\r\nContent-Length: 3\r\n\r\nabc",
            ct);
        string secondHead = Text(await reader.ReadHeadAsync(ct));
        Assert.StartsWith("HTTP/1.1 200 OK\r\n", secondHead);
        Assert.Equal("hello", Text(await reader.ReadExactAsync(5, ct)));

        ReceivedHttpRequest first = await target.ReadRequestAsync(ct);
        ReceivedHttpRequest second = await target.ReadRequestAsync(ct);
        Assert.Equal("GET /one HTTP/1.1", first.RequestLine);
        Assert.Equal("POST /two HTTP/1.1", second.RequestLine);
        Assert.Equal("example.test:8080", first.GetHeader("Host"));
        Assert.Equal("close", first.GetHeader("Connection"));
        Assert.Null(first.GetHeader("X-Hop"));
        Assert.Null(first.GetHeader("Proxy-Authorization"));
        Assert.Equal("abc", Text(second.Body));
        Assert.Equal(2, target.AcceptedConnections);

        client.ShutdownSend();
        await client.ReadToEofAsync(ct);
    }

    [Fact]
    public async Task PipelinedRequestsAreServedInOrderWithoutLosingBufferedBytes()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        await using var target = HttpProbeTarget.Start(Latin1(KeepAliveResponse));
        var connector = new RecordingTcpConnector(target.EndPoint);
        await using var host = await MixedTestServer.StartAsync(connector.Connector);
        await using var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct);
        var reader = new BufferedSocketReader(client.Socket);

        await client.SendAsync(
            "GET http://example.test:8080/pipe-one HTTP/1.1\r\nHost: example.test\r\n\r\n" +
            "GET http://example.test:8080/pipe-two HTTP/1.1\r\nHost: example.test\r\n\r\n",
            ct);
        Assert.StartsWith("HTTP/1.1 200 OK\r\n", Text(await reader.ReadHeadAsync(ct)));
        Assert.Equal("hello", Text(await reader.ReadExactAsync(5, ct)));
        Assert.StartsWith("HTTP/1.1 200 OK\r\n", Text(await reader.ReadHeadAsync(ct)));
        Assert.Equal("hello", Text(await reader.ReadExactAsync(5, ct)));

        ReceivedHttpRequest first = await target.ReadRequestAsync(ct);
        ReceivedHttpRequest second = await target.ReadRequestAsync(ct);
        Assert.Equal("GET /pipe-one HTTP/1.1", first.RequestLine);
        Assert.Equal("GET /pipe-two HTTP/1.1", second.RequestLine);
        Assert.Equal(2, target.AcceptedConnections);
    }

    [Fact]
    public async Task ChunkedResponseKeepsClientConnectionAndForwardsTrailers()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        const string chunkBody = "5\r\nhello\r\n6\r\n world\r\n0\r\nX-Note: one\r\n\r\n";
        await using var target = HttpProbeTarget.Start(Latin1("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n" + chunkBody));
        var connector = new RecordingTcpConnector(target.EndPoint);
        await using var host = await MixedTestServer.StartAsync(connector.Connector);
        await using var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct);
        var reader = new BufferedSocketReader(client.Socket);

        for (int index = 0; index < 2; index++)
        {
            await client.SendAsync("GET http://example.test:8080/chunked HTTP/1.1\r\nHost: example.test\r\n\r\n", ct);
            string head = Text(await reader.ReadHeadAsync(ct));
            Assert.StartsWith("HTTP/1.1 200 OK\r\n", head);
            Assert.Contains("Transfer-Encoding: chunked\r\n", head);
            Assert.Equal(chunkBody, Text(await reader.ReadExactAsync(chunkBody.Length, ct)));
        }

        Assert.Equal(2, target.AcceptedConnections);
    }

    [Fact]
    public async Task CloseDelimitedResponseIsForwardedUntilUpstreamEofAndClientCloses()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        const string response = "HTTP/1.1 200 OK\r\nConnection: close\r\n\r\nfirst-chunk-until-eof";
        await using var target = HttpProbeTarget.Start(Latin1(response));
        var connector = new RecordingTcpConnector(target.EndPoint);
        await using var host = await MixedTestServer.StartAsync(connector.Connector);
        await using var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct);

        await client.SendAsync("GET http://example.test:8080/eof HTTP/1.1\r\nHost: example.test\r\n\r\n", ct);
        byte[] received = await client.ReadToEofAsync(ct);
        Assert.Equal(response, Text(received));
        ReceivedHttpRequest forwarded = await target.ReadRequestAsync(ct);
        Assert.Equal("GET /eof HTTP/1.1", forwarded.RequestLine);
    }

    [Theory]
    [InlineData("GET", "HTTP/1.1 204 No Content\r\n\r\n", "HTTP/1.1 204 No Content")]
    [InlineData("GET", "HTTP/1.1 304 Not Modified\r\nContent-Length: 7\r\n\r\n", "HTTP/1.1 304 Not Modified")]
    [InlineData("HEAD", "HTTP/1.1 200 OK\r\nContent-Length: 7\r\n\r\n", "HTTP/1.1 200 OK")]
    public async Task BodylessResponsesDoNotConsumeABodyAndKeepTheClientConnection(string method, string response, string expectedStatusLine)
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        await using var target = HttpProbeTarget.Start(Latin1(response));
        var connector = new RecordingTcpConnector(target.EndPoint);
        await using var host = await MixedTestServer.StartAsync(connector.Connector, idleTimeout: TimeSpan.FromSeconds(2));
        await using var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct);
        var reader = new BufferedSocketReader(client.Socket);

        for (int index = 0; index < 2; index++)
        {
            await client.SendAsync(method + " http://example.test:8080/bodyless HTTP/1.1\r\nHost: example.test\r\n\r\n", ct);
            string head = Text(await reader.ReadHeadAsync(ct));
            Assert.StartsWith(expectedStatusLine + "\r\n", head);
        }

        Assert.Equal(2, target.AcceptedConnections);
        ReceivedHttpRequest first = await target.ReadRequestAsync(ct);
        Assert.Equal(method + " /bodyless HTTP/1.1", first.RequestLine);
    }

    [Fact]
    public async Task OptionsStarAndArbitraryTokenMethodAreForwardedOnAKeepAliveConnection()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        await using var target = HttpProbeTarget.Start(Latin1(KeepAliveResponse));
        var connector = new RecordingTcpConnector(target.EndPoint);
        await using var host = await MixedTestServer.StartAsync(connector.Connector);
        await using var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct);
        var reader = new BufferedSocketReader(client.Socket);

        await client.SendAsync("OPTIONS * HTTP/1.1\r\nHost: example.test:8080\r\n\r\n", ct);
        Assert.StartsWith("HTTP/1.1 200 OK\r\n", Text(await reader.ReadHeadAsync(ct)));
        Assert.Equal("hello", Text(await reader.ReadExactAsync(5, ct)));
        await client.SendAsync("BREW http://example.test:8080/pot HTTP/1.1\r\nHost: wrong.test\r\n\r\n", ct);
        Assert.StartsWith("HTTP/1.1 200 OK\r\n", Text(await reader.ReadHeadAsync(ct)));
        Assert.Equal("hello", Text(await reader.ReadExactAsync(5, ct)));

        ReceivedHttpRequest first = await target.ReadRequestAsync(ct);
        ReceivedHttpRequest second = await target.ReadRequestAsync(ct);
        Assert.Equal("OPTIONS * HTTP/1.1", first.RequestLine);
        Assert.Equal("example.test:8080", first.GetHeader("Host"));
        Assert.Equal("BREW /pot HTTP/1.1", second.RequestLine);
        Assert.Equal("example.test:8080", second.GetHeader("Host"));
    }

    [Fact]
    public async Task ExpectContinueWaitsForClientBodyAndRelaysInterimAndFinalResponses()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        string? forwardedHead = null;
        byte[]? forwardedBody = null;
        var upstream = new ScriptedTcpUpstream(async (socket, reader, upstreamCt) =>
        {
            string head = Text(await reader.ReadHeadAsync(upstreamCt));
            await TestIo.SendAllAsync(socket, Latin1("HTTP/1.1 100 Continue\r\nX-Info: interim\r\n\r\n"), upstreamCt);
            byte[] body = await reader.ReadExactAsync(5, upstreamCt);
            await TestIo.SendAllAsync(socket, Latin1("HTTP/1.1 201 Created\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"), upstreamCt);
            await ShutdownAndDrainAsync(socket, upstreamCt);
            forwardedHead = head;
            forwardedBody = body;
        });
        await using var upstreamScope = upstream;
        var connector = new RecordingTcpConnector(upstream.EndPoint);
        await using var host = await MixedTestServer.StartAsync(connector.Connector);
        await using var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct);
        var reader = new BufferedSocketReader(client.Socket);

        await client.SendAsync(
            "POST http://example.test:8080/expect HTTP/1.1\r\nHost: example.test\r\nContent-Length: 5\r\nExpect: 100-continue\r\n\r\n",
            ct);
        string interim = Text(await reader.ReadHeadAsync(ct));
        Assert.StartsWith("HTTP/1.1 100 Continue\r\n", interim);
        Assert.Contains("X-Info: interim\r\n", interim);
        await client.SendAsync(Latin1("hello"), ct);
        string finalHead = Text(await reader.ReadHeadAsync(ct));
        Assert.StartsWith("HTTP/1.1 201 Created\r\n", finalHead);
        Assert.Equal("ok", Text(await reader.ReadExactAsync(2, ct)));
        Assert.Empty(await client.ReadToEofAsync(ct));
        await upstream.Completion;
        Assert.IsType<string>(forwardedHead);
        Assert.Contains("Expect: 100-continue\r\n", forwardedHead);
        Assert.IsType<byte[]>(forwardedBody);
        Assert.Equal("hello", Text(forwardedBody));
    }

    [Fact]
    public async Task ProtocolUpgradeSwitchesToAnOpaqueByteTunnelAndKeepsBufferedBytes()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        string? forwardedHead = null;
        var upstream = new ScriptedTcpUpstream(async (socket, reader, upstreamCt) =>
        {
            string head = Text(await reader.ReadHeadAsync(upstreamCt));
            await TestIo.SendAllAsync(socket, Latin1("HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\nUpgrade: websocket\r\n\r\nserver-first"), upstreamCt);
            byte[] frame = await reader.ReadExactAsync(12, upstreamCt);
            await TestIo.SendAllAsync(socket, frame, upstreamCt);
            await ShutdownAndDrainAsync(socket, upstreamCt);
            forwardedHead = head;
        });
        await using var upstreamScope = upstream;
        var connector = new RecordingTcpConnector(upstream.EndPoint);
        await using var host = await MixedTestServer.StartAsync(connector.Connector);
        await using var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct);
        var reader = new BufferedSocketReader(client.Socket);

        await client.SendAsync(
            "GET http://example.test:8080/ws HTTP/1.1\r\nHost: example.test\r\n" +
            "Connection: keep-alive, Upgrade\r\nUpgrade: websocket\r\nProxy-Connection: keep-alive\r\n" +
            "Sec-WebSocket-Version: 13\r\n\r\n",
            ct);
        string head = Text(await reader.ReadHeadAsync(ct));
        Assert.StartsWith("HTTP/1.1 101 Switching Protocols\r\n", head);
        Assert.Equal("server-first", Text(await reader.ReadExactAsync(12, ct)));
        await client.SendAsync(Latin1("client-frame"), ct);
        Assert.Equal("client-frame", Text(await reader.ReadExactAsync(12, ct)));
        client.ShutdownSend();
        await upstream.Completion;
        Assert.IsType<string>(forwardedHead);
        Assert.Contains("Connection: Upgrade\r\n", forwardedHead);
        Assert.Contains("Upgrade: websocket\r\n", forwardedHead);
        Assert.DoesNotContain("Proxy-Connection:", forwardedHead, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task IdleKeepAliveConnectionIsClosedAfterTheConfiguredTimeout()
    {
        using var timeout = TestAssertions.CreateTimeout(10);
        CancellationToken ct = timeout.Token;
        await using var target = HttpProbeTarget.Start(Latin1(KeepAliveResponse));
        var connector = new RecordingTcpConnector(target.EndPoint);
        await using var host = await MixedTestServer.StartAsync(connector.Connector, idleTimeout: TimeSpan.FromMilliseconds(300));
        await using var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct);
        var reader = new BufferedSocketReader(client.Socket);

        await client.SendAsync("GET http://example.test:8080/idle HTTP/1.1\r\nHost: example.test\r\n\r\n", ct);
        Assert.StartsWith("HTTP/1.1 200 OK\r\n", Text(await reader.ReadHeadAsync(ct)));
        Assert.Equal("hello", Text(await reader.ReadExactAsync(5, ct)));
        var stopwatch = Stopwatch.StartNew();
        var one = new byte[1];
        int read = await client.Socket.ReceiveAsync(one, SocketFlags.None, ct);
        Assert.Equal(0, read);
        Assert.InRange(stopwatch.Elapsed, TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(5));
    }

    private static async Task ShutdownAndDrainAsync(Socket socket, CancellationToken ct)
    {
        try { socket.Shutdown(SocketShutdown.Send); } catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
        var drain = new byte[256];
        while (await socket.ReceiveAsync(drain, SocketFlags.None, ct) > 0)
        {
        }
    }
}

internal sealed class ScriptedTcpUpstream : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptTask;

    public ScriptedTcpUpstream(Func<Socket, BufferedSocketReader, CancellationToken, Task> script)
    {
        _listener.Start();
        EndPoint = (IPEndPoint)_listener.LocalEndpoint;
        _acceptTask = RunAsync(script);
    }

    public IPEndPoint EndPoint { get; }

    public Task Completion => _acceptTask;

    private async Task RunAsync(Func<Socket, BufferedSocketReader, CancellationToken, Task> script)
    {
        Socket socket = await _listener.AcceptSocketAsync(_cts.Token).ConfigureAwait(false);
        using (socket)
        {
            await script(socket, new BufferedSocketReader(socket), _cts.Token).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        try { await _acceptTask.ConfigureAwait(false); } catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException) { }
        _cts.Dispose();
    }
}
