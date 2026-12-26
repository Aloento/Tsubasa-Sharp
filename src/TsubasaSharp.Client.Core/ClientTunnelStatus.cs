namespace TsubasaSharp.Client.Core;

/// <summary>
/// Point-in-time facts reported by a mobile Layer 3 TUN adapter. Addresses, local IPv6 policy,
/// MTU, and counters are the locally applied values, not remote state.
/// </summary>
/// <param name="Ipv4Address">Local IPv4 address assigned to the platform tunnel interface.</param>
/// <param name="Ipv4PrefixLength">IPv4 prefix length installed with the local interface address.</param>
/// <param name="Ipv6Address">Local IPv6 address installed when IPv6 is enabled; null otherwise.</param>
/// <param name="Ipv6PrefixLength">IPv6 prefix length installed when IPv6 is enabled; zero otherwise.</param>
/// <param name="Ipv6Enabled">True when the local interface carries IPv6; false means captured IPv6 is dropped locally.</param>
/// <param name="Mtu">Local TUN interface MTU.</param>
/// <param name="PacketsToTunnel">Raw IP packets accepted from the platform TUN device for the client runtime.</param>
/// <param name="PacketsFromTunnel">Raw IP packets received from the client runtime and written to the platform TUN device.</param>
/// <param name="BytesToTunnel">Raw IP payload bytes accepted from the platform TUN device.</param>
/// <param name="BytesFromTunnel">Raw IP payload bytes written to the platform TUN device.</param>
/// <param name="LocalDrops">Packets dropped locally, including traffic for an inactive address family or a full send queue.</param>
/// <param name="Active">True while the raw-IP adapter is exchanging packets.</param>
public sealed record ClientTunnelStatus(
    string Ipv4Address,
    int Ipv4PrefixLength,
    string? Ipv6Address,
    int Ipv6PrefixLength,
    bool Ipv6Enabled,
    int Mtu,
    long PacketsToTunnel,
    long PacketsFromTunnel,
    long BytesToTunnel,
    long BytesFromTunnel,
    long LocalDrops,
    bool Active)
{
    /// <summary>True when an IPv6 address is installed and IPv6 is active on the local interface.</summary>
    public bool Ipv6Active => Ipv6Enabled && !string.IsNullOrWhiteSpace(Ipv6Address);

    /// <summary>True when the adapter must drop captured IPv6 traffic because no IPv6 interface is installed.</summary>
    public bool Ipv6BlockedLocally => !Ipv6Active;
}
