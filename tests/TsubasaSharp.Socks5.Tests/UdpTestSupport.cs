using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TsubasaSharp.Socks5.Tests;

internal sealed record Socks5UdpReply(byte AddressType, string Host, int Port, byte[] Payload);

internal static class Socks5UdpWire
{
    public static byte[] Ipv4(IPAddress address, int port, ReadOnlyMemory<byte> payload) =>
        Encode(0x01, address.GetAddressBytes(), port, payload);

    public static byte[] Ipv6(IPAddress address, int port, ReadOnlyMemory<byte> payload) =>
        Encode(0x04, address.GetAddressBytes(), port, payload);

    public static byte[] Domain(string host, int port, ReadOnlyMemory<byte> payload)
    {
        byte[] name = Encoding.UTF8.GetBytes(host);
        var field = new byte[1 + name.Length];
        field[0] = (byte)name.Length;
        name.CopyTo(field, 1);
        return Encode(0x03, field, port, payload);
    }

    public static byte[] Encode(byte addressType, ReadOnlySpan<byte> addressField, int port, ReadOnlyMemory<byte> payload, byte reserved = 0, byte fragment = 0)
    {
        var datagram = new byte[4 + addressField.Length + 2 + payload.Length];
        datagram[0] = reserved;
        datagram[2] = fragment;
        datagram[3] = addressType;
        addressField.CopyTo(datagram.AsSpan(4));
        int portOffset = 4 + addressField.Length;
        datagram[portOffset] = (byte)(port >> 8);
        datagram[portOffset + 1] = (byte)port;
        payload.Span.CopyTo(datagram.AsSpan(portOffset + 2));
        return datagram;
    }

    public static Socks5UdpReply Parse(ReadOnlySpan<byte> datagram)
    {
        if (datagram.Length < 4 || datagram[0] != 0 || datagram[1] != 0 || datagram[2] != 0)
            throw new InvalidDataException("Malformed SOCKS5 UDP reply header.");
        int headerLength;
        string host;
        switch (datagram[3])
        {
            case 0x01:
                if (datagram.Length < 10) throw new InvalidDataException("Truncated IPv4 reply.");
                host = new IPAddress(datagram.Slice(4, 4)).ToString();
                headerLength = 10;
                break;
            case 0x04:
                if (datagram.Length < 22) throw new InvalidDataException("Truncated IPv6 reply.");
                host = new IPAddress(datagram.Slice(4, 16)).ToString();
                headerLength = 22;
                break;
            case 0x03:
                if (datagram.Length < 7) throw new InvalidDataException("Truncated domain reply.");
                int length = datagram[4];
                if (length == 0 || datagram.Length < 7 + length) throw new InvalidDataException("Invalid domain reply length.");
                host = Encoding.UTF8.GetString(datagram.Slice(5, length));
                headerLength = 7 + length;
                break;
            default:
                throw new InvalidDataException("Unexpected reply address type.");
        }
        int portOffset = headerLength - 2;
        int port = (datagram[portOffset] << 8) | datagram[portOffset + 1];
        return new Socks5UdpReply(datagram[3], host, port, datagram[headerLength..].ToArray());
    }

    public static Task SendDatagramAsync(Socket socket, ReadOnlyMemory<byte> datagram, IPEndPoint endpoint, CancellationToken ct)
        => SendDatagramCoreAsync(socket, datagram, endpoint, ct);

    private static async Task SendDatagramCoreAsync(Socket socket, ReadOnlyMemory<byte> datagram, IPEndPoint endpoint, CancellationToken ct)
    {
        int sent = await socket.SendToAsync(datagram, SocketFlags.None, endpoint, ct).ConfigureAwait(false);
        if (sent != datagram.Length)
            throw new IOException("The UDP test socket returned a partial send.");
    }

    public static async Task<byte[]> ReceiveDatagramAsync(Socket socket, CancellationToken ct)
    {
        var buffer = new byte[65535];
        EndPoint any = socket.AddressFamily == AddressFamily.InterNetworkV6
            ? new IPEndPoint(IPAddress.IPv6Any, 0)
            : new IPEndPoint(IPAddress.Any, 0);
        SocketReceiveFromResult received = await socket.ReceiveFromAsync(buffer, SocketFlags.None, any, ct).ConfigureAwait(false);
        return buffer[..received.ReceivedBytes];
    }

    public static async Task<byte[]?> TryReceiveDatagramAsync(Socket socket, TimeSpan timeout, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            return await ReceiveDatagramAsync(socket, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (SocketException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return null;
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset && !ct.IsCancellationRequested)
        {
            // A late datagram sent to a closed relay port can surface an ICMP port-unreachable as WSAECONNRESET on Windows.
            return null;
        }
    }
}

internal sealed class UdpAssociationClient : IAsyncDisposable
{
    private UdpAssociationClient(Socks5TestClient control, Socket udp, IPEndPoint relay, Socks5Reply reply)
    {
        Control = control;
        Udp = udp;
        Relay = relay;
        Reply = reply;
    }

    public Socks5TestClient Control { get; }

    public Socket Udp { get; }

    public IPEndPoint Relay { get; }

    public Socks5Reply Reply { get; }

    public IPEndPoint LocalUdpEndPoint => (IPEndPoint)Udp.LocalEndPoint!;

    public static async Task<UdpAssociationClient> ConnectAsync(
        IPEndPoint proxy,
        CancellationToken ct,
        IPAddress? udpBindAddress = null,
        string? proxyUsername = null,
        string? proxyPassphrase = null)
    {
        Socks5TestClient control = await Socks5TestClient.ConnectAsync(proxy, ct).ConfigureAwait(false);
        try
        {
            if (proxyUsername is null)
            {
                byte[] greeting = await control.GreetAsync(new byte[] { 0x00 }, ct).ConfigureAwait(false);
                Assert.Equal(new byte[] { 0x05, 0x00 }, greeting);
            }
            else
            {
                byte[] greeting = await control.GreetAsync(new byte[] { 0x02 }, ct).ConfigureAwait(false);
                Assert.Equal(new byte[] { 0x05, 0x02 }, greeting);
                byte[] user = Encoding.UTF8.GetBytes(proxyUsername);
                byte[] pass = Encoding.UTF8.GetBytes(proxyPassphrase ?? string.Empty);
                var auth = new byte[3 + user.Length + pass.Length];
                auth[0] = 0x01;
                auth[1] = (byte)user.Length;
                user.CopyTo(auth.AsSpan(2));
                auth[2 + user.Length] = (byte)pass.Length;
                pass.CopyTo(auth.AsSpan(3 + user.Length));
                await control.SendAsync(auth, ct).ConfigureAwait(false);
                var authReply = new byte[2];
                await control.ReceiveExactAsync(authReply, ct).ConfigureAwait(false);
                Assert.Equal(new byte[] { 0x01, 0x00 }, authReply);
            }
            byte[] request = new byte[] { 0x05, 0x03, 0x00, 0x01, 0, 0, 0, 0, 0, 0 };
            Socks5Reply reply = await control.RequestAsync(request, ct).ConfigureAwait(false);
            Assert.Equal(0x00, reply.ReplyCode);
            Assert.Equal(0x00, reply.Reserved);
            Assert.Contains(reply.AddressType, new byte[] { 0x01, 0x04 });
            Assert.NotEqual(0, reply.BoundPort);
            var relay = new IPEndPoint(IPAddress.Parse(reply.BoundAddress), reply.BoundPort);
            AddressFamily family = udpBindAddress?.AddressFamily ?? relay.AddressFamily;
            IPAddress bind = udpBindAddress ?? (family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Loopback : IPAddress.Loopback);
            var udp = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                udp.Bind(new IPEndPoint(bind, 0));
            }
            catch
            {
                udp.Dispose();
                throw;
            }
            return new UdpAssociationClient(control, udp, relay, reply);
        }
        catch
        {
            await control.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public Task SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken ct)
        => Socks5UdpWire.SendDatagramAsync(Udp, datagram, Relay, ct);

    public Task<byte[]> ReceiveAsync(CancellationToken ct) => Socks5UdpWire.ReceiveDatagramAsync(Udp, ct);

    public async Task<Socks5UdpReply> RoundTripAsync(Socks5Target target, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        byte[] request = target.AddressType switch
        {
            0x01 => Socks5UdpWire.Ipv4(IPAddress.Parse(target.Host), target.Port, payload),
            0x04 => Socks5UdpWire.Ipv6(IPAddress.Parse(target.Host), target.Port, payload),
            0x03 => Socks5UdpWire.Domain(target.Host, target.Port, payload),
            _ => throw new ArgumentOutOfRangeException(nameof(target)),
        };
        await SendAsync(request, ct).ConfigureAwait(false);
        byte[] response = await ReceiveAsync(ct).ConfigureAwait(false);
        Socks5UdpReply reply = Socks5UdpWire.Parse(response);
        Assert.Equal(target.AddressType, reply.AddressType);
        Assert.Equal(target.Host, reply.Host);
        Assert.Equal(target.Port, reply.Port);
        return reply;
    }

    public async ValueTask DisposeAsync()
    {
        Udp.Dispose();
        await Control.DisposeAsync().ConfigureAwait(false);
    }
}

internal sealed class UdpEchoTarget : IAsyncDisposable
{
    private readonly Socket _socket;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    private UdpEchoTarget(Socket socket)
    {
        _socket = socket;
        EndPoint = (IPEndPoint)socket.LocalEndPoint!;
        _loop = EchoLoopAsync();
    }

    public IPEndPoint EndPoint { get; }

    public static UdpEchoTarget Start(AddressFamily family = AddressFamily.InterNetwork)
    {
        var socket = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            IPAddress address = family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Loopback : IPAddress.Loopback;
            socket.Bind(new IPEndPoint(address, 0));
            return new UdpEchoTarget(socket);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private async Task EchoLoopAsync()
    {
        var buffer = new byte[65535];
        EndPoint any = _socket.AddressFamily == AddressFamily.InterNetworkV6
            ? new IPEndPoint(IPAddress.IPv6Any, 0)
            : new IPEndPoint(IPAddress.Any, 0);
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    SocketReceiveFromResult received = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, any, _cts.Token).ConfigureAwait(false);
                    await _socket.SendToAsync(buffer.AsMemory(0, received.ReceivedBytes), SocketFlags.None, received.RemoteEndPoint, _cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_cts.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException) when (_cts.IsCancellationRequested)
                {
                    break;
                }
                catch (SocketException)
                {
                }
            }
        }
        finally
        {
            Array.Clear(buffer);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _socket.Dispose();
        try
        {
            await _loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        _cts.Dispose();
    }
}

internal sealed class UdpFlowConnector
{
    private readonly ConcurrentDictionary<string, int> _opens = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _disposals = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<UdpSocketFlow> _flows = new();
    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    public UdpSocketFlow[] Flows => _flows.ToArray();

    public int Opens(string host, int port) => _opens.GetValueOrDefault(FlowKey(host, port));

    public int Disposals(string host, int port) => _disposals.GetValueOrDefault(FlowKey(host, port));

    public ValueTask<ISocks5UdpFlow> ConnectAsync(Socks5Target target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (target.Host.Equals("open-fail.invalid", StringComparison.OrdinalIgnoreCase))
            throw new SocketException((int)SocketError.HostNotFound);
        Interlocked.Increment(ref _calls);
        string key = FlowKey(target.Host, target.Port);
        _opens.AddOrUpdate(key, 1, static (_, count) => count + 1);
        var flow = new UdpSocketFlow(target, () => _disposals.AddOrUpdate(key, 1, static (_, count) => count + 1));
        _flows.Enqueue(flow);
        return ValueTask.FromResult<ISocks5UdpFlow>(flow);
    }

    private static string FlowKey(string host, int port) => host + "|" + port;
}

internal sealed class UdpSocketFlow : ISocks5UdpFlow
{
    private readonly Socket _socket;
    private readonly Action _onDisposed;
    private int _disposed;

    public UdpSocketFlow(Socks5Target target, Action onDisposed)
    {
        _onDisposed = onDisposed;
        IPAddress address = Resolve(target.Host);
        _socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            _socket.Connect(new IPEndPoint(address, target.Port));
        }
        catch
        {
            _socket.Dispose();
            throw;
        }
    }

    public async ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(UdpSocketFlow));
        int sent = await _socket.SendAsync(payload, SocketFlags.None, ct).ConfigureAwait(false);
        if (sent != payload.Length)
            throw new IOException("The UDP test flow returned a partial send.");
    }

    public async ValueTask<ReadOnlyMemory<byte>?> ReceiveAsync(CancellationToken ct = default)
    {
        var buffer = new byte[65535];
        try
        {
            int read = await _socket.ReceiveAsync(buffer, SocketFlags.None, ct).ConfigureAwait(false);
            return buffer.AsMemory(0, read);
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
        catch (SocketException) when (Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return ValueTask.CompletedTask;
        _socket.Dispose();
        _onDisposed();
        return ValueTask.CompletedTask;
    }

    private static IPAddress Resolve(string host)
    {
        if (IPAddress.TryParse(host, out IPAddress? parsed))
            return parsed;
        IPAddress[] addresses = Dns.GetHostAddresses(host);
        foreach (IPAddress address in addresses)
        {
            if (address.AddressFamily == AddressFamily.InterNetwork)
                return address;
        }
        if (addresses.Length > 0)
            return addresses[0];
        throw new SocketException((int)SocketError.HostNotFound);
    }
}
