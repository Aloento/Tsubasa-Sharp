using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.Socks5.Tests;

public sealed class RelayTests
{
    private const int LargePayloadSize = 384 * 1024;

    [Fact]
    public async Task RealTcpEchoRelaysLargePayloadInBothDirections()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        await using var echo = EchoTarget.Start();
        await using var host = await TestServer.StartAsync(TcpSocks5Connection.ConnectAsync);
        await using var client = await Socks5TestClient.ConnectAsync(host.EndPoint, ct);

        Socks5Reply reply = await client.ConnectViaSocksAsync(
            Socks5Wire.Ipv4Request(0x01, IPAddress.Loopback, echo.Port), ct);
        Assert.Equal(Socks5Reply.Success, reply);

        byte[] payload = TestAssertions.CreatePayload(LargePayloadSize, 20261224);
        Task<byte[]> readTask = TestIo.ReceiveExactlyThenEofAsync(client.Socket, payload.Length, ct);
        await client.SendAsync(payload, ct);
        client.ShutdownSend();
        byte[] echoed = await readTask;

        Assert.True(payload.Length >= 256 * 1024);
        Assert.Equal(payload, echoed);
    }

    [Fact]
    public async Task HalfClosePropagatesClientEofBeforeRemoteRespondsAndReturnsFullResponse()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        byte[] requestPayload = TestAssertions.CreatePayload(32 * 1024, 11);
        byte[] response = TestAssertions.CreatePayload(64 * 1024, 22);
        await using var target = HalfCloseTarget.Start(response);
        await using var host = await TestServer.StartAsync(TcpSocks5Connection.ConnectAsync);
        await using var client = await Socks5TestClient.ConnectAsync(host.EndPoint, ct);

        Socks5Reply reply = await client.ConnectViaSocksAsync(
            Socks5Wire.Ipv4Request(0x01, IPAddress.Loopback, target.EndPoint.Port), ct);
        Assert.Equal(Socks5Reply.Success, reply);

        await client.SendAsync(requestPayload, ct);
        client.ShutdownSend();
        await target.ClientEof.WaitAsync(TimeSpan.FromSeconds(10), ct);
        target.ReleaseResponse();

        byte[] actualResponse = await TestIo.ReceiveUntilEofAsync(client.Socket, ct);
        Assert.Equal(requestPayload, await target.Received.WaitAsync(TimeSpan.FromSeconds(10), ct));
        Assert.Equal(response, actualResponse);
        await target.Completion.WaitAsync(TimeSpan.FromSeconds(10), ct);
    }

    [Fact]
    public async Task AbruptClientDisconnectDisposesRemoteAndServerKeepsServing()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        var connector = new RecordingConnector();
        await using var host = await TestServer.StartAsync(connector.Connector);
        TestRemoteConnection firstRemote;

        await using (var first = await Socks5TestClient.ConnectAsync(host.EndPoint, ct))
        {
            Socks5Reply reply = await first.ConnectViaSocksAsync(
                Socks5Wire.Ipv4Request(0x01, IPAddress.Parse("192.0.2.1"), 80), ct);
            Assert.Equal(Socks5Reply.Success, reply);
            firstRemote = Assert.Single(connector.Remotes);
            await first.SendAsync(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }, ct);
            first.Socket.LingerState = new LingerOption(true, 0);
        }

        await firstRemote.Disposed.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(1, connector.Calls);
        await TestAssertions.AssertServerStillServesConnectAsync(host, ct);
        Assert.Equal(2, connector.Calls);
        await connector.Remotes[1].Disposed.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(1, firstRemote.DisposeCalls);
        Assert.Equal(1, connector.Remotes[1].DisposeCalls);
    }

    [Fact]
    public async Task MultipleClientsAreRelayedConcurrently()
    {
        using var timeout = TestAssertions.CreateTimeout(60);
        CancellationToken ct = timeout.Token;
        const int clientCount = 16;
        const int payloadSize = 48 * 1024;
        await using var echo = EchoTarget.Start();
        await using var host = await TestServer.StartAsync(TcpSocks5Connection.ConnectAsync);
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        Task[] clients = Enumerable.Range(0, clientCount).Select(index => RunEchoClientAsync(index)).ToArray();
        gate.TrySetResult(true);
        await Task.WhenAll(clients);
        Assert.Equal(clientCount, echo.AcceptedCount);

        async Task RunEchoClientAsync(int index)
        {
            await gate.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            await using var client = await Socks5TestClient.ConnectAsync(host.EndPoint, ct);
            Socks5Reply reply = await client.ConnectViaSocksAsync(
                Socks5Wire.Ipv4Request(0x01, IPAddress.Loopback, echo.Port), ct);
            Assert.Equal(Socks5Reply.Success, reply);
            byte[] payload = TestAssertions.CreatePayload(payloadSize, 1000 + index);
            Task<byte[]> readTask = TestIo.ReceiveExactlyThenEofAsync(client.Socket, payload.Length, ct);
            await client.SendAsync(payload, ct);
            client.ShutdownSend();
            byte[] echoed = await readTask;
            Assert.Equal(payload, echoed);
        }
    }
}
