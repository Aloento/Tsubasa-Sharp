using System.Diagnostics;

namespace TsubasaSharp.FakeTcp;

/// <summary>
/// A client-side fake-TCP wire connection: a connected datagram channel to one
/// server endpoint. The raw socket is a transport only; handshake, sequence/ACK,
/// retransmission, reordering, windows, FIN and RST state all live in
/// <see cref="ReliableTcpEndpoint"/> through <see cref="ReliableTcpChannel"/>.
/// </summary>
public sealed class FakeTcpConnection : IDisposable, IAsyncDisposable
{
    private static readonly TimeSpan RetransmitInterval = TimeSpan.FromMilliseconds(10);

    private readonly ReliableTcpChannel _channel;
    private readonly RawTcpSocket _socket;
    private readonly Ipv4Address _serverAddress;
    private Timer? _timer;
    private int _disposed;
    private Exception? _cleanupError;

    private FakeTcpConnection(ReliableTcpChannel channel, RawTcpSocket socket, Ipv4Address serverAddress)
    {
        _channel = channel;
        _socket = socket;
        _serverAddress = serverAddress;
    }

    public Ipv4EndPoint LocalEndPoint => _channel.LocalEndPoint;
    public Ipv4EndPoint RemoteEndPoint => _channel.RemoteEndPoint;
    public bool IsEstablished => _channel.Established;
    public ReliableTcpState State => _channel.State;
    public bool RemoteClosed => _channel.RemoteClosed;
    public bool LocalClosed => _channel.LocalClosed;
    public bool ClosedByReset => _channel.ClosedByReset;
    public ReliableTcpOptions Options => _channel.Options;
    public ReliableTcpStatistics Statistics => _channel.Statistics;
    public int PendingSendBytes => _channel.PendingSendBytes;
    public int PendingSendSegments => _channel.PendingSendSegments;
    public int QueuedDatagrams => _channel.QueuedDatagrams;
    public Exception? CleanupError => Volatile.Read(ref _cleanupError);

    /// <summary>The fatal raw-socket receive error, if the receive loop stopped unexpectedly.</summary>
    public Exception? ReceiveError => _socket.ReceiveError;

    /// <summary>
    /// Opens a raw socket for localPort and handshakes with server. SYN uses the
    /// reliable endpoint's RTO/backoff state (300 ms initial) with the same sequence
    /// number until the handshake completes, the timeout elapses, an RST refuses the
    /// flow, or cancellation is requested.
    /// </summary>
    public static FakeTcpConnection Dial(
        Ipv4Address localAddress,
        ushort localPort,
        Ipv4EndPoint server,
        uint initialSequenceNumber,
        TimeSpan timeout,
        CancellationToken cancellationToken = default,
        ReliableTcpOptions? options = null)
    {
        FakeTcpPlatform.EnsureSupported("fake-TCP Dial");
        if (localPort == 0)
            throw new ArgumentOutOfRangeException(nameof(localPort), "the local TCP port must be non-zero");
        if (server.Port == 0)
            throw new ArgumentOutOfRangeException(nameof(server), "the server TCP port must be non-zero");
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout), "timeout must be positive");
        cancellationToken.ThrowIfCancellationRequested();

        ReliableTcpOptions effectiveOptions = options ?? FakeTcpDefaults.CreateOptions();
        effectiveOptions.Validate();
        RawTcpSocket? socket = null;
        FakeTcpConnection? connection = null;
        try
        {
            socket = RawTcpSocket.Open(localPort, localAddress);
            RawTcpSocket openedSocket = socket;
            ReliableTcpChannel channel = new(
                localAddress, localPort, server.Address, server.Port,
                initialSequenceNumber, isServer: false, effectiveOptions,
                ReliableTcpClock.GetNow,
                (packet, destination) => openedSocket.Send(packet, destination));
            connection = new FakeTcpConnection(channel, socket, server.Address);
            socket.Start(connection.OnRawPacket, connection.OnTransportClosed);

            channel.Open();
            Stopwatch elapsed = Stopwatch.StartNew();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (elapsed.Elapsed >= timeout)
                    throw HandshakeTimeout(server, timeout);
                if (socket.ReceiveError is not null)
                    throw new IOException("fake-TCP raw receive failed: " + socket.ReceiveError.Message, socket.ReceiveError);
                if (channel.State == ReliableTcpState.Closed)
                    throw new IOException($"fake-TCP handshake to {server} was refused (RST)");
                if (channel.Established)
                    break;

                // No timer yet: this loop supplies time while the initial SYN handshake is in flight.
                channel.Tick();
                if (channel.Established)
                    break;
                if (channel.State == ReliableTcpState.Closed)
                    throw new IOException($"fake-TCP handshake to {server} was refused (RST)");
                Thread.Sleep(5);
            }

            connection.StartTimer();
            return connection;
        }
        catch
        {
            connection?.Dispose();
            socket?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Sends one datagram as a PSH+ACK segment, waiting for bounded send-buffer space
    /// if previous datagrams are still unacknowledged; returns the datagram length.
    /// </summary>
    public int Send(ReadOnlySpan<byte> datagram)
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw ClosedException();
        _channel.Send(datagram);
        return datagram.Length;
    }

    public async ValueTask<int> SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw ClosedException();
        await _channel.SendAsync(datagram, cancellationToken).ConfigureAwait(false);
        return datagram.Length;
    }

    /// <summary>Queues our FIN once and returns true; false if not in a closable state.</summary>
    public bool Close()
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw ClosedException();
        return _channel.Close() is not null;
    }

    /// <summary>Receives one datagram payload, waiting until one is queued or cancellation/the connection ends.</summary>
    public ValueTask<byte[]> ReceiveDatagramAsync(CancellationToken cancellationToken = default) =>
        _channel.ReceiveAsync(cancellationToken);

    /// <summary>Copies one received datagram into buffer (truncating if buffer is smaller) and returns the copied length.</summary>
    public async ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        byte[] datagram = await ReceiveDatagramAsync(cancellationToken).ConfigureAwait(false);
        int count = Math.Min(buffer.Length, datagram.Length);
        datagram.AsSpan(0, count).CopyTo(buffer.Span);
        return count;
    }

    /// <summary>Blocking receive of one datagram into buffer; exceptions signal close.</summary>
    public int Receive(Span<byte> buffer)
    {
        byte[] datagram = ReceiveDatagramAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        int count = Math.Min(buffer.Length, datagram.Length);
        datagram.AsSpan(0, count).CopyTo(buffer);
        return count;
    }

    /// <summary>Aborts with a RST unless the reliable flow already completed gracefully/with RST, then closes the raw socket.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try
        {
            Timer? timer = Interlocked.Exchange(ref _timer, null);
            timer?.Dispose();
            if (_channel.State != ReliableTcpState.Closed)
            {
                byte[]? rst = _channel.Reset();
                if (rst is not null)
                {
                    try { _socket.Send(rst, _serverAddress); } catch (Exception) { }
                }
            }
        }
        finally
        {
            _channel.Abort();
            _socket.Dispose();
            Volatile.Write(ref _cleanupError, _socket.CleanupError);
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    private void StartTimer()
    {
        _timer = new Timer(static state => ((FakeTcpConnection)state!).OnTimer(), this,
            RetransmitInterval, RetransmitInterval);
    }

    private void OnTimer()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        try
        {
            _channel.Tick();
        }
        catch (Exception)
        {
            // A transport/timer callback must not take down the process; the raw socket
            // records its own fatal receive error and the connection stays inspectable.
        }
    }

    private void OnRawPacket(Ipv4Address sourceAddress, ushort sourcePort, ReadOnlySpan<byte> raw)
    {
        if (sourceAddress != _serverAddress || sourcePort != _channel.RemoteEndPoint.Port)
            return;
        _channel.OnPacket(raw);
    }

    private void OnTransportClosed() => _channel.Abort();

    private static TimeoutException HandshakeTimeout(Ipv4EndPoint server, TimeSpan timeout) =>
        new($"fake-TCP handshake to {server} did not complete within {timeout.TotalMilliseconds:0} ms");

    private static IOException ClosedException() => new("fake-TCP connection is closed");
}
