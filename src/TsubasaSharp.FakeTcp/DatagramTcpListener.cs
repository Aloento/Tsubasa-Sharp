using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.FakeTcp;

/// <summary>Options for <see cref="DatagramTcpListener"/>.</summary>
public sealed record DatagramTcpListenerOptions
{
    /// <summary>Maximum number of simultaneous peer flows; SYNs from new peers beyond this are dropped.</summary>
    public int MaxPeers { get; init; } = 4096;

    /// <summary>Idle time after which a peer flow is swept from the table.</summary>
    public TimeSpan PeerTtl { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Minimum spacing between lazy sweeps (performed on an arriving SYN).</summary>
    public TimeSpan SweepInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Bound on received payload datagrams awaiting <see cref="DatagramTcpListener.ReceiveAsync"/>; overflow is dropped (newest).</summary>
    public int ReceiveQueueCapacity { get; init; } = 256;

    /// <summary>Clock used for idle-peer TTL and sweep timing.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    internal void Validate()
    {
        if (MaxPeers <= 0)
            throw new ArgumentOutOfRangeException(nameof(MaxPeers), "MaxPeers must be positive");
        if (PeerTtl <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(PeerTtl), "PeerTtl must be positive");
        if (SweepInterval < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(SweepInterval), "SweepInterval cannot be negative");
        if (ReceiveQueueCapacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(ReceiveQueueCapacity), "ReceiveQueueCapacity must be positive");
        if (TimeProvider is null)
            throw new ArgumentNullException(nameof(TimeProvider));
    }
}

/// <summary>
/// Server-side unreliable fake-TCP datagram listener. Each SYN from a new remote IPv4/TCP
/// 4-tuple creates one <see cref="DatagramTcpEndpoint"/> (SYN-ACK reply); established
/// peers exchange independent datagrams with no stream semantics, no data ACKs, no
/// retransmission and no timer of their own. Incoming payloads are delivered to a single
/// bounded receive queue (drop-newest on overflow) without ever blocking the raw receive
/// loop. Idle peers are swept lazily on SYN arrival, closed/reset peers are removed
/// promptly, and the peer table is capped by <see cref="DatagramTcpListenerOptions.MaxPeers"/>.
/// </summary>
public sealed class DatagramTcpListener : IDisposable
{
    private readonly object _gate = new();
    private readonly object _receiveGate = new();
    private readonly Dictionary<Ipv4EndPoint, Peer> _peers = new();
    private readonly Queue<DatagramTcpDatagram> _received;
    private readonly DatagramTcpSendHandler _send;
    private readonly IRawTcpSocket? _rawSocket;
    private readonly ushort _port;
    private readonly int _maxPeers;
    private readonly TimeSpan _peerTtl;
    private readonly TimeSpan _sweepInterval;
    private readonly int _receiveQueueCapacity;
    private readonly TimeProvider _timeProvider;

    private TaskCompletionSource<bool> _signal = NewSignal();
    private long _lastSweepTimestamp;
    private uint _nextInitialSequenceNumber;
    private bool _receiveClosed;
    private int _disposed;
    private Exception? _cleanupError;

    private long _packetsSent;
    private long _packetsReceived;
    private long _datagramsSent;
    private long _datagramsReceived;
    private long _bytesSent;
    private long _bytesReceived;
    private long _handshakeRetransmissions;
    private long _receiveDrops;

    private DatagramTcpListener(
        ushort port,
        uint baseInitialSequenceNumber,
        DatagramTcpListenerOptions options,
        DatagramTcpSendHandler send,
        IRawTcpSocket? rawSocket)
    {
        options.Validate();
        if (port == 0)
            throw new ArgumentOutOfRangeException(nameof(port), "the local TCP port must be non-zero");
        _port = port;
        _maxPeers = options.MaxPeers;
        _peerTtl = options.PeerTtl;
        _sweepInterval = options.SweepInterval;
        _receiveQueueCapacity = options.ReceiveQueueCapacity;
        _timeProvider = options.TimeProvider;
        _send = send;
        _rawSocket = rawSocket;
        _received = new Queue<DatagramTcpDatagram>(Math.Min(options.ReceiveQueueCapacity, 16));
        _lastSweepTimestamp = _timeProvider.GetTimestamp();
        _nextInitialSequenceNumber = baseInitialSequenceNumber;
    }

    /// <summary>Deterministic in-memory seam: no raw socket, caller supplies the transport delegate.</summary>
    internal DatagramTcpListener(
        ushort port,
        uint baseInitialSequenceNumber,
        DatagramTcpListenerOptions options,
        DatagramTcpSendHandler send)
        : this(port, baseInitialSequenceNumber, options, send, rawSocket: null)
    {
    }

    /// <summary>
    /// Opens the raw fake-TCP listener socket (Linux x64/arm64 or Windows x64 raw
    /// transport with the existing scoped RST-suppression rule and WinDivert checksum
    /// repair) and begins accepting SYNs. Bind <paramref name="localAddress"/> only to a
    /// non-wildcard IPv4 address to filter one local address.
    /// </summary>
    public static DatagramTcpListener Bind(
        ushort port,
        uint baseInitialSequenceNumber,
        DatagramTcpListenerOptions? options = null,
        IPAddress? localAddress = null)
    {
        FakeTcpPlatform.EnsureSupported("fake-TCP datagram listeners");
        if (port == 0)
            throw new ArgumentOutOfRangeException(nameof(port), "the local TCP port must be non-zero");
        options ??= new DatagramTcpListenerOptions();
        options.Validate();

        Ipv4Address? destinationFilter = null;
        if (localAddress is not null)
        {
            if (localAddress.AddressFamily != AddressFamily.InterNetwork)
                throw new ArgumentException("fake-TCP listeners only accept IPv4 addresses", nameof(localAddress));
            if (!IPAddress.Any.Equals(localAddress))
                destinationFilter = Ipv4Address.FromIPAddress(localAddress);
        }

        RawTcpSocket socket = RawTcpSocket.Open(port, destinationFilter);
        try
        {
            DatagramTcpListener listener = new(
                port,
                baseInitialSequenceNumber,
                options,
                (packet, destination) => socket.Send(packet, destination),
                socket);
            socket.Start(listener.OnRawPacket, listener.OnTransportClosed);
            return listener;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public ushort Port => _port;

    public int PeerCount
    {
        get
        {
            lock (_gate)
                return _peers.Count;
        }
    }

    public int QueuedDatagrams
    {
        get
        {
            lock (_receiveGate)
                return _received.Count;
        }
    }

    public Exception? ReceiveError => _rawSocket?.ReceiveError;

    public Exception? CleanupError => _rawSocket?.CleanupError ?? Volatile.Read(ref _cleanupError);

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
    /// Sends one datagram to the established peer identified by its remote endpoint.
    /// Wraps the payload as one PSH+ACK segment with no ACK wait, window, queue or
    /// retransmission. Returns false when the peer is unknown or not established (the
    /// upstream "peer not established" / "no such peer" errors), throws for invalid
    /// payload sizes or after disposal, and lets raw send failures propagate.
    /// </summary>
    public bool SendTo(Ipv4EndPoint peer, ReadOnlySpan<byte> datagram)
    {
        if (datagram.Length == 0)
            throw new ArgumentException("a fake-TCP datagram must contain at least one byte", nameof(datagram));
        if (datagram.Length > Ipv4Tcp.MaxPayload)
            throw new ArgumentOutOfRangeException(nameof(datagram), $"a fake-TCP datagram cannot exceed {Ipv4Tcp.MaxPayload} bytes");
        if (Volatile.Read(ref _disposed) != 0)
            throw ListenerClosedException();

        Peer? entry;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw ListenerClosedException();
            if (!_peers.TryGetValue(peer, out entry))
                return false;
        }

        byte[] scratch = DatagramTcpSendScratch.Get(Ipv4Tcp.HeaderOverhead + datagram.Length);
        if (!entry.Endpoint.TrySend(datagram, scratch, out int written))
            return false;
        if (Volatile.Read(ref _disposed) != 0)
            return false;
        _send(scratch.AsSpan(0, written), peer.Address);
        Interlocked.Increment(ref _packetsSent);
        Interlocked.Increment(ref _datagramsSent);
        Interlocked.Add(ref _bytesSent, datagram.Length);
        return true;
    }

    /// <summary>
    /// Receives the next payload datagram with its remote peer, exactly as it arrived
    /// (no ordering, reassembly or deduplication). After disposal an <see cref="IOException"/>
    /// is thrown once the queue is drained.
    /// </summary>
    public async ValueTask<DatagramTcpDatagram> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task signal;
            lock (_receiveGate)
            {
                if (_received.TryDequeue(out DatagramTcpDatagram? datagram))
                    return datagram;
                if (Volatile.Read(ref _disposed) != 0 || _receiveClosed)
                    throw ListenerClosedException();
                signal = _signal.Task;
            }
            await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public bool TryReceive(out DatagramTcpDatagram? datagram)
    {
        lock (_receiveGate)
            return _received.TryDequeue(out datagram);
    }

    /// <summary>
    /// Closes one peer: removes its state and sends it an RST+ACK best effort. Returns
    /// false when the remote endpoint is unknown.
    /// </summary>
    public bool ClosePeer(Ipv4EndPoint peer)
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw ListenerClosedException();
        Peer? entry;
        lock (_gate)
        {
            if (!_peers.TryGetValue(peer, out entry))
                return false;
            _peers.Remove(peer);
        }
        byte[]? reset = entry.Endpoint.Close();
        if (reset is not null)
            SendPacketBestEffort(reset, peer.Address);
        return true;
    }

    /// <summary>Stops the raw listener, closes its socket and wakes pending receives.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        lock (_receiveGate)
        {
            _receiveClosed = true;
            SignalLocked();
        }
        _rawSocket?.Dispose();
        lock (_gate)
            _peers.Clear();
        if (_rawSocket is not null)
            Volatile.Write(ref _cleanupError, _rawSocket.CleanupError);
    }

    internal void OnRawPacket(Ipv4Address sourceAddress, ushort sourcePort, ReadOnlySpan<byte> raw)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        OnPacket(raw);
    }

    internal void OnPacket(ReadOnlySpan<byte> raw)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        if (!Ipv4Tcp.TryParse(raw, out ParsedTcpPacket segment, out _))
            return;
        if (segment.DestinationPort != _port)
            return;
        Interlocked.Increment(ref _packetsReceived);

        Ipv4EndPoint remote = new(segment.SourceAddress, segment.SourcePort);
        bool syn = (segment.Flags & TcpFlags.Syn) != 0;
        bool retransmittedSyn = false;
        Peer peer;
        long now = _timeProvider.GetTimestamp();
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;
            if (!_peers.TryGetValue(remote, out Peer? existing))
            {
                // Only a SYN creates per-peer state; anything else from an unknown peer is ignored.
                if (!syn)
                    return;
                if (_timeProvider.GetElapsedTime(_lastSweepTimestamp, now) > _sweepInterval)
                {
                    SweepLocked(now);
                    _lastSweepTimestamp = now;
                }
                if (_peers.Count >= _maxPeers)
                    return;
                _nextInitialSequenceNumber = unchecked(_nextInitialSequenceNumber + 0x01000000);
                peer = new Peer(new DatagramTcpEndpoint(
                    segment.DestinationAddress,
                    segment.DestinationPort,
                    segment.SourceAddress,
                    segment.SourcePort,
                    _nextInitialSequenceNumber,
                    isServer: true));
                _peers.Add(remote, peer);
            }
            else
            {
                peer = existing;
                retransmittedSyn = syn;
            }
            peer.LastSeenTimestamp = now;
        }

        peer.Endpoint.ProcessParsed(segment, out byte[]? reply, out byte[]? datagram);
        if (reply is not null)
        {
            SendPacketBestEffort(reply, remote.Address);
            if (retransmittedSyn)
                Interlocked.Increment(ref _handshakeRetransmissions);
        }
        if (datagram is not null)
            Enqueue(remote, datagram);
        if (peer.Endpoint.State == DatagramTcpState.Closed)
            RemovePeer(remote, peer);
    }

    internal void OnTransportClosed()
    {
        lock (_receiveGate)
        {
            _receiveClosed = true;
            SignalLocked();
        }
    }

    private void Enqueue(Ipv4EndPoint remote, byte[] payload)
    {
        lock (_receiveGate)
        {
            if (_receiveClosed)
                return;
            if (_received.Count >= _receiveQueueCapacity)
            {
                Interlocked.Increment(ref _receiveDrops);
                return;
            }
            _received.Enqueue(new DatagramTcpDatagram(remote, payload));
            Interlocked.Increment(ref _datagramsReceived);
            Interlocked.Add(ref _bytesReceived, payload.Length);
            SignalLocked();
        }
    }

    private void RemovePeer(Ipv4EndPoint remote, Peer peer)
    {
        lock (_gate)
        {
            if (_peers.TryGetValue(remote, out Peer? current) && ReferenceEquals(current, peer))
                _peers.Remove(remote);
        }
    }

    private void SweepLocked(long now)
    {
        List<Ipv4EndPoint>? expired = null;
        foreach (KeyValuePair<Ipv4EndPoint, Peer> pair in _peers)
        {
            if (_timeProvider.GetElapsedTime(pair.Value.LastSeenTimestamp, now) > _peerTtl)
                (expired ??= new List<Ipv4EndPoint>()).Add(pair.Key);
        }
        if (expired is null)
            return;
        foreach (Ipv4EndPoint key in expired)
            _peers.Remove(key);
    }

    private void SendPacketBestEffort(ReadOnlySpan<byte> packet, Ipv4Address destination)
    {
        try
        {
            _send(packet, destination);
            Interlocked.Increment(ref _packetsSent);
        }
        catch (Exception)
        {
        }
    }

    private Exception ListenerClosedException() => new IOException("fake-TCP datagram listener is closed");

    private static TaskCompletionSource<bool> NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void SignalLocked()
    {
        TaskCompletionSource<bool> previous = _signal;
        _signal = NewSignal();
        previous.TrySetResult(true);
    }

    private sealed class Peer
    {
        public Peer(DatagramTcpEndpoint endpoint)
        {
            Endpoint = endpoint;
        }

        public DatagramTcpEndpoint Endpoint { get; }
        public long LastSeenTimestamp { get; set; }
    }
}
