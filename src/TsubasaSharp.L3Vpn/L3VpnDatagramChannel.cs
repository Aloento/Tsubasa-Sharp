using System.Threading.Channels;

namespace TsubasaSharp.L3Vpn;

/// <summary>
/// Transport-neutral, unreliable, bounded datagram channel carrying complete raw IP packets for one
/// negotiated Layer 3 session. The reliable control stream keeps only the Hello/HelloAck/Bye
/// handshake; <see cref="L3VpnFrameType.Packet"/> payloads are exchanged through this contract.
/// Implementations must preserve packet boundaries, must never split or merge packets, and must
/// not block the producer: a full bounded queue is reported as a refused send so the caller can drop
/// the packet and let end-to-end TCP retransmission recover. Validation of source and destination
/// identity remains in <see cref="L3VpnClientSession"/> and the server session.
/// </summary>
public interface IL3VpnDatagramChannel : IAsyncDisposable
{
    /// <summary>True once this endpoint is closed, or the peer closed and no further packet can be delivered.</summary>
    bool IsClosed { get; }

    /// <summary>
    /// Attempts to queue one whole raw IP packet without waiting. Returns false when the channel is
    /// closed or the peer is gone, or when the bounded queue is full (the packet is dropped and the
    /// caller counts it). A false result is never an acknowledgement that the peer received it.
    /// </summary>
    ValueTask<bool> TrySendAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default);

    /// <summary>Waits for the next complete raw IP packet, or returns null when the channel is closed and drained.</summary>
    ValueTask<byte[]?> ReceiveAsync(CancellationToken cancellationToken = default);

    /// <summary>Closes this endpoint; the peer receive side completes after already queued packets. Idempotent.</summary>
    ValueTask CloseAsync();
}

/// <summary>
/// Bounded in-memory pair of <see cref="IL3VpnDatagramChannel"/> endpoints for tests and local
/// composition. Each direction has its own fixed-capacity queue; packets over capacity are refused
/// and counted, never awaited or silently grown.
/// </summary>
public sealed class L3VpnInMemoryDatagramChannel : IL3VpnDatagramChannel
{
    public const int DefaultCapacity = 64;
    private readonly Channel<byte[]> _inbound;
    private readonly int _maxPacketBytes;
    private L3VpnInMemoryDatagramChannel? _peer;
    private long _droppedSends;
    private int _closed;

    private L3VpnInMemoryDatagramChannel(int capacity, int maxPacketBytes)
    {
        Capacity = capacity;
        _maxPacketBytes = maxPacketBytes;
        _inbound = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
        });
    }

    /// <summary>Capacity of each direction queue.</summary>
    public int Capacity { get; }
    /// <summary>Largest packet accepted in either direction.</summary>
    public int MaxPacketBytes => _maxPacketBytes;
    /// <summary>Number of sends refused because the peer queue was full.</summary>
    public long DroppedSends => Interlocked.Read(ref _droppedSends);

    public bool IsClosed => Volatile.Read(ref _closed) != 0
        || _peer is null || Volatile.Read(ref _peer._closed) != 0;

    /// <summary>Creates a connected pair; each endpoint receives what the other sends.</summary>
    public static (L3VpnInMemoryDatagramChannel First, L3VpnInMemoryDatagramChannel Second) CreatePair(
        int capacity = DefaultCapacity, int maxPacketBytes = L3VpnProtocol.MaxPacketBytes)
    {
        if (capacity is < 1 or > 1_000_000) throw new ArgumentOutOfRangeException(nameof(capacity), "Capacity must be in 1..1000000.");
        if (maxPacketBytes is < L3VpnProtocol.MinPacketBytes or > L3VpnProtocol.MaxPacketBytes)
            throw new ArgumentOutOfRangeException(nameof(maxPacketBytes), "maxPacketBytes is outside the TSLV/1 packet range.");
        var first = new L3VpnInMemoryDatagramChannel(capacity, maxPacketBytes);
        var second = new L3VpnInMemoryDatagramChannel(capacity, maxPacketBytes);
        first._peer = second;
        second._peer = first;
        return (first, second);
    }

    public ValueTask<bool> TrySendAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        L3VpnInMemoryDatagramChannel? peer = _peer;
        if (Volatile.Read(ref _closed) != 0 || peer is null || Volatile.Read(ref peer._closed) != 0)
            return ValueTask.FromResult(false);
        if (packet.Length == 0 || packet.Length > peer._maxPacketBytes)
            return ValueTask.FromResult(false);
        if (!peer._inbound.Writer.TryWrite(packet.ToArray()))
        {
            Interlocked.Increment(ref _droppedSends);
            return ValueTask.FromResult(false);
        }
        return ValueTask.FromResult(true);
    }

    public async ValueTask<byte[]?> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await _inbound.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            return null;
        }
    }

    public ValueTask CloseAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return ValueTask.CompletedTask;
        _inbound.Writer.TryComplete();
        _peer?._inbound.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => CloseAsync();
}
