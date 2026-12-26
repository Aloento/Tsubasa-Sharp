using System.Globalization;

namespace TsubasaSharp.FakeTcp;

/// <summary>Builds the WinDivert filter used by a Windows fake-TCP raw-socket endpoint.</summary>
internal static class WinDivertFilter
{
    /// <summary>
    /// Intercepts inbound and loopback IPv4/TCP traffic addressed to the endpoint's local port
    /// and, when supplied, local address. Outbound traffic is not captured so the higher-priority
    /// send handle can inject segments, including resets, to remote peers without self-blocking.
    /// The receive handle consumes matching packets instead of re-injecting them.
    /// </summary>
    public static string Build(ushort port, Ipv4Address? localAddress = null)
    {
        if (port == 0)
            throw new ArgumentOutOfRangeException(nameof(port), "the local TCP port must be non-zero");

        string portText = port.ToString(CultureInfo.InvariantCulture);
        string destination = localAddress is Ipv4Address address
            ? " and ip.DstAddr == " + address.ToString()
            : string.Empty;
        return $"ip and tcp and (inbound or loopback) and tcp.DstPort == {portText}{destination}";
    }

    /// <summary>
    /// IPv6 form of <see cref="Build"/>: matches the IPv6 layer selector and, when an address is
    /// supplied, ipv6.DstAddr. Outbound traffic is still left to the send handle's injection.
    /// </summary>
    public static string Build6(ushort port, Ipv6Address? localAddress = null)
    {
        if (port == 0)
            throw new ArgumentOutOfRangeException(nameof(port), "the local TCP port must be non-zero");

        string portText = port.ToString(CultureInfo.InvariantCulture);
        string destination = localAddress is Ipv6Address address
            ? " and ipv6.DstAddr == " + address.ToString()
            : string.Empty;
        return $"ipv6 and tcp and (inbound or loopback) and tcp.DstPort == {portText}{destination}";
    }
}
