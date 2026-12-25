using System.Net;
using System.Text.Json;

namespace TsubasaSharp.TunnelHost;

/// <summary>Platform-neutral inputs needed to install and later remove OS ownership for one TUN session.</summary>
public sealed record TunnelPlatformRequest
{
    public required string InterfaceName { get; init; }
    public required IPAddress TunnelAddress { get; init; }
    public required int PrefixLength { get; init; }
    public required int Mtu { get; init; }
    public required IReadOnlyList<IPAddress> DnsServers { get; init; }
    /// <summary>Effective non-loopback IPv4 addresses that must bypass the two half-default routes.</summary>
    public required IReadOnlyList<IPAddress> BypassAddresses { get; init; }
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
