using TsubasaSharp.L3Vpn;

namespace TsubasaSharp.Tun.Runtime;

/// <summary>
/// One opened Layer 3 datagram transport: a reliable control stream used only for the TSLV/1
/// hello/ack/bye control exchange, the datagram channel that carries every raw IP packet as a
/// whole datagram, and an optional owner object (for example the authenticated relay client)
/// disposed last. The final resilient relay adapter returns this shape from its open method.
/// </summary>
public sealed class L3VpnDatagramSessionTransport : IAsyncDisposable
{
    public required Stream ControlStream { get; init; }
    public required IL3VpnDatagramChannel Packets { get; init; }
    public IAsyncDisposable? Owner { get; init; }

    public async ValueTask DisposeAsync()
    {
        try { await ControlStream.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
        try { await Packets.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
        if (Owner is not null)
        {
            try { await Owner.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
        }
    }
}
