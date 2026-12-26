using System.Runtime.InteropServices;

namespace TsubasaSharp.FakeTcp;

/// <summary>Selects the raw IPv4/TCP transport for the current process and architecture.</summary>
internal sealed class RawTcpSocket : IRawTcpSocket
{
    private readonly IRawTcpSocket _transport;

    private RawTcpSocket(IRawTcpSocket transport) => _transport = transport;

    public Exception? CleanupError => _transport.CleanupError;
    public Exception? ReceiveError => _transport.ReceiveError;
    public bool IsClosed => _transport.IsClosed;

    public static RawTcpSocket Open(ushort port, Ipv4Address? localAddress = null)
    {
        FakeTcpPlatform.EnsureSupported("fake-TCP raw socket");
        if (OperatingSystem.IsLinux())
            return new RawTcpSocket(LinuxRawTcpSocket.Open(port, localAddress));
        if (OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64)
            return new RawTcpSocket(WindowsRawTcpSocket.Open(port, localAddress));
        throw new PlatformNotSupportedException("fake-TCP raw socket is not implemented for this operating system and architecture.");
    }

    public void Start(Action<Ipv4Address, ushort, ReadOnlySpan<byte>> onPacket, Action onClosed) =>
        _transport.Start(onPacket, onClosed);

    public void Send(ReadOnlySpan<byte> packet, Ipv4Address destination) => _transport.Send(packet, destination);

    public void Close() => _transport.Close();

    public void Dispose() => _transport.Dispose();
}
