using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.Socks5.Tests;

public sealed class ConnectRequestTests
{
    [Fact]
    public async Task Ipv4TargetIsParsedAndSuccessReplyUsesZeroBoundEndpoint()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        var connector = new RecordingConnector();
        await using var host = await TestServer.StartAsync(connector.Connector);
        await using var client = await Socks5TestClient.ConnectAsync(host.EndPoint, ct);

        Socks5Reply reply = await client.ConnectViaSocksAsync(
            Socks5Wire.Ipv4Request(0x01, IPAddress.Parse("192.0.2.123"), 443), ct);

        Assert.Equal(Socks5Reply.Success, reply);
        Assert.Equal(1, connector.Calls);
        Assert.Equal(new Socks5Target(0x01, "192.0.2.123", 443), Assert.Single(connector.Targets));

        client.ShutdownSend();
        var extra = new byte[1];
        Assert.Equal(0, await client.ReceiveAsync(extra, ct));
        await connector.Remotes[0].Disposed.WaitAsync(TimeSpan.FromSeconds(10), ct);
    }

    [Fact]
    public async Task DomainTargetIsPassedVerbatimWithoutLocalResolution()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        var connector = new RecordingConnector();
        await using var host = await TestServer.StartAsync(connector.Connector);
        await using var client = await Socks5TestClient.ConnectAsync(host.EndPoint, ct);

        Socks5Reply reply = await client.ConnectViaSocksAsync(
            Socks5Wire.DomainRequest(0x01, "example.invalid", 8080), ct);

        Assert.Equal(Socks5Reply.Success, reply);
        Assert.Equal(1, connector.Calls);
        Assert.Equal(new Socks5Target(0x03, "example.invalid", 8080), Assert.Single(connector.Targets));
    }

    [Fact]
    public async Task Ipv6TargetIsCanonicalized()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        var connector = new RecordingConnector();
        await using var host = await TestServer.StartAsync(connector.Connector);
        await using var client = await Socks5TestClient.ConnectAsync(host.EndPoint, ct);

        IPAddress address = IPAddress.Parse("2001:0db8:0000:0000:0000:0000:0000:0001");
        Socks5Reply reply = await client.ConnectViaSocksAsync(
            Socks5Wire.Ipv6Request(0x01, address, 8443), ct);

        Assert.Equal(Socks5Reply.Success, reply);
        Assert.Equal(1, connector.Calls);
        Assert.Equal(new Socks5Target(0x04, "2001:db8::1", 8443), Assert.Single(connector.Targets));
    }

    [Fact]
    public async Task Utf8DomainBytesAreDecodedVerbatim()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        var connector = new RecordingConnector();
        await using var host = await TestServer.StartAsync(connector.Connector);
        await using var client = await Socks5TestClient.ConnectAsync(host.EndPoint, ct);

        Socks5Reply reply = await client.ConnectViaSocksAsync(
            Socks5Wire.DomainRequest(0x01, "b\u00fccher.example", 443), ct);

        Assert.Equal(Socks5Reply.Success, reply);
        Assert.Equal(new Socks5Target(0x03, "b\u00fccher.example", 443), Assert.Single(connector.Targets));
    }

    [Fact]
    public async Task MaximumLengthDomainIsAccepted()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        var connector = new RecordingConnector();
        await using var host = await TestServer.StartAsync(connector.Connector);
        await using var client = await Socks5TestClient.ConnectAsync(host.EndPoint, ct);

        string domain = new('d', 255);
        Socks5Reply reply = await client.ConnectViaSocksAsync(
            Socks5Wire.DomainRequest(0x01, domain, 80), ct);

        Assert.Equal(Socks5Reply.Success, reply);
        Assert.Equal(new Socks5Target(0x03, domain, 80), Assert.Single(connector.Targets));
    }

    [Theory]
    [InlineData((byte)0x02)]
    [InlineData((byte)0x03)]
    public async Task UnsupportedCommandsReplyWithCommandNotSupported(byte command)
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        var connector = new RecordingConnector();
        await using var host = await TestServer.StartAsync(connector.Connector);
        await using var client = await Socks5TestClient.ConnectAsync(host.EndPoint, ct);

        Socks5Reply reply = await client.ConnectViaSocksAsync(
            Socks5Wire.Ipv4Request(command, IPAddress.Parse("198.51.100.10"), 80), ct);
        client.ShutdownSend();

        Assert.Equal(new Socks5Reply(0x07, 0x00, 0x01, "0.0.0.0", 0), reply);
        var extra = new byte[1];
        Assert.Equal(0, await client.ReceiveAsync(extra, ct));
        Assert.Equal(0, connector.Calls);
    }

    [Theory]
    [InlineData(new byte[] { 0x05, 0x01, 0x00, 0x02 }, 0x08)]
    [InlineData(new byte[] { 0x05, 0x01, 0x00, 0x01, 0x7F, 0x00, 0x00, 0x01, 0x00, 0x00 }, 0x01)]
    [InlineData(new byte[] { 0x05, 0x01, 0x00, 0x03, 0x00, 0x00, 0x50 }, 0x01)]
    [InlineData(new byte[] { 0x05, 0x01, 0x00, 0x03, 0x08, 0x62, 0x61, 0x64, 0x00, 0x68, 0x6F, 0x73, 0x74, 0x00, 0x50 }, 0x01)]
    [InlineData(new byte[] { 0x05, 0x01, 0x00, 0x03, 0x02, 0xC3, 0x28, 0x00, 0x50 }, 0x01)]
    public async Task InvalidRequestsReplyWithProtocolErrorThenClose(byte[] request, int expectedReplyCode)
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        var connector = new RecordingConnector();
        await using var host = await TestServer.StartAsync(connector.Connector);
        await using var client = await Socks5TestClient.ConnectAsync(host.EndPoint, ct);

        Socks5Reply reply = await client.ConnectViaSocksAsync(request, ct);
        client.ShutdownSend();

        Assert.Equal(new Socks5Reply((byte)expectedReplyCode, 0x00, 0x01, "0.0.0.0", 0), reply);
        var extra = new byte[1];
        Assert.Equal(0, await client.ReceiveAsync(extra, ct));
        Assert.Equal(0, connector.Calls);
    }

    [Theory]
    [InlineData(new byte[] { 0x04, 0x01, 0x00, 0x01 })]
    [InlineData(new byte[] { 0x05, 0x01, 0x01, 0x01 })]
    [InlineData(new byte[] { 0x05, 0x01, 0x00 })]
    [InlineData(new byte[] { 0x05, 0x01, 0x00, 0x01, 0x7F, 0x00 })]
    [InlineData(new byte[] { 0x05, 0x01, 0x00, 0x03, 0x05, 0x61, 0x62 })]
    [InlineData(new byte[] { 0x05, 0x01, 0x00, 0x01, 0x7F, 0x00, 0x00, 0x01, 0x1F })]
    public async Task MalformedOrTruncatedRequestClosesWithoutResponseAndServerSurvives(byte[] request)
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        var connector = new RecordingConnector();
        await using var host = await TestServer.StartAsync(connector.Connector);
        await using (var client = await Socks5TestClient.ConnectAsync(host.EndPoint, ct))
        {
            byte[] greetingResponse = await client.GreetAsync(new byte[] { 0x00 }, ct);
            Assert.Equal(new byte[] { 0x05, 0x00 }, greetingResponse);
            await client.SendAsync(request, ct);
            client.ShutdownSend();
            var oneByte = new byte[1];
            Assert.Equal(0, await client.ReceiveAsync(oneByte, ct));
        }

        Assert.Equal(0, connector.Calls);
        await TestAssertions.AssertServerStillServesConnectAsync(host, ct);
    }

    [Theory]
    [InlineData((int)SocketError.ConnectionRefused, 0x05)]
    [InlineData((int)SocketError.NetworkUnreachable, 0x03)]
    [InlineData((int)SocketError.HostUnreachable, 0x04)]
    [InlineData((int)SocketError.HostNotFound, 0x04)]
    [InlineData((int)SocketError.TimedOut, 0x06)]
    [InlineData((int)SocketError.AccessDenied, 0x01)]
    public async Task ConnectorSocketErrorsMapToSocks5ReplyCodes(int socketErrorCode, int expectedReplyCode)
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        int calls = 0;
        Socks5Connector connector = (_, _) =>
        {
            Interlocked.Increment(ref calls);
            throw new SocketException(socketErrorCode);
        };
        await using var host = await TestServer.StartAsync(connector);
        await using var client = await Socks5TestClient.ConnectAsync(host.EndPoint, ct);

        Socks5Reply reply = await client.ConnectViaSocksAsync(
            Socks5Wire.Ipv4Request(0x01, IPAddress.Parse("127.0.0.1"), 80), ct);
        client.ShutdownSend();

        Assert.Equal(new Socks5Reply((byte)expectedReplyCode, 0x00, 0x01, "0.0.0.0", 0), reply);
        var extra = new byte[1];
        Assert.Equal(0, await client.ReceiveAsync(extra, ct));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ConnectorNonSocketExceptionMapsToGeneralFailure()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        Socks5Connector connector = (_, _) => throw new InvalidOperationException("simulated connector failure");
        await using var host = await TestServer.StartAsync(connector);
        await using var client = await Socks5TestClient.ConnectAsync(host.EndPoint, ct);

        Socks5Reply reply = await client.ConnectViaSocksAsync(
            Socks5Wire.Ipv4Request(0x01, IPAddress.Parse("127.0.0.1"), 80), ct);
        client.ShutdownSend();

        Assert.Equal(new Socks5Reply(0x01, 0x00, 0x01, "0.0.0.0", 0), reply);
        var extra = new byte[1];
        Assert.Equal(0, await client.ReceiveAsync(extra, ct));
    }

    [Fact]
    public async Task ConnectorReturningNullMapsToGeneralFailure()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        int calls = 0;
        Socks5Connector connector = (_, _) =>
        {
            Interlocked.Increment(ref calls);
            return ValueTask.FromResult<ISocks5Connection>(null!);
        };
        await using var host = await TestServer.StartAsync(connector);
        await using var client = await Socks5TestClient.ConnectAsync(host.EndPoint, ct);

        Socks5Reply reply = await client.ConnectViaSocksAsync(
            Socks5Wire.Ipv4Request(0x01, IPAddress.Parse("127.0.0.1"), 80), ct);
        client.ShutdownSend();

        Assert.Equal(new Socks5Reply(0x01, 0x00, 0x01, "0.0.0.0", 0), reply);
        var extra = new byte[1];
        Assert.Equal(0, await client.ReceiveAsync(extra, ct));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task StalledConnectorIsCanceledByHandshakeTimeoutAndRepliesTimedOut()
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

        await using var host = await TestServer.StartAsync(Connector, handshakeTimeout: TimeSpan.FromSeconds(2));
        await using var client = await Socks5TestClient.ConnectAsync(host.EndPoint, ct);
        byte[] greetingResponse = await client.GreetAsync(new byte[] { 0x00 }, ct);
        Assert.Equal(new byte[] { 0x05, 0x00 }, greetingResponse);
        await client.SendAsync(Socks5Wire.Ipv4Request(0x01, IPAddress.Loopback, 80), ct);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        Socks5Reply reply = await Socks5Reply.ReadAsync(client.Socket, ct);
        Assert.Equal(new Socks5Reply(0x06, 0x00, 0x01, "0.0.0.0", 0), reply);
        var oneByte = new byte[1];
        Assert.Equal(0, await client.ReceiveAsync(oneByte, ct));
        await canceled.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
    }

    [Fact]
    public async Task ConnectorTimeoutExceptionMapsToTimedOutReply()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        Socks5Connector connector = (_, _) => throw new TimeoutException("simulated connector timeout");
        await using var host = await TestServer.StartAsync(connector);
        await using var client = await Socks5TestClient.ConnectAsync(host.EndPoint, ct);

        Socks5Reply reply = await client.ConnectViaSocksAsync(
            Socks5Wire.DomainRequest(0x01, "example.invalid", 443), ct);
        client.ShutdownSend();

        Assert.Equal(new Socks5Reply(0x06, 0x00, 0x01, "0.0.0.0", 0), reply);
        var extra = new byte[1];
        Assert.Equal(0, await client.ReceiveAsync(extra, ct));
    }
}
