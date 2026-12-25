using System.Buffers;
using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.Socks5;

/// <summary>
/// A small SOCKS5 server implementing only RFC 1928 no-authentication and CONNECT.
/// Domain names are passed verbatim to the connector; this type never performs DNS resolution.
/// </summary>
public sealed class Socks5Server : IAsyncDisposable
{
    private const int ListenBacklog = 512;
    private const int PumpBufferSize = 16 * 1024;
    private static readonly TimeSpan RejectionDrainTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan MaxHandshakeTimeout = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    private readonly Socket _listener;
    private readonly Socks5Connector _connector;
    private readonly Action<string>? _log;
    private readonly Socks5Counters? _counters;
    private readonly IPEndPoint _boundEndPoint;
    private readonly object _gate = new();
    private readonly HashSet<Task> _connections = [];
    private readonly CancellationTokenSource _disposeCts = new();
    private CancellationTokenSource? _lifetimeCts;
    private TaskCompletionSource<bool>? _disposeCompletion;
    private Task? _acceptLoop;
    private bool _started;
    private bool _disposed;

    /// <summary>
    /// Creates a server and binds its TCP listener socket (without accepting until <see cref="StartAsync"/>).
    /// <see cref="BoundEndPoint"/> is therefore already resolved for an ephemeral port.
    /// </summary>
    /// <param name="counters">Optional connection and payload counters. When null, counting is skipped.</param>
    public Socks5Server(IPEndPoint listen, Socks5Connector connector, Action<string>? log = null, Socks5Counters? counters = null)
    {
        ArgumentNullException.ThrowIfNull(listen);
        ArgumentNullException.ThrowIfNull(connector);
        _connector = connector;
        _log = log;
        _counters = counters;

        _listener = new Socket(listen.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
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
            Log($"SOCKS5 shutdown callback failed ({DescribeException(ex.GetBaseException())}).");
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
                Log($"SOCKS5 accept loop ended with an error ({DescribeException(ex)}).");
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
                Log($"SOCKS5 connection cleanup failed ({DescribeException(ex)}).");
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
                        Log($"SOCKS5 accept loop stopped ({DescribeException(ex)}).");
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
                            server.Log($"SOCKS5 connection task failed ({DescribeException(completed.Exception!.GetBaseException())}).");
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
                Log($"SOCKS5 accept loop failed unexpectedly ({DescribeException(ex)}).");
            }
        }
    }

    private async Task HandleClientAsync(Socket acceptedSocket, CancellationToken lifetimeToken)
    {
        _counters?.ConnectionAccepted();
        try
        {
            await HandleClientCoreAsync(acceptedSocket, lifetimeToken).ConfigureAwait(false);
        }
        finally
        {
            _counters?.ConnectionClosed();
        }
    }

    private async Task HandleClientCoreAsync(Socket acceptedSocket, CancellationToken lifetimeToken)
    {
        await using var client = new TcpSocks5Connection(acceptedSocket);
        using var setupCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        setupCts.CancelAfter(HandshakeTimeout);
        CancellationToken setupToken = setupCts.Token;
        ISocks5Connection? remote = null;

        try
        {
            GreetingResult greeting = await Socks5Protocol.ReadGreetingAsync(client, setupToken).ConfigureAwait(false);
            if (greeting == GreetingResult.Malformed)
            {
                return;
            }

            if (greeting == GreetingResult.NoAcceptableMethods)
            {
                await RejectAsync(client, Socks5Protocol.GreetingNoAcceptableMethods, lifetimeToken).ConfigureAwait(false);
                return;
            }

            await client.WriteAsync(Socks5Protocol.GreetingAccepted, setupToken).ConfigureAwait(false);

            Socks5Request request = await Socks5Protocol.ReadRequestAsync(client, setupToken).ConfigureAwait(false);
            switch (request.Result)
            {
                case RequestReadResult.Malformed:
                    return;
                case RequestReadResult.InvalidAddressType:
                    await RejectReplyAsync(client, Socks5Protocol.ReplyAddressTypeNotSupported, lifetimeToken).ConfigureAwait(false);
                    return;
                case RequestReadResult.InvalidTarget:
                    await RejectReplyAsync(client, Socks5Protocol.ReplyGeneralFailure, lifetimeToken).ConfigureAwait(false);
                    return;
                case RequestReadResult.Parsed:
                    break;
                default:
                    return;
            }

            if (request.Command != Socks5Protocol.CommandConnect)
            {
                await RejectReplyAsync(client, Socks5Protocol.ReplyCommandNotSupported, lifetimeToken).ConfigureAwait(false);
                return;
            }

            Socks5Target target = request.Target!;
            if (target.Port == 0)
            {
                await RejectReplyAsync(client, Socks5Protocol.ReplyGeneralFailure, lifetimeToken).ConfigureAwait(false);
                return;
            }

            try
            {
                remote = await _connector(target, setupToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested || setupToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                byte replyCode = Socks5Protocol.MapConnectorException(ex);
                Log($"SOCKS5 connector failed ({DescribeException(ex)}); replying 0x{replyCode:X2}.");
                await RejectReplyAsync(client, replyCode, lifetimeToken).ConfigureAwait(false);
                return;
            }

            if (remote is null)
            {
                Log("SOCKS5 connector returned null; replying general failure.");
                await RejectReplyAsync(client, Socks5Protocol.ReplyGeneralFailure, lifetimeToken).ConfigureAwait(false);
                return;
            }

            await client.WriteAsync(Socks5Protocol.CreateReply(Socks5Protocol.ReplySucceeded), setupToken).ConfigureAwait(false);

            // Setup, including connector setup, is complete: do not let the short setup deadline expire later relays.
            setupCts.CancelAfter(Timeout.InfiniteTimeSpan);
            await RelayAsync(client, remote, lifetimeToken, _counters).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException) when (setupCts.IsCancellationRequested)
        {
            Log("SOCKS5 setup timed out.");
        }
        catch (EndOfStreamException)
        {
        }
        catch (IOException ex)
        {
            if (!lifetimeToken.IsCancellationRequested)
            {
                Log($"SOCKS5 I/O error ({DescribeException(ex)}).");
            }
        }
        catch (SocketException ex)
        {
            if (!lifetimeToken.IsCancellationRequested)
            {
                Log($"SOCKS5 socket error ({ex.SocketErrorCode}).");
            }
        }
        catch (ObjectDisposedException ex)
        {
            if (!lifetimeToken.IsCancellationRequested)
            {
                Log($"SOCKS5 connection object was disposed ({DescribeException(ex)}).");
            }
        }
        catch (Exception ex)
        {
            if (!lifetimeToken.IsCancellationRequested)
            {
                Log($"SOCKS5 connection failed ({DescribeException(ex)}).");
            }
        }
        finally
        {
            if (remote is not null)
            {
                try
                {
                    await remote.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log($"SOCKS5 remote connection disposal failed ({DescribeException(ex)}).");
                }
            }
        }
    }

    private static async Task RelayAsync(TcpSocks5Connection client, ISocks5Connection remote, CancellationToken lifetimeToken, Socks5Counters? counters)
    {
        using var abortCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        CancellationToken ct = abortCts.Token;
        byte[] clientBuffer = ArrayPool<byte>.Shared.Rent(PumpBufferSize);
        byte[] remoteBuffer = ArrayPool<byte>.Shared.Rent(PumpBufferSize);
        try
        {
            // bytesUp counts what was read from the local client after the SOCKS5 handshake;
            // bytesDown counts what was successfully written back to that client socket.
            Task clientToRemote = PumpAsync(client, remote, clientBuffer, abortCts, ct, counters, isClientSource: true, isClientDestination: false);
            Task remoteToClient = PumpAsync(remote, client, remoteBuffer, abortCts, ct, counters, isClientSource: false, isClientDestination: true);
            await Task.WhenAll(clientToRemote, remoteToClient).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(clientBuffer, clearArray: true);
            ArrayPool<byte>.Shared.Return(remoteBuffer, clearArray: true);
        }
    }

    private static async Task PumpAsync(
        ISocks5Connection source,
        ISocks5Connection destination,
        byte[] buffer,
        CancellationTokenSource abortCts,
        CancellationToken ct,
        Socks5Counters? counters,
        bool isClientSource,
        bool isClientDestination)
    {
        try
        {
            Memory<byte> readBuffer = buffer.AsMemory(0, PumpBufferSize);
            while (true)
            {
                int read = await source.ReadAsync(readBuffer, ct).ConfigureAwait(false);
                if (read == 0)
                {
                    await destination.CompleteWritesAsync(ct).ConfigureAwait(false);
                    return;
                }

                if (read < 0 || read > PumpBufferSize)
                {
                    throw new IOException("The SOCKS5 connection returned an invalid byte count.");
                }

                if (isClientSource)
                {
                    counters?.AddBytesUp(read);
                }

                await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);

                if (isClientDestination)
                {
                    counters?.AddBytesDown(read);
                }
            }
        }
        catch
        {
            try
            {
                abortCts.Cancel();
            }
            catch (AggregateException)
            {
            }

            throw;
        }
    }

    private static Task RejectReplyAsync(TcpSocks5Connection client, byte replyCode, CancellationToken lifetimeToken)
        => RejectAsync(client, Socks5Protocol.CreateReply(replyCode), lifetimeToken);

    private static async Task RejectAsync(TcpSocks5Connection client, ReadOnlyMemory<byte> response, CancellationToken lifetimeToken)
    {
        using var rejectCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        rejectCts.CancelAfter(RejectionDrainTimeout);
        CancellationToken ct = rejectCts.Token;
        try
        {
            await client.WriteAsync(response, ct).ConfigureAwait(false);
            await client.CompleteWritesAsync(ct).ConfigureAwait(false);

            // Consume any unparsed tail (for example the port after an invalid domain) so closing does not reset the
            // client before it can read the rejection. A client that keeps sending is bounded by the drain deadline.
            var drain = new byte[256];
            while (await client.ReadAsync(drain, ct).ConfigureAwait(false) > 0)
            {
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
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

    private static string DescribeException(Exception exception) => exception switch
    {
        SocketException socketException => $"{nameof(SocketException)}.{socketException.SocketErrorCode}",
        _ => exception.GetType().Name,
    };

    private static bool IsRecoverableAcceptError(SocketError error) => error is
        SocketError.ConnectionReset or
        SocketError.NetworkReset or
        SocketError.OperationAborted or
        SocketError.Interrupted;
}
