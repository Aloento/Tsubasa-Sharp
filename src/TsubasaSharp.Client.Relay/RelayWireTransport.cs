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
    private readonly FakeTcpConnection _connection;

    public FakeTcpRelayWire(FakeTcpConnection connection) => _connection = connection;

    public CarrierKind Carrier => CarrierKind.FakeTcp;

    public void Send(ReadOnlySpan<byte> data) => _connection.Send(data);

    public ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken ct) =>
        _connection.ReceiveAsync(buffer, ct);

    public void Dispose() => _connection.Dispose();
}
