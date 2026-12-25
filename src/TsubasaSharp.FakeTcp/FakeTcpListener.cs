using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace TsubasaSharp.FakeTcp;

/// <summary>Bounds for the server's per-peer table, receive queue and reliable state.</summary>
public sealed record FakeTcpListenerOptions
{
    /// <summary>Hard cap on tracked peers; a new SYN beyond it is dropped.</summary>
    public int MaxPeers { get; init; } = 4096;

    /// <summary>A peer idle longer than this is reclaimed at the next sweep.</summary>
    public TimeSpan PeerTtl { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Minimum time between TTL sweeps, checked when a new SYN arrives.</summary>
    public TimeSpan SweepInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Bound on datagrams in the listener-wide dispatch queue waiting for ReceiveAsync.</summary>
    public int ReceiveQueueCapacity { get; init; } = 256;

    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>
    /// Reliable endpoint limits shared by all peer channels. Defaults accept one
    /// datagram up to <see cref="Ipv4Tcp.MaxPayload"/> and keep every send/receive
    /// queue bounded; memory is bounded per peer and by <see cref="MaxPeers"/>.
    /// </summary>
    public ReliableTcpOptions ReliableOptions { get; init; } = FakeTcpDefaults.CreateOptions();
}

/// <summary>
/// Server-side fake-TCP wire listener: one raw socket answers handshakes from many
/// clients, demultiplexes them into per-peer <see cref="ReliableTcpEndpoint"/> state,
/// and exposes a datagram channel (SendTo / ReceiveAsync) plus bounded per-peer
/// state with a TTL. All retransmission, reorder, FIN and RST handling is in the
/// reliable endpoint; this class only supplies raw I/O, timers and receive dispatch.
/// </summary>
public sealed class FakeTcpListener : IDisposable
{
    private static readonly TimeSpan RetransmitInterval = TimeSpan.FromMilliseconds(10);

    private readonly RawTcpSocket _socket;
    private readonly ushort _port;
    private readonly PeerTable _peers;
    private readonly Channel<FakeTcpDatagram> _datagrams;
    private readonly int _receiveQueueCapacity;
    private readonly object _pumpGate = new();
    private readonly Queue<ReliableTcpChannel> _readyPeers = new();
    private readonly HashSet<ReliableTcpChannel> _readySet = new();
    private Timer? _timer;
    private int _disposed;
    private Exception? _cleanupError;

    private FakeTcpListener(
        RawTcpSocket socket,
        ushort port,
        PeerTable peers,
        Channel<FakeTcpDatagram> datagrams,
        int receiveQueueCapacity)
    {
        _socket = socket;
        _port = port;
        _peers = peers;
        _datagrams = datagrams;
        _receiveQueueCapacity = receiveQueueCapacity;
    }

    public ushort Port => _port;
    public int PeerCount => _peers.Count;

    /// <summary>Datagrams accepted for ReceiveAsync, including peer-queued overflow not yet moved into the dispatch queue.</summary>
    public int QueuedDatagrams
    {
        get
        {
            lock (_pumpGate)
            {
                int count = _datagrams.Reader.Count;
                foreach (ReliableTcpChannel peer in _readyPeers)
                    count += peer.QueuedDatagrams;
                return count;
            }
        }
    }

    public Exception? CleanupError => Volatile.Read(ref _cleanupError);

    /// <summary>The fatal raw-socket receive error, if the receive loop stopped unexpectedly.</summary>
    public Exception? ReceiveError => _socket.ReceiveError;

    /// <summary>Opens the raw socket, installs the scoped RST rule, and starts receiving and RTO ticking.</summary>
    /// <param name="localAddress">Optional local IPv4 destination address; segments addressed to another interface are ignored. Null or <see cref="IPAddress.Any"/> accepts every local address on the port.</param>
    public static FakeTcpListener Bind(ushort port, uint baseInitialSequenceNumber, FakeTcpListenerOptions? options = null, IPAddress? localAddress = null)
    {
        FakeTcpPlatform.EnsureSupported("fake-TCP Listener");
        if (port == 0)
            throw new ArgumentOutOfRangeException(nameof(port), "the local TCP port must be non-zero");
        Ipv4Address? destinationFilter = null;
        if (localAddress is not null)
        {
            if (localAddress.AddressFamily != AddressFamily.InterNetwork)
                throw new ArgumentException("fake-TCP listeners only accept IPv4 addresses", nameof(localAddress));
            if (!IPAddress.Any.Equals(localAddress))
                destinationFilter = Ipv4Address.FromIPAddress(localAddress);
        }
        options ??= new FakeTcpListenerOptions();
        if (options.MaxPeers <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxPeers must be positive");
        if (options.PeerTtl <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "PeerTtl must be positive");
        if (options.SweepInterval < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "SweepInterval cannot be negative");
        if (options.ReceiveQueueCapacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "ReceiveQueueCapacity must be positive");
        ArgumentNullException.ThrowIfNull(options.TimeProvider);
        if (options.ReliableOptions is null)
            throw new ArgumentNullException(nameof(options), "ReliableOptions cannot be null");
        options.ReliableOptions.Validate();

        Channel<FakeTcpDatagram> datagrams = Channel.CreateBounded<FakeTcpDatagram>(new BoundedChannelOptions(options.ReceiveQueueCapacity)
        {
            SingleReader = false,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false,
        });

        RawTcpSocket socket = RawTcpSocket.Open(port, destinationFilter);
        try
        {
            TimeProvider timeProvider = options.TimeProvider;
            long clockOrigin = timeProvider.GetTimestamp();
            Func<TimeSpan> clock = () => timeProvider.GetElapsedTime(clockOrigin);
            PeerTable peers = new(
                baseInitialSequenceNumber,
                options.MaxPeers,
                options.PeerTtl,
                options.SweepInterval,
                timeProvider,
                options.ReliableOptions,
                clock,
                (packet, destination) => socket.Send(packet, destination));
            FakeTcpListener listener = new(socket, port, peers, datagrams, options.ReceiveQueueCapacity);
            socket.Start(listener.OnRawPacket, listener.OnTransportClosed);
            listener.StartTimer();
            return listener;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Wraps one datagram for peer as a PSH+ACK segment, waiting for bounded send-buffer
    /// space if necessary; returns its length. Must be called from a thread other than
    /// one required to process ACKs for the same peer if the send window is full.
    /// </summary>
    public int SendTo(Ipv4EndPoint peer, ReadOnlySpan<byte> datagram)
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new IOException("fake-TCP listener is closed");
        if (datagram.Length > Ipv4Tcp.MaxPayload)
            throw new ArgumentOutOfRangeException(nameof(datagram), $"a fake-TCP datagram cannot exceed {Ipv4Tcp.MaxPayload} bytes");
        ReliableTcpChannel channel = GetPeerOrThrow(peer);
        try
        {
            channel.Send(datagram);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException($"fake-TCP peer {peer} is not established or is closed", ex);
        }
        return datagram.Length;
    }

    public async ValueTask<int> SendToAsync(Ipv4EndPoint peer, ReadOnlyMemory<byte> datagram, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _disposed) != 0)
            throw new IOException("fake-TCP listener is closed");
        if (datagram.Length > Ipv4Tcp.MaxPayload)
            throw new ArgumentOutOfRangeException(nameof(datagram), $"a fake-TCP datagram cannot exceed {Ipv4Tcp.MaxPayload} bytes");
        ReliableTcpChannel channel = GetPeerOrThrow(peer);
        try
        {
            await channel.SendAsync(datagram, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException($"fake-TCP peer {peer} is not established or is closed", ex);
        }
        return datagram.Length;
    }

    /// <summary>
    /// Queues a graceful FIN on one peer and returns true. Returns false when the peer
    /// is unknown or not in Established/CloseWait; the peer remains addressable for
    /// reading and for completing the FIN handshake.
    /// </summary>
    public bool ClosePeer(Ipv4EndPoint peer)
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new IOException("fake-TCP listener is closed");
        if (!_peers.TryGet(peer, out ReliableTcpChannel? channel) || channel is null)
            return false;
        return channel.Close() is not null;
    }

    /// <summary>Waits for the next delivered datagram (payload and remote endpoint).</summary>
    public async ValueTask<FakeTcpDatagram> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            FakeTcpDatagram datagram = await _datagrams.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            Pump();
            return datagram;
        }
        catch (ChannelClosedException)
        {
            throw new IOException("fake-TCP listener is closed");
        }
    }

    public bool TryReceive(out FakeTcpDatagram? datagram)
    {
        if (!_datagrams.Reader.TryRead(out datagram))
            return false;
        Pump();
        return true;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        Timer? timer = Interlocked.Exchange(ref _timer, null);
        timer?.Dispose();
        _socket.Dispose();
        _datagrams.Writer.TryComplete();
        _peers.Clear();
        lock (_pumpGate)
        {
            _readyPeers.Clear();
            _readySet.Clear();
        }
        Volatile.Write(ref _cleanupError, _socket.CleanupError);
    }

    private ReliableTcpChannel GetPeerOrThrow(Ipv4EndPoint peer)
    {
        if (!_peers.TryGet(peer, out ReliableTcpChannel? channel) || channel is null)
            throw new InvalidOperationException($"no fake-TCP peer {peer}");
        return channel;
    }

    private void StartTimer()
    {
        _timer = new Timer(static state => ((FakeTcpListener)state!).OnTimer(), this,
            RetransmitInterval, RetransmitInterval);
    }

    private void OnTimer()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        foreach (ReliableTcpChannel channel in _peers.Snapshot())
        {
            if (Volatile.Read(ref _disposed) != 0)
                break;
            try
            {
                channel.Tick();
            }
            catch (Exception)
            {
                // One peer's transport error must not stop RTO ticking for the other peers.
            }
        }
    }

    private void OnRawPacket(Ipv4Address sourceAddress, ushort sourcePort, ReadOnlySpan<byte> raw)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        if (!Ipv4Tcp.TryParse(raw, out ParsedTcpPacket segment, out _))
            return;
        if (segment.DestinationPort != _port)
            return;
        ReliableTcpChannel? channel = _peers.GetOrCreate(segment);
        if (channel is null)
            return;
        channel.OnPacket(raw);
        ScheduleAndPump(channel);
    }

    private void OnTransportClosed()
    {
        _datagrams.Writer.TryComplete();
        _peers.Clear();
    }

    private void ScheduleAndPump(ReliableTcpChannel channel)
    {
        lock (_pumpGate)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;
            if (channel.QueuedDatagrams > 0 && _readySet.Add(channel))
                _readyPeers.Enqueue(channel);
            DrainReadyLocked();
        }
    }

    private void Pump()
    {
        lock (_pumpGate)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;
            DrainReadyLocked();
        }
    }

    private void DrainReadyLocked()
    {
        while (_datagrams.Reader.Count < _receiveQueueCapacity && _readyPeers.Count > 0)
        {
            ReliableTcpChannel peer = _readyPeers.Dequeue();
            _readySet.Remove(peer);
            if (!peer.TryReceive(out byte[]? payload) || payload is null)
                continue;
            bool written = _datagrams.Writer.TryWrite(new FakeTcpDatagram(peer.RemoteEndPoint, payload));
            if (peer.QueuedDatagrams > 0)
            {
                _readySet.Add(peer);
                _readyPeers.Enqueue(peer);
            }
            if (!written)
                break; // listener is disposing and the dispatch channel is completed
        }
    }
}
