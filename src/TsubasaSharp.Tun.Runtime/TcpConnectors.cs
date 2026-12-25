using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.Tun.Runtime;

/// <summary>Opens a direct TCP stream to an already chosen destination address.</summary>
/// <remarks>
/// Implementations must not resolve a host name and must not fall back to a proxy. The runtime
/// invokes this only after the router returned Direct for a flow whose destination passed the
/// pipeline and handler protected-destination gates. Ownership of a returned stream passes to the
/// TCP terminator, which disposes it when the flow ends. Returning <see langword="null"/> is a failure.
/// </remarks>
public interface IDirectTcpConnector
{
    ValueTask<Stream> ConnectAsync(IPEndPoint destination, CancellationToken cancellationToken = default);
}

/// <summary>
/// Direct TCP socket connector. Each connection gets a fresh dual-stack-family TCP socket, runs the
/// optional <see cref="ISocketProtector"/> seam, connects asynchronously and returns a
/// <see cref="NetworkStream"/> that owns the socket. Any failure disposes the socket before rethrowing.
/// With no protector the socket follows the host routing table (documented limitation).
/// </summary>
public sealed class ProtectedDirectTcpConnector : IDirectTcpConnector
{
    private readonly ISocketProtector? _protector;

    public ProtectedDirectTcpConnector(ISocketProtector? protector = null)
    {
        _protector = protector;
    }

    public async ValueTask<Stream> ConnectAsync(IPEndPoint destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        int port = destination.Port;
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(destination), "The TCP destination port must be 1..65535.");
        if (destination.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
            throw new ArgumentException("Only IPv4 and IPv6 TCP destinations are supported.", nameof(destination));

        var socket = new Socket(destination.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true,
        };
        try
        {
            _protector?.Protect(socket);
            await socket.ConnectAsync(destination, cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
