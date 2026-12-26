using TsubasaSharp.L3Vpn;

namespace TsubasaSharp.Vpn;

/// <summary>
/// What a gateway lets its clients do with inner IP packets. Immutable; validated when
/// a <see cref="VpnGatewayCore"/> is created.
/// </summary>
public sealed record VpnGatewayPolicy
{
    /// <summary>Forward client packets that are for no connected client to the gateway forwarder.</summary>
    public bool EnableGateway { get; init; }

    /// <summary>Deliver packets whose destination is another connected client directly to that client.</summary>
    public bool EnableClientToClient { get; init; }

    /// <summary>Serve reliable streams, including clients configured with no inner addresses.</summary>
    public bool EnableStreams { get; init; } = true;

    /// <summary>Accept and deliver IPv6 inner packets.</summary>
    public bool EnableIpv6 { get; init; } = true;

    /// <summary>
    /// Destinations a gateway-forwarded packet may have. Empty means no destination is
    /// allowed: list the networks explicitly (for example 0.0.0.0/0 and ::/0 for a full tunnel).
    /// </summary>
    public IReadOnlyList<L3VpnCidr> GatewayAllowedNetworks { get; init; } = [];

    /// <summary>Destinations never forwarded to the gateway, even when an allow entry covers them.</summary>
    public IReadOnlyList<L3VpnCidr> GatewayDeniedNetworks { get; init; } = [];

    /// <summary>Most authenticated sessions open at once.</summary>
    public int MaxSessions { get; init; } = 64;

    /// <summary>A session with no inner traffic for this long is closed; <see cref="Timeout.InfiniteTimeSpan"/> disables reaping.</summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Largest inner IP packet accepted from a client.</summary>
    public int MaxPacketBytes { get; init; } = 65535;

    /// <summary>Validates the policy and returns it.</summary>
    public VpnGatewayPolicy Validate()
    {
        if (MaxSessions is < 1 or > 100_000)
            throw new ArgumentOutOfRangeException(nameof(MaxSessions), MaxSessions, "MaxSessions must be between 1 and 100000.");
        if (IdleTimeout != Timeout.InfiniteTimeSpan && IdleTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(IdleTimeout), IdleTimeout, "IdleTimeout must be positive or Timeout.InfiniteTimeSpan.");
        if (MaxPacketBytes is < 20 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(MaxPacketBytes), MaxPacketBytes, "MaxPacketBytes must be between 20 and 65535.");
        ValidateNetworks(GatewayAllowedNetworks, nameof(GatewayAllowedNetworks));
        ValidateNetworks(GatewayDeniedNetworks, nameof(GatewayDeniedNetworks));
        return this;
    }

    private static void ValidateNetworks(IReadOnlyList<L3VpnCidr> networks, string name)
    {
        if (networks is null) throw new ArgumentNullException(name);
        foreach (L3VpnCidr? network in networks)
        {
            if (network is null) throw new ArgumentException("A network entry cannot be null.", name);
        }
    }
}
