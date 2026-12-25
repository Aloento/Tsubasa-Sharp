using System.Net.Sockets;

namespace TsubasaSharp.Tun.Runtime;

/// <summary>
/// Platform seam that marks a freshly created direct socket so its packets do not re-enter the TUN.
/// On Windows this typically means binding the socket to the physical adapter; on Android it means
/// calling <c>VpnService.protect</c>; on Linux it usually means setting a routing mark or binding to
/// the physical interface. The runtime deliberately does not guess a platform policy: when no
/// protector is supplied, direct sockets follow the host routing table and may loop back into the TUN.
/// The callback runs once, immediately after socket creation and before bind/connect/send.
/// It must not retain or dispose the socket. Throwing aborts the flow before any packet is sent.
/// </summary>
public interface ISocketProtector
{
    void Protect(Socket socket);
}

/// <summary>
/// Thrown when a direct socket could not be pinned to the upstream path. Callers must treat this as a
/// fail-closed flow failure: the socket is not connected and no direct payload is sent.
/// </summary>
public sealed class SocketProtectionException : Exception
{
    public SocketProtectionException(string message) : base(message)
    {
    }

    public SocketProtectionException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>Convenience <see cref="ISocketProtector"/> backed by a delegate.</summary>
public sealed class DelegateSocketProtector : ISocketProtector
{
    private readonly Action<Socket> _protect;

    public DelegateSocketProtector(Action<Socket> protect)
    {
        ArgumentNullException.ThrowIfNull(protect);
        _protect = protect;
    }

    public void Protect(Socket socket)
    {
        ArgumentNullException.ThrowIfNull(socket);
        _protect(socket);
    }
}
