using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.Cli;

internal static class UdpSupport
{
    public static Socket Bind(IPEndPoint endpoint)
    {
        var socket = new Socket(endpoint.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            if (endpoint.AddressFamily == AddressFamily.InterNetworkV6 && endpoint.Address.Equals(IPAddress.IPv6Any))
                socket.DualMode = true;
            socket.Bind(endpoint);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public static Socket Connect(IPEndPoint remote)
    {
        var socket = new Socket(remote.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.Connect(remote);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public static IPEndPoint AnyEndPoint(IPEndPoint local) =>
        new(local.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
}

internal sealed class UdpAppSocket : IDisposable
{
    private readonly Socket _socket;
    private readonly object _sendGate = new();

    private UdpAppSocket(Socket socket, IPEndPoint localEndPoint)
    {
        _socket = socket;
        LocalEndPoint = localEndPoint;
    }

    public IPEndPoint LocalEndPoint { get; }
    public IPAddress Address => ((IPEndPoint)_socket.LocalEndPoint!).Address;

    public static UdpAppSocket Bind(IPEndPoint endpoint)
    {
        var socket = UdpSupport.Bind(endpoint);
        return new UdpAppSocket(socket, (IPEndPoint)socket.LocalEndPoint!);
    }

    public IPEndPoint CreateAnyEndPoint() =>
        new(Address.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);

    public ValueTask<SocketReceiveFromResult> ReceiveFromAsync(Memory<byte> buffer, EndPoint remote, CancellationToken cancellationToken) =>
        _socket.ReceiveFromAsync(buffer, SocketFlags.None, remote, cancellationToken);

    public void SendTo(ReadOnlySpan<byte> payload, EndPoint destination)
    {
        lock (_sendGate) _socket.SendTo(payload, SocketFlags.None, destination);
    }

    public void Dispose() => _socket.Dispose();
}
