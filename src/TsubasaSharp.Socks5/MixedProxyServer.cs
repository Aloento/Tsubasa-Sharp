using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.Socks5;

/// <summary>
/// A dual-protocol local proxy listener: SOCKS5 clients (first byte 0x05) and HTTP proxy clients
/// (an ASCII HTTP method token) share one TCP port, one <see cref="Socks5Connector"/>, one counter set,
/// and one log callback. The connector owns DNS resolution for both protocols.
/// </summary>
/// <remarks>
/// HTTP proxy support covers CONNECT authority-form tunnels (responds with 200 Connection Established, then relays)
/// and absolute-form plain HTTP requests (rewrites the request line to origin-form, replaces Host with the
/// request-target authority, removes hop-by-hop proxy headers, adds Connection: close, forwards the request body and
/// relays the upstream response). Request heads are limited to <see cref="MaxHeaderBytes"/> bytes. Responses use
/// 400 for malformed or oversized heads, 405 for unsupported methods, 408 when the head times out, and 502/504 when
/// the connector fails. Log messages never contain request lines, header values, targets, payloads, or credentials.
/// Counters cover both protocols on the shared <see cref="Socks5Counters"/>: accepted/closed client connections plus
/// bytesUp/bytesDown. For CONNECT, counted bytes are tunnel payload after the 200 response. For plain HTTP, bytesUp
/// counts rewritten request-head bytes and forwarded client bytes, and bytesDown counts upstream response bytes
/// written to the client. Plain HTTP handles one request per client connection: Connection: close is sent upstream,
/// bodyless requests half-close the upstream write side after the head, and the response is relayed verbatim until
/// upstream EOF (persistent client keep-alive, response reframing, and protocol upgrades are not implemented).
/// </remarks>
public sealed class MixedProxyServer : IAsyncDisposable
{
    private const int ListenBacklog = 512;
    private const int MaxHeaderBytesLimit = 16 * 1024 * 1024;
    private static readonly TimeSpan MaxHandshakeTimeout = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    private readonly Socket _listener;
    private readonly Socks5Connector _connector;
    private readonly Action<string>? _log;
    private readonly Socks5Counters? _counters;
    private readonly IProxyConnectionObserver? _connectionObserver;
    private readonly IPEndPoint _boundEndPoint;
    private readonly object _gate = new();
    private readonly HashSet<Task> _connections = [];
    private readonly CancellationTokenSource _disposeCts = new();
    private CancellationTokenSource? _lifetimeCts;
    private TaskCompletionSource<bool>? _disposeCompletion;
    private Task? _acceptLoop;
    private long _nextConnectionId;
    private bool _started;
    private bool _disposed;

    /// <summary>
    /// Creates a server and binds its TCP listener socket (without accepting until <see cref="StartAsync"/>).
    /// <see cref="BoundEndPoint"/> is therefore already resolved for an ephemeral port.
    /// </summary>
    /// <param name="counters">Optional connection and payload counters. When null, counting is skipped.</param>
    /// <param name="connectionObserver">Optional best-effort per-flow telemetry observer; never invoked on a control-stream I/O path.</param>
    public MixedProxyServer(IPEndPoint listen, Socks5Connector connector, Action<string>? log = null, Socks5Counters? counters = null, IProxyConnectionObserver? connectionObserver = null)
    {
        ArgumentNullException.ThrowIfNull(listen);
        ArgumentNullException.ThrowIfNull(connector);
        _connector = connector;
        _log = log;
        _counters = counters;
        _connectionObserver = connectionObserver;

        _listener = new Socket(listen.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            if (listen.AddressFamily == AddressFamily.InterNetworkV6 && listen.Address.Equals(IPAddress.IPv6Any))
                _listener.DualMode = true;
            _listener.Bind(listen);
            _boundEndPoint = (IPEndPoint)_listener.LocalEndPoint!;
        }
        catch
        {
            _listener.Dispose();
            _disposeCts.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Maximum time from accepting a client through protocol setup: receipt of a successful SOCKS5 CONNECT reply,
    /// the HTTP CONNECT 200 response, or writing a rewritten plain HTTP request head upstream (including the connector
    /// call and reading the HTTP request head). Must be positive and no larger than 4,294,967,294 milliseconds.
    /// Defaults to 30 seconds. Validated by <see cref="StartAsync"/>.
    /// </summary>
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Maximum size in bytes of an HTTP request head, including the request line, all headers, and the terminating
    /// CRLFCRLF. Defaults to 32 KiB. Validated by <see cref="StartAsync"/>.
    /// </summary>
    public int MaxHeaderBytes { get; init; } = HttpProxyProtocol.DefaultMaxHeaderBytes;

    /// <summary>The actual bound TCP endpoint (a new snapshot on every read; includes the assigned ephemeral port).</summary>
    public IPEndPoint BoundEndPoint => new(_boundEndPoint.Address, _boundEndPoint.Port);

    /// <summary>
    /// Starts accepting SOCKS5 and HTTP proxy clients and returns once the accept loop has been started.
    /// <paramref name="ct"/> is a lifetime token: cancellation closes the listener, cancels in-flight setup/relays, and stops accepting.
    /// May be called only once while the server is alive.
    /// </summary>
    public Task StartAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(MixedProxyServer));
            }

            if (_started)
            {
                throw new InvalidOperationException("The mixed proxy server has already been started.");
            }

            if (HandshakeTimeout <= TimeSpan.Zero || HandshakeTimeout > MaxHandshakeTimeout)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(HandshakeTimeout),
                    "HandshakeTimeout must be positive and no larger than 4294967294 milliseconds.");
            }

            if (MaxHeaderBytes is <= 0 or > MaxHeaderBytesLimit)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(MaxHeaderBytes),
                    "MaxHeaderBytes must be between 1 and 16777216 bytes.");
            }

            ct.ThrowIfCancellationRequested();
            _listener.Listen(ListenBacklog);
            var lifetimeCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, ct);
            _lifetimeCts = lifetimeCts;
            _started = true;
            _ = lifetimeCts.Token.Register(static state => ((MixedProxyServer)state!).CloseListener(), this);
            _acceptLoop = AcceptLoopAsync(lifetimeCts.Token);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Stops accepting, cancels all in-flight connections, closes the listener, and waits for tracked connection tasks
    /// (including active relays) to finish. Safe to call more than once and concurrently.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        TaskCompletionSource<bool> completion;
        bool owner;
        lock (_gate)
        {
            _disposed = true;
            owner = _disposeCompletion is null;
            if (owner)
            {
                _disposeCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            completion = _disposeCompletion!;
        }

        if (owner)
        {
            _ = CompleteDisposeAsync(completion);
        }

        return new ValueTask(completion.Task);
    }

    private async Task CompleteDisposeAsync(TaskCompletionSource<bool> completion)
    {
        try
        {
            await DisposeCoreAsync().ConfigureAwait(false);
            completion.TrySetResult(true);
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
        }
    }

    private async Task DisposeCoreAsync()
    {
        try
        {
            _disposeCts.Cancel();
        }
        catch (AggregateException ex)
        {
            Log($"Mixed proxy shutdown callback failed ({Socks5Log.DescribeException(ex.GetBaseException())}).");
        }

        CloseListener();

        Task? acceptLoop;
        lock (_gate)
        {
            acceptLoop = _acceptLoop;
        }

        if (acceptLoop is not null)
        {
            try
            {
                await acceptLoop.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log($"Mixed proxy accept loop ended with an error ({Socks5Log.DescribeException(ex)}).");
            }
        }

        Task[] connections;
        lock (_gate)
        {
            connections = _connections.ToArray();
        }

        if (connections.Length > 0)
        {
            try
            {
                await Task.WhenAll(connections).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log($"Mixed proxy connection cleanup failed ({Socks5Log.DescribeException(ex)}).");
            }
        }

        lock (_gate)
        {
            _connections.Clear();
            _lifetimeCts?.Dispose();
            _lifetimeCts = null;
            _disposeCts.Dispose();
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                Socket accepted;
                try
                {
                    accepted = await _listener.AcceptAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (SocketException ex) when (ct.IsCancellationRequested)
                {
                    _ = ex;
                    break;
                }
                catch (SocketException ex) when (IsRecoverableAcceptError(ex.SocketErrorCode))
                {
                    Log($"Mixed proxy accept attempt failed ({ex.SocketErrorCode}); retrying.");
                    try
                    {
                        await Task.Delay(50, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    continue;
                }
                catch (Exception ex)
                {
                    if (!ct.IsCancellationRequested)
                    {
                        Log($"Mixed proxy accept loop stopped ({Socks5Log.DescribeException(ex)}).");
                    }

                    break;
                }

                if (ct.IsCancellationRequested)
                {
                    accepted.Dispose();
                    break;
                }

                try
                {
                    accepted.NoDelay = true;
                }
                catch (SocketException)
                {
                }
                catch (ObjectDisposedException)
                {
                }

                Task connectionTask = HandleClientAsync(accepted, ct);
                lock (_gate)
                {
                    _connections.Add(connectionTask);
                }

                _ = connectionTask.ContinueWith(
                    static (completed, state) =>
                    {
                        var (server, task) = ((MixedProxyServer Server, Task Task))state!;
                        if (completed.IsFaulted)
                        {
                            server.Log($"Mixed proxy connection task failed ({Socks5Log.DescribeException(completed.Exception!.GetBaseException())}).");
                        }

                        lock (server._gate)
                        {
                            server._connections.Remove(task);
                        }
                    },
                    (this, connectionTask),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                Log($"Mixed proxy accept loop failed unexpectedly ({Socks5Log.DescribeException(ex)}).");
            }
        }
    }

    private async Task HandleClientAsync(Socket acceptedSocket, CancellationToken lifetimeToken)
    {
        _counters?.ConnectionAccepted();
        ProxyConnectionTracker? telemetry = null;
        if (_connectionObserver is not null)
        {
            long id = Interlocked.Increment(ref _nextConnectionId);
            telemetry = new ProxyConnectionTracker(_connectionObserver, id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
        try
        {
            await HandleClientCoreAsync(acceptedSocket, lifetimeToken, telemetry).ConfigureAwait(false);
        }
        finally
        {
            telemetry?.Close();
            _counters?.ConnectionClosed();
        }
    }

    private async Task HandleClientCoreAsync(Socket acceptedSocket, CancellationToken lifetimeToken, ProxyConnectionTracker? telemetry)
    {
        await using var client = new TcpSocks5Connection(acceptedSocket);
        using var setupCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        setupCts.CancelAfter(HandshakeTimeout);
        try
        {
            var firstByte = new byte[1];
            int read = await client.ReadAsync(firstByte, setupCts.Token).ConfigureAwait(false);
            if (read == 0)
            {
                return;
            }

            if (read != 1)
            {
                throw new IOException("The proxy connection returned an invalid byte count.");
            }

            var stream = new PrefixedSocks5Connection(client, firstByte[0]);
            if (firstByte[0] == Socks5Protocol.Version)
            {
                await Socks5Session.HandleAsync(stream, _connector, setupCts, lifetimeToken, Log, _counters, telemetry).ConfigureAwait(false);
            }
            else
            {
                await HttpProxySession.HandleAsync(stream, _connector, setupCts, lifetimeToken, Log, _counters, MaxHeaderBytes, telemetry).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException) when (setupCts.IsCancellationRequested)
        {
            telemetry?.Fail("Mixed proxy setup timed out before a protocol was chosen");
            Log("Mixed proxy setup timed out before a protocol was chosen.");
        }
        catch (EndOfStreamException)
        {
        }
        catch (IOException ex)
        {
            if (!lifetimeToken.IsCancellationRequested)
            {
                telemetry?.Fail($"Mixed proxy I/O error ({Socks5Log.DescribeException(ex)})");
                Log($"Mixed proxy I/O error ({Socks5Log.DescribeException(ex)}).");
            }
        }
        catch (SocketException ex)
        {
            if (!lifetimeToken.IsCancellationRequested)
            {
                telemetry?.Fail($"Mixed proxy socket error ({ex.SocketErrorCode})");
                Log($"Mixed proxy socket error ({ex.SocketErrorCode}).");
            }
        }
        catch (ObjectDisposedException ex)
        {
            if (!lifetimeToken.IsCancellationRequested)
            {
                telemetry?.Fail($"Mixed proxy connection object was disposed ({Socks5Log.DescribeException(ex)})");
                Log($"Mixed proxy connection object was disposed ({Socks5Log.DescribeException(ex)}).");
            }
        }
        catch (Exception ex)
        {
            if (!lifetimeToken.IsCancellationRequested)
            {
                telemetry?.Fail($"Mixed proxy connection failed ({Socks5Log.DescribeException(ex)})");
                Log($"Mixed proxy connection failed ({Socks5Log.DescribeException(ex)}).");
            }
        }
    }

    private void CloseListener()
    {
        try
        {
            _listener.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void Log(string message)
    {
        Action<string>? log = _log;
        if (log is null)
        {
            return;
        }

        try
        {
            log(message);
        }
        catch
        {
            // Diagnostics must never take down a connection or the accept loop.
        }
    }

    private static bool IsRecoverableAcceptError(SocketError error) => error is
        SocketError.ConnectionReset or
        SocketError.NetworkReset or
        SocketError.OperationAborted or
        SocketError.Interrupted;
}
