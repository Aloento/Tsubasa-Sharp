using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.Socks5;

/// <summary>
/// A small SOCKS5 server implementing RFC 1928 no-authentication, CONNECT, and (when
/// <see cref="UdpConnector"/> is configured) UDP ASSOCIATE with FRAG=0 datagrams.
/// Domain names are passed verbatim to the connector; this type never performs DNS resolution.
/// </summary>
public sealed class Socks5Server : IAsyncDisposable
{
    private const int ListenBacklog = 512;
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
    public Socks5Server(IPEndPoint listen, Socks5Connector connector, Action<string>? log = null, Socks5Counters? counters = null, IProxyConnectionObserver? connectionObserver = null)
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
    /// Maximum time from accepting a client through receipt of a successful CONNECT reply, including the connector call.
    /// Must be positive and no larger than 4,294,967,294 milliseconds. Defaults to 30 seconds. Validated by <see cref="StartAsync"/>.
    /// </summary>
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Optional upstream opener for SOCKS5 UDP ASSOCIATE. Each association reuses at most
    /// <see cref="UdpMaxFlowsPerAssociation"/> destination flows opened through this delegate. When null, UDP ASSOCIATE is
    /// refused with reply code 0x07. UDP is also unavailable when the relay client did not negotiate a UDP capability.
    /// </summary>
    public Socks5UdpConnector? UdpConnector { get; init; }

    /// <summary>Maximum concurrent destination flows cached by one UDP association (1 to 65535). Defaults to 32. Validated by <see cref="StartAsync"/>.</summary>
    public int UdpMaxFlowsPerAssociation { get; init; } = Socks5UdpAssociation.DefaultMaxFlows;

    /// <summary>
    /// Idle time after which one destination flow is closed and evicted. Defaults to 60 seconds; infinite disables
    /// idle eviction. Otherwise it must be between 10 and 4,294,967,294 milliseconds. Validated by <see cref="StartAsync"/>.
    /// </summary>
    public TimeSpan UdpFlowIdleTimeout { get; init; } = Socks5UdpAssociation.DefaultFlowIdleTimeout;

    /// <summary>The actual bound TCP endpoint (a new snapshot on every read; includes the assigned ephemeral port).</summary>
    public IPEndPoint BoundEndPoint => new(_boundEndPoint.Address, _boundEndPoint.Port);

    /// <summary>
    /// Starts accepting SOCKS5 clients and returns once the accept loop has been started.
    /// <paramref name="ct"/> is a lifetime token: cancellation closes the listener, cancels in-flight setup/relays, and stops accepting.
    /// May be called only once while the server is alive.
    /// </summary>
    public Task StartAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(Socks5Server));
            }

            if (_started)
            {
                throw new InvalidOperationException("The SOCKS5 server has already been started.");
            }

            if (HandshakeTimeout <= TimeSpan.Zero || HandshakeTimeout > MaxHandshakeTimeout)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(HandshakeTimeout),
                    "HandshakeTimeout must be positive and no larger than 4294967294 milliseconds.");
            }

            if (UdpMaxFlowsPerAssociation is < 1 or > 65535)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(UdpMaxFlowsPerAssociation),
                    "UdpMaxFlowsPerAssociation must be between 1 and 65535.");
            }

            if (!Socks5UdpAssociation.IsValidFlowIdleTimeout(UdpFlowIdleTimeout))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(UdpFlowIdleTimeout),
                    "UdpFlowIdleTimeout must be infinite or between 10 and 4294967294 milliseconds.");
            }

            ct.ThrowIfCancellationRequested();
            _listener.Listen(ListenBacklog);
            var lifetimeCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, ct);
            _lifetimeCts = lifetimeCts;
            _started = true;
            _ = lifetimeCts.Token.Register(static state => ((Socks5Server)state!).CloseListener(), this);
            _acceptLoop = AcceptLoopAsync(lifetimeCts.Token);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Stops accepting, cancels all in-flight connections, closes the listener, and waits for tracked connection tasks to finish.
    /// Safe to call more than once and concurrently.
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
            Log($"SOCKS5 shutdown callback failed ({Socks5Log.DescribeException(ex.GetBaseException())}).");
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
                Log($"SOCKS5 accept loop ended with an error ({Socks5Log.DescribeException(ex)}).");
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
                Log($"SOCKS5 connection cleanup failed ({Socks5Log.DescribeException(ex)}).");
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
                    Log($"SOCKS5 accept attempt failed ({ex.SocketErrorCode}); retrying.");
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
                        Log($"SOCKS5 accept loop stopped ({Socks5Log.DescribeException(ex)}).");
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
                        var (server, task) = ((Socks5Server Server, Task Task))state!;
                        if (completed.IsFaulted)
                        {
                            server.Log($"SOCKS5 connection task failed ({Socks5Log.DescribeException(completed.Exception!.GetBaseException())}).");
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
                Log($"SOCKS5 accept loop failed unexpectedly ({Socks5Log.DescribeException(ex)}).");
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
        IPEndPoint? clientEndPoint = acceptedSocket.RemoteEndPoint as IPEndPoint;
        IPEndPoint? localEndPoint = acceptedSocket.LocalEndPoint as IPEndPoint;
        await using var client = new TcpSocks5Connection(acceptedSocket);
        using var setupCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        setupCts.CancelAfter(HandshakeTimeout);
        await Socks5Session.HandleAsync(
            client,
            _connector,
            setupCts,
            lifetimeToken,
            Log,
            _counters,
            telemetry,
            udpConnector: UdpConnector,
            clientEndPoint: clientEndPoint,
            localEndPoint: localEndPoint,
            udpMaxFlows: UdpMaxFlowsPerAssociation,
            udpFlowIdleTimeout: UdpFlowIdleTimeout).ConfigureAwait(false);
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
