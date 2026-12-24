using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.Socks5.Tests;

internal static class TestAssertions
{
    public static CancellationTokenSource CreateTimeout(int seconds = 30) => new(TimeSpan.FromSeconds(seconds));

    public static byte[] CreatePayload(int length, int seed)
    {
        var payload = new byte[length];
        new Random(seed).NextBytes(payload);
        return payload;
    }

    public static async Task AssertServerStillServesConnectAsync(TestServer host, CancellationToken ct)
    {
        await using var client = await Socks5TestClient.ConnectAsync(host.EndPoint, ct).ConfigureAwait(false);
        Socks5Reply reply = await client.ConnectViaSocksAsync(
            Socks5Wire.Ipv4Request(0x01, IPAddress.Loopback, 80), ct).ConfigureAwait(false);
        Assert.Equal(Socks5Reply.Success, reply);
        client.ShutdownSend();
        var extra = new byte[1];
        Assert.Equal(0, await client.ReceiveAsync(extra, ct).ConfigureAwait(false));
    }

    public static async Task AssertConnectionRefusedAsync(IPEndPoint endpoint, CancellationToken ct)
    {
        using var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        SocketException exception = await Assert.ThrowsAsync<SocketException>(
            async () => await socket.ConnectAsync(endpoint, ct).ConfigureAwait(false)).ConfigureAwait(false);
        Assert.Equal(SocketError.ConnectionRefused, exception.SocketErrorCode);
    }
}

internal static class TestConnectors
{
    public static ValueTask<ISocks5Connection> Throw(Socks5Target target, CancellationToken ct)
        => throw new InvalidOperationException("The connector must not be called for this request.");
}
