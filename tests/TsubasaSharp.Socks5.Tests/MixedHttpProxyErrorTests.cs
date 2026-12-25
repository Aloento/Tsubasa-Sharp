using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TsubasaSharp.Socks5.Tests;

public sealed class MixedHttpProxyErrorTests
{
    private static string FirstLine(byte[] response)
    {
        string text = Encoding.Latin1.GetString(response);
        int end = text.IndexOf("\r\n", StringComparison.Ordinal);
        return end < 0 ? text : text[..end];
    }

    [Theory]
    [InlineData("GET /only-origin HTTP/1.1\r\nHost: example.test\r\n\r\n")]
    [InlineData("GET http://example.test:8080/path HTTP/1.1\r\nBrokenHeader\r\n\r\n")]
    [InlineData("GET http://example.test:8080/path HTTP/1.1\r\nHost: a.test\r\nHost: b.test\r\n\r\n")]
    [InlineData("GET http://example.test:8080/path HTTP/1.1\r\nContent-Length: 1\r\nTransfer-Encoding: chunked\r\n\r\n")]
    [InlineData("CONNECT example.test HTTP/1.1\r\n\r\n")]
    [InlineData("GET ftp://example.test/x HTTP/1.1\r\nHost: example.test\r\n\r\n")]
    [InlineData("GET http://example.test:70000/ HTTP/1.1\r\n\r\n")]
    [InlineData("GET http://user:secret@example.test/ HTTP/1.1\r\n\r\n")]
    [InlineData("GET http://example.test:8080/path HTTP/1.1\r\nContent-Length: nope\r\n\r\n")]
    [InlineData("GET http://example.test:8080/path HTTP/2.0\r\nHost: example.test\r\n\r\n")]
    [InlineData("GET http://example.test:8080/path HTTP/1.1\r\nHost: example.test\r\nTransfer-Encoding: gzip\r\n\r\n")]
    [InlineData("GET http://[::1 HTTP/1.1\r\n\r\n")]
    [InlineData("GET http://example.test:8080/path HTTP/1.1\r\nContent-Length: 1\r\nContent-Length: 2\r\n\r\n")]
    [InlineData("GET http://example.test:8080/path HTTP/1.1\r\nHeader With Space: value\r\n\r\n")]
    public async Task InvalidHttpRequestsReturn400WithoutCallingConnector(string request)
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        int calls = 0;
        Socks5Connector connector = (_, _) =>
        {
            Interlocked.Increment(ref calls);
            throw new InvalidOperationException("The connector must not be called for rejected requests.");
        };
        await using var host = await MixedTestServer.StartAsync(connector);
        await using var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct);
        await client.SendAsync(request, ct);
        client.ShutdownSend();

        string response = Encoding.Latin1.GetString(await client.ReadToEofAsync(ct));
        Assert.Equal("HTTP/1.1 400 Bad Request", response.Split("\r\n")[0]);
        Assert.Contains("Connection: close", response);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("BREW http://example.test:8080/pot HTTP/1.1\r\nHost: example.test\r\n\r\n")]
    [InlineData("TRACE http://example.test:8080/trace HTTP/1.1\r\nHost: example.test\r\n\r\n")]
    public async Task UnsupportedMethodsReturn405WithAllowHeader(string request)
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        int calls = 0;
        Socks5Connector connector = (_, _) =>
        {
            Interlocked.Increment(ref calls);
            throw new InvalidOperationException("The connector must not be called for unsupported methods.");
        };
        await using var host = await MixedTestServer.StartAsync(connector);
        await using var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct);
        await client.SendAsync(request, ct);
        client.ShutdownSend();

        string response = Encoding.Latin1.GetString(await client.ReadToEofAsync(ct));
        Assert.Equal("HTTP/1.1 405 Method Not Allowed", response.Split("\r\n")[0]);
        Assert.Contains("Allow: ", response);
        Assert.Contains("CONNECT", response);
        Assert.Contains("GET", response);
        Assert.Contains("POST", response);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task OversizedHttpHeadReturns400ThenServerStillServes()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        await using var target = HttpProbeTarget.Start();
        var connector = new RecordingTcpConnector(target.EndPoint);
        await using var host = await MixedTestServer.StartAsync(connector.Connector, maxHeaderBytes: 512);

        await using (var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct))
        {
            string oversized =
                "GET http://example.test:8080/ HTTP/1.1\r\n" +
                "Host: example.test:8080\r\n" +
                "X-Fill: " + new string('a', 800) + "\r\n\r\n";
            await client.SendAsync(oversized, ct);
            client.ShutdownSend();
            string response = Encoding.Latin1.GetString(await client.ReadToEofAsync(ct));
            Assert.Equal("HTTP/1.1 400 Bad Request", response.Split("\r\n")[0]);
        }

        Assert.Empty(connector.Targets);
        await using (var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct))
        {
            await client.SendAsync("GET http://example.test:8080/ok HTTP/1.1\r\nHost: example.test\r\n\r\n", ct);
            byte[] response = await client.ReadToEofAsync(ct);
            Assert.StartsWith("HTTP/1.1 200 OK\r\n", Encoding.Latin1.GetString(response));
            Assert.EndsWith("hello", Encoding.Latin1.GetString(response));
        }

        Assert.Single(connector.Targets);
    }

    [Fact]
    public async Task MaxHeaderBytesBoundaryIsInclusive()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        await using var target = HttpProbeTarget.Start();
        string request = "GET http://limit.test:8080/boundary HTTP/1.1\r\nHost: limit.test:8080\r\n\r\n";
        int headLength = Encoding.Latin1.GetByteCount(request);

        var accepted = new RecordingTcpConnector(target.EndPoint);
        await using (var host = await MixedTestServer.StartAsync(accepted.Connector, maxHeaderBytes: headLength))
        await using (var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct))
        {
            await client.SendAsync(request, ct);
            byte[] response = await client.ReadToEofAsync(ct);
            Assert.StartsWith("HTTP/1.1 200 OK\r\n", Encoding.Latin1.GetString(response));
        }

        Assert.Single(accepted.Targets);
        await target.ReadRequestAsync(ct);

        var rejected = new RecordingTcpConnector(target.EndPoint);
        await using (var host = await MixedTestServer.StartAsync(rejected.Connector, maxHeaderBytes: headLength - 1))
        await using (var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct))
        {
            await client.SendAsync(request, ct);
            client.ShutdownSend();
            string response = Encoding.Latin1.GetString(await client.ReadToEofAsync(ct));
            Assert.Equal("HTTP/1.1 400 Bad Request", response.Split("\r\n")[0]);
        }

        Assert.Empty(rejected.Targets);
    }

    private static Socks5Connector CreateFailingConnector(string kind) => (_, _) => kind switch
    {
        "refused" => throw new SocketException((int)SocketError.ConnectionRefused),
        "hostnotfound" => throw new SocketException((int)SocketError.HostNotFound),
        "networkunreachable" => throw new SocketException((int)SocketError.NetworkUnreachable),
        "accessdenied" => throw new SocketException((int)SocketError.AccessDenied),
        "timedout" => throw new SocketException((int)SocketError.TimedOut),
        "canceled" => throw new OperationCanceledException("leaked-cancellation-detail"),
        "generic" => throw new InvalidOperationException("leaked-exception-detail"),
        "null" => ValueTask.FromResult<ISocks5Connection>(null!),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    [Theory]
    [InlineData("refused", "HTTP/1.1 502 Bad Gateway")]
    [InlineData("hostnotfound", "HTTP/1.1 502 Bad Gateway")]
    [InlineData("networkunreachable", "HTTP/1.1 502 Bad Gateway")]
    [InlineData("accessdenied", "HTTP/1.1 502 Bad Gateway")]
    [InlineData("timedout", "HTTP/1.1 504 Gateway Timeout")]
    [InlineData("canceled", "HTTP/1.1 504 Gateway Timeout")]
    [InlineData("generic", "HTTP/1.1 502 Bad Gateway")]
    [InlineData("null", "HTTP/1.1 502 Bad Gateway")]
    public async Task PlainHttpConnectorFailuresReturnMappedStatusWithoutLeakingDetails(string kind, string expectedStatus)
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        await using var host = await MixedTestServer.StartAsync(CreateFailingConnector(kind));
        await using var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct);
        await client.SendAsync(
            "GET http://failure.example.test:8080/path HTTP/1.1\r\n" +
            "Host: failure.example.test:8080\r\n" +
            "Proxy-Authorization: Basic c2VjcmV0\r\n\r\n", ct);
        client.ShutdownSend();

        string response = Encoding.Latin1.GetString(await client.ReadToEofAsync(ct));
        Assert.Equal(expectedStatus, response.Split("\r\n")[0]);
        Assert.Contains("Connection: close", response);
        Assert.DoesNotContain("leaked", response, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("InvalidOperationException", response);
        Assert.DoesNotContain("failure.example.test", response, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("c2VjcmV0", response);
    }

    [Theory]
    [InlineData("refused", "HTTP/1.1 502 Bad Gateway")]
    [InlineData("timedout", "HTTP/1.1 504 Gateway Timeout")]
    [InlineData("generic", "HTTP/1.1 502 Bad Gateway")]
    [InlineData("null", "HTTP/1.1 502 Bad Gateway")]
    public async Task ConnectConnectorFailuresReturnMappedStatusWithoutLeakingDetails(string kind, string expectedStatus)
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        await using var host = await MixedTestServer.StartAsync(CreateFailingConnector(kind));
        await using var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct);
        await client.SendAsync(
            "CONNECT failure.example.test:443 HTTP/1.1\r\nHost: failure.example.test:443\r\n\r\n", ct);
        client.ShutdownSend();

        string response = Encoding.Latin1.GetString(await client.ReadToEofAsync(ct));
        Assert.Equal(expectedStatus, response.Split("\r\n")[0]);
        Assert.DoesNotContain("leaked", response, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("InvalidOperationException", response);
        Assert.DoesNotContain("failure.example.test", response, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("GET http://stall.example.test:8080/ HTTP/1.1\r\nHost: stall.example.test:8080\r\n\r\n")]
    [InlineData("CONNECT stall.example.test:443 HTTP/1.1\r\nHost: stall.example.test:443\r\n\r\n")]
    public async Task StalledConnectorIsCanceledAndReturns504(string request)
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

        await using var host = await MixedTestServer.StartAsync(Connector, handshakeTimeout: TimeSpan.FromMilliseconds(400));
        await using var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct);
        await client.SendAsync(request, ct);
        client.ShutdownSend();

        string response = Encoding.Latin1.GetString(await client.ReadToEofAsync(ct));
        Assert.Equal("HTTP/1.1 504 Gateway Timeout", response.Split("\r\n")[0]);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        await canceled.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
    }

    [Fact]
    public async Task StalledHttpHeadTimesOutWith408()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        await using var host = await MixedTestServer.StartAsync(TestConnectors.Throw, handshakeTimeout: TimeSpan.FromMilliseconds(400));
        await using var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct);
        await client.SendAsync("GET http://slow.example.test:8080/ HTTP/1.1\r\nHost: slow.example.test:8080\r\n", ct);

        string response = Encoding.Latin1.GetString(await client.ReadToEofAsync(ct));
        Assert.Equal("HTTP/1.1 408 Request Timeout", response.Split("\r\n")[0]);
    }

    [Fact]
    public async Task IdleConnectionsOnMixedPortAreClosedByHandshakeTimeout()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        await using var target = HttpProbeTarget.Start();
        var connector = new RecordingTcpConnector(target.EndPoint);
        await using var host = await MixedTestServer.StartAsync(
            connector.Connector, handshakeTimeout: TimeSpan.FromMilliseconds(400));

        await using (var idle = await RawProxyClient.ConnectAsync(host.EndPoint, ct))
        {
            Assert.Empty(await idle.ReadToEofAsync(ct));
        }

        await using (var socksStalled = await RawProxyClient.ConnectAsync(host.EndPoint, ct))
        {
            await socksStalled.SendAsync(new byte[] { 0x05 }, ct);
            Assert.Empty(await socksStalled.ReadToEofAsync(ct));
        }

        Assert.Empty(connector.Targets);
        await using (var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct))
        {
            await client.SendAsync("GET http://example.test:8080/after-timeout HTTP/1.1\r\nHost: example.test\r\n\r\n", ct);
            byte[] response = await client.ReadToEofAsync(ct);
            Assert.StartsWith("HTTP/1.1 200 OK\r\n", Encoding.Latin1.GetString(response));
        }

        Assert.Single(connector.Targets);
    }

    [Fact]
    public async Task LogsNeverContainTargetsPathsHeadersCredentialsOrExceptionMessages()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        var logs = new ConcurrentQueue<string>();
        await using var target = HttpProbeTarget.Start();
        Socks5Connector connector = (requested, connectorCt) =>
        {
            if (requested.Host == "fail.example.test")
            {
                throw new InvalidOperationException("leaked-exception-detail");
            }

            return TcpSocks5Connection.ConnectAsync(
                new Socks5Target(0x01, "127.0.0.1", requested.Port), connectorCt);
        };
        await using var host = await MixedTestServer.StartAsync(connector, log: message => logs.Enqueue(message));

        await using (var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct))
        {
            await client.SendAsync(
                $"GET http://127.0.0.1:{target.Port}/private-path?token=topsecret-path HTTP/1.1\r\n" +
                "Host: 127.0.0.1\r\n" +
                "Authorization: Bearer topsecret-header\r\n" +
                "Proxy-Authorization: Basic c2VjcmV0\r\n" +
                "Cookie: session=topsecret-cookie\r\n\r\n", ct);
            Assert.StartsWith("HTTP/1.1 200 OK\r\n", Encoding.Latin1.GetString(await client.ReadToEofAsync(ct)));
        }

        await using (var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct))
        {
            await client.SendAsync("BROKEN topsecret-malformed\r\n\r\n", ct);
            client.ShutdownSend();
            Assert.StartsWith("HTTP/1.1 400 Bad Request\r\n", Encoding.Latin1.GetString(await client.ReadToEofAsync(ct)));
        }

        await using (var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct))
        {
            await client.SendAsync(
                "GET http://fail.example.test:8080/topsecret-failure HTTP/1.1\r\n" +
                "Host: fail.example.test:8080\r\n\r\n", ct);
            client.ShutdownSend();
            Assert.StartsWith("HTTP/1.1 502 Bad Gateway\r\n", Encoding.Latin1.GetString(await client.ReadToEofAsync(ct)));
        }

        string[] snapshot = logs.ToArray();
        Assert.NotEmpty(snapshot);
        foreach (string line in snapshot)
        {
            Assert.DoesNotContain("topsecret", line, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("c2VjcmV0", line);
            Assert.DoesNotContain("Authorization", line, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Cookie", line, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("private-path", line);
            Assert.DoesNotContain("fail.example.test", line, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("leaked-exception-detail", line, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("127.0.0.1", line);
        }
    }
}
