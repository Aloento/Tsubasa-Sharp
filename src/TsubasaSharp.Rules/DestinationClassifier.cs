using System.Net;

namespace TsubasaSharp.Rules;

/// <summary>
/// Classifies destination IP addresses into the ranges the engine always protects, the non-public ranges that
/// go DIRECT by default, and ordinary public addresses. Classification is purely syntactic: no lookup, no DNS,
/// no network access. IPv4-mapped IPv6 input is normalized to IPv4 first. Unknown (null) addresses have scope
/// <see cref="DestinationScope.Unknown"/> and never trigger the protection override.
/// </summary>
public static class DestinationClassifier
{
    private static readonly IpCidr[] ProtectedRanges =
    [
        IpCidr.Parse("0.0.0.0/8"),
        IpCidr.Parse("127.0.0.0/8"),
        IpCidr.Parse("169.254.0.0/16"),
        IpCidr.Parse("224.0.0.0/4"),
        IpCidr.Parse("255.255.255.255/32"),
        IpCidr.Parse("::/128"),
        IpCidr.Parse("::1/128"),
        IpCidr.Parse("fe80::/10"),
        IpCidr.Parse("ff00::/8"),
    ];

    private static readonly IpCidr[] PrivateRanges =
    [
        IpCidr.Parse("10.0.0.0/8"),
        IpCidr.Parse("172.16.0.0/12"),
        IpCidr.Parse("192.168.0.0/16"),
        IpCidr.Parse("100.64.0.0/10"),
        IpCidr.Parse("fc00::/7"),
    ];

    public static DestinationScope Classify(IPAddress? address)
    {
        address = IpAddressUtil.Normalize(address);
        if (address is null)
        {
            return DestinationScope.Unknown;
        }

        foreach (IpCidr range in ProtectedRanges)
        {
            if (range.Contains(address))
            {
                return DestinationScope.Protected;
            }
        }

        foreach (IpCidr range in PrivateRanges)
        {
            if (range.Contains(address))
            {
                return DestinationScope.Private;
            }
        }

        return DestinationScope.Public;
    }

    /// <summary>True for loopback, link-local, multicast, broadcast and unspecified ranges that are never proxied.</summary>
    public static bool IsProtected(IPAddress? address) => Classify(address) == DestinationScope.Protected;

    /// <summary>
    /// True only for RFC 1918, shared (100.64.0.0/10) and unique-local (fc00::/7) ranges that default to DIRECT.
    /// Protected ranges are reported by <see cref="IsProtected"/>, not by this method.
    /// </summary>
    public static bool IsPrivate(IPAddress? address) => Classify(address) == DestinationScope.Private;

    /// <summary>The protected CIDR that contains the address, or null when the address is not protected.</summary>
    public static string? DescribeProtection(IPAddress? address)
    {
        address = IpAddressUtil.Normalize(address);
        if (address is null)
        {
            return null;
        }

        foreach (IpCidr range in ProtectedRanges)
        {
            if (range.Contains(address))
            {
                return range.ToString();
            }
        }

        return null;
    }
}
