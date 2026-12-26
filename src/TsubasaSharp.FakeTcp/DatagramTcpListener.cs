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

    /// <summary>
    /// Optional SYN admission gate. When set, only new flows whose initial sequence
    /// number the gate admits become peers; existing peers bypass the gate. A null gate
    /// keeps the original behavior of accepting every valid SYN.
    /// </summary>
    public FakeTcpSynGate? SynGate { get; init; }

    /// <summary>
    /// Optional receiver for packets belonging to a flow refused by <see cref="SynGate"/>.
    /// The callback is given a copy of each IP/TCP packet after a SYN is refused and for
    /// later packets from the same remote endpoint, allowing a site TCP stack to answer
    /// unauthenticated probes. There is no callback when it is null.
    /// </summary>
    public Action<byte[]>? UnadmittedPacket { get; init; }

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
/// Server-side unreliable fake-TCP datagram listener. Each SYN from a new remote IPv4 or
/// IPv6 TCP 4-tuple creates one <see cref="DatagramTcpEndpoint"/> (SYN-ACK reply); established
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
    private readonly Dictionary<TcpFlowEndPoint, Peer> _peers = new();
    private readonly Dictionary<TcpFlowEndPoint, long> _strangers = new();
    private readonly Queue<DatagramTcpDatagram> _received;
    private readonly TcpPacketSendHandler _send;
    private readonly IRawTcpSocket? _rawSocket;
    private readonly IRawTcpSocket6? _rawSocket6;
    private readonly AddressFamily _family;
    private readonly ushort _port;
    private readonly int _maxPeers;
    private readonly TimeSpan _peerTtl;
    private readonly TimeSpan _sweepInterval;
    private readonly int _receiveQueueCapacity;
    private readonly TimeProvider _timeProvider;
    private readonly FakeTcpSynGate? _synGate;
    private readonly Action<byte[]>? _unadmittedPacket;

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
        TcpPacketSendHandler send,
        AddressFamily family,
        IRawTcpSocket? rawSocket,
        IRawTcpSocket6? rawSocket6)
    {
        options.Validate();
        if (port == 0)
            throw new ArgumentOutOfRangeException(nameof(port), "the local TCP port must be non-zero");
        ArgumentNullException.ThrowIfNull(send);
        _port = port;
        _maxPeers = options.MaxPeers;
        _peerTtl = options.PeerTtl;
        _sweepInterval = options.SweepInterval;
        _receiveQueueCapacity = options.ReceiveQueueCapacity;
        _timeProvider = options.TimeProvider;
        _synGate = options.SynGate;
        _unadmittedPacket = options.UnadmittedPacket;
        _send = send;
        _family = family;
        _rawSocket = rawSocket;
        _rawSocket6 = rawSocket6;
        _received = new Queue<DatagramTcpDatagram>(Math.Min(options.ReceiveQueueCapacity, 16));
        _lastSweepTimestamp = _timeProvider.GetTimestamp();
        _nextInitialSequenceNumber = baseInitialSequenceNumber;
    }

    /// <summary>Deterministic in-memory IPv4 seam: no raw socket, caller supplies the transport delegate.</summary>
    internal DatagramTcpListener(
        ushort port,
        uint baseInitialSequenceNumber,
        DatagramTcpListenerOptions options,
        DatagramTcpSendHandler send)
        : this(
            port,
            baseInitialSequenceNumber,
            options,
            (packet, destination) => send(packet, destination.AsIpv4),
            AddressFamily.InterNetwork,
            rawSocket: null,
            rawSocket6: null)
    {
    }

    /// <summary>Deterministic in-memory IPv6 seam: no raw socket, caller supplies the transport delegate.</summary>
    internal static DatagramTcpListener CreateIpv6(
        ushort port,
        uint baseInitialSequenceNumber,
        DatagramTcpListenerOptions options,
        DatagramTcpSendHandler6 send)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(send);
        return new DatagramTcpListener(
            port,
            baseInitialSequenceNumber,
            options,
            (packet, destination) => send(packet, destination.AsIpv6),
            AddressFamily.InterNetworkV6,
            rawSocket: null,
            rawSocket6: null);
    }

    /// <summary>
    /// Opens the raw fake-TCP listener socket (Linux x64/arm64 or Windows x64 raw
    /// transport with the existing scoped RST-suppression rule and WinDivert checksum
    /// repair) and begins accepting SYNs. The address family follows
    /// <paramref name="localAddress"/>; null or <see cref="IPAddress.Any"/> selects IPv4,
    /// <see cref="IPAddress.IPv6Any"/> selects IPv6, and any other address filters one
    /// local address. IPv4-mapped IPv6 addresses are rejected.
    /// </summary>
    public static DatagramTcpListener Bind(
        ushort port,
        uint baseInitialSequenceNumber,
        DatagramTcpListenerOptions? options = null,
        IPAddress? localAddress = null)
    {
        AddressFamily family = localAddress?.AddressFamily == AddressFamily.InterNetworkV6
            ? AddressFamily.InterNetworkV6
            : AddressFamily.InterNetwork;
        FakeTcpPlatform.EnsureSupported(family, family == AddressFamily.InterNetworkV6
            ? "fake-TCP IPv6 datagram listeners"
            : "fake-TCP datagram listeners");
        if (port == 0)
            throw new ArgumentOutOfRangeException(nameof(port), "the local TCP port must be non-zero");
        options ??= new DatagramTcpListenerOptions();
        options.Validate();

        if (family == AddressFamily.InterNetwork)
        {
            Ipv4Address? destinationFilter = null;
            if (localAddress is not null)
            {
                if (localAddress.AddressFamily != AddressFamily.InterNetwork)
                    throw new ArgumentException("fake-TCP listeners only accept IPv4 or IPv6 addresses", nameof(localAddress));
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
                    (packet, destination) => socket.Send(packet, destination.AsIpv4),
                    AddressFamily.InterNetwork,
                    socket,
                    rawSocket6: null);
                socket.Start(listener.OnRawPacket, listener.OnTransportClosed);
                return listener;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        else
        {
            Ipv6Address? destinationFilter = null;
            if (localAddress is not null)
            {
                if (localAddress.AddressFamily != AddressFamily.InterNetworkV6)
                    throw new ArgumentException("fake-TCP listeners only accept IPv4 or IPv6 addresses", nameof(localAddress));
                Ipv6Address parsed = Ipv6Address.FromIPAddress(localAddress);
                if (parsed.IsIPv4MappedToIPv6)
                    throw new ArgumentException("IPv4-mapped IPv6 local addresses are not supported; bind the IPv4 endpoint instead", nameof(localAddress));
                if (!IPAddress.IPv6Any.Equals(localAddress))
                    destinationFilter = parsed;
            }

            IRawTcpSocket6 socket = RawTcpSocket6.Open(port, destinationFilter);
            try
            {
                DatagramTcpListener listener = new(
                    port,
                    baseInitialSequenceNumber,
                    options,
                    (packet, destination) => socket.Send(packet, destination.AsIpv6),
                    AddressFamily.InterNetworkV6,
                    rawSocket: null,
                    socket);
                socket.Start(listener.OnRawPacket6, listener.OnTransportClosed);
                return listener;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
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

    /// <summary>Number of refused-flow remote endpoints currently routed to <see cref="DatagramTcpListenerOptions.UnadmittedPacket"/>.</summary>
    public int StrangerCount
    {
        get
        {
            lock (_gate)
                return _strangers.Count;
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

    public Exception? ReceiveError => _rawSocket?.ReceiveError ?? _rawSocket6?.ReceiveError;

    public Exception? CleanupError => _rawSocket?.CleanupError ?? _rawSocket6?.CleanupError ?? Volatile.Read(ref _cleanupError);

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
    /// Sends one datagram to the established peer identified by its remote IPv4 endpoint.
    /// Wraps the payload as the final segment of its push run with no ACK wait, window, queue or
    /// retransmission. Returns false when the peer is unknown or not established (the
    /// upstream "peer not established" / "no such peer" errors), throws for invalid
    /// payload sizes or after disposal, and lets raw send failures propagate.
    /// </summary>
    public bool SendTo(Ipv4EndPoint peer, ReadOnlySpan<byte> datagram) =>
        SendTo(peer, datagram, lastInRun: true);

    /// <summary>
    /// IPv4 form that marks whether this datagram ends a push run. With peer Cap312
    /// enabled, a complete TLS application-data record and <paramref name="lastInRun"/>
    /// false is sent ACK-only so adjacent records share one PSH-delimited run; other
    /// data and the final segment retain PSH+ACK.
    /// </summary>
    public bool SendTo(Ipv4EndPoint peer, ReadOnlySpan<byte> datagram, bool lastInRun) =>
        SendTo(new TcpFlowEndPoint(TcpAddress.From(peer.Address), peer.Port), datagram, lastInRun);

    /// <summary>IPv6 form of <see cref="SendTo(Ipv4EndPoint, ReadOnlySpan{byte})"/>; up to <see cref="Ipv6Tcp.MaxPayload"/> bytes.</summary>
    public bool SendTo(Ipv6EndPoint peer, ReadOnlySpan<byte> datagram) =>
        SendTo(peer, datagram, lastInRun: true);

    /// <summary>IPv6 form of <see cref="SendTo(Ipv4EndPoint, ReadOnlySpan{byte}, bool)"/>.</summary>
    public bool SendTo(Ipv6EndPoint peer, ReadOnlySpan<byte> datagram, bool lastInRun) =>
        SendTo(new TcpFlowEndPoint(TcpAddress.From(peer.Address), peer.Port), datagram, lastInRun);

    /// <summary>Family-neutral form of <see cref="SendTo(Ipv4EndPoint, ReadOnlySpan{byte})"/> using a received <see cref="DatagramTcpDatagram.RemoteIPEndPoint"/>.</summary>
    public bool SendTo(IPEndPoint peer, ReadOnlySpan<byte> datagram) =>
        SendTo(peer, datagram, lastInRun: true);

    /// <summary>Family-neutral form that marks whether this datagram ends a push run.</summary>
    public bool SendTo(IPEndPoint peer, ReadOnlySpan<byte> datagram, bool lastInRun)
    {
        ArgumentNullException.ThrowIfNull(peer);
        TcpAddress address = peer.AddressFamily switch
        {
            AddressFamily.InterNetwork => TcpAddress.From(Ipv4Address.FromIPAddress(peer.Address)),
            AddressFamily.InterNetworkV6 => TcpAddress.From(Ipv6Address.FromIPAddress(peer.Address)),
            _ => throw new ArgumentException("the peer endpoint must be IPv4 or IPv6", nameof(peer)),
        };
        return SendTo(new TcpFlowEndPoint(address, (ushort)peer.Port), datagram, lastInRun);
    }

    /// <summary>
    /// Records whether an established peer negotiated Cap312. It defaults to false;
    /// call after session negotiation. Returns false when the peer is unknown or has a
    /// different address family.
    /// </summary>
    public bool SetPeerUsesCap312(Ipv4EndPoint peer, bool usesCap312) =>
        SetPeerUsesCap312(new TcpFlowEndPoint(TcpAddress.From(peer.Address), peer.Port), usesCap312);

    /// <summary>IPv6 form of <see cref="SetPeerUsesCap312(Ipv4EndPoint, bool)"/>.</summary>
    public bool SetPeerUsesCap312(Ipv6EndPoint peer, bool usesCap312) =>
        SetPeerUsesCap312(new TcpFlowEndPoint(TcpAddress.From(peer.Address), peer.Port), usesCap312);

    /// <summary>Family-neutral form of <see cref="SetPeerUsesCap312(Ipv4EndPoint, bool)"/>.</summary>
    public bool SetPeerUsesCap312(IPEndPoint peer, bool usesCap312)
    {
        ArgumentNullException.ThrowIfNull(peer);
        TcpAddress address = peer.AddressFamily switch
        {
            AddressFamily.InterNetwork => TcpAddress.From(Ipv4Address.FromIPAddress(peer.Address)),
            AddressFamily.InterNetworkV6 => TcpAddress.From(Ipv6Address.FromIPAddress(peer.Address)),
            _ => throw new ArgumentException("the peer endpoint must be IPv4 or IPv6", nameof(peer)),
        };
        return SetPeerUsesCap312(new TcpFlowEndPoint(address, (ushort)peer.Port), usesCap312);
    }

    private bool SetPeerUsesCap312(TcpFlowEndPoint peer, bool usesCap312)
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw ListenerClosedException();
        if (peer.Address.AddressFamily != _family)
            return false;
        Peer? entry;
        lock (_gate)
        {
            if (!_peers.TryGetValue(peer, out entry))
                return false;
        }
        entry.Endpoint.UsesCap312 = usesCap312;
        return true;
    }

    private bool SendTo(TcpFlowEndPoint peer, ReadOnlySpan<byte> datagram, bool lastInRun)
    {
        if (datagram.Length == 0)
            throw new ArgumentException("a fake-TCP datagram must contain at least one byte", nameof(datagram));
        int maxPayload = peer.Address.IsIpv6 ? Ipv6Tcp.MaxPayload : Ipv4Tcp.MaxPayload;
        if (datagram.Length > maxPayload)
            throw new ArgumentOutOfRangeException(nameof(datagram), $"a fake-TCP datagram cannot exceed {maxPayload} bytes");
        if (Volatile.Read(ref _disposed) != 0)
            throw ListenerClosedException();
        if (peer.Address.AddressFamily != _family)
            return false;

        Peer? entry;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw ListenerClosedException();
            if (!_peers.TryGetValue(peer, out entry))
                return false;
        }

        int headerOverhead = peer.Address.IsIpv6 ? Ipv6Tcp.HeaderOverhead : Ipv4Tcp.HeaderOverhead;
        byte[] scratch = DatagramTcpSendScratch.Get(headerOverhead + datagram.Length);
        if (!entry.Endpoint.TrySend(datagram, lastInRun, scratch, out int written))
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
    /// false when the remote IPv4 endpoint is unknown.
    /// </summary>
    public bool ClosePeer(Ipv4EndPoint peer) =>
        ClosePeer(new TcpFlowEndPoint(TcpAddress.From(peer.Address), peer.Port));

    /// <summary>IPv6 form of <see cref="ClosePeer(Ipv4EndPoint)"/>.</summary>
    public bool ClosePeer(Ipv6EndPoint peer) =>
        ClosePeer(new TcpFlowEndPoint(TcpAddress.From(peer.Address), peer.Port));

    /// <summary>Family-neutral form of <see cref="ClosePeer(Ipv4EndPoint)"/>, e.g. with a received <see cref="DatagramTcpDatagram.RemoteIPEndPoint"/>.</summary>
    public bool ClosePeer(IPEndPoint peer)
    {
        ArgumentNullException.ThrowIfNull(peer);
        TcpAddress address = peer.AddressFamily switch
        {
            AddressFamily.InterNetwork => TcpAddress.From(Ipv4Address.FromIPAddress(peer.Address)),
            AddressFamily.InterNetworkV6 => TcpAddress.From(Ipv6Address.FromIPAddress(peer.Address)),
            _ => throw new ArgumentException("the peer endpoint must be IPv4 or IPv6", nameof(peer)),
        };
        return ClosePeer(new TcpFlowEndPoint(address, (ushort)peer.Port));
    }

    private bool ClosePeer(TcpFlowEndPoint peer)
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw ListenerClosedException();
        if (peer.Address.AddressFamily != _family)
            return false;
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
        _rawSocket6?.Dispose();
        lock (_gate)
        {
            _peers.Clear();
            _strangers.Clear();
        }
        if (_rawSocket is not null)
            Volatile.Write(ref _cleanupError, _rawSocket.CleanupError);
        else if (_rawSocket6 is not null)
            Volatile.Write(ref _cleanupError, _rawSocket6.CleanupError);
    }

    internal void OnRawPacket(Ipv4Address sourceAddress, ushort sourcePort, ReadOnlySpan<byte> raw)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        OnPacket(raw);
    }

    internal void OnRawPacket6(Ipv6Address sourceAddress, ushort sourcePort, ReadOnlySpan<byte> raw)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        OnPacket(raw);
    }

    internal void OnPacket(ReadOnlySpan<byte> raw)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        if (!TcpPacketCodec.TryParse(raw, out ParsedTcpSegment segment, out _))
            return;
        if (segment.DestinationAddress.AddressFamily != _family || segment.DestinationPort != _port)
            return;
        Interlocked.Increment(ref _packetsReceived);

        TcpFlowEndPoint remote = new(segment.SourceAddress, segment.SourcePort);
        bool syn = (segment.Flags & TcpFlags.Syn) != 0;
        bool retransmittedSyn = false;
        bool strangerRoute = false;
        Peer? peer = null;
        long now = _timeProvider.GetTimestamp();
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;
            if (_peers.TryGetValue(remote, out Peer? existing))
            {
                peer = existing;
                retransmittedSyn = syn;
                existing.LastSeenTimestamp = now;
            }
            else
            {
                if (_strangers.TryGetValue(remote, out long strangerSince))
                {
                    if (_timeProvider.GetElapsedTime(strangerSince, now) <= _peerTtl)
                    {
                        _strangers[remote] = now;
                        strangerRoute = true;
                    }
                    else
                    {
                        _strangers.Remove(remote);
                    }
                }
                if (!strangerRoute)
                {
                    // Only an admitted SYN may create per-peer state.
                    if (!syn)
                        return;
                    if (_timeProvider.GetElapsedTime(_lastSweepTimestamp, now) > _sweepInterval)
                    {
                        SweepLocked(now);
                        _lastSweepTimestamp = now;
                    }
                    if (_synGate is not null &&
                        !_synGate.Admit(segment.SequenceNumber, remote.ToIPEndPoint(), _timeProvider.GetUtcNow()))
                    {
                        if (_strangers.Count < _maxPeers)
                            _strangers[remote] = now;
                        strangerRoute = true;
                    }
                    else if (_peers.Count < _maxPeers)
                    {
                        _nextInitialSequenceNumber = unchecked(_nextInitialSequenceNumber + 0x01000000);
                        DatagramTcpEndpoint endpoint = _family == AddressFamily.InterNetworkV6
                            ? new DatagramTcpEndpoint(
                                segment.DestinationAddress.AsIpv6,
                                segment.DestinationPort,
                                segment.SourceAddress.AsIpv6,
                                segment.SourcePort,
                                _nextInitialSequenceNumber,
                                isServer: true)
                            : new DatagramTcpEndpoint(
                                segment.DestinationAddress.AsIpv4,
                                segment.DestinationPort,
                                segment.SourceAddress.AsIpv4,
                                segment.SourcePort,
                                _nextInitialSequenceNumber,
                                isServer: true);
                        peer = new Peer(endpoint);
                        _peers.Add(remote, peer);
                        peer.LastSeenTimestamp = now;
                    }
                    else
                    {
                        return;
                    }
                }
            }
        }

        if (strangerRoute)
        {
            _unadmittedPacket?.Invoke(raw.ToArray());
            return;
        }
        if (peer is null)
            return;

        peer.Endpoint.ProcessParsed(segment, out byte[]? reply, out byte[]? datagram);
        if (reply is not null)
        {
            SendPacketBestEffort(reply, remote.Address);
            if (retransmittedSyn)
                Interlocked.Increment(ref _handshakeRetransmissions);
        }
        if (datagram is not null)
            Enqueue(remote, datagram, (segment.Flags & TcpFlags.Psh) != 0);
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

    private void Enqueue(TcpFlowEndPoint remote, byte[] payload, bool push)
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
            _received.Enqueue(new DatagramTcpDatagram(remote.Address, remote.Port, payload, push));
            Interlocked.Increment(ref _datagramsReceived);
            Interlocked.Add(ref _bytesReceived, payload.Length);
            SignalLocked();
        }
    }

    private void RemovePeer(TcpFlowEndPoint remote, Peer peer)
    {
        lock (_gate)
        {
            if (_peers.TryGetValue(remote, out Peer? current) && ReferenceEquals(current, peer))
                _peers.Remove(remote);
        }
    }

    private void SweepLocked(long now)
    {
        List<TcpFlowEndPoint>? expired = null;
        List<TcpFlowEndPoint>? oldStrangers = null;
        foreach (KeyValuePair<TcpFlowEndPoint, long> pair in _strangers)
        {
            if (_timeProvider.GetElapsedTime(pair.Value, now) > _peerTtl)
                (oldStrangers ??= new List<TcpFlowEndPoint>()).Add(pair.Key);
        }
        if (oldStrangers is not null)
        {
            foreach (TcpFlowEndPoint key in oldStrangers)
                _strangers.Remove(key);
        }
        foreach (KeyValuePair<TcpFlowEndPoint, Peer> pair in _peers)
        {
            if (_timeProvider.GetElapsedTime(pair.Value.LastSeenTimestamp, now) > _peerTtl)
                (expired ??= new List<TcpFlowEndPoint>()).Add(pair.Key);
        }
        if (expired is null)
            return;
        foreach (TcpFlowEndPoint key in expired)
            _peers.Remove(key);
    }

    private void SendPacketBestEffort(ReadOnlySpan<byte> packet, TcpAddress destination)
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
