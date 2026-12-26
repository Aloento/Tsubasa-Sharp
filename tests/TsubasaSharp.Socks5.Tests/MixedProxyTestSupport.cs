using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;

namespace TsubasaSharp.Socks5.Tests;

internal sealed class MixedTestServer : IAsyncDisposable
{
    private readonly MixedProxyServer _server;

    private MixedTestServer(MixedProxyServer server)
    {
        _server = server;
    }

    public MixedProxyServer Server => _server;

    public IPEndPoint EndPoint => _server.BoundEndPoint;

    public static async Task<MixedTestServer> StartAsync(
        Socks5Connector connector,
        TimeSpan? handshakeTimeout = null,
        Action<string>? log = null,
        Socks5Counters? counters = null,
        int? maxHeaderBytes = null,
        IProxyConnectionObserver? connectionObserver = null,
        TimeSpan? idleTimeout = null,
        ProxyProtocolMode protocol = ProxyProtocolMode.Mixed,
        string? proxyUsername = null,
        string? proxyPassphrase = null,
        Socks5UdpConnector? udpConnector = null)
    {
        var server = new MixedProxyServer(new IPEndPoint(IPAddress.Loopback, 0), connector, log, counters, connectionObserver)
        {
            HandshakeTimeout = handshakeTimeout ?? TimeSpan.FromSeconds(30),
            MaxHeaderBytes = maxHeaderBytes ?? 32 * 1024,
            IdleTimeout = idleTimeout ?? TimeSpan.FromMinutes(2),
            ProtocolMode = protocol,
            ProxyUsername = proxyUsername,
            ProxyPassphrase = proxyPassphrase,
            UdpConnector = udpConnector,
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

        return new MixedTestServer(server);
    }

    public ValueTask DisposeAsync() => _server.DisposeAsync();
}

/// <summary>Records each requested target and dials a fixed local stub endpoint instead of resolving the target.</summary>
internal sealed class RecordingTcpConnector
{
    private readonly ConcurrentQueue<Socks5Target> _targets = new();
    private readonly IPEndPoint _destination;

    public RecordingTcpConnector(IPEndPoint destination)
    {
        _destination = destination;
    }

    public Socks5Target[] Targets => _targets.ToArray();

    public Socks5Connector Connector => ConnectAsync;

    private ValueTask<ISocks5Connection> ConnectAsync(Socks5Target target, CancellationToken ct)
    {
        _targets.Enqueue(target);
        return TcpSocks5Connection.ConnectAsync(
            new Socks5Target(0x01, _destination.Address.ToString(), _destination.Port), ct);
    }
}

internal static class MixedTestWait
{
    public static async Task UntilAsync(Func<bool> condition, CancellationToken ct, int timeoutSeconds = 10)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The expected condition was not reached in time.");
            }

            await Task.Delay(10, ct).ConfigureAwait(false);
        }
    }
}

internal sealed class ReceivedHttpRequest
{
    public ReceivedHttpRequest(string head, byte[] body)
    {
        Head = head;
        Body = body;
        string[] lines = head.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        RequestLine = lines.Length > 0 ? lines[0] : string.Empty;
        var headers = new List<KeyValuePair<string, string>>();
        foreach (string line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon > 0)
            {
                headers.Add(new(line[..colon], line[(colon + 1)..].Trim()));
            }
        }

        Headers = headers;
    }

    public string Head { get; }

    public string RequestLine { get; }

    public IReadOnlyList<KeyValuePair<string, string>> Headers { get; }

    public byte[] Body { get; }

    public string? GetHeader(string name)
    {
        string? found = null;
        foreach (KeyValuePair<string, string> header in Headers)
        {
            if (header.Key.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                found = header.Value;
                break;
            }
        }

        return found;
    }

    public int CountHeaders(string name)
        => Headers.Count(header => header.Key.Equals(name, StringComparison.OrdinalIgnoreCase));
}

/// <summary>A local TCP stub that parses one HTTP request per connection, records it, and writes a canned response.</summary>
internal sealed class HttpProbeTarget : IAsyncDisposable
{
    private static readonly byte[] DefaultResponse = Encoding.Latin1.GetBytes(
        "HTTP/1.1 200 OK\r\nContent-Length: 5\r\nConnection: close\r\n\r\nhello");

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Channel<ReceivedHttpRequest> _requests = Channel.CreateUnbounded<ReceivedHttpRequest>();
    private readonly ConcurrentDictionary<Socket, Task> _clients = new();
    private readonly byte[] _response;
    private readonly Task? _responseGate;
    private readonly Task _acceptLoop;
    private int _connections;

    private HttpProbeTarget(TcpListener listener, byte[] response, Task? responseGate)
    {
        _listener = listener;
        _response = response;
        _responseGate = responseGate;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _acceptLoop = AcceptLoopAsync();
    }

    public int Port { get; }

    public IPEndPoint EndPoint => new(IPAddress.Loopback, Port);

    public int AcceptedConnections => Volatile.Read(ref _connections);

    public static HttpProbeTarget Start(byte[]? response = null, Task? responseGate = null)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return new HttpProbeTarget(listener, response ?? DefaultResponse, responseGate);
    }

    public ValueTask<ReceivedHttpRequest> ReadRequestAsync(CancellationToken ct) => _requests.Reader.ReadAsync(ct);

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                Socket client = await _listener.AcceptSocketAsync(_cts.Token).ConfigureAwait(false);
                Interlocked.Increment(ref _connections);
                _clients[client] = HandleClientAsync(client);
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

    private async Task HandleClientAsync(Socket socket)
    {
        try
        {
            await using var stream = new NetworkStream(socket, ownsSocket: true);
            var reader = new BufferedSocketReader(socket);
            byte[] headBytes = await reader.ReadHeadAsync(_cts.Token).ConfigureAwait(false);
            string head = Encoding.Latin1.GetString(headBytes);
            int contentLength = 0;
            bool chunked = false;
            foreach (string line in head.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Skip(1))
            {
                int colon = line.IndexOf(':');
                if (colon <= 0)
                {
                    continue;
                }

                string name = line[..colon].Trim();
                string value = line[(colon + 1)..].Trim();
                if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    contentLength = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
                }
                else if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                {
                    chunked = value.Contains("chunked", StringComparison.OrdinalIgnoreCase);
                }
            }

            byte[] body;
            if (chunked)
            {
                body = await ReadChunkedAsync(reader, _cts.Token).ConfigureAwait(false);
            }
            else if (contentLength > 0)
            {
                body = await reader.ReadExactAsync(contentLength, _cts.Token).ConfigureAwait(false);
            }
            else
            {
                body = [];
            }

            _requests.Writer.TryWrite(new ReceivedHttpRequest(head, body));
            if (_responseGate is not null)
            {
                await _responseGate.WaitAsync(_cts.Token).ConfigureAwait(false);
            }

            await TestIo.SendAllAsync(socket, _response, _cts.Token).ConfigureAwait(false);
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

            // Keep the accepted socket open until the peer closes, so active proxy relays stay observable.
            var drain = new byte[256];
            while (await socket.ReceiveAsync(drain, SocketFlags.None, _cts.Token).ConfigureAwait(false) > 0)
            {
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
            _clients.TryRemove(socket, out _);
        }
    }

    private static async Task<byte[]> ReadChunkedAsync(BufferedSocketReader reader, CancellationToken ct)
    {
        using var decoded = new MemoryStream();
        while (true)
        {
            string sizeLine = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            int extension = sizeLine.IndexOf(';');
            if (extension >= 0)
            {
                sizeLine = sizeLine[..extension];
            }

            int size = int.Parse(sizeLine.Trim(), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
            if (size == 0)
            {
                while ((await reader.ReadLineAsync(ct).ConfigureAwait(false)).Length > 0)
                {
                }

                return decoded.ToArray();
            }

            byte[] chunk = await reader.ReadExactAsync(size, ct).ConfigureAwait(false);
            decoded.Write(chunk, 0, chunk.Length);
            await reader.ReadExactAsync(2, ct).ConfigureAwait(false);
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

        foreach (Socket socket in _clients.Keys)
        {
            socket.Dispose();
        }

        Task[] tasks = _clients.Values.ToArray();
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

internal sealed class BufferedSocketReader
{
    private readonly Socket _socket;
    private readonly byte[] _buffer = new byte[16 * 1024];
    private int _start;
    private int _end;

    public BufferedSocketReader(Socket socket)
    {
        _socket = socket;
    }

    private async ValueTask<bool> FillAsync(CancellationToken ct)
    {
        if (_start < _end)
        {
            return true;
        }

        _start = 0;
        _end = 0;
        int read = await _socket.ReceiveAsync(_buffer.AsMemory(), SocketFlags.None, ct).ConfigureAwait(false);
        if (read == 0)
        {
            return false;
        }

        _end = read;
        return true;
    }

    public async Task<byte[]> ReadHeadAsync(CancellationToken ct)
    {
        using var collected = new MemoryStream();
        while (true)
        {
            if (!await FillAsync(ct).ConfigureAwait(false))
            {
                throw new EndOfStreamException("The peer closed before the head terminator arrived.");
            }

            collected.WriteByte(_buffer[_start++]);
            byte[] buffer = collected.GetBuffer();
            int length = (int)collected.Length;
            if (length >= 4 &&
                buffer[length - 4] == (byte)'\r' && buffer[length - 3] == (byte)'\n' &&
                buffer[length - 2] == (byte)'\r' && buffer[length - 1] == (byte)'\n')
            {
                return collected.ToArray();
            }
        }
    }

    public async Task<byte[]> ReadExactAsync(int count, CancellationToken ct)
    {
        var result = new byte[count];
        int offset = 0;
        while (offset < count)
        {
            if (!await FillAsync(ct).ConfigureAwait(false))
            {
                throw new EndOfStreamException("The peer closed before the expected bytes arrived.");
            }

            int available = _end - _start;
            int take = Math.Min(available, count - offset);
            Buffer.BlockCopy(_buffer, _start, result, offset, take);
            _start += take;
            offset += take;
        }

        return result;
    }

    public async Task<string> ReadLineAsync(CancellationToken ct)
    {
        using var line = new MemoryStream();
        while (true)
        {
            if (!await FillAsync(ct).ConfigureAwait(false))
            {
                throw new EndOfStreamException("The peer closed in the middle of a line.");
            }

            byte value = _buffer[_start++];
            if (value == (byte)'\n')
            {
                byte[] bytes = line.ToArray();
                int length = bytes.Length;
                if (length > 0 && bytes[length - 1] == (byte)'\r')
                {
                    length--;
                }

                return Encoding.Latin1.GetString(bytes, 0, length);
            }

            line.WriteByte(value);
        }
    }
}

internal sealed class RawProxyClient : IAsyncDisposable
{
    private readonly Socket _socket;

    private RawProxyClient(Socket socket)
    {
        _socket = socket;
    }

    public Socket Socket => _socket;

    public static async Task<RawProxyClient> ConnectAsync(IPEndPoint endpoint, CancellationToken ct)
    {
        var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(endpoint, ct).ConfigureAwait(false);
            return new RawProxyClient(socket);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public Task SendAsync(string text, CancellationToken ct)
        => TestIo.SendAllAsync(_socket, Encoding.Latin1.GetBytes(text), ct);

    public Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        => TestIo.SendAllAsync(_socket, data, ct);

    public Task<byte[]> ReadToEofAsync(CancellationToken ct) => TestIo.ReceiveUntilEofAsync(_socket, ct);

    public async Task<byte[]> ReadUntilAsync(ReadOnlyMemory<byte> delimiter, CancellationToken ct)
    {
        var collected = new List<byte>(256);
        var one = new byte[1];
        while (true)
        {
            int read = await _socket.ReceiveAsync(one, SocketFlags.None, ct).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException("The connection closed before the delimiter was received.");
            }

            collected.Add(one[0]);
            if (collected.Count >= delimiter.Length)
            {
                int offset = collected.Count - delimiter.Length;
                bool match = true;
                for (int i = 0; i < delimiter.Length; i++)
                {
                    if (collected[offset + i] != delimiter.Span[i])
                    {
                        match = false;
                        break;
                    }
                }

                if (match)
                {
                    return collected.ToArray();
                }
            }
        }
    }

    public async Task<string> ReadHeadAsync(CancellationToken ct)
        => Encoding.Latin1.GetString(await ReadUntilAsync("\r\n\r\n"u8.ToArray(), ct).ConfigureAwait(false));

    public void ShutdownSend() => _socket.Shutdown(SocketShutdown.Send);

    public ValueTask DisposeAsync()
    {
        _socket.Dispose();
        return ValueTask.CompletedTask;
    }
}
