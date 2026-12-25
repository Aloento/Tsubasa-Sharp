using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.Socks5.Tests;

public sealed class TcpSocks5ConnectionTests
{
    [Fact]
    public async Task ConnectAsyncValidatesPortAddressTypeAndAddressFamily()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
        {
            await TcpSocks5Connection.ConnectAsync(new Socks5Target(0x01, "127.0.0.1", 0));
        });
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
        {
            await TcpSocks5Connection.ConnectAsync(new Socks5Target(0x02, "127.0.0.1", 80));
        });
        await Assert.ThrowsAsync<ArgumentException>(async () =>
        {
            await TcpSocks5Connection.ConnectAsync(new Socks5Target(0x01, "::1", 80));
        });
        await Assert.ThrowsAsync<ArgumentException>(async () =>
        {
            await TcpSocks5Connection.ConnectAsync(new Socks5Target(0x03, "bad\0host", 80));
        });
    }

    [Fact]
    public async Task AddressConnect_StaggersPastUnreachableIPv6AndReturnsWorkingIPv4()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task<Socket> accept = listener.AcceptSocketAsync(ct).AsTask();
            IPAddress stalled = IPAddress.Parse("2001:db8::1");
            Task<Socket> FakeConnect(IPAddress address, int targetPort, CancellationToken token) =>
                address.Equals(stalled) ? NeverConnectAsync(token) : ConnectLoopbackAsync(address, targetPort, token);

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            await using TcpSocks5Connection connection = await TcpSocks5Connection.ConnectAddressesAsync(
                [stalled, IPAddress.Loopback], port, ct, TimeSpan.FromMilliseconds(30), FakeConnect);
            stopwatch.Stop();

            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), "IPv4 must not wait for the stalled IPv6 attempt.");
            using Socket server = await accept;
            await connection.WriteAsync("ping"u8.ToArray(), ct);
            byte[] received = new byte[4];
            int n = await server.ReceiveAsync(received, ct);
            Assert.Equal("ping"u8.ToArray(), received[..n]);
        }
        finally
        {
            listener.Stop();
        }

        static async Task<Socket> NeverConnectAsync(CancellationToken token)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            throw new InvalidOperationException("A never-completing connect returned.");
        }

        static async Task<Socket> ConnectLoopbackAsync(IPAddress address, int port, CancellationToken token)
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, port), token).ConfigureAwait(false);
                return socket;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    }

    [Fact]
    public async Task DomainConnect_UsesLocalhostResolverAndReachableListener()
    {
        using var timeout = TestAssertions.CreateTimeout();
        CancellationToken ct = timeout.Token;
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task<Socket> accept = listener.AcceptSocketAsync(ct).AsTask();
            await using var connection = (TcpSocks5Connection)await TcpSocks5Connection.ConnectAsync(
                new Socks5Target(0x03, "localhost", port), ct);
            using Socket server = await accept;
            await connection.WriteAsync(new byte[] { 0x5A }, ct);
            byte[] received = new byte[1];
            Assert.Equal(1, await server.ReceiveAsync(received, ct));
            Assert.Equal(0x5A, received[0]);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task AddressConnect_CancellationStopsPendingAttempts()
    {
        using var timeout = TestAssertions.CreateTimeout();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        IPAddress first = IPAddress.Parse("2001:db8::2");
        Task<Socket> Pending(IPAddress address, int port, CancellationToken token)
        {
            return WaitAsync(token);
            static async Task<Socket> WaitAsync(CancellationToken token)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
                throw new InvalidOperationException("A never-completing connect returned.");
            }
        }

        ValueTask<TcpSocks5Connection> attempt = TcpSocks5Connection.ConnectAddressesAsync(
            [first], 443, cancel.Token, TimeSpan.FromMilliseconds(30), Pending);
        cancel.CancelAfter(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await attempt);
    }
}
