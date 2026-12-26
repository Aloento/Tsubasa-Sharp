using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace TsubasaSharp.FakeTcp;

internal delegate void DatagramTcpSendHandler6(ReadOnlySpan<byte> packet, Ipv6Address destination);

/// <summary>Family-agnostic packet emission seam shared by the endpoint plumbing.</summary>
internal delegate void TcpPacketSendHandler(ReadOnlySpan<byte> packet, TcpAddress destination);

/// <summary>Raw IPv6/TCP socket abstraction, symmetric with <see cref="IRawTcpSocket"/> for IPv4.</summary>
internal interface IRawTcpSocket6 : IDisposable
{
    Exception? CleanupError { get; }
    Exception? ReceiveError { get; }
    bool IsClosed { get; }
    void Start(Action<Ipv6Address, ushort, ReadOnlySpan<byte>> onPacket, Action onClosed);
    void Send(ReadOnlySpan<byte> packet, Ipv6Address destination);
    void Close();
}

/// <summary>IPv6 raw transport entry point, mirroring <see cref="RawTcpSocket"/>.</summary>
internal static class RawTcpSocket6
{
    public static IRawTcpSocket6 Open(ushort port, Ipv6Address? localAddress = null)
    {
        if (port == 0)
            throw new ArgumentOutOfRangeException(nameof(port), "the local TCP port must be non-zero");
        FakeTcpPlatform.EnsureSupported(AddressFamily.InterNetworkV6, "fake-TCP IPv6 raw sockets");
        if (OperatingSystem.IsLinux())
            return LinuxRawTcpSocket.Open6(port, localAddress);
        if (OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64)
            return WindowsRawTcpSocket.Open6(port, localAddress);
        throw new PlatformNotSupportedException("fake-TCP IPv6 raw sockets require Linux x64/arm64 or Windows x64");
    }
}
