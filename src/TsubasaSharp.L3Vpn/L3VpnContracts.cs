using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.L3Vpn;

/// <summary>Static client identity and MTU requested in the TSLV/1 hello.</summary>
public sealed class L3VpnClientOptions
{
    public IPAddress IPv4Address { get; init; } = IPAddress.Parse("10.111.222.1");
    public IPAddress? IPv6Address { get; init; }
    public int Mtu { get; init; } = L3VpnProtocol.DefaultMtu;

    /// <summary>Validates the client identity, optional IPv6 address and MTU range.</summary>
    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(IPv4Address);
        if (IPv4Address.AddressFamily != AddressFamily.InterNetwork) throw new ArgumentException("IPv4Address must be an IPv4 address.", nameof(IPv4Address));
        if (!L3VpnPacketCodec.IsUnicast(IPv4Address)) throw new ArgumentException("IPv4Address must be a unicast address.", nameof(IPv4Address));
        if (IPv6Address is not null)
        {
            if (IPv6Address.AddressFamily != AddressFamily.InterNetworkV6) throw new ArgumentException("IPv6Address must be an IPv6 address.", nameof(IPv6Address));
            if (!L3VpnPacketCodec.IsUnicast(IPv6Address)) throw new ArgumentException("IPv6Address must be a unicast address.", nameof(IPv6Address));
        }
        if (Mtu is < L3VpnProtocol.MinMtu or > L3VpnProtocol.MaxMtu) throw new ArgumentOutOfRangeException(nameof(Mtu), "Mtu must be in 576..65535.");
    }
}

/// <summary>Explicit server policy for the L3 VPN gateway. Every forwarded destination and client identity is allowlisted here.</summary>
public sealed class L3VpnGatewayOptions
{
    /// <summary>Networks from which a client identity may be declared. Required and non-empty.</summary>
    public IReadOnlyList<L3VpnCidr> ClientNetworks { get; init; } = [];
    /// <summary>Networks the gateway may forward client packets to. Required and non-empty.</summary>
    public IReadOnlyList<L3VpnCidr> AllowedNetworks { get; init; } = [];
    /// <summary>Addresses owned by the gateway that answer ICMP echo requests locally.</summary>
    public IReadOnlyList<IPAddress> LocalAddresses { get; init; } = [];
    public int MaxPacketBytes { get; init; } = L3VpnProtocol.MaxPacketBytes;
    public int MaxSessions { get; init; } = 64;
    public int Mtu { get; init; } = L3VpnProtocol.DefaultMtu;
    public bool EnableIcmpEcho { get; init; } = true;

    /// <summary>Validates required allowlists and all bounded gateway limits.</summary>
    public void Validate()
    {
        if (ClientNetworks is null || ClientNetworks.Count == 0) throw new ArgumentException("At least one client network must be allowlisted.", nameof(ClientNetworks));
        if (AllowedNetworks is null || AllowedNetworks.Count == 0) throw new ArgumentException("At least one destination network must be allowlisted.", nameof(AllowedNetworks));
        foreach (L3VpnCidr cidr in ClientNetworks) ArgumentNullException.ThrowIfNull(cidr, nameof(ClientNetworks));
        foreach (L3VpnCidr cidr in AllowedNetworks) ArgumentNullException.ThrowIfNull(cidr, nameof(AllowedNetworks));
        if (LocalAddresses is null) throw new ArgumentException("LocalAddresses must not be null.", nameof(LocalAddresses));
        foreach (IPAddress address in LocalAddresses)
        {
            ArgumentNullException.ThrowIfNull(address, nameof(LocalAddresses));
            if (!L3VpnPacketCodec.IsUnicast(address)) throw new ArgumentException("Each local address must be a unicast IPv4 or IPv6 address.", nameof(LocalAddresses));
        }
        if (MaxPacketBytes is < L3VpnProtocol.MinPacketBytes or > L3VpnProtocol.MaxPacketBytes) throw new ArgumentOutOfRangeException(nameof(MaxPacketBytes), "MaxPacketBytes must be in 576..65575.");
        if (MaxSessions is < 1 or > 4096) throw new ArgumentOutOfRangeException(nameof(MaxSessions), "MaxSessions must be in 1..4096.");
        if (Mtu is < L3VpnProtocol.MinMtu or > L3VpnProtocol.MaxMtu) throw new ArgumentOutOfRangeException(nameof(Mtu), "Mtu must be in 576..65535.");
    }
}

/// <summary>Bounded per-session packet delivery into an authenticated L3 VPN session.</summary>
public interface IL3VpnReturnPath
{
    IPAddress IPv4Address { get; }
    IPAddress? IPv6Address { get; }

    /// <summary>False once the owning session can no longer send return packets.</summary>
    bool IsAccepting => true;

    /// <summary>
    /// Sends one server-to-client IP packet after enforcing the return path rules: the destination
    /// must be owned by this session, the source must be unicast and allowlisted, locally owned, or
    /// owned by another registered client, and the packet must fit the negotiated limit.
    /// Returns false without throwing when the packet is rejected or the session is closed.
    /// </summary>
    ValueTask<bool> TrySendPacketAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default);
}

/// <summary>Server-side packet sink. The gateway has already performed handshake, source/destination and hop-limit checks.</summary>
public interface IL3VpnPacketForwarder
{
    /// <summary>Forwards one client packet. Implementations must not block indefinitely and must not mutate the buffer.</summary>
    ValueTask ForwardAsync(ReadOnlyMemory<byte> packet, IL3VpnReturnPath returnPath, CancellationToken cancellationToken = default);
}

public readonly record struct L3VpnGatewaySnapshot
{
    public int ActiveSessions { get; init; }
    public long TotalSessions { get; init; }
    public long RejectedSessions { get; init; }
    public long PacketsIn { get; init; }
    public long PacketsOut { get; init; }
    public long BytesIn { get; init; }
    public long BytesOut { get; init; }
    public long Forwarded { get; init; }
    public long EchoReplies { get; init; }
    public long DroppedPackets { get; init; }
    public long RejectedPackets { get; init; }
    public long ProtocolErrors { get; init; }
    public long ReturnDrops { get; init; }
    public long ForwarderErrors { get; init; }
}
