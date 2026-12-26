using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace TsubasaSharp.FakeTcp;

/// <summary>Options for <see cref="DatagramTcpConnection.Dial"/>.</summary>
public sealed record DatagramTcpConnectionOptions
{
    /// <summary>Local IPv4 address to bind. Null resolves it with a UDP route probe (as upstream does).</summary>
    public Ipv4Address? LocalAddress { get; init; }

    /// <summary>Local TCP port; 0 picks an ephemeral port in [0x8000, 0xffff].</summary>
    public ushort LocalPort { get; init; }

    /// <summary>Interval between SYN retransmissions while the handshake is in SynSent.</summary>
    public TimeSpan HandshakeRetryInterval { get; init; } = TimeSpan.FromMilliseconds(300);

    /// <summary>Bound on received payload datagrams awaiting <see cref="DatagramTcpConnection.ReceiveAsync"/>; overflow is dropped (newest).</summary>
    public int ReceiveQueueCapacity { get; init; } = 256;

    /// <summary>Clock and timer source for the handshake retry loop.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    internal Func<ushort, Ipv4Address, IRawTcpSocket>? SocketFactory { get; init; }

    internal void Validate()
    {
        if (HandshakeRetryInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(HandshakeRetryInterval), "HandshakeRetryInterval must be positive");
        if (ReceiveQueueCapacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(ReceiveQueueCapacity), "ReceiveQueueCapacity must be positive");
        if (TimeProvider is null)
            throw new ArgumentNullException(nameof(TimeProvider));
    }
}

/// <summary>
/// Client-side connected unreliable fake-TCP datagram connection mirroring the pinned
/// upstream fake-TCP wire. Dial performs a real SYN / SYN-ACK / ACK handshake (the SYN is
/// retried at a bounded interval until the timeout; nothing is retransmitted afterwards).
/// <see cref="Send"/> wraps each datagram as one PSH+ACK segment up to
/// <see cref="Ipv4Tcp.MaxPayload"/> bytes and returns immediately: there is no send
/// window, no ACK wait, no queue, no retransmission and no reordering of received
/// datagrams. Loss recovery is the responsibility of layers above this wire.
/// </summary>
public sealed class DatagramTcpConnection : IDisposable, IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly object _handshakeGate = new();
    private readonly DatagramTcpEndpoint _endpoint;
    private readonly DatagramTcpSendHandler _send;
    private readonly Action? _release;
    private readonly IRawTcpSocket? _rawSocket;
    private readonly Func<TimeSpan> _clock;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _handshakeRetryInterval;
    private readonly Queue<byte[]> _received;
    private readonly int _receiveQueueCapacity;

    private TaskCompletionSource<bool> _signal = NewSignal();
    private bool _receiveClosed;
    private bool _peerClosed;
    private int _transportClosed;
    private Exception? _transportError;
    private int _disposed;
    private TimeSpan _lastSynSent;

    private long _packetsSent;
    private long _packetsReceived;
    private long _datagramsSent;
    private long _datagramsReceived;
    private long _bytesSent;
    private long _bytesReceived;
    private long _handshakeRetransmissions;
    private long _receiveDrops;

    /// <summary>Deterministic in-memory seam: no raw socket, caller supplies the transport delegate and clock.</summary>
    internal DatagramTcpConnection(
        Ipv4Address localAddress,
        ushort localPort,
        Ipv4Address remoteAddress,
        ushort remotePort,
        uint initialSequenceNumber,
        DatagramTcpSendHandler send,
        Func<TimeSpan>? clock = null,
        int receiveQueueCapacity = 256,
        TimeSpan? handshakeRetryInterval = null)
        : this(
            localAddress,
            localPort,
            remoteAddress,
            remotePort,
            initialSequenceNumber,
            send,
            clock ?? (static () => TimeSpan.Zero),
            TimeProvider.System,
            receiveQueueCapacity,
            handshakeRetryInterval ?? TimeSpan.FromMilliseconds(300),
            release: null,
            rawSocket: null)
    {
    }

    private DatagramTcpConnection(
        Ipv4Address localAddress,
        ushort localPort,
        Ipv4Address remoteAddress,
        ushort remotePort,
        uint initialSequenceNumber,
        DatagramTcpSendHandler send,
        Func<TimeSpan> clock,
        TimeProvider timeProvider,
        int receiveQueueCapacity,
        TimeSpan handshakeRetryInterval,
        Action? release,
        IRawTcpSocket? rawSocket)
    {
        if (localPort == 0)
            throw new ArgumentOutOfRangeException(nameof(localPort), "the local TCP port must be non-zero");
        if (remotePort == 0)
            throw new ArgumentOutOfRangeException(nameof(remotePort), "the remote TCP port must be non-zero");
        if (receiveQueueCapacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(receiveQueueCapacity), "receiveQueueCapacity must be positive");
        if (handshakeRetryInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(handshakeRetryInterval), "handshakeRetryInterval must be positive");
        _endpoint = new DatagramTcpEndpoint(localAddress, localPort, remoteAddress, remotePort, initialSequenceNumber, isServer: false);
        _send = send;
        _clock = clock;
        _timeProvider = timeProvider;
        _receiveQueueCapacity = receiveQueueCapacity;
        _handshakeRetryInterval = handshakeRetryInterval;
        _release = release;
        _rawSocket = rawSocket;
        _received = new Queue<byte[]>(Math.Min(receiveQueueCapacity, 16));
    }

    public Ipv4EndPoint LocalEndPoint => _endpoint.LocalEndPoint;
    public Ipv4EndPoint RemoteEndPoint => _endpoint.RemoteEndPoint;
    public uint InitialSequenceNumber => _endpoint.InitialSequenceNumber;
    public DatagramTcpState State => _endpoint.State;

    /// <summary>The next sequence number this end will emit.</summary>
    public uint SendSequence => _endpoint.SendSequence;

    /// <summary>The highest peer byte end seen (advertised as the ACK field); never a reliability guarantee.</summary>
    public uint ReceiveSequence => _endpoint.ReceiveSequence;

    public bool IsEstablished => _endpoint.Established;
    public bool IsClosed => Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _transportClosed) != 0 || _endpoint.State == DatagramTcpState.Closed;
    public bool ClosedByReset => _endpoint.ClosedByReset;

    /// <summary>True when the peer closed the flow (RST or FIN) rather than local Close.</summary>
    public bool ClosedByPeer
    {
        get
        {
            lock (_gate)
                return _peerClosed;
        }
    }

    public int QueuedDatagrams
    {
        get
        {
            lock (_gate)
                return _received.Count;
        }
    }

    /// <summary>The fatal raw receive error, when the transport reported one.</summary>
    public Exception? ReceiveError => _rawSocket?.ReceiveError ?? Volatile.Read(ref _transportError);

    /// <summary>A socket cleanup error observed while releasing the raw transport.</summary>
    public Exception? CleanupError => _rawSocket?.CleanupError;

    public DatagramTcpStatistics Statistics => new(
        Interlocked.Read(ref _packetsSent),
        Interlocked.Read(ref _packetsReceived),
        Interlocked.Read(ref _datagramsSent),
        Interlocked.Read(ref _datagramsReceived),
        Interlocked.Read(ref _bytesSent),
        Interlocked.Read(ref _bytesReceived),
        Interlocked.Read(ref _handshakeRetransmissions),
        Interlocked.Read(ref _receiveDrops));

    /// <summary>
    /// Opens a connected unreliable fake-TCP datagram flow to <paramref name="server"/>.
    /// Blocks until the three-way handshake completes or <paramref name="timeout"/>
    /// elapses, retransmitting only the SYN. Throws <see cref="TimeoutException"/> when
    /// no handshake completes; local transport failures surface as <see cref="IOException"/>.
    /// </summary>
    public static DatagramTcpConnection Dial(
        Ipv4EndPoint server,
        TimeSpan timeout,
        uint initialSequenceNumber,
        DatagramTcpConnectionOptions? options = null)
    {
        options ??= new DatagramTcpConnectionOptions();
        options.Validate();
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout), "timeout must be positive");
        if (server.Port == 0)
            throw new ArgumentOutOfRangeException(nameof(server), "the server TCP port must be non-zero");

        Func<ushort, Ipv4Address, IRawTcpSocket>? socketFactory = options.SocketFactory;
        if (socketFactory is null)
        {
            FakeTcpPlatform.EnsureSupported("fake-TCP datagram connections");
            socketFactory = static (port, localAddress) => RawTcpSocket.Open(port, localAddress);
        }

        TimeProvider timeProvider = options.TimeProvider;
        long origin = timeProvider.GetTimestamp();
        Func<TimeSpan> clock = () => timeProvider.GetElapsedTime(origin);
        Ipv4Address localAddress = options.LocalAddress ?? ResolveLocalAddress(server);
        ushort localPort = options.LocalPort != 0 ? options.LocalPort : EphemeralPort();
        IRawTcpSocket socket = socketFactory(localPort, localAddress);
        DatagramTcpConnection? connection = null;
        try
        {
            connection = new DatagramTcpConnection(
                localAddress,
                localPort,
                server.Address,
                server.Port,
                initialSequenceNumber,
                (packet, destination) => socket.Send(packet, destination),
                clock,
                timeProvider,
                options.ReceiveQueueCapacity,
                options.HandshakeRetryInterval,
                release: socket.Dispose,
                rawSocket: socket);
            socket.Start(connection.OnRawPacket, connection.OnTransportClosed);
            if (connection.Open() is null)
                throw new InvalidOperationException("fake-TCP datagram connection could not start its handshake");
            connection.WaitForHandshake(timeout);
            return connection;
        }
        catch
        {
            if (connection is not null)
            {
                connection.Dispose();
            }
            else
            {
                try
                {
                    socket.Dispose();
                }
                catch (Exception)
                {
                }
            }
            throw;
        }
    }

    internal byte[]? Open()
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw ClosedException();
        byte[]? syn = _endpoint.Open();
        if (syn is null)
            return null;
        lock (_handshakeGate)
            _lastSynSent = _clock();
        SendPacket(syn, _endpoint.RemoteEndPoint.Address);
        return syn;
    }

    /// <summary>
    /// Handshake-only timer: resends the SYN while the dialer is in SynSent and the retry
    /// interval has elapsed. Once established this returns 0 forever; data segments are
    /// never retransmitted.
    /// </summary>
    internal int Tick()
    {
        if (Volatile.Read(ref _disposed) != 0 || _endpoint.State != DatagramTcpState.SynSent)
            return 0;
        byte[]? syn;
        lock (_handshakeGate)
        {
            if (_endpoint.State != DatagramTcpState.SynSent)
                return 0;
            if (_clock() - _lastSynSent < _handshakeRetryInterval)
                return 0;
            syn = _endpoint.Open();
            if (syn is null)
                return 0;
            _lastSynSent = _clock();
        }
        SendPacket(syn, _endpoint.RemoteEndPoint.Address);
        Interlocked.Increment(ref _handshakeRetransmissions);
        return 1;
    }

    /// <summary>
    /// Sends one datagram as a single PSH+ACK segment (at most
    /// <see cref="Ipv4Tcp.MaxPayload"/> bytes) and advances the sequence number. Never
    /// waits for an ACK, a window or a timer, never queues and never retransmits.
    /// Returns the payload length written. Throws <see cref="IOException"/> after close,
    /// <see cref="InvalidOperationException"/> before the handshake completes, and
    /// <see cref="ArgumentException"/>/<see cref="ArgumentOutOfRangeException"/> for an
    /// empty or oversized datagram. A raw transport failure propagates as-is.
    /// </summary>
    public int Send(ReadOnlySpan<byte> datagram)
    {
        if (datagram.Length == 0)
            throw new ArgumentException("a fake-TCP datagram must contain at least one byte", nameof(datagram));
        if (datagram.Length > Ipv4Tcp.MaxPayload)
            throw new ArgumentOutOfRangeException(nameof(datagram), $"a fake-TCP datagram cannot exceed {Ipv4Tcp.MaxPayload} bytes");
        if (Volatile.Read(ref _disposed) != 0)
            throw ClosedException();

        int required = Ipv4Tcp.HeaderOverhead + datagram.Length;
        byte[] scratch = DatagramTcpSendScratch.Get(required);
        if (!_endpoint.TrySend(datagram, scratch, out int written))
            throw ClosedOrNotEstablishedException();

        if (Volatile.Read(ref _disposed) != 0)
            throw ClosedException();
        _send(scratch.AsSpan(0, written), _endpoint.RemoteEndPoint.Address);
        Interlocked.Increment(ref _packetsSent);
        Interlocked.Increment(ref _datagramsSent);
        Interlocked.Add(ref _bytesSent, datagram.Length);
        return datagram.Length;
    }

    /// <summary>
    /// Receives the next payload datagram exactly as it arrived (no ordering, no
    /// reassembly, no duplicate removal). When the connection has closed, queued
    /// datagrams are drained first and then an <see cref="IOException"/> is thrown.
    /// </summary>
    public async ValueTask<byte[]> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task signal;
            lock (_gate)
            {
                if (_received.TryDequeue(out byte[]? datagram))
                    return datagram;
                if (Volatile.Read(ref _disposed) != 0)
                    throw ClosedException();
                if (_receiveClosed)
                    throw ReceiveClosedExceptionLocked();
                signal = _signal.Task;
            }
            await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public bool TryReceive(out byte[]? datagram)
    {
        lock (_gate)
            return _received.TryDequeue(out datagram);
    }

    /// <summary>
    /// Closes locally: marks the flow Closed, sends RST+ACK best effort, releases the
    /// raw socket (and its scoped RST-suppression rule) and wakes receivers.
    /// </summary>
    public void Close()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        byte[]? reset = null;
        try
        {
            reset = _endpoint.Close();
        }
        catch (Exception)
        {
        }
        if (reset is not null)
            SendPacketBestEffort(reset, _endpoint.RemoteEndPoint.Address);
        lock (_gate)
        {
            _receiveClosed = true;
            SignalLocked();
        }
        try
        {
            _release?.Invoke();
        }
        catch (Exception)
        {
        }
    }

    public void Dispose() => Close();

    public ValueTask DisposeAsync()
    {
        Close();
        return default;
    }

    internal void OnRawPacket(Ipv4Address sourceAddress, ushort sourcePort, ReadOnlySpan<byte> raw)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        Ipv4EndPoint remote = _endpoint.RemoteEndPoint;
        if (sourceAddress != remote.Address || sourcePort != remote.Port)
            return;
        OnPacket(raw);
    }

    internal void OnPacket(ReadOnlySpan<byte> raw)
    {
        if (!Ipv4Tcp.TryParse(raw, out ParsedTcpPacket segment, out _))
            return;
        ProcessPacket(segment);
    }

    private void ProcessPacket(in ParsedTcpPacket segment)
    {
        Ipv4EndPoint local = _endpoint.LocalEndPoint;
        Ipv4EndPoint remote = _endpoint.RemoteEndPoint;
        if (segment.DestinationAddress != local.Address || segment.SourceAddress != remote.Address ||
            segment.DestinationPort != local.Port || segment.SourcePort != remote.Port)
            return;
        Interlocked.Increment(ref _packetsReceived);
        DatagramTcpState before = _endpoint.State;
        _endpoint.ProcessParsed(segment, out byte[]? reply, out byte[]? datagram);
        DatagramTcpState after = _endpoint.State;
        if (reply is not null)
            SendPacketBestEffort(reply, remote.Address);
        if (datagram is not null)
            EnqueueReceived(datagram);
        if (after == before)
            return;
        if (after == DatagramTcpState.Closed)
        {
            lock (_gate)
            {
                if (!_receiveClosed)
                {
                    _receiveClosed = true;
                    if (Volatile.Read(ref _disposed) == 0)
                        _peerClosed = true;
                }
                SignalLocked();
            }
        }
        else
        {
            lock (_gate)
                SignalLocked();
        }
    }

    private void EnqueueReceived(byte[] datagram)
    {
        lock (_gate)
        {
            if (_receiveClosed || Volatile.Read(ref _disposed) != 0)
                return;
            if (_received.Count >= _receiveQueueCapacity)
            {
                Interlocked.Increment(ref _receiveDrops);
                return;
            }
            _received.Enqueue(datagram);
            Interlocked.Increment(ref _datagramsReceived);
            Interlocked.Add(ref _bytesReceived, datagram.Length);
            SignalLocked();
        }
    }

    internal void OnTransportClosed()
    {
        lock (_gate)
        {
            _transportClosed = 1;
            _receiveClosed = true;
            _transportError ??= _rawSocket?.ReceiveError;
            SignalLocked();
        }
    }

    private void SendPacket(ReadOnlySpan<byte> packet, Ipv4Address destination)
    {
        _send(packet, destination);
        Interlocked.Increment(ref _packetsSent);
    }

    private void SendPacketBestEffort(ReadOnlySpan<byte> packet, Ipv4Address destination)
    {
        try
        {
            SendPacket(packet, destination);
        }
        catch (Exception)
        {
        }
    }

    private void WaitForHandshake(TimeSpan timeout)
    {
        TimeProvider timeProvider = _timeProvider;
        long start = timeProvider.GetTimestamp();
        while (true)
        {
            if (_endpoint.State == DatagramTcpState.Established)
                return;
            if (Volatile.Read(ref _disposed) != 0)
                throw ClosedException();
            if (Volatile.Read(ref _transportClosed) != 0)
                throw TransportClosedException();
            if (_endpoint.State == DatagramTcpState.Closed)
                throw new IOException($"fake-TCP handshake to {_endpoint.RemoteEndPoint} was reset by the peer");
            TimeSpan elapsed = timeProvider.GetElapsedTime(start);
            if (elapsed >= timeout)
                throw new TimeoutException($"fake-TCP handshake to {_endpoint.RemoteEndPoint} timed out after {timeout.TotalMilliseconds:0.###} ms");

            TimeSpan now = _clock();
            TimeSpan due;
            lock (_handshakeGate)
                due = _lastSynSent + _handshakeRetryInterval - now;
            if (due <= TimeSpan.Zero)
            {
                Tick();
                continue;
            }

            TimeSpan remaining = timeout - elapsed;
            TimeSpan wait = due < remaining ? due : remaining;
            Task signal;
            lock (_gate)
                signal = _signal.Task;
            using CancellationTokenSource delayCancellation = new();
            Task delay = Task.Delay(wait, timeProvider, delayCancellation.Token);
            _ = Task.WhenAny(signal, delay).GetAwaiter().GetResult();
            delayCancellation.Cancel();
        }
    }

    private Exception ClosedException() => new IOException("fake-TCP datagram connection is closed");

    private Exception TransportClosedException()
    {
        Exception? error = _rawSocket?.ReceiveError ?? Volatile.Read(ref _transportError);
        return error is null
            ? new IOException("fake-TCP datagram connection transport closed")
            : new IOException($"fake-TCP datagram connection transport failed: {error.Message}", error);
    }

    private Exception ReceiveClosedExceptionLocked()
    {
        Exception? error = _rawSocket?.ReceiveError ?? _transportError;
        if (error is not null)
            return new IOException($"fake-TCP datagram connection transport failed: {error.Message}", error);
        if (_transportClosed != 0)
            return new IOException("fake-TCP datagram connection transport closed");
        if (_peerClosed)
        {
            return _endpoint.ClosedByReset
                ? new IOException("fake-TCP datagram connection was reset by the peer")
                : new IOException("fake-TCP datagram connection was closed by the peer");
        }
        return ClosedException();
    }

    private Exception ClosedOrNotEstablishedException() =>
        _endpoint.State == DatagramTcpState.Closed
            ? ClosedException()
            : new InvalidOperationException("fake-TCP datagram connection is not established");

    private static TaskCompletionSource<bool> NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void SignalLocked()
    {
        TaskCompletionSource<bool> previous = _signal;
        _signal = NewSignal();
        previous.TrySetResult(true);
    }

    private static Ipv4Address ResolveLocalAddress(Ipv4EndPoint server)
    {
        using Socket probe = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            probe.Connect(server.ToIPEndPoint());
            if (probe.LocalEndPoint is IPEndPoint local && local.AddressFamily == AddressFamily.InterNetwork)
                return Ipv4Address.FromIPAddress(local.Address);
        }
        catch (SocketException exception)
        {
            throw new IOException($"fake-TCP could not resolve the local address for {server}: {exception.Message}", exception);
        }
        throw new IOException($"fake-TCP could not resolve the local address for {server}");
    }

    private static ushort EphemeralPort() => (ushort)RandomNumberGenerator.GetInt32(0x8000, 0x10000);
}
