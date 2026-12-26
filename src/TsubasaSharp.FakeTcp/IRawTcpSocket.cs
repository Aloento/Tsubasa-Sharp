namespace TsubasaSharp.FakeTcp;

/// <summary>The operating-system raw IPv4/TCP transport used by the listener and connection.</summary>
internal interface IRawTcpSocket : IDisposable
{
    Exception? CleanupError { get; }
    Exception? ReceiveError { get; }
    bool IsClosed { get; }
    void Start(Action<Ipv4Address, ushort, ReadOnlySpan<byte>> onPacket, Action onClosed);
    void Send(ReadOnlySpan<byte> packet, Ipv4Address destination);
    void Close();
}
