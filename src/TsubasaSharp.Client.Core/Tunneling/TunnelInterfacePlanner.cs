using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.Client.Core.Tunneling;

/// <summary>A normalized IPv4 or IPv6 network prefix.</summary>
public readonly record struct TunnelCidr
{
    private TunnelCidr(IPAddress address, int prefixLength)
    {
        Address = address;
        PrefixLength = prefixLength;
    }

    /// <summary>Network address with host bits cleared.</summary>
    public IPAddress Address { get; }

    /// <summary>Number of leading network bits.</summary>
    public int PrefixLength { get; }

    /// <summary>Address family of the network prefix.</summary>
    public AddressFamily AddressFamily => Address.AddressFamily;

    /// <summary>Number of bits in an address of this family.</summary>
    public int BitLength => AddressFamily == AddressFamily.InterNetwork ? 32 : 128;

    /// <summary>Creates a prefix, clearing any host bits in <paramref name="address"/>.</summary>
    public static TunnelCidr Create(IPAddress address, int prefixLength)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (!IsSupportedAddress(address))
            throw new ArgumentException("The address must be an unscoped IPv4 or IPv6 address.", nameof(address));

        int bits = address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        if (prefixLength < 0 || prefixLength > bits)
            throw new ArgumentOutOfRangeException(nameof(prefixLength), prefixLength, "The prefix length is invalid for the address family.");

        return new TunnelCidr(Mask(address, prefixLength), prefixLength);
    }

    /// <summary>Parses CIDR notation, clearing host bits like the local route parser does.</summary>
    public static TunnelCidr Parse(string text)
    {
        if (!TryParse(text, out TunnelCidr value))
            throw new FormatException($"'{text}' is not a valid IPv4 or IPv6 CIDR prefix.");
        return value;
    }

    /// <summary>Attempts to parse CIDR notation and normalize the network address.</summary>
    public static bool TryParse(string? text, out TunnelCidr value)
    {
        value = default;
        if (!TryParseAddressAndPrefix(text, out IPAddress address, out int prefixLength))
            return false;
        value = Create(address, prefixLength);
        return true;
    }

    /// <summary>True when <paramref name="address"/> is inside this normalized prefix.</summary>
    public bool Contains(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.AddressFamily != AddressFamily || !IsSupportedAddress(address))
            return false;

        byte[] network = Address.GetAddressBytes();
        byte[] candidate = address.GetAddressBytes();
        int fullBytes = PrefixLength / 8;
        for (int i = 0; i < fullBytes; i++)
        {
            if (network[i] != candidate[i])
                return false;
        }

        int remainingBits = PrefixLength % 8;
        if (remainingBits == 0)
            return true;
        byte mask = (byte)(0xFF << (8 - remainingBits));
        return (network[fullBytes] & mask) == (candidate[fullBytes] & mask);
    }

    /// <inheritdoc />
    public override string ToString() =>
        Address.ToString() + "/" + PrefixLength.ToString(CultureInfo.InvariantCulture);

    internal static bool IsSupportedAddress(IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetwork)
            return true;
        if (address.AddressFamily != AddressFamily.InterNetworkV6)
            return false;
        return !address.IsIPv4MappedToIPv6 && address.ScopeId == 0;
    }

    internal static bool TryParseAddressAndPrefix(string? text, out IPAddress address, out int prefixLength)
    {
        address = IPAddress.None;
        prefixLength = 0;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        string value = text.Trim();
        int slash = value.IndexOf('/');
        if (slash <= 0 || slash == value.Length - 1 || value.LastIndexOf('/') != slash)
            return false;
        if (!int.TryParse(value.AsSpan(slash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out prefixLength))
            return false;
        if (!IPAddress.TryParse(value.AsSpan(0, slash), out IPAddress? parsed) || parsed is null || !IsSupportedAddress(parsed))
            return false;

        int bits = parsed.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        if (prefixLength < 0 || prefixLength > bits)
            return false;
        address = parsed;
        return true;
    }

    private static IPAddress Mask(IPAddress address, int prefixLength)
    {
        byte[] bytes = address.GetAddressBytes();
        for (int i = 0; i < bytes.Length; i++)
        {
            int bits = Math.Clamp(prefixLength - (i * 8), 0, 8);
            bytes[i] = bits == 0 ? (byte)0 : bits == 8 ? bytes[i] : (byte)(bytes[i] & (0xFF << (8 - bits)));
        }

        return new IPAddress(bytes);
    }
}

/// <summary>A local tunnel interface address and its prefix length.</summary>
public readonly record struct TunnelIpAssignment(IPAddress Address, int PrefixLength)
{
    /// <summary>Returns the connected subnet prefix, with host bits cleared.</summary>
    public TunnelCidr ToNetwork() => TunnelCidr.Create(Address, PrefixLength);

    /// <summary>Returns the host prefix advertised as a local interface address.</summary>
    public TunnelCidr ToHostPrefix() =>
        TunnelCidr.Create(Address, Address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128);

    /// <inheritdoc />
    public override string ToString() =>
        Address.ToString() + "/" + PrefixLength.ToString(CultureInfo.InvariantCulture);
}

/// <summary>The local interface addresses parsed from the <c>tun-addr</c> setting.</summary>
public sealed record TunnelLocalAddresses(TunnelIpAssignment Ipv4, TunnelIpAssignment? Ipv6)
{
    /// <summary>
    /// Parses <c>IPv4/prefix</c> with an optional comma-separated <c>IPv6/prefix</c>. IPv4 is required
    /// because the mobile platform tunnel interfaces and their connected routes need an IPv4 identity.
    /// </summary>
    public static TunnelLocalAddresses Parse(string tunAddr)
    {
        if (string.IsNullOrWhiteSpace(tunAddr))
            throw new ArgumentException("A local tunnel address is required.", nameof(tunAddr));

        string[] parts = tunAddr.Split(',');
        if (parts.Length is < 1 or > 2)
            throw new FormatException("A local tunnel address contains at most one IPv4 and one IPv6 prefix.");

        TunnelIpAssignment? ipv4 = null;
        TunnelIpAssignment? ipv6 = null;
        foreach (string part in parts)
        {
            if (!TunnelCidr.TryParseAddressAndPrefix(part, out IPAddress address, out int prefixLength))
                throw new FormatException($"'{part.Trim()}' is not a valid local tunnel address.");

            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                if (ipv4 is not null)
                    throw new FormatException("A local tunnel address contains more than one IPv4 prefix.");
                ipv4 = new TunnelIpAssignment(address, prefixLength);
            }
            else
            {
                if (ipv6 is not null)
                    throw new FormatException("A local tunnel address contains more than one IPv6 prefix.");
                ipv6 = new TunnelIpAssignment(address, prefixLength);
            }
        }

        if (ipv4 is null)
            throw new FormatException("A local tunnel address must include an IPv4 prefix.");
        return new TunnelLocalAddresses(ipv4.Value, ipv6);
    }

    /// <summary>Returns the configured local addresses in IPv4, then IPv6 order.</summary>
    public IReadOnlyList<TunnelIpAssignment> All => Ipv6 is { } v6 ? new[] { Ipv4, v6 } : new[] { Ipv4 };
}

/// <summary>Local inputs needed to plan the platform TUN interface.</summary>
public sealed record TunnelInterfaceRequest
{
    /// <summary>Local address in <c>IPv4/prefix</c> or <c>IPv4/prefix,IPv6/prefix</c> form.</summary>
    public required string TunAddr { get; init; }

    /// <summary>Local IPv6 policy. False disables IPv6 and installs local drop routes.</summary>
    public bool Ipv6Enabled { get; init; } = true;

    /// <summary>Local TUN MTU. The default matches the latest client default of 1380.</summary>
    public int TunMtu { get; init; } = TunnelInterfacePlanner.DefaultMtu;

    /// <summary>
    /// Explicit included routes. Null selects full-tunnel defaults; a non-null list selects split-tunnel routes
    /// plus the connected subnet routes needed for the local interface address.
    /// </summary>
    public IReadOnlyList<TunnelCidr>? Routes { get; init; }

    /// <summary>Prefixes to exclude from capture, such as direct networks; server addresses are added automatically.</summary>
    public IReadOnlyList<TunnelCidr> ExcludedRoutes { get; init; } = Array.Empty<TunnelCidr>();

    /// <summary>Server endpoint addresses excluded from capture as host routes.</summary>
    public IReadOnlyList<IPAddress> ServerAddresses { get; init; } = Array.Empty<IPAddress>();

    /// <summary>Local DNS server addresses; IPv6 servers are omitted when IPv6 is not active locally.</summary>
    public IReadOnlyList<IPAddress> DnsServers { get; init; } = Array.Empty<IPAddress>();
}

/// <summary>Raw-IP packet and byte counters maintained by a mobile tunnel adapter.</summary>
public readonly record struct TunnelPacketCounters(
    long PacketsToTunnel = 0,
    long PacketsFromTunnel = 0,
    long BytesToTunnel = 0,
    long BytesFromTunnel = 0,
    long LocalDrops = 0);

/// <summary>
/// Platform-neutral TUN interface plan derived only from local settings. It contains no remote identity
/// and no remote IPv6 state: IPv6 is enabled locally only when requested and configured with a local IPv6 address.
/// </summary>
public sealed record TunnelInterfacePlan
{
    /// <summary>Local IPv4 interface address.</summary>
    public required TunnelIpAssignment Ipv4Address { get; init; }

    /// <summary>Local IPv6 interface address when IPv6 is active; null when IPv6 is disabled or not configured.</summary>
    public TunnelIpAssignment? Ipv6Address { get; init; }

    /// <summary>Local drop target installed only when IPv6 is inactive, so captured IPv6 is captured and discarded locally.</summary>
    public TunnelIpAssignment? Ipv6BlockAddress { get; init; }

    /// <summary>Local TUN MTU.</summary>
    public required int Mtu { get; init; }

    /// <summary>Default/configured routes plus connected subnet routes and IPv6 drop routes.</summary>
    public required IReadOnlyList<TunnelCidr> IncludedRoutes { get; init; }

    /// <summary>Routes that must stay outside the tunnel, including server endpoint addresses.</summary>
    public required IReadOnlyList<TunnelCidr> ExcludedRoutes { get; init; }

    /// <summary>Local DNS servers for the active address families.</summary>
    public required IReadOnlyList<IPAddress> DnsServers { get; init; }

    /// <summary>True when IPv6 is configured and active on the local interface.</summary>
    public bool Ipv6Enabled { get; init; }

    /// <summary>True when local IPv6 capture is installed with drop routes and no IPv6 interface address.</summary>
    public bool Ipv6BlockedLocally { get; init; }

    /// <summary>Host prefixes advertised as the local addresses of the raw-IP client session.</summary>
    public IReadOnlyList<TunnelCidr> InnerAddresses => Ipv6Enabled && Ipv6Address is { } v6
        ? new[] { Ipv4Address.ToHostPrefix(), v6.ToHostPrefix() }
        : new[] { Ipv4Address.ToHostPrefix() };

    /// <summary>Projects this plan and adapter counters into the shared dashboard status.</summary>
    public ClientTunnelStatus ToClientStatus(TunnelPacketCounters counters, bool active)
    {
        if (counters.PacketsToTunnel < 0 || counters.PacketsFromTunnel < 0 || counters.BytesToTunnel < 0 ||
            counters.BytesFromTunnel < 0 || counters.LocalDrops < 0)
            throw new ArgumentOutOfRangeException(nameof(counters), "Tunnel counters cannot be negative.");

        return new ClientTunnelStatus(
            Ipv4Address.Address.ToString(),
            Ipv4Address.PrefixLength,
            Ipv6Enabled ? Ipv6Address?.Address.ToString() : null,
            Ipv6Enabled ? Ipv6Address?.PrefixLength ?? 0 : 0,
            Ipv6Enabled,
            Mtu,
            counters.PacketsToTunnel,
            counters.PacketsFromTunnel,
            counters.BytesToTunnel,
            counters.BytesFromTunnel,
            counters.LocalDrops,
            active);
    }
}

/// <summary>Builds local TUN interface settings from local address, MTU, route, exclusion, and DNS configuration.</summary>
public static class TunnelInterfacePlanner
{
    /// <summary>Default local TUN MTU, matching the latest client default.</summary>
    public const int DefaultMtu = 1380;

    /// <summary>Smallest MTU accepted by the local setting validator.</summary>
    public const int MinimumMtu = 1;

    /// <summary>Largest MTU accepted by the local setting validator.</summary>
    public const int MaximumMtu = 65535;

    /// <summary>Prefix length of the local IPv6 drop address installed when IPv6 is disabled.</summary>
    public const int Ipv6BlockPrefixLength = 64;

    /// <summary>Local IPv6 drop address used to install drop routes without enabling IPv6 traffic.</summary>
    public static readonly IPAddress Ipv6BlockAddress = IPAddress.Parse("fd00::1");

    private static readonly TunnelCidr[] Ipv6Halves =
    [
        TunnelCidr.Parse("::/1"),
        TunnelCidr.Parse("8000::/1"),
    ];

    /// <summary>Plans the local mobile TUN interface.</summary>
    /// <exception cref="ArgumentException">A setting or address is invalid.</exception>
    /// <exception cref="FormatException">The local tunnel address or a route cannot be parsed.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The MTU is outside the supported range.</exception>
    public static TunnelInterfacePlan Create(TunnelInterfaceRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        TunnelLocalAddresses local = TunnelLocalAddresses.Parse(request.TunAddr ?? throw new ArgumentException("A local tunnel address is required.", nameof(request)));
        if (request.TunMtu < MinimumMtu || request.TunMtu > MaximumMtu)
            throw new ArgumentOutOfRangeException(nameof(request.TunMtu), request.TunMtu, $"TunMtu must be between {MinimumMtu} and {MaximumMtu}.");

        TunnelCidr[]? configuredRoutes = NormalizeRoutes(request.Routes, nameof(request.Routes));
        TunnelCidr[] configuredExclusions = NormalizeRoutes(request.ExcludedRoutes, nameof(request.ExcludedRoutes))
            ?? throw new ArgumentNullException(nameof(request.ExcludedRoutes));
        bool ipv6Enabled = request.Ipv6Enabled && local.Ipv6 is not null;

        var included = new List<TunnelCidr>();
        var excluded = new List<TunnelCidr>();
        var includedSet = new HashSet<TunnelCidr>();
        var excludedSet = new HashSet<TunnelCidr>();

        void Include(TunnelCidr cidr)
        {
            if (includedSet.Add(cidr))
                included.Add(cidr);
        }

        void Exclude(TunnelCidr cidr)
        {
            if (excludedSet.Add(cidr))
                excluded.Add(cidr);
        }

        if (configuredRoutes is null)
            Include(TunnelCidr.Create(IPAddress.Any, 0));
        else
        {
            foreach (TunnelCidr route in configuredRoutes)
            {
                if (route.AddressFamily == AddressFamily.InterNetwork)
                    Include(route);
            }
        }

        if (local.Ipv4.PrefixLength < 32)
            Include(local.Ipv4.ToNetwork());

        if (ipv6Enabled)
        {
            bool hasIpv6Route = configuredRoutes?.Any(route => route.AddressFamily == AddressFamily.InterNetworkV6) == true;
            if (configuredRoutes is null)
            {
                foreach (TunnelCidr route in Ipv6Halves)
                    Include(route);
            }
            else
            {
                foreach (TunnelCidr route in configuredRoutes)
                {
                    if (route.AddressFamily == AddressFamily.InterNetworkV6)
                        Include(route);
                }

                if (!hasIpv6Route)
                {
                    foreach (TunnelCidr route in Ipv6Halves)
                        Include(route);
                }
            }

            if (local.Ipv6 is { } ipv6 && ipv6.PrefixLength < 128)
                Include(ipv6.ToNetwork());
        }
        else
        {
            foreach (TunnelCidr route in Ipv6Halves)
                Include(route);
        }

        foreach (TunnelCidr route in configuredExclusions)
            Exclude(route);
        foreach (TunnelCidr route in HostRoutes(request.ServerAddresses, nameof(request.ServerAddresses)))
            Exclude(route);

        var dns = new List<IPAddress>();
        var dnsSet = new HashSet<IPAddress>();
        foreach (IPAddress server in ValidateAddresses(request.DnsServers, nameof(request.DnsServers)))
        {
            if (!ipv6Enabled && server.AddressFamily == AddressFamily.InterNetworkV6)
                continue;
            if (dnsSet.Add(server))
                dns.Add(server);
        }

        return new TunnelInterfacePlan
        {
            Ipv4Address = local.Ipv4,
            Ipv6Address = ipv6Enabled ? local.Ipv6 : null,
            Ipv6BlockAddress = ipv6Enabled ? null : new TunnelIpAssignment(Ipv6BlockAddress, Ipv6BlockPrefixLength),
            Mtu = request.TunMtu,
            IncludedRoutes = included.ToArray(),
            ExcludedRoutes = excluded.ToArray(),
            DnsServers = dns.ToArray(),
            Ipv6Enabled = ipv6Enabled,
            Ipv6BlockedLocally = !ipv6Enabled,
        };
    }

    private static TunnelCidr[]? NormalizeRoutes(IReadOnlyList<TunnelCidr>? routes, string parameterName)
    {
        if (routes is null)
            return null;
        var normalized = new List<TunnelCidr>(routes.Count);
        foreach (TunnelCidr route in routes)
        {
            if (route.Address is null)
                throw new ArgumentException("A route prefix is missing its network address.", parameterName);
            normalized.Add(TunnelCidr.Create(route.Address, route.PrefixLength));
        }

        return normalized.ToArray();
    }

    private static IEnumerable<TunnelCidr> HostRoutes(IReadOnlyList<IPAddress>? addresses, string parameterName)
    {
        foreach (IPAddress address in ValidateAddresses(addresses, parameterName))
        {
            int bits = address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
            yield return TunnelCidr.Create(address, bits);
        }
    }

    private static IReadOnlyList<IPAddress> ValidateAddresses(IReadOnlyList<IPAddress>? addresses, string parameterName)
    {
        if (addresses is null)
            throw new ArgumentNullException(parameterName);
        foreach (IPAddress address in addresses)
        {
            if (address is null)
                throw new ArgumentException("Address lists cannot contain null entries.", parameterName);
            if (!TunnelCidr.IsSupportedAddress(address))
                throw new ArgumentException("Addresses must be unscoped IPv4 or IPv6 addresses.", parameterName);
        }

        return addresses;
    }
}
