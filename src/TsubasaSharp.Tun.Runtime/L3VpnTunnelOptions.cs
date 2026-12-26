using TsubasaSharp.L3Vpn;

namespace TsubasaSharp.Tun.Runtime;

/// <summary>Opt-in Layer 3 VPN tunnel settings layered on top of the authenticated relay stream.</summary>
public sealed class L3VpnTunnelOptions
{
    /// <summary>Client identity, optional IPv6 identity and MTU offered during the TSLV/1 hello.</summary>
    public L3VpnClientOptions Client { get; init; } = new();

    /// <summary>Largest raw IP packet accepted from the device and the relay. Defaults to the protocol ceiling.</summary>
    public int MaxPacketBytes { get; init; } = L3VpnProtocol.MaxPacketBytes;

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Client);
        Client.Validate();
        if (MaxPacketBytes < Client.Mtu || MaxPacketBytes > L3VpnProtocol.MaxPacketBytes)
            throw new ArgumentOutOfRangeException(nameof(MaxPacketBytes), "MaxPacketBytes must cover the offer MTU and stay within the TSLV/1 packet ceiling.");
    }
}
