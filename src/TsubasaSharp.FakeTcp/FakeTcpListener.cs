using System.Threading.Channels;

namespace TsubasaSharp.FakeTcp;

/// <summary>Bounds for the server's per-peer table and receive queue.</summary>
public sealed record FakeTcpListenerOptions
{
    /// <summary>Hard cap on tracked peers; a new SYN beyond it is dropped.</summary>
    public int MaxPeers { get; init; } = 4096;

    /// <summary>A peer idle longer than this is reclaimed at the next sweep.</summary>
    public TimeSpan PeerTtl { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Minimum time between TTL sweeps, checked when a new SYN arrives.</summary>
    public TimeSpan SweepInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Bound on datagrams waiting for ReceiveAsync; overflow drops the new datagram.</summary>
    public int ReceiveQueueCapacity { get; init; } = 256;

    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}

/// <summary>
/// Server-side fake-TCP wire listener: one raw socket answers handshakes from many
/// clients, demultiplexes them by peer endpoint, and exposes a datagram channel
/// (SendTo / ReceiveAsync) plus bounded per-peer state with a TTL.
/// </summary>
public sealed class FakeTcpListener : IDisposable
{
    private readonly RawTcpSocket _socket;
    private readonly ushort _port;
    private readonly PeerTable _peers;
    private readonly Channel<FakeTcpDatagram> _datagrams;
    private int _disposed;
    private Exception? _cleanupError;

    private FakeTcpListener(RawTcpSocket socket, ushort port, PeerTable peers, Channel<FakeTcpDatagram> datagrams)
    {
        _socket = socket;
        _port = port;
        _peers = peers;
        _datagrams = datagrams;
    }

    public ushort Port => _port;
    public int PeerCount => _peers.Count;
    public int QueuedDatagrams => _datagrams.Reader.Count;
    public Exception? CleanupError => Volatile.Read(ref _cleanupError);

    /// <summary>The fatal raw-socket receive error, if the receive loop stopped unexpectedly.</summary>
    public Exception? ReceiveError => _socket.ReceiveError;

    /// <summary>Opens the raw socket, installs the scoped RST rule, and starts receiving.</summary>
    public static FakeTcpListener Bind(ushort port, uint baseInitialSequenceNumber, FakeTcpListenerOptions? options = null)
    {
        FakeTcpPlatform.EnsureSupported("fake-TCP Listener");
        if (port == 0)
            throw new ArgumentOutOfRangeException(nameof(port), "the local TCP port must be non-zero");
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

        Channel<FakeTcpDatagram> datagrams = Channel.CreateBounded<FakeTcpDatagram>(new BoundedChannelOptions(options.ReceiveQueueCapacity)
        {
            SingleReader = false,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.DropWrite,
            AllowSynchronousContinuations = false,
        });
        PeerTable peers = new(baseInitialSequenceNumber, options.MaxPeers, options.PeerTtl, options.SweepInterval, options.TimeProvider);
        RawTcpSocket socket = RawTcpSocket.Open(port);
        try
        {
            FakeTcpListener listener = new(socket, port, peers, datagrams);
            socket.Start(listener.OnRawPacket, listener.OnTransportClosed);
            return listener;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Wraps one datagram for peer as a PSH+ACK segment; returns its length.</summary>
    public int SendTo(Ipv4EndPoint peer, ReadOnlySpan<byte> datagram)
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new IOException("fake-TCP listener is closed");
        if (datagram.Length > Ipv4Tcp.MaxPayload)
            throw new ArgumentOutOfRangeException(nameof(datagram), $"a fake-TCP datagram cannot exceed {Ipv4Tcp.MaxPayload} bytes");
        if (!_peers.TryGet(peer, out Endpoint? endpoint) || endpoint is null)
            throw new InvalidOperationException($"no fake-TCP peer {peer}");
        byte[]? packet = endpoint.Seal(datagram);
        if (packet is null)
            throw new InvalidOperationException($"fake-TCP peer {peer} is not established or is closed");
        _socket.Send(packet, peer.Address);
        return datagram.Length;
    }

    public ValueTask<int> SendToAsync(Ipv4EndPoint peer, ReadOnlyMemory<byte> datagram, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return ValueTask.FromCanceled<int>(cancellationToken);
        try
        {
            return ValueTask.FromResult(SendTo(peer, datagram.Span));
        }
        catch (Exception ex)
        {
            return ValueTask.FromException<int>(ex);
        }
    }

    /// <summary>Waits for the next delivered datagram (payload and remote endpoint).</summary>
    public async ValueTask<FakeTcpDatagram> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await _datagrams.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            throw new IOException("fake-TCP listener is closed");
        }
    }

    public bool TryReceive(out FakeTcpDatagram? datagram) => _datagrams.Reader.TryRead(out datagram);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _socket.Dispose();
        _datagrams.Writer.TryComplete();
        _peers.Clear();
        Volatile.Write(ref _cleanupError, _socket.CleanupError);
    }

    private void OnRawPacket(Ipv4Address sourceAddress, ushort sourcePort, ReadOnlySpan<byte> raw)
    {
        if (!Ipv4Tcp.TryParse(raw, out ParsedTcpPacket segment, out _))
            return;
        if (segment.DestinationPort != _port)
            return;
        Endpoint? endpoint = _peers.GetOrCreate(segment);
        if (endpoint is null)
            return;
        EndpointResult result = endpoint.OnPacket(raw);
        if (result.Reply is not null)
        {
            try { _socket.Send(result.Reply, segment.SourceAddress); } catch (IOException) { }
        }
        if (result.Payload is not null)
        {
            _datagrams.Writer.TryWrite(new FakeTcpDatagram(
                new Ipv4EndPoint(segment.SourceAddress, segment.SourcePort), result.Payload));
        }
    }

    private void OnTransportClosed()
    {
        _datagrams.Writer.TryComplete();
    }
}

