using System.Globalization;
using System.Net;
using System.Net.Sockets;
using TsubasaSharp.Client.Core.Tunneling;

namespace TsubasaSharp.App.Avalonia.Platforms.Android;

/// <summary>Raised when VPN options are structurally invalid; the service reports Blocked/InvalidConfiguration.</summary>
public sealed class TsubasaVpnConfigurationException : Exception
{
    public TsubasaVpnConfigurationException(string message) : base(message)
    {
    }
}

/// <summary>
/// Immutable local interface settings for the Layer 3 VPN. The TUN exchanges complete raw IP packets;
/// server profile policy and session state come from the registered native runtime, not from these options.
/// Values are validated again by <see cref="Validate"/> and by <see cref="TsubasaVpnOptionsStore"/>.
/// </summary>
public sealed class TsubasaVpnOptions
{
    public const int DefaultMtu = TunnelInterfacePlanner.DefaultMtu;
    public const int MinimumMtu = TunnelInterfacePlanner.MinimumMtu;
    public const int MaximumMtu = TunnelInterfacePlanner.MaximumMtu;
    public const int MaximumPerAppPackages = 256;
    public const string DefaultIpv4Address = "10.111.222.1";
    public const int DefaultIpv4PrefixLength = 30;
    public const string DefaultIpv6Address = "fd74:7375:6261::1";
    public const int DefaultIpv6PrefixLength = 64;
    public const bool DefaultEnableIpv6 = true;

    public required string SessionName { get; init; }

    public required IPAddress Ipv4Address { get; init; }

    public required int Ipv4PrefixLength { get; init; }

    /// <summary>When non-empty, only these packages are routed through the VPN.</summary>
    public IReadOnlyList<string> AllowedPackages { get; init; } = Array.Empty<string>();

    /// <summary>When non-empty, these packages bypass the VPN. Mutually exclusive with <see cref="AllowedPackages"/>.</summary>
    public IReadOnlyList<string> DisallowedPackages { get; init; } = Array.Empty<string>();

    public required int Mtu { get; init; }

    /// <summary>
    /// Local IPv6 capture policy. When false, the TUN installs local drop routes and the adapter discards
    /// IPv6 packets without sending them through the raw-IP client session.
    /// </summary>
    public bool EnableIpv6 { get; init; } = DefaultEnableIpv6;

    /// <summary>The tunnel-local IPv6 interface address used when <see cref="EnableIpv6"/> is true.</summary>
    public IPAddress Ipv6Address { get; init; } = IPAddress.Parse(DefaultIpv6Address);

    /// <summary>The tunnel-local IPv6 prefix length.</summary>
    public int Ipv6PrefixLength { get; init; } = DefaultIpv6PrefixLength;

    /// <summary>Throws <see cref="TsubasaVpnConfigurationException"/> when the configuration is not safe to apply.</summary>
    public void Validate() => TsubasaVpnOptionsValidator.Validate(this);

    internal static bool TryParseIPv4Literal(string? text, out IPAddress address)
    {
        address = IPAddress.None;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var value = text.Trim();
        if (!IPAddress.TryParse(value, out var parsed) || parsed.AddressFamily != AddressFamily.InterNetwork)
            return false;
        // Require a canonical dotted quad instead of accepting shorthand forms.
        if (!string.Equals(parsed.ToString(), value, StringComparison.Ordinal))
            return false;
        address = parsed;
        return true;
    }

    internal static bool TryParseIPv6Literal(string? text, out IPAddress address)
    {
        address = IPAddress.IPv6None;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var value = text.Trim();
        if (!IPAddress.TryParse(value, out var parsed) || parsed.AddressFamily != AddressFamily.InterNetworkV6)
            return false;
        if (parsed.IsIPv4MappedToIPv6 || parsed.ScopeId != 0)
            return false;
        if (!string.Equals(parsed.ToString(), value, StringComparison.OrdinalIgnoreCase))
            return false;
        address = parsed;
        return true;
    }

    internal static bool IsUsableUnicastAddress(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
            return false;
        var bytes = address.GetAddressBytes();
        if (bytes.Length != 4)
            return false;
        // Reject this-network, loopback, multicast and reserved/broadcast ranges.
        return bytes[0] != 0 && bytes[0] != 127 && bytes[0] < 224;
    }

    internal static bool IsUsableIpv6UnicastAddress(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6 || address.IsIPv4MappedToIPv6 || address.ScopeId != 0)
            return false;
        return !address.Equals(IPAddress.IPv6Any) && !IPAddress.IsLoopback(address) &&
               !address.IsIPv6Multicast && !address.IsIPv6LinkLocal && !address.IsIPv6SiteLocal;
    }
}

internal static class TsubasaVpnOptionsValidator
{
    public static void Validate(TsubasaVpnOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var sessionName = options.SessionName;
        if (string.IsNullOrWhiteSpace(sessionName))
            throw new TsubasaVpnConfigurationException("The VPN session name must not be empty.");
        if (sessionName.Length > 100)
            throw new TsubasaVpnConfigurationException("The VPN session name must not exceed 100 characters.");
        foreach (var character in sessionName)
        {
            if (char.IsControl(character))
                throw new TsubasaVpnConfigurationException("The VPN session name must not contain control characters.");
        }

        var address = options.Ipv4Address;
        if (address is null || !TsubasaVpnOptions.IsUsableUnicastAddress(address))
            throw new TsubasaVpnConfigurationException("The VPN IPv4 address must be a usable unicast IPv4 address.");
        if (options.Ipv4PrefixLength is < 1 or > 32)
            throw new TsubasaVpnConfigurationException("The VPN IPv4 address prefix length must be between 1 and 32.");

        var ipv6Address = options.Ipv6Address;
        if (ipv6Address is null || !TsubasaVpnOptions.IsUsableIpv6UnicastAddress(ipv6Address))
            throw new TsubasaVpnConfigurationException("The VPN IPv6 address must be a usable unicast IPv6 address.");
        if (options.Ipv6PrefixLength is < 1 or > 128)
            throw new TsubasaVpnConfigurationException("The VPN IPv6 address prefix length must be between 1 and 128.");

        if (options.Mtu is < TsubasaVpnOptions.MinimumMtu or > TsubasaVpnOptions.MaximumMtu)
            throw new TsubasaVpnConfigurationException($"The VPN MTU must be between {TsubasaVpnOptions.MinimumMtu} and {TsubasaVpnOptions.MaximumMtu}.");

        if (options.AllowedPackages is null || options.DisallowedPackages is null)
            throw new TsubasaVpnConfigurationException("The per-app VPN package lists must not be null.");
        ValidatePackages(options.AllowedPackages, "allowed");
        ValidatePackages(options.DisallowedPackages, "disallowed");
        if (options.AllowedPackages.Count > 0 && options.DisallowedPackages.Count > 0)
            throw new TsubasaVpnConfigurationException("Per-app allow and disallow lists are mutually exclusive; configure only one of them.");
    }

    private static void ValidatePackages(IReadOnlyList<string> packages, string listName)
    {
        if (packages.Count > TsubasaVpnOptions.MaximumPerAppPackages)
            throw new TsubasaVpnConfigurationException($"At most {TsubasaVpnOptions.MaximumPerAppPackages} packages may be listed in the {listName} list.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var packageName in packages)
        {
            if (!IsValidPackageName(packageName))
                throw new TsubasaVpnConfigurationException($"The {listName} package name '{packageName}' is not a valid Android package name.");
            if (!seen.Add(packageName))
                throw new TsubasaVpnConfigurationException($"The {listName} package name '{packageName}' is listed more than once.");
        }
    }

    private static bool IsValidPackageName(string? packageName)
    {
        if (string.IsNullOrEmpty(packageName) || packageName.Length > 255)
            return false;
        var segments = packageName.Split('.');
        if (segments.Length < 2)
            return false;
        foreach (var segment in segments)
        {
            if (segment.Length == 0 || !char.IsAsciiLetter(segment[0]))
                return false;
            foreach (var character in segment)
            {
                if (!char.IsAsciiLetterOrDigit(character) && character != '_')
                    return false;
            }
        }
        return true;
    }
}
