namespace TsubasaSharp.FakeTcp;

/// <summary>
/// Production limits for the raw-socket wrappers. The public interoperability
/// harness sends single datagrams up to <see cref="Ipv4Tcp.MaxPayload"/> bytes, so
/// these deliberately differ from the conservative standalone endpoint defaults.
/// </summary>
internal static class FakeTcpDefaults
{
    public static ReliableTcpOptions CreateOptions() => new()
    {
        MaxSegmentPayload = Ipv4Tcp.MaxPayload,
        MaxSendBufferedBytes = 4 * Ipv4Tcp.MaxPayload,
        MaxSendBufferedSegments = 64,
        MaxReceiveBufferedBytes = 4 * Ipv4Tcp.MaxPayload,
        MaxReceiveBufferedSegments = 64,
        MaxDeliveredDatagrams = 256,
        MaxOutgoingPackets = 1024,
        InitialRto = TimeSpan.FromMilliseconds(300),
        MaxRto = TimeSpan.FromSeconds(5),
    };
}
