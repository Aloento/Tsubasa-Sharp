using System.Globalization;

namespace TsubasaSharp.FakeTcp;

/// <summary>Builds the WinDivert filter used by a Windows fake-TCP raw-socket endpoint.</summary>
internal static class WinDivertFilter
{
    /// <summary>
    /// Captures IPv4/TCP segments addressed to the endpoint's local port and, when supplied,
    /// local address. Outbound kernel RSTs from the port are dropped; RSTs injected by this
    /// transport carry the impostor flag and pass through. The receive handle consumes matching
    /// packets instead of re-injecting them, while the higher-priority send handle feeds its
    /// injected packets back to the lower-priority receive/RST path.
    /// </summary>
    public static string Build(ushort port, Ipv4Address? localAddress = null)
    {
        if (port == 0)
            throw new ArgumentOutOfRangeException(nameof(port), "the local TCP port must be non-zero");

        string portText = port.ToString(CultureInfo.InvariantCulture);
        string destination = localAddress is Ipv4Address address
            ? " and ip.DstAddr == " + address.ToString()
            : string.Empty;
        return $"ip and tcp and ((tcp.DstPort == {portText} and (inbound or loopback){destination}) or " +
               $"(outbound and not impostor and tcp.SrcPort == {portText} and tcp.Rst))";
    }
}
