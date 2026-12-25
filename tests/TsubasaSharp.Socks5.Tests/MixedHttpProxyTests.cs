using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TsubasaSharp.Socks5.Tests;

public sealed class MixedHttpProxyTests
{
    private static int FindHeaderEnd(byte[] data)
    {
        for (int i = 0; i + 4 <= data.Length; i++)
        {
            if (data[i] == (byte)'\r' && data[i + 1] == (byte)'\n' &&
                data[i + 2] == (byte)'\r' && data[i + 3] == (byte)'\n')
            {
                return i + 4;
            }
        }

        return -1;
    }

    [Fact]
    public async Task Socks5ConnectStillRelaysOnMixedPort()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        await using var echo = EchoTarget.Start();
        var connector = new RecordingTcpConnector(echo.EndPoint);
        await using var host = await MixedTestServer.StartAsync(connector.Connector);
        await using var client = await Socks5TestClient.ConnectAsync(host.EndPoint, ct);

        Socks5Reply reply = await client.ConnectViaSocksAsync(
            Socks5Wire.DomainRequest(0x01, "socks.example.test", echo.Port), ct);
        Assert.Equal(Socks5Reply.Success, reply);
        Assert.Equal(new Socks5Target(0x03, "socks.example.test", echo.Port), Assert.Single(connector.Targets));

        byte[] payload = TestAssertions.CreatePayload(64 * 1024, 7);
        Task<byte[]> readTask = TestIo.ReceiveExactlyThenEofAsync(client.Socket, payload.Length, ct);
        await client.SendAsync(payload, ct);
        client.ShutdownSend();
        Assert.Equal(payload, await readTask);
    }

    [Fact]
    public async Task HttpAbsoluteFormGetIsRewrittenAndHopByHopHeadersAreStripped()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        await using var target = HttpProbeTarget.Start();
        var connector = new RecordingTcpConnector(target.EndPoint);
        await using var host = await MixedTestServer.StartAsync(connector.Connector);
        await using var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct);

        string request =
            "GET http://example.test:8080/a/b?q=1 HTTP/1.1\r\n" +
            "Host: ignored.invalid\r\n" +
            "Proxy-Connection: keep-alive\r\n" +
            "Proxy-Authorization: Basic c2VjcmV0\r\n" +
            "Connection: keep-alive, X-Hop-Only\r\n" +
            "X-Hop-Only: drop-me\r\n" +
            "X-Custom: keep-me\r\n" +
            "\r\n";
        await client.SendAsync(request, ct);
        byte[] response = await client.ReadToEofAsync(ct);
        string responseText = Encoding.Latin1.GetString(response);
        Assert.StartsWith("HTTP/1.1 200 OK\r\n", responseText);
        Assert.EndsWith("hello", responseText);

        Assert.Equal(new Socks5Target(0x03, "example.test", 8080), Assert.Single(connector.Targets));
        ReceivedHttpRequest received = await target.ReadRequestAsync(ct);
        Assert.Equal("GET /a/b?q=1 HTTP/1.1", received.RequestLine);
        Assert.Equal("example.test:8080", received.GetHeader("Host"));
        Assert.Equal(1, received.CountHeaders("Host"));
        Assert.Null(received.GetHeader("Proxy-Connection"));
        Assert.Null(received.GetHeader("Proxy-Authorization"));
        Assert.Null(received.GetHeader("X-Hop-Only"));
        Assert.Equal("close", received.GetHeader("Connection"));
        Assert.Equal("keep-me", received.GetHeader("X-Custom"));
        Assert.Empty(received.Body);
        Assert.StartsWith("GET /a/b?q=1 HTTP/1.1\r\n", received.Head);
    }

    [Theory]
    [InlineData("http://example.test/path", "/path", "example.test", "example.test", 80, 0x03)]
    [InlineData("http://example.test?x=1&y=2", "/?x=1&y=2", "example.test", "example.test", 80, 0x03)]
    [InlineData("http://example.test:8080", "/", "example.test:8080", "example.test", 8080, 0x03)]
    [InlineData("HTTP://EXAMPLE.test:81/dot/.", "/dot/.", "EXAMPLE.test:81", "EXAMPLE.test", 81, 0x03)]
    [InlineData("http://127.0.0.1:9000/ip", "/ip", "127.0.0.1:9000", "127.0.0.1", 9000, 0x01)]
    public async Task AbsoluteFormVariantsAreNormalizedToOriginForm(
        string absoluteTarget, string expectedOriginForm, string expectedHostHeader,
        string expectedHost, int expectedPort, int expectedAddressType)
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        await using var target = HttpProbeTarget.Start();
        var connector = new RecordingTcpConnector(target.EndPoint);
        await using var host = await MixedTestServer.StartAsync(connector.Connector);
        await using var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct);

        await client.SendAsync($"GET {absoluteTarget} HTTP/1.1\r\nHost: stale.invalid\r\n\r\n", ct);
        byte[] response = await client.ReadToEofAsync(ct);
        Assert.StartsWith("HTTP/1.1 200 OK\r\n", Encoding.Latin1.GetString(response));

        Socks5Target recorded = Assert.Single(connector.Targets);
        Assert.Equal((byte)expectedAddressType, recorded.AddressType);
        Assert.Equal(expectedHost, recorded.Host);
        Assert.Equal(expectedPort, recorded.Port);
        ReceivedHttpRequest received = await target.ReadRequestAsync(ct);
        Assert.Equal($"GET {expectedOriginForm} HTTP/1.1", received.RequestLine);
        Assert.Equal(expectedHostHeader, received.GetHeader("Host"));
    }

    [Fact]
    public async Task HttpPostForwardsBinaryBodyAndRelaysLargeResponse()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        byte[] responseBody = TestAssertions.CreatePayload(48 * 1024, 99);
        byte[] responseHead = Encoding.Latin1.GetBytes(
            $"HTTP/1.1 201 Created\r\nContent-Length: {responseBody.Length}\r\nConnection: close\r\n\r\n");
        await using var target = HttpProbeTarget.Start(responseHead.Concat(responseBody).ToArray());
        var connector = new RecordingTcpConnector(target.EndPoint);
        await using var host = await MixedTestServer.StartAsync(connector.Connector);
        await using var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct);

        byte[] body = TestAssertions.CreatePayload(32 * 1024, 5);
        string head =
            "POST http://post.test:8080/submit?x=1 HTTP/1.1\r\n" +
            "Host: post.test:8080\r\n" +
            "Content-Type: application/octet-stream\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "X-Custom: yes\r\n" +
            "\r\n";
        byte[] requestBytes = Encoding.Latin1.GetBytes(head).Concat(body).ToArray();
        await client.SendAsync(requestBytes, ct);
        byte[] actual = await client.ReadToEofAsync(ct);
        int headerEnd = FindHeaderEnd(actual);
        Assert.True(headerEnd > 0);
        Assert.StartsWith("HTTP/1.1 201 Created\r\n", Encoding.Latin1.GetString(actual, 0, headerEnd));
        Assert.Equal(responseBody, actual[headerEnd..]);

        ReceivedHttpRequest received = await target.ReadRequestAsync(ct);
        Assert.Equal("POST /submit?x=1 HTTP/1.1", received.RequestLine);
        Assert.Equal("post.test:8080", received.GetHeader("Host"));
        Assert.Equal(body, received.Body);
        Assert.Equal("yes", received.GetHeader("X-Custom"));
    }

    [Fact]
    public async Task HttpChunkedPostBodyIsForwardedWithoutReframing()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        await using var target = HttpProbeTarget.Start();
        var connector = new RecordingTcpConnector(target.EndPoint);
        await using var host = await MixedTestServer.StartAsync(connector.Connector);
        await using var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct);

        string request =
            "POST http://post.test:8080/chunked HTTP/1.1\r\n" +
            "Host: post.test:8080\r\n" +
            "Transfer-Encoding: chunked\r\n" +
            "\r\n" +
            "5\r\nhello\r\n6\r\n world\r\n0\r\n\r\n";
        await client.SendAsync(request, ct);
        byte[] response = await client.ReadToEofAsync(ct);
        Assert.StartsWith("HTTP/1.1 200 OK\r\n", Encoding.Latin1.GetString(response));

        ReceivedHttpRequest received = await target.ReadRequestAsync(ct);
        Assert.Equal("POST /chunked HTTP/1.1", received.RequestLine);
        Assert.Equal("chunked", received.GetHeader("Transfer-Encoding"));
        Assert.Null(received.GetHeader("Content-Length"));
        Assert.Equal("hello world", Encoding.ASCII.GetString(received.Body));
    }

    [Fact]
    public async Task HttpPostHalfCloseStillReceivesUpstreamResponse()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        byte[] httpResponse = Encoding.Latin1.GetBytes(
            "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok");
        await using var target = HalfCloseTarget.Start(httpResponse);
        await using var host = await MixedTestServer.StartAsync(TcpSocks5Connection.ConnectAsync);
        await using var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct);

        byte[] body = TestAssertions.CreatePayload(8 * 1024, 77);
        string head =
            $"POST http://127.0.0.1:{target.EndPoint.Port}/half HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{target.EndPoint.Port}\r\n" +
            $"Content-Length: {body.Length}\r\n\r\n";
        await client.SendAsync(Encoding.Latin1.GetBytes(head).Concat(body).ToArray(), ct);
        client.ShutdownSend();
        await target.ClientEof.WaitAsync(TimeSpan.FromSeconds(10), ct);
        target.ReleaseResponse();

        byte[] actual = await client.ReadToEofAsync(ct);
        Assert.Equal(httpResponse, actual);
        byte[] rawRequest = await target.Received.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.True(rawRequest.AsSpan().StartsWith("POST /half HTTP/1.1\r\n"u8));
        Assert.Contains("Connection: close\r\n", Encoding.Latin1.GetString(rawRequest));
        Assert.True(rawRequest.AsSpan().EndsWith(body));
        await target.Completion.WaitAsync(TimeSpan.FromSeconds(10), ct);
    }

    [Fact]
    public async Task HttpGetHalfClosesUpstreamSoTargetCanAnswerAfterRequestEof()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        byte[] httpResponse = Encoding.Latin1.GetBytes(
            "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok");
        await using var target = HalfCloseTarget.Start(httpResponse);
        await using var host = await MixedTestServer.StartAsync(TcpSocks5Connection.ConnectAsync);
        await using var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct);

        await client.SendAsync(
            $"GET http://127.0.0.1:{target.EndPoint.Port}/wait-for-eof HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{target.EndPoint.Port}\r\n\r\n", ct);
        await target.ClientEof.WaitAsync(TimeSpan.FromSeconds(10), ct);
        byte[] rawRequest = await target.Received.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.True(rawRequest.AsSpan().StartsWith("GET /wait-for-eof HTTP/1.1\r\n"u8));
        target.ReleaseResponse();

        Assert.Equal(httpResponse, await client.ReadToEofAsync(ct));
        await target.Completion.WaitAsync(TimeSpan.FromSeconds(10), ct);
    }

    [Fact]
    public async Task HttpDeleteWithContentLengthBodyIsForwarded()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        await using var target = HttpProbeTarget.Start();
        var connector = new RecordingTcpConnector(target.EndPoint);
        await using var host = await MixedTestServer.StartAsync(connector.Connector);
        await using var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct);

        byte[] body = Encoding.ASCII.GetBytes("delete-me");
        string request =
            "DELETE http://delete.test:8080/item HTTP/1.1\r\n" +
            "Host: delete.test:8080\r\n" +
            $"Content-Length: {body.Length}\r\n\r\n";
        await client.SendAsync(Encoding.Latin1.GetBytes(request).Concat(body).ToArray(), ct);
        byte[] response = await client.ReadToEofAsync(ct);
        Assert.StartsWith("HTTP/1.1 200 OK\r\n", Encoding.Latin1.GetString(response));

        ReceivedHttpRequest received = await target.ReadRequestAsync(ct);
        Assert.Equal("DELETE /item HTTP/1.1", received.RequestLine);
        Assert.Equal(body, received.Body);
    }

    [Fact]
    public async Task ConnectEstablishesTunnelAndRelaysEchoWithConnectorTarget()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        await using var echo = EchoTarget.Start();
        var connector = new RecordingTcpConnector(echo.EndPoint);
        await using var host = await MixedTestServer.StartAsync(connector.Connector);
        await using var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct);

        await client.SendAsync(
            "CONNECT tunnel.example.test:443 HTTP/1.1\r\n" +
            "Host: tunnel.example.test:443\r\n" +
            "Proxy-Authorization: Basic c2VjcmV0\r\n\r\n", ct);
        string head = await client.ReadHeadAsync(ct);
        Assert.Equal("HTTP/1.1 200 Connection Established\r\n\r\n", head);
        Assert.Equal(new Socks5Target(0x03, "tunnel.example.test", 443), Assert.Single(connector.Targets));

        byte[] payload = TestAssertions.CreatePayload(96 * 1024, 31);
        await client.SendAsync(payload, ct);
        byte[] echoed = new byte[payload.Length];
        await TestIo.ReceiveExactAsync(client.Socket, echoed, ct);
        Assert.Equal(payload, echoed);

        client.ShutdownSend();
        var one = new byte[1];
        Assert.Equal(0, await client.Socket.ReceiveAsync(one, SocketFlags.None, ct));
    }

    [Fact]
    public async Task ConnectPipelinedTunnelBytesAfterHeadAreForwarded()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        await using var echo = EchoTarget.Start();
        var connector = new RecordingTcpConnector(echo.EndPoint);
        await using var host = await MixedTestServer.StartAsync(connector.Connector);
        await using var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct);

        string request =
            $"CONNECT 127.0.0.1:{echo.Port} HTTP/1.1\r\nHost: 127.0.0.1:{echo.Port}\r\n\r\nping";
        await client.SendAsync(request, ct);
        Assert.Equal("HTTP/1.1 200 Connection Established\r\n\r\n", await client.ReadHeadAsync(ct));
        byte[] echoed = new byte[4];
        await TestIo.ReceiveExactAsync(client.Socket, echoed, ct);
        Assert.Equal("ping", Encoding.ASCII.GetString(echoed));
        Assert.Equal(new Socks5Target(0x01, "127.0.0.1", echo.Port), Assert.Single(connector.Targets));
    }

    [Fact]
    public async Task ConnectPropagatesHalfCloseAndReturnsResponseAfterClientEof()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        byte[] requestPayload = TestAssertions.CreatePayload(32 * 1024, 12);
        byte[] response = TestAssertions.CreatePayload(64 * 1024, 13);
        await using var target = HalfCloseTarget.Start(response);
        await using var host = await MixedTestServer.StartAsync(TcpSocks5Connection.ConnectAsync);
        await using var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct);

        await client.SendAsync(
            $"CONNECT 127.0.0.1:{target.EndPoint.Port} HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n", ct);
        Assert.Equal("HTTP/1.1 200 Connection Established\r\n\r\n", await client.ReadHeadAsync(ct));
        await client.SendAsync(requestPayload, ct);
        client.ShutdownSend();
        await target.ClientEof.WaitAsync(TimeSpan.FromSeconds(10), ct);
        target.ReleaseResponse();

        byte[] actual = await client.ReadToEofAsync(ct);
        Assert.Equal(requestPayload, await target.Received.WaitAsync(TimeSpan.FromSeconds(10), ct));
        Assert.Equal(response, actual);
        await target.Completion.WaitAsync(TimeSpan.FromSeconds(10), ct);
    }
}
