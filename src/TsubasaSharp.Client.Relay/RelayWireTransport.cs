using System.Net.Sockets;
using TsubasaSharp.Carrier;
using TsubasaSharp.FakeTcp;

namespace TsubasaSharp.Client.Relay;

/// <summary>One datagram-capable wire carrying sealed relay frames: either a UDP socket or a fake-TCP connection.</summary>
internal interface IRelayWireTransport : IDisposable
{
    CarrierKind Carrier { get; }
    void Send(ReadOnlySpan<byte> data);
    ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken ct);
}

internal sealed class UdpRelayWire : IRelayWireTransport
{
    private readonly Socket _socket;

    public UdpRelayWire(Socket socket) => _socket = socket;

    public CarrierKind Carrier => CarrierKind.Udp;

    public void Send(ReadOnlySpan<byte> data) => _socket.Send(data, SocketFlags.None);

    public ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken ct) =>
        _socket.ReceiveAsync(buffer, SocketFlags.None, ct);

    public void Dispose() => _socket.Dispose();
}

internal sealed class FakeTcpRelayWire : IRelayWireTransport
{
    private readonly DatagramTcpConnection _connection;

    public FakeTcpRelayWire(DatagramTcpConnection connection) => _connection = connection;

    public CarrierKind Carrier => CarrierKind.FakeTcp;

    // The unreliable fake-TCP wire carries one relay datagram per TCP payload segment.
    // Packet loss, duplication and reordering are handled by the layer above this wire:
    // the shared FEC/HARQ/reorder rail for L3 raw IP datagrams, or the upstream reliable
    // stream protocol for ordinary proxy streams. This class never adds reliability.
    public void Send(ReadOnlySpan<byte> data) => _connection.Send(data);

    public async ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken ct)
    {
        byte[] datagram = await _connection.ReceiveAsync(ct).ConfigureAwait(false);
        if (datagram.Length > buffer.Length)
            throw new InvalidDataException($"fake-TCP relay datagram of {datagram.Length} bytes exceeds receive buffer {buffer.Length}.");
        datagram.AsSpan().CopyTo(buffer.Span);
        return datagram.Length;
    }

    public void Dispose() => _connection.Dispose();
}
