using System.Net;
using System.Text.Json;
using TsubasaSharp.Tun.Runtime;

namespace TsubasaSharp.TunnelHost;

/// <summary>Platform-neutral inputs needed to install and later remove OS ownership for one TUN session.</summary>
public sealed record TunnelPlatformRequest
{
    public required string InterfaceName { get; init; }
    public required IPAddress TunnelAddress { get; init; }
    public required int PrefixLength { get; init; }
    /// <summary>When true, the platform also owns IPv6 routes, and (unless <see cref="BlockIpv6"/> is set) an IPv6 tunnel address, IPv6 DNS and IPv6 bypass endpoints.</summary>
    public bool EnableIpv6 { get; init; }
    /// <summary>
    /// True when the peer denied IPv6: the platform captures and restores existing IPv6 state, installs
    /// the IPv6 half-default routes toward the TUN device but assigns no IPv6 identity or DNS, so the OS
    /// sends IPv6 traffic into the tunnel where the client drops it locally. Requires <see cref="EnableIpv6"/>.
    /// </summary>
    public bool BlockIpv6 { get; init; }
    /// <summary>Local IPv6 tunnel address when <see cref="EnableIpv6"/> is true; null while IPv6 is disabled.</summary>
    public IPAddress? Ipv6TunnelAddress { get; init; }
    /// <summary>Prefix length for <see cref="Ipv6TunnelAddress"/>; zero while IPv6 is disabled.</summary>
    public int Ipv6PrefixLength { get; init; }
    public required int Mtu { get; init; }
    /// <summary>DNS servers written to the OS for this TUN interface (the in-tunnel sink when configured).</summary>
    public required IReadOnlyList<IPAddress> DnsServers { get; init; }
    /// <summary>Effective non-loopback IPv4/IPv6 addresses that must bypass the half-default routes.</summary>
    public required IReadOnlyList<IPAddress> BypassAddresses { get; init; }
    /// <summary>DNS ownership backend for Linux platforms; defaults to resolvectl. Other platforms require Resolvectl.</summary>
    public LinuxDnsBackend LinuxDnsBackend { get; init; } = LinuxDnsBackend.Resolvectl;
}

/// <summary>
/// Read-only captured OS state plus its platform identifier. <see cref="OriginalState"/> is a platform-owned
/// JSON value that is journaled verbatim and handed back to <see cref="ITunnelPlatform.RestoreAsync"/>.
/// It must not contain credentials or packet payloads.
/// </summary>
public sealed record TunnelPlatformSnapshot
{
    public required string PlatformId { get; init; }
    public required string InterfaceName { get; init; }
    public required JsonElement OriginalState { get; init; }
}

/// <summary>
/// Boundary between the TUN host lifecycle and privileged OS networking. Implementations must make
/// <see cref="CaptureAsync"/> read-only, <see cref="ApplyAsync"/> journal-ready and idempotent enough to
/// roll back after a partial apply, and <see cref="RestoreAsync"/> idempotent for crash recovery.
/// </summary>
public interface ITunnelPlatform
{
    /// <summary>Stable identifier written into the journal; recovery refuses a mismatched platform.</summary>
    string Id { get; }

    /// <summary>Captures original OS state without changing routes, DNS, addresses or interface settings.</summary>
    ValueTask<TunnelPlatformSnapshot> CaptureAsync(TunnelPlatformRequest request, CancellationToken cancellationToken = default);

    /// <summary>Applies interface, routes and DNS. The caller has already durably written the journal.</summary>
    ValueTask ApplyAsync(TunnelPlatformSnapshot original, TunnelPlatformRequest request, CancellationToken cancellationToken = default);

    /// <summary>Restores the captured state, tolerating already-removed items after a partial apply or crash.</summary>
    ValueTask RestoreAsync(TunnelPlatformSnapshot original, TunnelPlatformRequest request, CancellationToken cancellationToken = default);

    /// <summary>True when this backend can construct a socket protector from captured upstream state.</summary>
    bool SupportsSocketProtection => false;

    /// <summary>
    /// Builds a direct-socket protector from a captured snapshot without mutating OS state. Returning null
    /// means the captured upstream identifiers are insufficient; callers must keep DIRECT paths fail-closed.
    /// </summary>
    ISocketProtector? CreateSocketProtector(TunnelPlatformSnapshot original, TunnelPlatformRequest request) => null;
}

/// <summary>Actionable failure from a platform adapter.</summary>
public sealed class TunnelPlatformException : Exception
{
    public TunnelPlatformException(string platformId, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        PlatformId = platformId;
    }

    public string PlatformId { get; }
}
