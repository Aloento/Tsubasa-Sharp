using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace TsubasaSharp.FakeTcp;

/// <summary>Options for <see cref="DatagramTcpConnection.Dial"/>.</summary>
public sealed record DatagramTcpConnectionOptions
{
    /// <summary>Local IPv4 address to bind. Null resolves it with a UDP route probe (as upstream does).</summary>
    public Ipv4Address? LocalAddress { get; init; }

    /// <summary>
    /// Local IP address to bind for an IPv6 dial. Null resolves it with an IPv6 UDP route
    /// probe. An IPv4 <see cref="IPAddress"/> is accepted for an IPv4 dial; do not combine
    /// it with <see cref="LocalAddress"/>.
    /// </summary>
    public IPAddress? LocalIPAddress { get; init; }

    /// <summary>Local TCP port; 0 picks an ephemeral port in [0x8000, 0xffff].</summary>
    public ushort LocalPort { get; init; }

    /// <summary>Interval between SYN retransmissions while the handshake is in SynSent.</summary>
    public TimeSpan HandshakeRetryInterval { get; init; } = TimeSpan.FromMilliseconds(300);

    /// <summary>Bound on received payload datagrams awaiting <see cref="DatagramTcpConnection.ReceiveAsync"/>; overflow is dropped (newest).</summary>
    public int ReceiveQueueCapacity { get; init; } = 256;

    /// <summary>Clock and timer source for the handshake retry loop.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    internal Func<ushort, Ipv4Address, IRawTcpSocket>? SocketFactory { get; init; }

    internal Func<ushort, Ipv6Address, IRawTcpSocket6>? SocketFactory6 { get; init; }

    internal void Validate()
    {
        if (LocalAddress is not null && LocalIPAddress is not null)
            throw new ArgumentException("specify either LocalAddress or LocalIPAddress, not both");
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
/// <see cref="Send"/> wraps each datagram as one PSH+ACK segment up to the family's
/// maximum payload (65475 bytes for IPv6, 65515 for IPv4) and returns immediately: there
/// is no send window, no ACK wait, no queue, no retransmission and no reordering of
/// received datagrams. Loss recovery is the responsibility of layers above this wire.
/// </summary>
public sealed class DatagramTcpConnection : IDisposable, IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly object _handshakeGate = new();
    private readonly DatagramTcpEndpoint _endpoint;
    private readonly TcpPacketSendHandler _send;
    private readonly Action? _release;
    private readonly IRawTcpSocket? _rawSocket;
    private readonly IRawTcpSocket6? _rawSocket6;
    private readonly bool _isIpv6;
    private readonly Func<TimeSpan> _clock;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _handshakeRetryInterval;
    private readonly Queue<DatagramTcpFrame> _received;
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

    /// <summary>Deterministic in-memory IPv4 seam: no raw socket, caller supplies the transport delegate and clock.</summary>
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
            TcpAddress.From(localAddress),
            TcpAddress.From(remoteAddress),
            localPort,
            remotePort,
            initialSequenceNumber,
            WrapIpv4(send),
            clock ?? (static () => TimeSpan.Zero),
            TimeProvider.System,
            receiveQueueCapacity,
            handshakeRetryInterval ?? TimeSpan.FromMilliseconds(300),
            release: null,
            rawSocket: null,
            rawSocket6: null)
    {
    }

    /// <summary>Deterministic in-memory IPv6 seam: no raw socket, caller supplies the transport delegate and clock.</summary>
    internal DatagramTcpConnection(
        Ipv6Address localAddress,
        ushort localPort,
        Ipv6Address remoteAddress,
        ushort remotePort,
        uint initialSequenceNumber,
        DatagramTcpSendHandler6 send,
        Func<TimeSpan>? clock = null,
        int receiveQueueCapacity = 256,
        TimeSpan? handshakeRetryInterval = null)
        : this(
            TcpAddress.From(localAddress),
            TcpAddress.From(remoteAddress),
            localPort,
            remotePort,
            initialSequenceNumber,
            WrapIpv6(send),
            clock ?? (static () => TimeSpan.Zero),
            TimeProvider.System,
            receiveQueueCapacity,
            handshakeRetryInterval ?? TimeSpan.FromMilliseconds(300),
            release: null,
            rawSocket: null,
            rawSocket6: null)
    {
    }

    private static TcpPacketSendHandler WrapIpv4(DatagramTcpSendHandler send)
    {
        ArgumentNullException.ThrowIfNull(send);
        return (packet, destination) => send(packet, destination.AsIpv4);
    }

    private static TcpPacketSendHandler WrapIpv6(DatagramTcpSendHandler6 send)
    {
        ArgumentNullException.ThrowIfNull(send);
        return (packet, destination) => send(packet, destination.AsIpv6);
    }

    private DatagramTcpConnection(
        TcpAddress localAddress,
        TcpAddress remoteAddress,
        ushort localPort,
        ushort remotePort,
        uint initialSequenceNumber,
        TcpPacketSendHandler send,
        Func<TimeSpan> clock,
        TimeProvider timeProvider,
        int receiveQueueCapacity,
        TimeSpan handshakeRetryInterval,
        Action? release,
        IRawTcpSocket? rawSocket,
        IRawTcpSocket6? rawSocket6)
    {
        if (localPort == 0)
            throw new ArgumentOutOfRangeException(nameof(localPort), "the local TCP port must be non-zero");
        if (remotePort == 0)
            throw new ArgumentOutOfRangeException(nameof(remotePort), "the remote TCP port must be non-zero");
        if (receiveQueueCapacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(receiveQueueCapacity), "receiveQueueCapacity must be positive");
        if (handshakeRetryInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(handshakeRetryInterval), "handshakeRetryInterval must be positive");
        if (localAddress.AddressFamily != remoteAddress.AddressFamily)
            throw new ArgumentException("the local and remote fake-TCP endpoints must use the same address family");
        ArgumentNullException.ThrowIfNull(send);
        _endpoint = localAddress.IsIpv6
            ? new DatagramTcpEndpoint(localAddress.AsIpv6, localPort, remoteAddress.AsIpv6, remotePort, initialSequenceNumber, isServer: false)
            : new DatagramTcpEndpoint(localAddress.AsIpv4, localPort, remoteAddress.AsIpv4, remotePort, initialSequenceNumber, isServer: false);
        _send = send;
        _clock = clock;
        _timeProvider = timeProvider;
        _receiveQueueCapacity = receiveQueueCapacity;
        _handshakeRetryInterval = handshakeRetryInterval;
        _release = release;
        _rawSocket = rawSocket;
        _rawSocket6 = rawSocket6;
        _isIpv6 = localAddress.IsIpv6;
        _received = new Queue<DatagramTcpFrame>(Math.Min(receiveQueueCapacity, 16));
    }

    public Ipv4EndPoint LocalEndPoint => _endpoint.LocalEndPoint;
    public Ipv4EndPoint RemoteEndPoint => _endpoint.RemoteEndPoint;
    public Ipv6EndPoint LocalIpv6EndPoint => _endpoint.LocalIpv6EndPoint;
    public Ipv6EndPoint RemoteIpv6EndPoint => _endpoint.RemoteIpv6EndPoint;
    public IPEndPoint LocalIPEndPoint => _endpoint.LocalIPEndPoint;
    public IPEndPoint RemoteIPEndPoint => _endpoint.RemoteIPEndPoint;
    public AddressFamily AddressFamily => _endpoint.AddressFamily;
    public uint InitialSequenceNumber => _endpoint.InitialSequenceNumber;
    public DatagramTcpState State => _endpoint.State;

    /// <summary>
    /// Whether the established peer negotiated Cap312. Set this after the session
    /// handshake; it defaults to false. A complete TLS application-data record sent
    /// with <c>lastInRun: false</c> omits PSH only while this is true.
    /// </summary>
    public bool UsesCap312
    {
        get => _endpoint.UsesCap312;
        set => _endpoint.UsesCap312 = value;
    }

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
    public Exception? ReceiveError => _rawSocket?.ReceiveError ?? _rawSocket6?.ReceiveError ?? Volatile.Read(ref _transportError);

    /// <summary>A socket cleanup error observed while releasing the raw transport.</summary>
    public Exception? CleanupError => _rawSocket?.CleanupError ?? _rawSocket6?.CleanupError;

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
        Ipv4Address? configuredLocal = options.LocalAddress;
        if (configuredLocal is null && options.LocalIPAddress is { } configuredIp)
        {
            if (configuredIp.AddressFamily != AddressFamily.InterNetwork)
                throw new ArgumentException("LocalIPAddress must be IPv4 when dialing an IPv4 endpoint", nameof(options));
            configuredLocal = Ipv4Address.FromIPAddress(configuredIp);
        }
        Ipv4Address localAddress = configuredLocal ?? ResolveLocalAddress(server);
        ushort localPort = options.LocalPort != 0 ? options.LocalPort : EphemeralPort();
        IRawTcpSocket socket = socketFactory(localPort, localAddress);
        DatagramTcpConnection? connection = null;
        try
        {
            connection = new DatagramTcpConnection(
                TcpAddress.From(localAddress),
                TcpAddress.From(server.Address),
                localPort,
                server.Port,
                initialSequenceNumber,
                (packet, destination) => socket.Send(packet, destination.AsIpv4),
                clock,
                timeProvider,
                options.ReceiveQueueCapacity,
                options.HandshakeRetryInterval,
                release: socket.Dispose,
                rawSocket: socket,
                rawSocket6: null);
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


    /// <summary>
    /// Opens a connected unreliable fake-TCP IPv6 datagram flow to <paramref name="server"/>.
    /// Blocks until the three-way handshake completes or <paramref name="timeout"/> elapses,
    /// retransmitting only the SYN. Throws <see cref="TimeoutException"/> when no handshake
    /// completes; local transport failures surface as <see cref="IOException"/>. The local
    /// address is <see cref="DatagramTcpConnectionOptions.LocalIPAddress"/> or an IPv6 UDP
    /// route probe; IPv4-mapped addresses are rejected.
    /// </summary>
    public static DatagramTcpConnection Dial(
        Ipv6EndPoint server,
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
        if (options.LocalAddress is not null)
            throw new ArgumentException("LocalAddress is IPv4-only; set LocalIPAddress for an IPv6 dial", nameof(options));
        if (server.Address.IsIPv4MappedToIPv6)
            throw new ArgumentException("IPv4-mapped IPv6 destinations are not supported; dial the IPv4 endpoint instead", nameof(server));

        Func<ushort, Ipv6Address, IRawTcpSocket6>? socketFactory = options.SocketFactory6;
        if (socketFactory is null)
        {
            FakeTcpPlatform.EnsureSupported(AddressFamily.InterNetworkV6, "fake-TCP IPv6 datagram connections");
            socketFactory = static (port, localAddress) => RawTcpSocket6.Open(port, localAddress);
        }

        TimeProvider timeProvider = options.TimeProvider;
        long origin = timeProvider.GetTimestamp();
        Func<TimeSpan> clock = () => timeProvider.GetElapsedTime(origin);
        Ipv6Address localAddress;
        if (options.LocalIPAddress is { } configuredIp)
        {
            if (configuredIp.AddressFamily != AddressFamily.InterNetworkV6)
                throw new ArgumentException("LocalIPAddress must be IPv6 when dialing an IPv6 endpoint", nameof(options));
            localAddress = Ipv6Address.FromIPAddress(configuredIp);
            if (localAddress.IsIPv4MappedToIPv6)
                throw new ArgumentException("IPv4-mapped IPv6 local addresses are not supported", nameof(options));
        }
        else
        {
            localAddress = ResolveLocalAddress6(server);
        }
        ushort localPort = options.LocalPort != 0 ? options.LocalPort : EphemeralPort();
        IRawTcpSocket6 socket = socketFactory(localPort, localAddress);
        DatagramTcpConnection? connection = null;
        try
        {
            connection = new DatagramTcpConnection(
                TcpAddress.From(localAddress),
                TcpAddress.From(server.Address),
                localPort,
                server.Port,
                initialSequenceNumber,
                (packet, destination) => socket.Send(packet, destination.AsIpv6),
                clock,
                timeProvider,
                options.ReceiveQueueCapacity,
                options.HandshakeRetryInterval,
                release: socket.Dispose,
                rawSocket: null,
                rawSocket6: socket);
            socket.Start(connection.OnRawPacket6, connection.OnTransportClosed);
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
        SendPacket(syn, _endpoint.RemoteAddress);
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
        SendPacket(syn, _endpoint.RemoteAddress);
        Interlocked.Increment(ref _handshakeRetransmissions);
        return 1;
    }

    /// <summary>
    /// Sends one datagram as the final segment of its push run (at most the family's maximum
    /// payload: <see cref="Ipv6Tcp.MaxPayload"/> for IPv6, <see cref="Ipv4Tcp.MaxPayload"/> for
    /// IPv4) and advances the sequence number. Never
    /// waits for an ACK, a window or a timer, never queues and never retransmits.
    /// Returns the payload length written. Throws <see cref="IOException"/> after close,
    /// <see cref="InvalidOperationException"/> before the handshake completes, and
    /// <see cref="ArgumentException"/>/<see cref="ArgumentOutOfRangeException"/> for an
    /// empty or oversized datagram. A raw transport failure propagates as-is.
    /// </summary>
    public int Send(ReadOnlySpan<byte> datagram) => Send(datagram, lastInRun: true);

    /// <summary>
    /// Sends one datagram and advances the sequence number. With <see cref="UsesCap312"/>
    /// set, a non-final complete TLS application-data record is sent ACK-only so adjacent
    /// records form one PSH-delimited push run; other data and every final segment retain
    /// PSH+ACK. Nothing is acknowledged, queued or retransmitted. The return value is the
    /// payload length written; the exception contract matches <see cref="Send(ReadOnlySpan{byte})"/>.
    /// </summary>
    public int Send(ReadOnlySpan<byte> datagram, bool lastInRun)
    {
        if (datagram.Length == 0)
            throw new ArgumentException("a fake-TCP datagram must contain at least one byte", nameof(datagram));
        int maxPayload = _isIpv6 ? Ipv6Tcp.MaxPayload : Ipv4Tcp.MaxPayload;
        if (datagram.Length > maxPayload)
            throw new ArgumentOutOfRangeException(nameof(datagram), $"a fake-TCP datagram cannot exceed {maxPayload} bytes");
        if (Volatile.Read(ref _disposed) != 0)
            throw ClosedException();

        int required = (_isIpv6 ? Ipv6Tcp.HeaderOverhead : Ipv4Tcp.HeaderOverhead) + datagram.Length;
        byte[] scratch = DatagramTcpSendScratch.Get(required);
        if (!_endpoint.TrySend(datagram, lastInRun, scratch, out int written))
            throw ClosedOrNotEstablishedException();

        if (Volatile.Read(ref _disposed) != 0)
            throw ClosedException();
        _send(scratch.AsSpan(0, written), _endpoint.RemoteAddress);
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
                if (_received.TryDequeue(out DatagramTcpFrame? frame))
                    return frame.Payload;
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
        {
            if (_received.TryDequeue(out DatagramTcpFrame? frame))
            {
                datagram = frame.Payload;
                return true;
            }
            datagram = null;
            return false;
        }
    }

    /// <summary>Receives the next frame, including the PSH bit needed to delimit Cap312 push runs.</summary>
    public async ValueTask<DatagramTcpFrame> ReceiveFrameAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task signal;
            lock (_gate)
            {
                if (_received.TryDequeue(out DatagramTcpFrame? frame))
                    return frame;
                if (Volatile.Read(ref _disposed) != 0)
                    throw ClosedException();
                if (_receiveClosed)
                    throw ReceiveClosedExceptionLocked();
                signal = _signal.Task;
            }
            await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public bool TryReceiveFrame(out DatagramTcpFrame? frame)
    {
        lock (_gate)
            return _received.TryDequeue(out frame);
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
            SendPacketBestEffort(reset, _endpoint.RemoteAddress);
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
        if (_isIpv6 || sourceAddress != _endpoint.RemoteAddress.AsIpv4 || sourcePort != _endpoint.RemotePort)
            return;
        OnPacket(raw);
    }

    internal void OnRawPacket6(Ipv6Address sourceAddress, ushort sourcePort, ReadOnlySpan<byte> raw)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        if (!_isIpv6 || sourceAddress != _endpoint.RemoteAddress.AsIpv6 || sourcePort != _endpoint.RemotePort)
            return;
        OnPacket(raw);
    }

    internal void OnPacket(ReadOnlySpan<byte> raw)
    {
        if (!TcpPacketCodec.TryParse(raw, out ParsedTcpSegment segment, out _))
            return;
        ProcessPacket(segment);
    }

    private void ProcessPacket(in ParsedTcpSegment segment)
    {
        TcpAddress local = _endpoint.LocalAddress;
        TcpAddress remote = _endpoint.RemoteAddress;
        if (segment.DestinationAddress != local || segment.SourceAddress != remote ||
            segment.DestinationPort != _endpoint.LocalPort || segment.SourcePort != _endpoint.RemotePort)
            return;
        Interlocked.Increment(ref _packetsReceived);
        DatagramTcpState before = _endpoint.State;
        _endpoint.ProcessParsed(segment, out byte[]? reply, out byte[]? datagram);
        DatagramTcpState after = _endpoint.State;
        if (reply is not null)
            SendPacketBestEffort(reply, remote);
        if (datagram is not null)
            EnqueueReceived(datagram, (segment.Flags & TcpFlags.Psh) != 0);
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

    private void EnqueueReceived(byte[] datagram, bool push)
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
            _received.Enqueue(new DatagramTcpFrame(datagram, push));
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
            _transportError ??= _rawSocket?.ReceiveError ?? _rawSocket6?.ReceiveError;
            SignalLocked();
        }
    }

    private void SendPacket(ReadOnlySpan<byte> packet, TcpAddress destination)
    {
        _send(packet, destination);
        Interlocked.Increment(ref _packetsSent);
    }

    private void SendPacketBestEffort(ReadOnlySpan<byte> packet, TcpAddress destination)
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
                throw new IOException($"fake-TCP handshake to {_endpoint.RemoteIPEndPoint} was reset by the peer");
            TimeSpan elapsed = timeProvider.GetElapsedTime(start);
            if (elapsed >= timeout)
                throw new TimeoutException($"fake-TCP handshake to {_endpoint.RemoteIPEndPoint} timed out after {timeout.TotalMilliseconds:0.###} ms");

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
        Exception? error = _rawSocket?.ReceiveError ?? _rawSocket6?.ReceiveError ?? Volatile.Read(ref _transportError);
        return error is null
            ? new IOException("fake-TCP datagram connection transport closed")
            : new IOException($"fake-TCP datagram connection transport failed: {error.Message}", error);
    }

    private Exception ReceiveClosedExceptionLocked()
    {
        Exception? error = _rawSocket?.ReceiveError ?? _rawSocket6?.ReceiveError ?? _transportError;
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

    private static Ipv6Address ResolveLocalAddress6(Ipv6EndPoint server)
    {
        using Socket probe = new(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            probe.Connect(server.ToIPEndPoint());
            if (probe.LocalEndPoint is IPEndPoint local && local.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (local.Address.ScopeId != 0)
                    throw new IOException($"fake-TCP resolved a scoped local IPv6 address for {server}; specify a scope-free LocalIPAddress");
                return Ipv6Address.FromIPAddress(local.Address);
            }
        }
        catch (SocketException exception)
        {
            throw new IOException($"fake-TCP could not resolve the local IPv6 address for {server}: {exception.Message}", exception);
        }
        throw new IOException($"fake-TCP could not resolve the local IPv6 address for {server}");
    }

    private static ushort EphemeralPort() => (ushort)RandomNumberGenerator.GetInt32(0x8000, 0x10000);
}
