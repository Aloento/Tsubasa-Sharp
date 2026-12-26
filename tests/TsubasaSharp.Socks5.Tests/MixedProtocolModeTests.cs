using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TsubasaSharp.Socks5.Tests;

public sealed class MixedProtocolModeTests
{
    private static byte[] Latin1(string text) => Encoding.Latin1.GetBytes(text);

    [Fact]
    public async Task HttpOnlyAcceptsPlainHttpRequests()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        await using var target = HttpProbeTarget.Start(Latin1("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"));
        var connector = new RecordingTcpConnector(target.EndPoint);
        await using var host = await MixedTestServer.StartAsync(connector.Connector, protocol: ProxyProtocolMode.HttpOnly);
        await using var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct);

        await client.SendAsync("GET http://example.test:8080/only-http HTTP/1.1\r\nHost: example.test\r\nConnection: close\r\n\r\n", ct);
        byte[] response = await client.ReadToEofAsync(ct);
        string text = Encoding.Latin1.GetString(response);
        Assert.StartsWith("HTTP/1.1 200 OK\r\n", text);
        Assert.EndsWith("\r\n\r\nok", text);
        Assert.Equal("example.test", Assert.Single(connector.Targets).Host);
    }

    [Fact]
    public async Task HttpOnlyDoesNotAcceptSocks5Greeting()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        var connector = new RecordingConnector();
        await using var host = await MixedTestServer.StartAsync(connector.Connector, protocol: ProxyProtocolMode.HttpOnly);
        await using var client = await RawProxyClient.ConnectAsync(host.EndPoint, ct);

        await client.SendAsync(new byte[] { 0x05, 0x01, 0x00 }, ct);
        client.ShutdownSend();
        string response = Encoding.Latin1.GetString(await client.ReadToEofAsync(ct));
        Assert.True(response.Length == 0 || response.StartsWith("HTTP/1.1 400 ", StringComparison.Ordinal), response);
        Assert.Equal(0, connector.Calls);
    }

    [Fact]
    public async Task Socks5OnlyAcceptsSocks5AndRejectsHttp()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        var connector = new RecordingConnector();
        await using var host = await MixedTestServer.StartAsync(connector.Connector, protocol: ProxyProtocolMode.Socks5Only);
        await using (var socks = await Socks5TestClient.ConnectAsync(host.EndPoint, ct))
        {
            Socks5Reply reply = await socks.ConnectViaSocksAsync(Socks5Wire.DomainRequest(0x01, "example.invalid", 80), ct);
            Assert.Equal(Socks5Reply.Success, reply);
            Assert.Equal(new Socks5Target(0x03, "example.invalid", 80), Assert.Single(connector.Targets));
        }

        await using var http = await RawProxyClient.ConnectAsync(host.EndPoint, ct);
        await http.SendAsync("GET http://example.test:8080/not-socks HTTP/1.1\r\nHost: example.test\r\n\r\n", ct);
        http.ShutdownSend();
        byte[] rejected;
        try
        {
            rejected = await http.ReadToEofAsync(ct);
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
        {
            rejected = [];
        }
        Assert.Empty(rejected);
        Assert.Single(connector.Targets);
    }

    [Fact]
    public async Task MixedProtocolModeIsDefault()
    {
        await using var server = new MixedProxyServer(new IPEndPoint(IPAddress.Loopback, 0), new RecordingConnector().Connector);
        Assert.Equal(ProxyProtocolMode.Mixed, server.ProtocolMode);
        Assert.Equal(TimeSpan.FromMinutes(2), server.IdleTimeout);
    }

    [Fact]
    public async Task UndefinedProtocolModeAndNonPositiveIdleTimeoutAreRejectedByStart()
    {
        await using var invalidMode = new MixedProxyServer(
            new IPEndPoint(IPAddress.Loopback, 0), new RecordingConnector().Connector)
        {
            ProtocolMode = (ProxyProtocolMode)99,
        };
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => invalidMode.StartAsync());

        await using var invalidIdle = new MixedProxyServer(
            new IPEndPoint(IPAddress.Loopback, 0), new RecordingConnector().Connector)
        {
            IdleTimeout = TimeSpan.Zero,
        };
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => invalidIdle.StartAsync());
    }

    [Fact]
    public async Task Ipv6LoopbackHttpOnlyListenerAcceptsHttpRequestsWhenAvailable()
    {
        if (!Socket.OSSupportsIPv6) return;
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        await using var target = HttpProbeTarget.Start(Latin1("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"));
        var connector = new RecordingTcpConnector(target.EndPoint);
        await using var server = new MixedProxyServer(new IPEndPoint(IPAddress.IPv6Loopback, 0), connector.Connector)
        {
            ProtocolMode = ProxyProtocolMode.HttpOnly,
        };
        await server.StartAsync(ct);
        await using var client = await RawProxyClient.ConnectAsync(server.BoundEndPoint, ct);
        await client.SendAsync("GET http://example.test:8080/ipv6 HTTP/1.1\r\nHost: example.test\r\nConnection: close\r\n\r\n", ct);
        string response = Encoding.Latin1.GetString(await client.ReadToEofAsync(ct));
        Assert.StartsWith("HTTP/1.1 200 OK\r\n", response);
    }
}
