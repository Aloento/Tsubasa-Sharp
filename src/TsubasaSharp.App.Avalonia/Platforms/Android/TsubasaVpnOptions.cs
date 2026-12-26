using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.App.Avalonia.Platforms.Android;

/// <summary>An IPv4 or IPv6 route pushed to the Android VPN interface.</summary>
public readonly record struct TsubasaVpnRoute(IPAddress NetworkAddress, int PrefixLength)
{
    /// <summary>The default IPv4 default route (0.0.0.0/0).</summary>
    public static TsubasaVpnRoute DefaultRoute { get; } = new(IPAddress.Any, 0);

    /// <summary>The lower half of the IPv6 default route (::/1).</summary>
    public static TsubasaVpnRoute DefaultIpv6LowerHalf { get; } = new(IPAddress.IPv6Any, 1);

    /// <summary>The upper half of the IPv6 default route (8000::/1).</summary>
    public static TsubasaVpnRoute DefaultIpv6UpperHalf { get; } = new(IPAddress.Parse("8000::"), 1);

    /// <summary>Parses an IPv4 or IPv6 CIDR whose host bits must be zero.</summary>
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
            error = $"Route '{value}' must be an IP CIDR such as 0.0.0.0/0 or 2001:db8::/32.";
            return false;
        }

        if (!TsubasaVpnOptions.TryParseIPLiteral(value[..slash], out var network))
        {
            error = $"Route '{value}' does not contain a valid IP network address.";
            return false;
        }

        var isIpv4 = network.AddressFamily == AddressFamily.InterNetwork;
        if (isIpv4)
        {
            if (!(network.Equals(IPAddress.Any) || TsubasaVpnOptions.IsUsableUnicastAddress(network)))
            {
                error = $"Route '{value}' does not contain a valid IPv4 network address.";
                return false;
            }
        }
        else
        {
            if (!(network.Equals(IPAddress.IPv6Any) || TsubasaVpnOptions.IsUsableIpv6UnicastAddress(network)))
            {
                error = $"Route '{value}' does not contain a valid IPv6 network address.";
                return false;
            }
        }

        var maximumPrefix = isIpv4 ? 32 : 128;
        var prefixText = value[(slash + 1)..];
        if (prefixText.Length == 0 ||
            !int.TryParse(prefixText, NumberStyles.None, CultureInfo.InvariantCulture, out var prefixLength) ||
            prefixLength < 0 || prefixLength > maximumPrefix)
        {
            error = $"Route '{value}' must use a prefix length between 0 and {maximumPrefix}.";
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

    /// <summary>Returns true when this CIDR contains <paramref name="address"/> in the same address family.</summary>
    public bool Contains(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (NetworkAddress is null || address.AddressFamily != NetworkAddress.AddressFamily ||
            NetworkAddress.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
            return false;
        var maximumPrefix = NetworkAddress.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        if (PrefixLength is < 0 || PrefixLength > maximumPrefix)
            return false;
        if (PrefixLength == 0)
            return true;
        byte[] network = NetworkAddress.GetAddressBytes();
        byte[] value = address.GetAddressBytes();
        int fullBytes = PrefixLength / 8;
        int remainingBits = PrefixLength % 8;
        for (int index = 0; index < fullBytes; index++)
        {
            if (network[index] != value[index])
                return false;
        }
        if (remainingBits == 0)
            return true;
        byte mask = (byte)(0xFF << (8 - remainingBits));
        return (network[fullBytes] & mask) == (value[fullBytes] & mask);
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
/// Immutable dual-stack VPN interface configuration. Android 12+ is the minimum target. IPv6 is enabled
/// by default; disabling it keeps the interface, routes, DNS and pipeline IPv4-only.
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
    // A unique-local IPv6 subnet mirrors the iOS tunnel and provides the IPv6 DNS sink peer. Two /1
    // routes cover the IPv6 default route while remaining acceptable to Android's VpnService.Builder.
    public const string DefaultIpv6Address = "fd74:7375:6261::1";
    public const int DefaultIpv6PrefixLength = 64;
    public const string DefaultIpv6Routes = "::/1,8000::/1";
    public const string DefaultDnsServers = "1.1.1.1,9.9.9.9,2606:4700:4700::1111,2620:fe::fe";
    public const bool DefaultEnableIpv6 = true;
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
    /// When true (the default), the TUN carries IPv4 and IPv6, the shared pipeline allows IPv6, the
    /// resolver returns real A and AAAA addresses, and protocol DNS is resolved through the relay.
    /// When false, the TUN is IPv4-only and the resolver keeps the fake-IP IPv4 flow.
    /// </summary>
    public bool EnableIpv6 { get; init; } = DefaultEnableIpv6;

    /// <summary>The tunnel-local IPv6 interface address. The DNS sink is the next address in this subnet.</summary>
    public IPAddress Ipv6Address { get; init; } = IPAddress.Parse(DefaultIpv6Address);

    /// <summary>The IPv6 prefix length. At least /126 is required so the subnet contains a DNS sink peer.</summary>
    public int Ipv6PrefixLength { get; init; } = DefaultIpv6PrefixLength;

    /// <summary>The IPv6 routes pushed to Android; defaults to ::/1 and 8000::/1.</summary>
    public IReadOnlyList<TsubasaVpnRoute> Ipv6Routes { get; init; } = [TsubasaVpnRoute.DefaultIpv6LowerHalf, TsubasaVpnRoute.DefaultIpv6UpperHalf];

    /// <summary>
    /// Optional rule-language text. Null or whitespace means <see cref="DefaultRoutingRules"/> (all proxy).
    /// Supported rules are MATCH, DOMAIN, DOMAIN-SUFFIX, DOMAIN-KEYWORD, regex-free GEOSITE sites and
    /// domain-only RULE-SET datasets with PROXY(group) or REJECT actions; DIRECT and IP/port/process rules
    /// are refused fail-closed by <see cref="Validate"/>. With <see cref="EnableIpv6"/> on, a PROXY domain
    /// rule that would fall through to a non-PROXY MATCH rule is refused because IPv6 flows carry real
    /// destination addresses; use MATCH,PROXY for dual-stack routing.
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

    /// <summary>
    /// Computes the next IPv6 address in this tunnel subnet. It is the IPv6 DNS sink pushed to
    /// VpnService.Builder; a subnet with no room for a peer is rejected by <see cref="Validate"/>.
    /// </summary>
    public bool TryGetIpv6TunnelPeerAddress(out IPAddress? peerAddress)
    {
        peerAddress = null;
        if (Ipv6Address is null || Ipv6Address.AddressFamily != AddressFamily.InterNetworkV6 ||
            Ipv6PrefixLength is < 1 or > 126 || !IsUsableIpv6UnicastAddress(Ipv6Address))
            return false;

        byte[] bytes = Ipv6Address.GetAddressBytes();
        if (bytes.Length != 16)
            return false;
        byte[] network = MaskAddressBytes(bytes, Ipv6PrefixLength);
        bool isNetworkAddress = true;
        for (int index = 0; index < bytes.Length; index++)
        {
            if (bytes[index] != network[index])
            {
                isNetworkAddress = false;
                break;
            }
        }
        if (isNetworkAddress)
            return false;

        byte[] candidate = (byte[])bytes.Clone();
        for (int index = candidate.Length - 1; index >= 0; index--)
        {
            candidate[index]++;
            if (candidate[index] != 0)
                break;
            if (index == 0)
                return false;
        }
        byte[] candidateNetwork = MaskAddressBytes(candidate, Ipv6PrefixLength);
        if (!candidateNetwork.AsSpan().SequenceEqual(network))
            return false;
        peerAddress = new IPAddress(candidate);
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
        // Require the canonical compressed representation instead of accepting unnormalised forms.
        if (!string.Equals(parsed.ToString(), value, StringComparison.OrdinalIgnoreCase))
            return false;
        address = parsed;
        return true;
    }

    internal static bool TryParseIPLiteral(string? text, out IPAddress address)
    {
        if (TryParseIPv4Literal(text, out address))
            return true;
        if (TryParseIPv6Literal(text, out address))
            return true;
        address = IPAddress.None;
        return false;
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

    internal static bool IsUsableIpv6UnicastAddress(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6 || address.IsIPv4MappedToIPv6 || address.ScopeId != 0)
            return false;
        // Reject unspecified, loopback, multicast, link-local and deprecated site-local addresses.
        return !address.Equals(IPAddress.IPv6Any) && !IPAddress.IsLoopback(address) &&
               !address.IsIPv6Multicast && !address.IsIPv6LinkLocal && !address.IsIPv6SiteLocal;
    }

    internal static bool HasHostBitsSet(IPAddress address, int prefixLength)
    {
        if (prefixLength <= 0)
            return false;
        var bytes = address.GetAddressBytes();
        if (bytes.Length is not (4 or 16) || prefixLength > bytes.Length * 8)
            return true;
        int fullBytes = prefixLength / 8;
        int remainingBits = prefixLength % 8;
        for (int index = fullBytes; index < bytes.Length; index++)
        {
            byte mask = index == fullBytes && remainingBits != 0 ? (byte)(0xFF << (8 - remainingBits)) : (byte)0;
            if ((bytes[index] & ~mask) != 0)
                return true;
        }
        return false;
    }

    private static byte[] MaskAddressBytes(byte[] address, int prefixLength)
    {
        var network = (byte[])address.Clone();
        int fullBytes = prefixLength / 8;
        int remainingBits = prefixLength % 8;
        if (remainingBits != 0)
        {
            byte mask = (byte)(0xFF << (8 - remainingBits));
            network[fullBytes] &= mask;
        }
        for (int index = fullBytes + (remainingBits != 0 ? 1 : 0); index < network.Length; index++)
            network[index] = 0;
        return network;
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

        var ipv6Address = options.Ipv6Address;
        if (ipv6Address is null || !TsubasaVpnOptions.IsUsableIpv6UnicastAddress(ipv6Address))
            throw new TsubasaVpnConfigurationException("The VPN IPv6 address must be a usable unicast IPv6 address.");
        if (options.Ipv6PrefixLength is < 1 or > 128)
            throw new TsubasaVpnConfigurationException("The VPN IPv6 address prefix length must be between 1 and 128.");
        if (!options.TryGetIpv6TunnelPeerAddress(out _))
            throw new TsubasaVpnConfigurationException("The VPN IPv6 subnet must be at least /126 and must not be the network address so a tunnel peer can be used as the IPv6 DNS sink.");

        if (options.Ipv6Routes is null || options.Ipv6Routes.Count == 0)
            throw new TsubasaVpnConfigurationException("At least one IPv6 route must be configured.");
        if (options.Ipv6Routes.Count > TsubasaVpnOptions.MaximumRoutes)
            throw new TsubasaVpnConfigurationException($"At most {TsubasaVpnOptions.MaximumRoutes} IPv6 routes may be configured.");
        var seenIpv6Routes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var route in options.Ipv6Routes)
        {
            var network = route.NetworkAddress;
            if (route.PrefixLength is < 0 or > 128 || network is null ||
                network.AddressFamily != AddressFamily.InterNetworkV6 ||
                !(network.Equals(IPAddress.IPv6Any) || TsubasaVpnOptions.IsUsableIpv6UnicastAddress(network)) ||
                TsubasaVpnOptions.HasHostBitsSet(network, route.PrefixLength))
                throw new TsubasaVpnConfigurationException($"Route '{route}' is not a canonical IPv6 network.");
            if (!seenIpv6Routes.Add(route.ToString()))
                throw new TsubasaVpnConfigurationException($"Route '{route}' is listed more than once.");
        }

        if (options.DnsServers is null || options.DnsServers.Count == 0)
            throw new TsubasaVpnConfigurationException("At least one DNS server must be configured.");
        if (options.DnsServers.Count > TsubasaVpnOptions.MaximumDnsServers)
            throw new TsubasaVpnConfigurationException($"At most {TsubasaVpnOptions.MaximumDnsServers} DNS servers may be configured.");
        var seenDns = new HashSet<string>(StringComparer.Ordinal);
        foreach (var dns in options.DnsServers)
        {
            if (dns is null || !(TsubasaVpnOptions.IsUsableUnicastAddress(dns) || TsubasaVpnOptions.IsUsableIpv6UnicastAddress(dns)))
                throw new TsubasaVpnConfigurationException("Every DNS server must be a usable IPv4 or IPv6 address.");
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

        // Compiles the user rules and rejects unsupported actions/types before any service start. IPv6
        // flows carry real destination addresses, so the selected rules must also be flow-consistent in
        // that mode; a PROXY domain rule before a non-PROXY MATCH is refused fail-closed.
        TsubasaVpnRoutingPlan routingPlan = TsubasaVpnRoutingRules.Compile(options.RoutingRules);
        if (options.EnableIpv6)
            TsubasaVpnRoutingRules.ValidateRealAddressFlows(routingPlan);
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
