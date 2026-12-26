using TsubasaSharp.L3Vpn;
using TsubasaSharp.Protocol;

namespace TsubasaSharp.Client.Relay;

/// <summary>
/// Adapts one shared <see cref="TunnelDatagramChannel"/> to the transport-neutral
/// <see cref="IL3VpnDatagramChannel"/> contract used by the Layer 3 gateway. Every call keeps
/// whole raw-IP packet boundaries; the rail fragments and protects the packet internally.
/// Closing this adapter stops only the datagram rail: it lets already queued inbound packets
/// drain, then receive returns null. It does not dispose the owning relay client, Session or
/// the TSMS/1 control stream.
/// </summary>
public sealed class RelayL3DatagramChannel : IL3VpnDatagramChannel
{
    private readonly TunnelDatagramChannel _rail;

    /// <summary>Wraps an existing shared rail; the adapter owns its lifetime.</summary>
    public RelayL3DatagramChannel(TunnelDatagramChannel rail)
    {
        ArgumentNullException.ThrowIfNull(rail);
        _rail = rail;
    }

    /// <summary>True once the rail was closed, including after the owning client or peer shut down.</summary>
    public bool IsClosed => _rail.IsClosed;

    /// <summary>Complete raw-IP packets waiting for <see cref="ReceiveAsync"/>.</summary>
    public int InboundQueueLength => _rail.InboundQueueLength;

    /// <summary>Complete raw-IP packets waiting for the rail send loop.</summary>
    public int OutboundQueueLength => _rail.OutboundQueueLength;

    /// <summary>Packets dropped because the bounded inbound queue was full while open.</summary>
    public long DroppedInboundDatagrams => _rail.DroppedInboundDatagrams;

    /// <summary>Sends refused because the bounded outbound queue was full or the rail was closed.</summary>
    public long RejectedOutboundDatagrams => _rail.RejectedOutboundDatagrams;

    /// <summary>
    /// Non-blocking bounded send: returns false without waiting when the outbound queue is full
    /// or the rail is closed. An empty packet or one above 65575 bytes throws
    /// <see cref="ArgumentOutOfRangeException"/>; cancellation requested by the caller throws.
    /// </summary>
    public ValueTask<bool> TrySendAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default) =>
        _rail.TrySendAsync(packet, cancellationToken);

    /// <summary>Waits for the next whole raw-IP packet, or null after close once the inbound queue is drained.</summary>
    public ValueTask<byte[]?> ReceiveAsync(CancellationToken cancellationToken = default) =>
        _rail.ReceiveAsync(cancellationToken);

    /// <summary>Stops the datagram rail and completes its inbound queue after queued packets drain. Idempotent.</summary>
    public ValueTask CloseAsync() => _rail.DisposeAsync();

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _rail.DisposeAsync();
}
