namespace TsubasaSharp.Client.Net;

/// <summary>Classification of an IP destination. Only <see cref="Public"/> may be proxied.</summary>
public enum DestinationClass : byte
{
    Public = 0,
    Unspecified,
    Loopback,
    LinkLocal,
    Multicast,
    Broadcast,
}

/// <summary>
/// Protected-destination classifier. The IPv4 0.0.0.0/8 "this network" range (including 0.0.0.0),
/// loopback, link-local, multicast and broadcast destinations (and IPv4-mapped IPv6 forms of those
/// IPv4 ranges) are never proxied.
/// </summary>
public static class ProtectedDestination
{
    public static DestinationClass Classify(IpAddress address)
    {
        if (address.IsIPv4MappedToIPv6) return Classify(address.MapToIPv4());
        if (address.IsIPv4)
        {
            // Rules' DestinationClassifier protects all of 0.0.0.0/8, not just the exact unspecified
            // address; keep the data-plane gates consistent so 0.x cannot fall through to DIRECT.
            Span<byte> octets = stackalloc byte[4];
            address.TryWriteTo(octets, out _);
            if (octets[0] == 0) return DestinationClass.Unspecified;
            if (address.IsLoopback) return DestinationClass.Loopback;
            if (address.IsLinkLocal) return DestinationClass.LinkLocal;
            if (address.IsMulticast) return DestinationClass.Multicast;
            if (address.IsBroadcast) return DestinationClass.Broadcast;
            return DestinationClass.Public;
        }

        if (address.IsUnspecified) return DestinationClass.Unspecified;
        if (address.IsLoopback) return DestinationClass.Loopback;
        if (address.IsLinkLocal) return DestinationClass.LinkLocal;
        if (address.IsMulticast) return DestinationClass.Multicast;
        return DestinationClass.Public;
    }

    /// <summary>True when the destination must be dropped/bypassed and never sent to a proxy transport.</summary>
    public static bool IsProtected(IpAddress address) => Classify(address) != DestinationClass.Public;
}
