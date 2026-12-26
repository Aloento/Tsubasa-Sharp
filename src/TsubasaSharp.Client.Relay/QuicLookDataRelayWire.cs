using System.Net.Sockets;
using TsubasaSharp.Carrier;
using TsubasaSharp.Look;

namespace TsubasaSharp.Client.Relay;

/// <summary>
/// Carries sealed relay packets as QUIC 1-RTT short-header shaped datagrams over the UDP wire.
/// The receive direction drops datagrams that do not unwrap as a shaped data packet (for example
/// duplicates of the handshake reply flight).
/// </summary>
internal sealed class QuicLookDataRelayWire : IRelayWireTransport
{
    private readonly IRelayWireTransport _inner;
    private readonly QuicLookDataShaper _shaper;
    private readonly byte[] _receiveBuffer = new byte[65535];

    public QuicLookDataRelayWire(IRelayWireTransport inner, QuicLookDataShaper shaper)
    {
        _inner = inner;
        _shaper = shaper;
    }

    public CarrierKind Carrier => _inner.Carrier;

    public void Send(ReadOnlySpan<byte> data) => _inner.Send(_shaper.Wrap(data));

    public async ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken ct)
    {
        while (true)
        {
            int n = await _inner.ReceiveAsync(_receiveBuffer.AsMemory(), ct).ConfigureAwait(false);
            if (n <= 0) continue;
            if (!_shaper.TryUnwrap(_receiveBuffer.AsSpan(0, n), out byte[] inner)) continue;
            if (inner.Length > buffer.Length)
                throw new InvalidDataException("A shaped relay packet is larger than the receive buffer.");
            inner.CopyTo(buffer);
            return inner.Length;
        }
    }

    public void Dispose() => _inner.Dispose();
}
