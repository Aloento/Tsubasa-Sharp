using System.Net;

namespace TsubasaSharp.Socks5;

/// <summary>
/// One upstream UDP flow bound to a single destination. It carries datagrams without a wire header;
/// the SOCKS5 server adds and validates RFC 1928 UDP headers and owns destination reuse.
/// </summary>
/// <remarks>
/// <see cref="ReceiveAsync"/> must unblock when the flow is disposed or closed. Implementations must
/// support one concurrent sender and one concurrent receiver; disposal is idempotent. The payload
/// returned by <see cref="ReceiveAsync"/> remains valid until the next receive or flow disposal.
/// </remarks>
public interface ISocks5UdpFlow : IAsyncDisposable
{
    /// <summary>Sends one datagram, preserving its boundary and payload. A failed send must not be silently truncated.</summary>
    ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken ct = default);

    /// <summary>Waits for the next destination reply, or returns null once the flow was closed or disposed.</summary>
    ValueTask<ReadOnlyMemory<byte>?> ReceiveAsync(CancellationToken ct = default);
}

/// <summary>Opens an upstream UDP flow for one exact SOCKS5 destination. Implementations must honor cancellation and never log payloads.</summary>
public delegate ValueTask<ISocks5UdpFlow> Socks5UdpConnector(Socks5Target target, CancellationToken ct);
