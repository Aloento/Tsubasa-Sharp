using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TsubasaSharp.Socks5.Tests;

internal static class TestIo
{
    public static async Task SendAllAsync(Socket socket, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        while (!data.IsEmpty)
        {
            int sent = await socket.SendAsync(data, SocketFlags.None, ct).ConfigureAwait(false);
            if (sent <= 0)
            {
                throw new IOException("The socket closed while data was being sent.");
            }

            data = data[sent..];
        }
    }

    public static async Task ReceiveExactAsync(Socket socket, Memory<byte> buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await socket.ReceiveAsync(buffer[offset..], SocketFlags.None, ct).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException($"The socket closed after receiving {offset} of {buffer.Length} expected bytes.");
            }

            offset += read;
        }
    }

    public static async Task<byte[]> ReceiveUntilEofAsync(Socket socket, CancellationToken ct, int maxBytes = 8 * 1024 * 1024)
    {
        using var received = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            int read = await socket.ReceiveAsync(buffer, SocketFlags.None, ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            received.Write(buffer, 0, read);
            if (received.Length > maxBytes)
            {
                throw new InvalidDataException($"Received more than {maxBytes} bytes before EOF.");
            }
        }

        return received.ToArray();
    }

    public static async Task<byte[]> ReceiveExactlyThenEofAsync(Socket socket, int length, CancellationToken ct)
    {
        var result = new byte[length];
        await ReceiveExactAsync(socket, result, ct).ConfigureAwait(false);
        var extra = new byte[1];
        int read = await socket.ReceiveAsync(extra, SocketFlags.None, ct).ConfigureAwait(false);
        if (read != 0)
        {
            throw new InvalidDataException($"Expected EOF after {length} bytes but more data arrived.");
        }

        return result;
    }
}

internal static class Socks5Wire
{
    public static byte[] Request(byte command, byte addressType, ReadOnlySpan<byte> addressField, int port)
    {
        if (port is < 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port));
        }

        var request = new byte[4 + addressField.Length + 2];
        request[0] = 0x05;
        request[1] = command;
        request[2] = 0x00;
        request[3] = addressType;
        addressField.CopyTo(request.AsSpan(4));
        int portOffset = 4 + addressField.Length;
        request[portOffset] = (byte)(port >> 8);
        request[portOffset + 1] = (byte)port;
        return request;
    }

    public static byte[] Ipv4Request(byte command, IPAddress address, int port)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            throw new ArgumentException("An IPv4 address is required.", nameof(address));
        }

        return Request(command, 0x01, address.GetAddressBytes(), port);
    }

    public static byte[] Ipv6Request(byte command, IPAddress address, int port)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            throw new ArgumentException("An IPv6 address is required.", nameof(address));
        }

        return Request(command, 0x04, address.GetAddressBytes(), port);
    }

    public static byte[] DomainRequest(byte command, string domain, int port)
    {
        byte[] name = Encoding.UTF8.GetBytes(domain);
        if (name.Length > 255)
        {
            throw new ArgumentException("The encoded domain must fit in one length byte.", nameof(domain));
        }

        var field = new byte[1 + name.Length];
        field[0] = (byte)name.Length;
        name.CopyTo(field, 1);
        return Request(command, 0x03, field, port);
    }
}

internal sealed record Socks5Reply(byte ReplyCode, byte Reserved, byte AddressType, string BoundAddress, int BoundPort)
{
    public static Socks5Reply Success { get; } = new(0x00, 0x00, 0x01, "0.0.0.0", 0);

    public static async Task<Socks5Reply> ReadAsync(Socket socket, CancellationToken ct)
    {
        var header = new byte[4];
        await TestIo.ReceiveExactAsync(socket, header, ct).ConfigureAwait(false);
        if (header[0] != 0x05)
        {
            throw new InvalidDataException($"Unexpected SOCKS reply version 0x{header[0]:X2}.");
        }

        int addressLength = header[3] switch
        {
            0x01 => 4,
            0x04 => 16,
            _ => throw new InvalidDataException($"Unexpected SOCKS reply address type 0x{header[3]:X2}."),
        };

        var tail = new byte[addressLength + 2];
        await TestIo.ReceiveExactAsync(socket, tail, ct).ConfigureAwait(false);
        var address = new IPAddress(tail.AsSpan(0, addressLength)).ToString();
        int port = (tail[addressLength] << 8) | tail[addressLength + 1];
        return new Socks5Reply(header[1], header[2], header[3], address, port);
    }
}

internal sealed class Socks5TestClient : IAsyncDisposable
{
    private readonly Socket _socket;

    private Socks5TestClient(Socket socket)
    {
        _socket = socket;
    }

    public Socket Socket => _socket;

    public static async Task<Socks5TestClient> ConnectAsync(IPEndPoint endpoint, CancellationToken ct)
    {
        var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(endpoint, ct).ConfigureAwait(false);
            return new Socks5TestClient(socket);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct) => TestIo.SendAllAsync(_socket, data, ct);

    public Task ReceiveExactAsync(Memory<byte> buffer, CancellationToken ct) => TestIo.ReceiveExactAsync(_socket, buffer, ct);

    public ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken ct)
        => _socket.ReceiveAsync(buffer, SocketFlags.None, ct);

    public async Task<byte[]> GreetAsync(ReadOnlyMemory<byte> methods, CancellationToken ct)
    {
        var greeting = new byte[2 + methods.Length];
        greeting[0] = 0x05;
        greeting[1] = checked((byte)methods.Length);
        methods.Span.CopyTo(greeting.AsSpan(2));
        await SendAsync(greeting, ct).ConfigureAwait(false);
        var response = new byte[2];
        await ReceiveExactAsync(response, ct).ConfigureAwait(false);
        return response;
    }

    public async Task<Socks5Reply> RequestAsync(ReadOnlyMemory<byte> request, CancellationToken ct)
    {
        await SendAsync(request, ct).ConfigureAwait(false);
        return await Socks5Reply.ReadAsync(_socket, ct).ConfigureAwait(false);
    }

    public async Task<Socks5Reply> ConnectViaSocksAsync(ReadOnlyMemory<byte> request, CancellationToken ct)
    {
        byte[] greetingResponse = await GreetAsync(new byte[] { 0x00 }, ct).ConfigureAwait(false);
        Assert.Equal(new byte[] { 0x05, 0x00 }, greetingResponse);
        return await RequestAsync(request, ct).ConfigureAwait(false);
    }

    public void ShutdownSend() => _socket.Shutdown(SocketShutdown.Send);

    public ValueTask DisposeAsync()
    {
        _socket.Dispose();
        return ValueTask.CompletedTask;
    }
}

internal sealed class TestServer : IAsyncDisposable
{
    private readonly Socks5Server _server;

    private TestServer(Socks5Server server)
    {
        _server = server;
    }

    public Socks5Server Server => _server;

    public IPEndPoint EndPoint => _server.BoundEndPoint;

    public static async Task<TestServer> StartAsync(
        Socks5Connector connector,
        TimeSpan? handshakeTimeout = null,
        Action<string>? log = null,
        Socks5UdpConnector? udpConnector = null,
        IPAddress? listenAddress = null,
        int udpMaxFlows = Socks5UdpAssociation.DefaultMaxFlows,
        TimeSpan? udpFlowIdleTimeout = null)
    {
        var server = new Socks5Server(new IPEndPoint(listenAddress ?? IPAddress.Loopback, 0), connector, log)
        {
            HandshakeTimeout = handshakeTimeout ?? TimeSpan.FromSeconds(30),
            UdpConnector = udpConnector,
            UdpMaxFlowsPerAssociation = udpMaxFlows,
            UdpFlowIdleTimeout = udpFlowIdleTimeout ?? Socks5UdpAssociation.DefaultFlowIdleTimeout,
        };
        try
        {
            await server.StartAsync().ConfigureAwait(false);
        }
        catch
        {
            await server.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return new TestServer(server);
    }

    public ValueTask DisposeAsync() => _server.DisposeAsync();
}

internal sealed class RecordingConnector
{
    private readonly ConcurrentQueue<Socks5Target> _targets = new();
    private readonly ConcurrentQueue<TestRemoteConnection> _remotes = new();
    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    public Socks5Target[] Targets => _targets.ToArray();

    public TestRemoteConnection[] Remotes => _remotes.ToArray();

    public Socks5Connector Connector => ConnectAsync;

    private ValueTask<ISocks5Connection> ConnectAsync(Socks5Target target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _calls);
        _targets.Enqueue(target);
        var remote = new TestRemoteConnection();
        _remotes.Enqueue(remote);
        return ValueTask.FromResult<ISocks5Connection>(remote);
    }
}

internal sealed class TestRemoteConnection : ISocks5Connection
{
    private readonly TaskCompletionSource<bool> _writesCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposeCalls;

    public Task Disposed => _disposed.Task;

    public int DisposeCalls => Volatile.Read(ref _disposeCalls);

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
    {
        await _writesCompleted.Task.WaitAsync(ct).ConfigureAwait(false);
        return 0;
    }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.CompletedTask;
    }

    public ValueTask CompleteWritesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _writesCompleted.TrySetResult(true);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Increment(ref _disposeCalls) == 1)
        {
            _disposed.TrySetResult(true);
        }

        return ValueTask.CompletedTask;
    }
}

internal sealed class EchoTarget : IAsyncDisposable
{
    private const int BufferSize = 16 * 1024;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<int, Socket> _clients = new();
    private readonly ConcurrentDictionary<int, Task> _clientTasks = new();
    private readonly Task _acceptLoop;
    private int _nextId;
    private int _accepted;

    private EchoTarget(TcpListener listener)
    {
        _listener = listener;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _acceptLoop = AcceptLoopAsync();
    }

    public int Port { get; }

    public IPEndPoint EndPoint => new(IPAddress.Loopback, Port);

    public int AcceptedCount => Volatile.Read(ref _accepted);

    public static EchoTarget Start()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return new EchoTarget(listener);
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (true)
            {
                Socket client = await _listener.AcceptSocketAsync(_cts.Token).ConfigureAwait(false);
                if (_cts.IsCancellationRequested)
                {
                    client.Dispose();
                    break;
                }

                int id = Interlocked.Increment(ref _nextId);
                _clients[id] = client;
                _clientTasks[id] = EchoClientAsync(id, client);
                Interlocked.Increment(ref _accepted);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SocketException) when (_cts.IsCancellationRequested)
        {
        }
    }

    private async Task EchoClientAsync(int id, Socket socket)
    {
        try
        {
            var buffer = new byte[BufferSize];
            while (true)
            {
                int read = await socket.ReceiveAsync(buffer, SocketFlags.None, _cts.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    try
                    {
                        socket.Shutdown(SocketShutdown.Send);
                    }
                    catch (SocketException)
                    {
                    }
                    catch (ObjectDisposedException)
                    {
                    }

                    break;
                }

                await TestIo.SendAllAsync(socket, buffer.AsMemory(0, read), _cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SocketException)
        {
        }
        catch (IOException)
        {
        }
        finally
        {
            socket.Dispose();
            _clients.TryRemove(id, out _);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        try
        {
            await _acceptLoop.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        foreach (Socket socket in _clients.Values)
        {
            socket.Dispose();
        }

        Task[] tasks = _clientTasks.Values.ToArray();
        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        _cts.Dispose();
    }
}

internal sealed class HalfCloseTarget : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource<bool> _allowResponse = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _clientEof = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<byte[]> _received = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _runTask;
    private readonly int _port;

    private HalfCloseTarget(byte[] response)
    {
        Response = response;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        _port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _runTask = RunAsync();
    }

    public static HalfCloseTarget Start(byte[] response) => new(response);

    public IPEndPoint EndPoint => new(IPAddress.Loopback, _port);

    public byte[] Response { get; }

    public Task ClientEof => _clientEof.Task;

    public Task<byte[]> Received => _received.Task;

    public Task Completion => _runTask;

    public void ReleaseResponse() => _allowResponse.TrySetResult(true);

    private async Task RunAsync()
    {
        try
        {
            using Socket socket = await _listener.AcceptSocketAsync(_cts.Token).ConfigureAwait(false);
            using var received = new MemoryStream();
            var buffer = new byte[16 * 1024];
            while (true)
            {
                int read = await socket.ReceiveAsync(buffer, SocketFlags.None, _cts.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                received.Write(buffer, 0, read);
            }

            _received.TrySetResult(received.ToArray());
            _clientEof.TrySetResult(true);
            await _allowResponse.Task.WaitAsync(_cts.Token).ConfigureAwait(false);
            await TestIo.SendAllAsync(socket, Response, _cts.Token).ConfigureAwait(false);
            socket.Shutdown(SocketShutdown.Send);
        }
        catch (OperationCanceledException)
        {
            _clientEof.TrySetCanceled();
            _received.TrySetCanceled();
        }
        catch (Exception ex)
        {
            _clientEof.TrySetException(ex);
            _received.TrySetException(ex);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _allowResponse.TrySetResult(true);
        _cts.Cancel();
        _listener.Stop();
        try
        {
            await _runTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        _cts.Dispose();
    }
}
