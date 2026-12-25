using System.Net;
using System.Net.Sockets;
using TsubasaSharp.Dns;
using TsubasaSharp.Tun.Runtime;

namespace TsubasaSharp.App.Avalonia.Platforms.Android;

/// <summary>Marks every managed socket created for direct traffic with VpnService.protect before use.</summary>
internal sealed class TsubasaVpnAndroidSocketProtector : ISocketProtector
{
    private readonly TsubasaVpnEngineContext _context;

    public TsubasaVpnAndroidSocketProtector(TsubasaVpnEngineContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    public void Protect(Socket socket)
    {
        ArgumentNullException.ThrowIfNull(socket);
        int fd;
        bool protectedSocket;
        try
        {
            fd = socket.Handle.ToInt32();
            protectedSocket = _context.ProtectSocket(fd);
        }
        catch (Exception ex)
        {
            throw new SocketProtectionException("Android could not protect the socket.", ex);
        }
        if (!protectedSocket)
            throw new SocketProtectionException("Android refused to protect a socket from the VPN.");
    }
}

/// <summary>
/// IDnsDatagramSocket wrapper whose UDP socket is protected before its first send. Used only for
/// policy-direct DNS queries; the all-proxy Android default answers through the relay without upstream DNS.
/// </summary>
internal sealed class TsubasaVpnProtectedDnsDatagramSocket : IDnsDatagramSocket
{
    private readonly Socket _socket;
    private readonly IPEndPoint _receiveTemplate = new(IPAddress.Any, 0);

    public TsubasaVpnProtectedDnsDatagramSocket(ISocketProtector protector)
    {
        ArgumentNullException.ThrowIfNull(protector);
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            protector.Protect(socket);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
        _socket = socket;
    }

    public ValueTask<int> SendToAsync(ReadOnlyMemory<byte> datagram, IPEndPoint remoteEndPoint, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(remoteEndPoint);
        return _socket.SendToAsync(datagram, SocketFlags.None, remoteEndPoint, cancellationToken);
    }

    public async ValueTask<DnsDatagram> ReceiveFromAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        SocketReceiveFromResult result = await _socket.ReceiveFromAsync(
            buffer, SocketFlags.None, _receiveTemplate, cancellationToken).ConfigureAwait(false);
        return new DnsDatagram(result.ReceivedBytes, (IPEndPoint)result.RemoteEndPoint);
    }

    public void Dispose() => _socket.Dispose();
}
