using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace TsubasaSharp.Cli;

/// <summary>
/// Requests a 1 ms Windows timer while a tunnel runs. The periodic flush/reorder/NACK sleeper sleeps
/// locally instead of waking through PeriodicTimer; without this the default ~15.6 ms Sleep granularity
/// would bunch those ticks together on Windows. No-op elsewhere.
/// </summary>
internal readonly struct TimerResolutionScope : IDisposable
{
    private readonly bool _active;

    private TimerResolutionScope(bool active) => _active = active;

    public static TimerResolutionScope TryEnable()
    {
        if (!OperatingSystem.IsWindows()) return default;
        return timeBeginPeriod(1) == 0 ? new TimerResolutionScope(true) : default;
    }

    public void Dispose()
    {
        if (_active) timeEndPeriod(1);
    }

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod", ExactSpelling = true)]
    private static extern uint timeBeginPeriod(uint period);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod", ExactSpelling = true)]
    private static extern uint timeEndPeriod(uint period);
}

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

    /// <summary>Blocking receive used by the hot CLI loops to avoid a thread-pool wake per datagram.</summary>
    public int ReceiveFrom(Span<byte> buffer, ref EndPoint remote) =>
        _socket.ReceiveFrom(buffer, SocketFlags.None, ref remote);

    public int ReceiveTimeoutMilliseconds { set => _socket.ReceiveTimeout = value; }

    public void SendTo(ReadOnlySpan<byte> payload, EndPoint destination)
    {
        lock (_sendGate) _socket.SendTo(payload, SocketFlags.None, destination);
    }

    public void Dispose() => _socket.Dispose();
}
