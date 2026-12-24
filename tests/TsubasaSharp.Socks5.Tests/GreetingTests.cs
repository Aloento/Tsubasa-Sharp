using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.Socks5.Tests;

public sealed class GreetingTests
{
    [Fact]
    public async Task NoAuthAmongSeveralMethodsIsAcceptedAndConnectWorks()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        var connector = new RecordingConnector();
        await using var host = await TestServer.StartAsync(connector.Connector);
        await using var client = await Socks5TestClient.ConnectAsync(host.EndPoint, ct);

        byte[] response = await client.GreetAsync(new byte[] { 0x02, 0x00, 0x01 }, ct);
        Assert.Equal(new byte[] { 0x05, 0x00 }, response);

        Socks5Reply reply = await client.RequestAsync(
            Socks5Wire.Ipv4Request(0x01, IPAddress.Loopback, 80), ct);
        Assert.Equal(Socks5Reply.Success, reply);
        Assert.Equal(1, connector.Calls);
    }

    [Fact]
    public async Task MaximumMethodCountFindsNoAuthAtLastPosition()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        await using var host = await TestServer.StartAsync(TestConnectors.Throw);
        await using var client = await Socks5TestClient.ConnectAsync(host.EndPoint, ct);

        var methods = new byte[255];
        Array.Fill(methods, (byte)0x02);
        methods[^1] = 0x00;

        byte[] response = await client.GreetAsync(methods, ct);
        Assert.Equal(new byte[] { 0x05, 0x00 }, response);
    }

    [Fact]
    public async Task NoAuthNotOfferedGetsMethodNotAcceptableAndCloses()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        await using var host = await TestServer.StartAsync(TestConnectors.Throw);
        await using var client = await Socks5TestClient.ConnectAsync(host.EndPoint, ct);

        byte[] response = await client.GreetAsync(new byte[] { 0x02, 0x01 }, ct);
        Assert.Equal(new byte[] { 0x05, 0xFF }, response);

        var extra = new byte[1];
        Assert.Equal(0, await client.ReceiveAsync(extra, ct));
    }

    [Theory]
    [InlineData(new byte[] { 0x04, 0x01 })]
    [InlineData(new byte[] { 0x05, 0x00 })]
    [InlineData(new byte[] { 0x05, 0x02, 0x00 })]
    [InlineData(new byte[] { 0x05, 0x01 })]
    public async Task MalformedOrTruncatedGreetingClosesWithoutResponseAndServerSurvives(byte[] greeting)
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        var connector = new RecordingConnector();
        await using var host = await TestServer.StartAsync(connector.Connector);
        await using (var client = await Socks5TestClient.ConnectAsync(host.EndPoint, ct))
        {
            await client.SendAsync(greeting, ct);
            client.ShutdownSend();
            var oneByte = new byte[1];
            Assert.Equal(0, await client.ReceiveAsync(oneByte, ct));
        }

        Assert.Equal(0, connector.Calls);
        await TestAssertions.AssertServerStillServesConnectAsync(host, ct);
    }

    [Fact]
    public async Task StalledGreetingIsClosedByHandshakeTimeout()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        var connector = new RecordingConnector();
        await using var host = await TestServer.StartAsync(
            connector.Connector, handshakeTimeout: TimeSpan.FromSeconds(2));
        await using var client = await Socks5TestClient.ConnectAsync(host.EndPoint, ct);

        var oneByte = new byte[1];
        Assert.Equal(0, await client.ReceiveAsync(oneByte, ct));
        Assert.Equal(0, connector.Calls);
    }
}
