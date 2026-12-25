using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Buffers.Binary;

namespace TsubasaSharp.App.Avalonia.Platforms.Android;

/// <summary>An IPv4 route pushed to the Android VPN interface.</summary>
public readonly record struct TsubasaVpnRoute(IPAddress NetworkAddress, int PrefixLength)
{
    /// <summary>The default IPv4 default route (0.0.0.0/0).</summary>
    public static TsubasaVpnRoute DefaultRoute { get; } = new(IPAddress.Any, 0);

    /// <summary>Parses an IPv4 CIDR whose host bits must be zero.</summary>
    public static bool TryParse(string? text, out TsubasaVpnRoute route, out string error)
    {
        route = default;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "A route must not be empty.";
            return false;
        }

        var value = text.Trim();
        var slash = value.IndexOf('/');
        if (slash <= 0 || slash != value.LastIndexOf('/'))
        {
            error = $"Route '{value}' must be an IPv4 CIDR such as 0.0.0.0/0.";
            return false;
        }

        if (!TsubasaVpnOptions.TryParseIPv4Literal(value[..slash], out var network) ||
            !(network.Equals(IPAddress.Any) || TsubasaVpnOptions.IsUsableUnicastAddress(network)))
        {
            error = $"Route '{value}' does not contain a valid IPv4 network address.";
            return false;
        }

        var prefixText = value[(slash + 1)..];
        if (prefixText.Length == 0 ||
            !int.TryParse(prefixText, NumberStyles.None, CultureInfo.InvariantCulture, out var prefixLength) ||
            prefixLength is < 0 or > 32)
        {
            error = $"Route '{value}' must use a prefix length between 0 and 32.";
            return false;
        }

        if (TsubasaVpnOptions.HasHostBitsSet(network, prefixLength))
        {
            error = $"Route '{value}' has host bits set; use the network address for /{prefixLength}.";
            return false;
        }

        route = new TsubasaVpnRoute(network, prefixLength);
        return true;
    }

    public override string ToString() => $"{NetworkAddress}/{PrefixLength}";

    /// <summary>Returns true when this IPv4 CIDR contains <paramref name="address"/>.</summary>
    public bool Contains(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.AddressFamily != AddressFamily.InterNetwork ||
            NetworkAddress is null || NetworkAddress.AddressFamily != AddressFamily.InterNetwork ||
            PrefixLength is < 0 or > 32)
            return false;
        if (PrefixLength == 0)
            return true;
        uint network = BinaryPrimitives.ReadUInt32BigEndian(NetworkAddress.GetAddressBytes());
        uint value = BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());
        uint mask = uint.MaxValue << (32 - PrefixLength);
        return (network & mask) == (value & mask);
    }
}

/// <summary>Raised when VPN options are structurally invalid; the service reports Blocked/InvalidConfiguration.</summary>
public sealed class TsubasaVpnConfigurationException : Exception
{
    public TsubasaVpnConfigurationException(string message) : base(message)
    {
    }
}

/// <summary>
/// Immutable IPv4-only VPN interface configuration. Android 12+ is the minimum target and IPv6 stays off.
/// Values are validated again by <see cref="Validate"/> and by <see cref="TsubasaVpnOptionsStore"/>.
/// </summary>
public sealed class TsubasaVpnOptions
{
    public const int DefaultMtu = 1400;
    public const int MinimumMtu = 576;
    public const int MaximumMtu = 9000;
    public const int MaximumRoutes = 64;
    public const int MaximumDnsServers = 4;
    public const int MaximumPerAppPackages = 256;
    // A /30 leaves a peer address inside the tunnel subnet. Android's DNS server is that peer: queries enter
    // the TUN and are answered by the in-process resolver instead of leaking to an OS-selected resolver.
    public const string DefaultIpv4Address = "10.111.222.1";
    public const int DefaultIpv4PrefixLength = 30;
    public const string DefaultRoutes = "0.0.0.0/0";
    public const string DefaultDnsServers = "1.1.1.1,9.9.9.9";
    public const bool DefaultBlockingIo = false;
    public const int MaximumRoutingRulesBytes = 1_048_576;
    /// <summary>The all-proxy default used when no routing rules are supplied.</summary>
    public const string DefaultRoutingRules = "GROUP g type=manual nodes=relay selected=relay\nRULE MATCH,PROXY(g)";

    public required string SessionName { get; init; }

    public required IPAddress Ipv4Address { get; init; }

    public required int Ipv4PrefixLength { get; init; }

    public required IReadOnlyList<TsubasaVpnRoute> Routes { get; init; }

    public required IReadOnlyList<IPAddress> DnsServers { get; init; }

    /// <summary>When non-empty, only these packages are routed through the VPN.</summary>
    public IReadOnlyList<string> AllowedPackages { get; init; } = Array.Empty<string>();

    /// <summary>When non-empty, these packages bypass the VPN. Mutually exclusive with <see cref="AllowedPackages"/>.</summary>
    public IReadOnlyList<string> DisallowedPackages { get; init; } = Array.Empty<string>();

    public required int Mtu { get; init; }

    /// <summary>
    /// Whether the TUN descriptor is handed to the engine in blocking mode. The Android data plane polls the
    /// descriptor through android.system.Os, so it requires false (non-blocking).
    /// </summary>
    public required bool BlockingIo { get; init; }

    /// <summary>
    /// Optional rule-language text. Null or whitespace means <see cref="DefaultRoutingRules"/> (all proxy).
    /// Supported rules are MATCH, DOMAIN, DOMAIN-SUFFIX, DOMAIN-KEYWORD, regex-free GEOSITE sites and
    /// domain-only RULE-SET datasets with PROXY(group) or REJECT actions; DIRECT and IP/port/process rules
    /// are refused fail-closed by <see cref="Validate"/>.
    /// </summary>
    public string RoutingRules { get; init; } = DefaultRoutingRules;

    /// <summary>
    /// Computes the other usable IPv4 address in this narrow tunnel subnet. It is the DNS sink pushed to
    /// VpnService.Builder; a /31 or /32 has no peer and is rejected by <see cref="Validate"/>.
    /// </summary>
    public bool TryGetTunnelPeerAddress(out IPAddress? peerAddress)
    {
        peerAddress = null;
        if (Ipv4Address is null || Ipv4Address.AddressFamily != AddressFamily.InterNetwork ||
            Ipv4PrefixLength is < 1 or > 32)
            return false;

        var bytes = Ipv4Address.GetAddressBytes();
        var value = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes);
        var mask = uint.MaxValue << (32 - Ipv4PrefixLength);
        var network = value & mask;
        var broadcast = network | ~mask;
        if (value == network || value == broadcast)
            return false;

        var candidate = value + 1;
        if (candidate >= broadcast)
            candidate = value - 1;
        if (candidate <= network || candidate >= broadcast)
            return false;

        Span<byte> candidateBytes = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(candidateBytes, candidate);
        peerAddress = new IPAddress(candidateBytes);
        return true;
    }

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
        // IPAddress.TryParse accepts shorthand forms ("1.1.1"); require a canonical dotted quad.
        if (!string.Equals(parsed.ToString(), value, StringComparison.Ordinal))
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
        // Reject this-network (0/8), loopback (127/8), multicast (224/4) and reserved/broadcast (240/4).
        return bytes[0] != 0 && bytes[0] != 127 && bytes[0] < 224;
    }

    internal static bool HasHostBitsSet(IPAddress address, int prefixLength)
    {
        if (prefixLength <= 0)
            return false;
        var bytes = address.GetAddressBytes();
        if (bytes.Length != 4)
            return true;
        var bits = ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
        var mask = uint.MaxValue << (32 - prefixLength);
        return (bits & ~mask) != 0;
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
        if (!options.TryGetTunnelPeerAddress(out _))
            throw new TsubasaVpnConfigurationException("The VPN IPv4 subnet must be at least /30 so a tunnel peer can be used as the DNS sink.");

        if (options.Routes is null || options.Routes.Count == 0)
            throw new TsubasaVpnConfigurationException("At least one IPv4 route must be configured.");
        if (options.Routes.Count > TsubasaVpnOptions.MaximumRoutes)
            throw new TsubasaVpnConfigurationException($"At most {TsubasaVpnOptions.MaximumRoutes} IPv4 routes may be configured.");
        var seenRoutes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var route in options.Routes)
        {
            var network = route.NetworkAddress;
            if (route.PrefixLength is < 0 or > 32 || network is null ||
                !(network.Equals(IPAddress.Any) || TsubasaVpnOptions.IsUsableUnicastAddress(network)) ||
                TsubasaVpnOptions.HasHostBitsSet(network, route.PrefixLength))
                throw new TsubasaVpnConfigurationException($"Route '{route}' is not a canonical IPv4 network.");
            if (!seenRoutes.Add(route.ToString()))
                throw new TsubasaVpnConfigurationException($"Route '{route}' is listed more than once.");
        }

        if (options.DnsServers is null || options.DnsServers.Count == 0)
            throw new TsubasaVpnConfigurationException("At least one IPv4 DNS server must be configured.");
        if (options.DnsServers.Count > TsubasaVpnOptions.MaximumDnsServers)
            throw new TsubasaVpnConfigurationException($"At most {TsubasaVpnOptions.MaximumDnsServers} IPv4 DNS servers may be configured.");
        var seenDns = new HashSet<string>(StringComparer.Ordinal);
        foreach (var dns in options.DnsServers)
        {
            if (dns is null || !TsubasaVpnOptions.IsUsableUnicastAddress(dns))
                throw new TsubasaVpnConfigurationException("Every DNS server must be a usable IPv4 address.");
            if (!seenDns.Add(dns.ToString()))
                throw new TsubasaVpnConfigurationException($"DNS server '{dns}' is listed more than once.");
        }

        if (options.Mtu is < TsubasaVpnOptions.MinimumMtu or > TsubasaVpnOptions.MaximumMtu)
            throw new TsubasaVpnConfigurationException($"The VPN MTU must be between {TsubasaVpnOptions.MinimumMtu} and {TsubasaVpnOptions.MaximumMtu}.");

        if (options.BlockingIo)
            throw new TsubasaVpnConfigurationException("The Android VPN engine requires non-blocking, poll-driven TUN I/O (blocking_io=false).");

        if (options.AllowedPackages is null || options.DisallowedPackages is null)
            throw new TsubasaVpnConfigurationException("The per-app VPN package lists must not be null.");
        ValidatePackages(options.AllowedPackages, "allowed");
        ValidatePackages(options.DisallowedPackages, "disallowed");
        if (options.AllowedPackages.Count > 0 && options.DisallowedPackages.Count > 0)
            throw new TsubasaVpnConfigurationException("Per-app allow and disallow lists are mutually exclusive; configure only one of them.");

        // Compiles the user rules and rejects unsupported actions/types before any service start.
        _ = TsubasaVpnRoutingRules.Compile(options.RoutingRules);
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
