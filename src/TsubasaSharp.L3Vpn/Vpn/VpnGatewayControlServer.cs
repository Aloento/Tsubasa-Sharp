using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TsubasaSharp.Vpn;

/// <summary>
/// Loopback-only HTTP control interface of a gateway:
/// <list type="bullet">
/// <item><description><c>GET /v1/users</c> — per-client sessions, flows and byte counters.</description></item>
/// <item><description><c>GET /v1/status</c> — policy switches, session counts and packet/drop counters.</description></item>
/// <item><description><c>GET /v1/flows</c> — the stream flow list (empty: flows belong to the stream layer).</description></item>
/// <item><description><c>POST /v1/reload</c> — re-read the peers file and apply it atomically; 400 with an error otherwise.</description></item>
/// </list>
/// The listener refuses any non-loopback bind address, one request is served per
/// connection, and no response contains key material. A failed reload is reported
/// with a short message and leaves the running peer set unchanged.
/// </summary>
public sealed class VpnGatewayControlServer : IAsyncDisposable
{
    private const int MaxHeaderBytes = 16 * 1024;
    private const int MaxBodyBytes = 64 * 1024;
    private const int MaxErrorMessageLength = 512;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private readonly VpnGatewayCore _gateway;
    private readonly Func<CancellationToken, ValueTask<VpnReloadResult>> _reloadAsync;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stopping = new();
    private readonly SemaphoreSlim _reloadGate = new(1, 1);
    private readonly ConcurrentDictionary<long, Task> _connections = new();
    private readonly Task _acceptLoop;
    private long _nextConnectionId;
    private int _disposed;

    /// <summary>Binds the listener and starts serving.</summary>
    /// <param name="gateway">Gateway whose state the interface reports.</param>
    /// <param name="reloadAsync">Reload operation behind POST /v1/reload.</param>
    /// <param name="bindAddress">Loopback address to listen on; default 127.0.0.1.</param>
    /// <param name="port">TCP port, or 0 to pick a free port.</param>
    public VpnGatewayControlServer(
        VpnGatewayCore gateway,
        Func<CancellationToken, ValueTask<VpnReloadResult>> reloadAsync,
        IPAddress? bindAddress = null,
        int port = 0)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(reloadAsync);
        IPAddress address = bindAddress ?? IPAddress.Loopback;
        if (!IPAddress.IsLoopback(address))
            throw new ArgumentException("The gateway control interface may listen on a loopback address only.", nameof(bindAddress));
        if (port is < 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));

        _gateway = gateway;
        _reloadAsync = reloadAsync;
        _listener = new TcpListener(address, port);
        if (address.AddressFamily == AddressFamily.InterNetworkV6) _listener.Server.DualMode = false;
        _listener.Start(32);
        EndPoint = (IPEndPoint)_listener.LocalEndpoint;
        BaseAddress = new UriBuilder(Uri.UriSchemeHttp, address.ToString(), EndPoint.Port).Uri;
        _acceptLoop = AcceptLoopAsync(_stopping.Token);
    }

    /// <summary>The bound loopback endpoint.</summary>
    public IPEndPoint EndPoint { get; }

    /// <summary>Base URI of the control interface, with a trailing slash.</summary>
    public Uri BaseAddress { get; }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                long id = Interlocked.Increment(ref _nextConnectionId);
                Task task = HandleConnectionAsync(client, cancellationToken);
                _connections[id] = task;
                _ = ForgetAsync(id, task);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) when (cancellationToken.IsCancellationRequested) { }
        catch (SocketException) { }
    }

    private async Task ForgetAsync(long id, Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Each connection handles its own failures; this only keeps the completion observed.
        }
        finally
        {
            _connections.TryRemove(id, out _);
        }
    }

    private async Task HandleConnectionAsync(TcpClient client, CancellationToken stopping)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                NetworkStream stream = client.GetStream();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                timeout.CancelAfter(RequestTimeout);
                CancellationToken cancellationToken = timeout.Token;
                try
                {
                    ControlRequest request = await ReadRequestAsync(stream, cancellationToken).ConfigureAwait(false);
                    await DispatchAsync(stream, request, cancellationToken).ConfigureAwait(false);
                }
                catch (HttpProtocolException ex)
                {
                    await WriteResponseAsync(stream, ex.Status, ex.Reason, VpnGatewayJson.Error(ex.Message), null, cancellationToken).ConfigureAwait(false);
                    await DrainUnreadRequestAsync(client).ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // The peer went away, the request timed out, or the server is stopping: the connection just closes.
            }
        }
    }

    private async Task DispatchAsync(NetworkStream stream, ControlRequest request, CancellationToken cancellationToken)
    {
        switch (request.Target)
        {
            case "/v1/users":
                if (request.Method != "GET") { await MethodNotAllowedAsync(stream, "GET", cancellationToken).ConfigureAwait(false); return; }
                await WriteResponseAsync(stream, 200, "OK", VpnGatewayJson.Users(_gateway.GetUsers()), null, cancellationToken).ConfigureAwait(false);
                return;
            case "/v1/flows":
                if (request.Method != "GET") { await MethodNotAllowedAsync(stream, "GET", cancellationToken).ConfigureAwait(false); return; }
                await WriteResponseAsync(stream, 200, "OK", VpnGatewayJson.EmptyArray(), null, cancellationToken).ConfigureAwait(false);
                return;
            case "/v1/status":
                if (request.Method != "GET") { await MethodNotAllowedAsync(stream, "GET", cancellationToken).ConfigureAwait(false); return; }
                await WriteResponseAsync(stream, 200, "OK", VpnGatewayJson.Status(_gateway.GetStatus()), null, cancellationToken).ConfigureAwait(false);
                return;
            case "/v1/reload":
                if (request.Method != "POST") { await MethodNotAllowedAsync(stream, "POST", cancellationToken).ConfigureAwait(false); return; }
                await ReloadAsync(stream, cancellationToken).ConfigureAwait(false);
                return;
            default:
                await WriteResponseAsync(stream, 404, "Not Found", VpnGatewayJson.Error("not found"), null, cancellationToken).ConfigureAwait(false);
                return;
        }
    }

    private async Task ReloadAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        await _reloadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            VpnReloadResult result = await _reloadAsync(cancellationToken).ConfigureAwait(false);
            await WriteResponseAsync(stream, 200, "OK", VpnGatewayJson.Reload(result), null, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            await WriteResponseAsync(stream, 400, "Bad Request", VpnGatewayJson.Error(SafeMessage(ex)), null, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _reloadGate.Release();
        }
    }

    private static async Task MethodNotAllowedAsync(NetworkStream stream, string allow, CancellationToken cancellationToken)
    {
        await WriteResponseAsync(stream, 405, "Method Not Allowed", VpnGatewayJson.Error("method not allowed"), allow, cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteResponseAsync(
        NetworkStream stream,
        int status,
        string reason,
        byte[] body,
        string? allow,
        CancellationToken cancellationToken)
    {
        var header = new StringBuilder();
        header.Append("HTTP/1.1 ").Append(status.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(reason).Append("\r\n");
        header.Append("Content-Type: application/json; charset=utf-8\r\n");
        header.Append("Content-Length: ").Append(body.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        header.Append("Cache-Control: no-store\r\n");
        if (allow is not null) header.Append("Allow: ").Append(allow).Append("\r\n");
        header.Append("Connection: close\r\n\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header.ToString()), cancellationToken).ConfigureAwait(false);
        if (body.Length > 0) await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ControlRequest> ReadRequestAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[4096];
        int length = 0;
        int headerEnd;
        int separatorLength;
        while (true)
        {
            if (length == buffer.Length)
            {
                if (length >= MaxHeaderBytes)
                    throw new HttpProtocolException(431, "Request Header Fields Too Large", "The request headers are too large.");
                Array.Resize(ref buffer, Math.Min(buffer.Length * 2, MaxHeaderBytes));
            }
            int n = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false);
            if (n == 0)
                throw new HttpProtocolException(400, "Bad Request", "The connection ended before a complete request was received.");
            length += n;
            headerEnd = FindHeaderEnd(buffer.AsSpan(0, length), out separatorLength);
            if (headerEnd >= 0) break;
            if (length >= MaxHeaderBytes)
                throw new HttpProtocolException(431, "Request Header Fields Too Large", "The request headers are too large.");
        }

        string headerText = Encoding.Latin1.GetString(buffer, 0, headerEnd);
        string[] lines = headerText.Split('\n');
        string[] requestLine = lines[0].TrimEnd('\r').Split(' ');
        if (requestLine.Length != 3)
            throw new HttpProtocolException(400, "Bad Request", "Malformed request line.");
        string method = requestLine[0];
        string target = requestLine[1];
        string version = requestLine[2];
        if (version is not ("HTTP/1.1" or "HTTP/1.0"))
            throw new HttpProtocolException(400, "Bad Request", "Unsupported HTTP version.");
        if (!IsRequestMethod(method))
            throw new HttpProtocolException(400, "Bad Request", "Malformed request method.");
        if (target.Length == 0 || target[0] != '/' || target.Length > 1024 || target.Contains('#'))
            throw new HttpProtocolException(400, "Bad Request", "Malformed request target.");
        int query = target.IndexOf('?', StringComparison.Ordinal);
        if (query >= 0) target = target[..query];

        int contentLength = 0;
        bool hasContentLength = false;
        bool chunked = false;
        for (int i = 1; i < lines.Length; i++)
        {
            string line = lines[i].TrimEnd('\r');
            if (line.Length == 0) continue;
            if (line[0] is ' ' or '\t')
                throw new HttpProtocolException(400, "Bad Request", "Folded request headers are not supported.");
            int colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
                throw new HttpProtocolException(400, "Bad Request", "Malformed request header.");
            string name = line[..colon].Trim();
            string value = line[(colon + 1)..].Trim();
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                if (hasContentLength || !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out contentLength) || contentLength < 0)
                    throw new HttpProtocolException(400, "Bad Request", "Invalid Content-Length header.");
                hasContentLength = true;
                if (contentLength > MaxBodyBytes)
                    throw new HttpProtocolException(413, "Payload Too Large", "The request body is too large.");
            }
            else if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
            {
                chunked = true;
            }
        }
        if (chunked)
            throw new HttpProtocolException(400, "Bad Request", "Chunked request bodies are not supported.");

        int bodyStart = headerEnd + separatorLength;
        int have = Math.Max(0, length - bodyStart);
        if (have < contentLength)
        {
            int needed = bodyStart + contentLength;
            if (buffer.Length < needed) Array.Resize(ref buffer, needed);
            while (have < contentLength)
            {
                int n = await stream.ReadAsync(buffer.AsMemory(bodyStart + have, contentLength - have), cancellationToken).ConfigureAwait(false);
                if (n == 0)
                    throw new HttpProtocolException(400, "Bad Request", "The request body ended early.");
                have += n;
            }
        }
        return new ControlRequest(method, target);
    }

    private static bool IsRequestMethod(string method)
    {
        if (method.Length is 0 or > 16) return false;
        foreach (char c in method)
        {
            if (!char.IsAsciiLetterUpper(c)) return false;
        }
        return true;
    }

    private static int FindHeaderEnd(ReadOnlySpan<byte> data, out int separatorLength)
    {
        for (int i = 0; i < data.Length; i++)
        {
            if (data[i] != (byte)'\n') continue;
            if (i >= 3 && data[i - 1] == (byte)'\r' && data[i - 2] == (byte)'\n' && data[i - 3] == (byte)'\r')
            {
                separatorLength = 4;
                return i - 3;
            }
            if (i >= 1 && data[i - 1] == (byte)'\n')
            {
                separatorLength = 2;
                return i - 1;
            }
        }
        separatorLength = 0;
        return -1;
    }

    /// <summary>
    /// After an early rejection (for example an oversized header), unread request bytes
    /// would turn the close into a reset that can discard the error response. When data
    /// is still buffered, half-close our side and drain it briefly so the client sees
    /// the status and body instead of a connection reset.
    /// </summary>
    private static async Task DrainUnreadRequestAsync(TcpClient client)
    {
        try
        {
            Socket socket = client.Client;
            if (!socket.Connected || socket.Available == 0) return;
            socket.Shutdown(SocketShutdown.Send);
            byte[] discard = new byte[4096];
            using var grace = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            while (socket.Available > 0)
            {
                int n = await socket.ReceiveAsync(discard, SocketFlags.None, grace.Token).ConfigureAwait(false);
                if (n == 0) break;
            }
        }
        catch (Exception)
        {
            // Draining is best effort; the connection closes either way.
        }
    }

    private static string SafeMessage(Exception exception)
    {
        string message = exception.Message;
        if (message.Length == 0) return "reload failed";
        var safe = new StringBuilder(Math.Min(message.Length, MaxErrorMessageLength));
        foreach (char c in message)
        {
            if (safe.Length >= MaxErrorMessageLength) break;
            safe.Append(char.IsControl(c) ? ' ' : c);
        }
        return safe.ToString();
    }

    /// <summary>Stops the listener and lets in-flight requests finish or time out.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stopping.Cancel();
        _listener.Stop();
        try
        {
            await _acceptLoop.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The listener was stopping; nothing else to release.
        }
        Task[] connections = [.. _connections.Values];
        if (connections.Length > 0)
            await Task.WhenAny(Task.WhenAll(connections), Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
        _reloadGate.Dispose();
        _stopping.Dispose();
    }

    private readonly record struct ControlRequest(string Method, string Target);

    private sealed class HttpProtocolException : Exception
    {
        public HttpProtocolException(int status, string reason, string message) : base(message)
        {
            Status = status;
            Reason = reason;
        }

        public int Status { get; }
        public string Reason { get; }
    }
}
