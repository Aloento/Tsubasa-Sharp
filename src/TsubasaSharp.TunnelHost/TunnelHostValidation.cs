using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using TsubasaSharp.Dns;
using TsubasaSharp.Rules;
using TsubasaSharp.Tun;

namespace TsubasaSharp.TunnelHost;

internal static class TunnelHostValidation
{
    public static void ValidateInterfaceName(string? name, string paramName)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("InterfaceName must not be empty or whitespace.", paramName);
        if (name.Length > 15)
            throw new ArgumentException("InterfaceName is limited to 15 characters so it is valid on Linux, Windows and macOS.", paramName);
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            bool alphaNumeric = c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9';
            bool punctuation = c is '_' or '.' or '-';
            if (!alphaNumeric && !(punctuation && i > 0))
                throw new ArgumentException("InterfaceName must start with an ASCII letter or digit and contain only ASCII letters, digits, '_', '.' or '-'.", paramName);
        }
    }

    public static void ValidateTunnelAddress(IPAddress? address, string paramName)
    {
        if (address is null || address.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException("A non-null IPv4 tunnel address is required.", paramName);
        if (!IsUsableUnicast(address))
            throw new ArgumentException("TunnelAddress must be a usable IPv4 unicast address (not unspecified, loopback, multicast, link-local or broadcast).", paramName);
    }

    public static void ValidateIpv6TunnelAddress(IPAddress? address, string paramName)
    {
        if (address is null || address.AddressFamily != AddressFamily.InterNetworkV6)
            throw new ArgumentException("A non-null IPv6 tunnel address is required.", paramName);
        if (!IsUsableUnicast(address))
            throw new ArgumentException("Ipv6TunnelAddress must be a usable IPv6 unicast address (not unspecified, loopback, multicast, link-local, site-local or IPv4-mapped).", paramName);
    }

    public static void ValidateDnsServers(IReadOnlyList<IPAddress>? servers, string paramName)
    {
        if (servers is null || servers.Count == 0)
            throw new ArgumentException("At least one upstream IPv4 or IPv6 DNS server is required.", paramName);
        if (servers.Count > 8)
            throw new ArgumentException("At most 8 DNS servers are supported.", paramName);
        var seen = new HashSet<IPAddress>();
        foreach (IPAddress? server in servers)
        {
            if (server is null || server.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
                throw new ArgumentException("Every DNS server must be a non-null IPv4 or IPv6 address.", paramName);
            if (!IsUsableUnicast(server))
                throw new ArgumentException("DNS servers must be usable IPv4 or IPv6 unicast addresses (not unspecified, loopback, multicast, link-local or broadcast).", paramName);
            if (!seen.Add(server))
                throw new ArgumentException("DNS servers must not contain duplicates.", paramName);
        }
    }

    public static void ValidateBypassAddresses(IReadOnlyList<IPAddress>? addresses, string paramName)
    {
        if (addresses is null)
            throw new ArgumentException("Bypass addresses must not be null.", paramName);
        if (addresses.Count > 64)
            throw new ArgumentException("At most 64 relay bypass addresses are supported.", paramName);
        var seen = new HashSet<IPAddress>();
        foreach (IPAddress? address in addresses)
        {
            if (address is null || address.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
                throw new ArgumentException("Every relay bypass address must be a non-null IPv4 or IPv6 address.", paramName);
            if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.Broadcast)
                || address.IsIPv4MappedToIPv6 || IsMulticast(address))
                throw new ArgumentException("Relay bypass addresses must be unicast IPv4 or IPv6 addresses.", paramName);
            if (!seen.Add(address))
                throw new ArgumentException("Relay bypass addresses must not contain duplicates.", paramName);
        }
    }

    public static IReadOnlyList<IPAddress> EffectiveBypass(TunnelHostOptions options)
    {
        var seen = new HashSet<IPAddress>();
        var result = new List<IPAddress>();
        foreach (IPAddress address in options.DnsServers
            .Concat(options.RelayBypassAddresses)
            .Concat(DnsTransportDialAddresses(options)))
        {
            if (!IsUsableUnicast(address) || IsLinkLocal(address))
                continue;
            if (seen.Add(address))
                result.Add(address);
        }
        result.Sort(static (a, b) => a.GetAddressBytes().AsSpan().SequenceCompareTo(b.GetAddressBytes()));
        return result;
    }

    /// <summary>
    /// Validates optional custom DNS transports and requires every dial address to be known before routes
    /// change, so an encrypted-DNS bootstrap lookup can never be sent through the TUN it is protecting.
    /// </summary>
    public static void ValidateDnsTransportConfig(TunnelHostOptions options)
    {
        DnsTransportStackConfig? config = options.DnsTransportConfig;
        if (config is null)
            return;
        const string paramName = nameof(TunnelHostOptions.DnsTransportConfig);
        if (options.DnsResolver is not null || options.DnsInterceptor is not null)
            throw new ArgumentException("DnsTransportConfig is mutually exclusive with DnsResolver and DnsInterceptor.", paramName);
        if (config.Direct is null || config.Proxy is null)
            throw new ArgumentException("DnsTransportConfig transport lists must not be null.", paramName);
        if (config.Direct.Count == 0)
            throw new ArgumentException("DnsTransportConfig.Direct must contain at least one nameserver.", paramName);
        if (config.Direct.Count > 16 || config.Proxy.Count > 16)
            throw new ArgumentException("DnsTransportConfig supports at most 16 nameservers per tier.", paramName);

        ValidateDnsTransportTier(config.Direct, DnsTransportTier.Direct, "Direct", paramName);
        ValidateDnsTransportTier(config.Proxy, DnsTransportTier.Proxy, "Proxy", paramName);
        foreach (IPAddress dial in DnsTransportDialAddresses(options))
        {
            if (dial.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
                throw new ArgumentException("Every DNS transport dial address must be IPv4 or IPv6.", paramName);
            if (dial.AddressFamily == AddressFamily.InterNetworkV6 && !options.EnableIpv6)
                throw new ArgumentException("An IPv6 DNS transport dial address requires EnableIpv6 so it can be excluded from the TUN.", paramName);
            if (dial.Equals(options.TunnelAddress) || dial.Equals(options.Ipv6TunnelAddress))
                throw new ArgumentException("A DNS transport dial address must not equal the tunnel address.", paramName);
            // Loopback is a permitted local test dial address and is deliberately never installed as a bypass.
            // Every other dial address must be usable unicast so it can actually be placed on the OS bypass.
            if (IPAddress.IsLoopback(dial))
                continue;
            if (!IsUsableUnicast(dial) || IsLinkLocal(dial))
                throw new ArgumentException("Every DNS transport dial address must be usable IPv4 or IPv6 unicast (or loopback for local test servers).", paramName);
        }
    }

    // Loopback is deliberately permitted for a declared transport dial address: it never traverses the TUN
    // and is not installed as a bypass route. Invalid non-loopback ranges still fail closed above.
    private static void ValidateDnsTransportTier(
        IReadOnlyList<DnsNameserverConfig> entries,
        DnsTransportTier tier,
        string tierName,
        string paramName)
    {
        for (int i = 0; i < entries.Count; i++)
        {
            DnsNameserverConfig? entry = entries[i];
            if (entry is null)
                throw new ArgumentException($"DnsTransportConfig.{tierName}[{i}] must not be null.", paramName);
            try
            {
                DnsTransportFactory.Validate(entry, tier);
            }
            catch (ArgumentException ex)
            {
                throw new ArgumentException($"DnsTransportConfig.{tierName}[{i}] is invalid: {ex.Message}", paramName, ex);
            }
            catch (NotSupportedException ex)
            {
                throw new ArgumentException($"DnsTransportConfig.{tierName}[{i}] is invalid: {ex.Message}", paramName, ex);
            }
            if (TryGetDnsDialAddress(entry) is null)
            {
                throw new ArgumentException(
                    $"DnsTransportConfig.{tierName}[{i}] ({entry.Protocol}) has a hostname but no known IPv4 dial address or IPv6 dial address; set BootstrapAddress (or an IP literal endpoint/host) so the dial address can be excluded from the TUN before any bootstrap lookup.",
                    paramName);
            }
        }
    }

    internal static IReadOnlyList<IPAddress> DnsTransportDialAddresses(TunnelHostOptions options)
    {
        DnsTransportStackConfig? config = options.DnsTransportConfig;
        if (config is null)
            return Array.Empty<IPAddress>();
        var result = new List<IPAddress>();
        AddDnsDialAddresses(config.Direct, result);
        AddDnsDialAddresses(config.Proxy, result);
        return result;
    }

    private static void AddDnsDialAddresses(IReadOnlyList<DnsNameserverConfig>? entries, List<IPAddress> result)
    {
        if (entries is null)
            return;
        foreach (DnsNameserverConfig? entry in entries)
        {
            if (entry is null)
                continue;
            IPAddress? dial = TryGetDnsDialAddress(entry);
            if (dial is not null && !result.Contains(dial))
                result.Add(dial);
        }
    }

    // Mirrors DnsTransportFactory's dial selection: an explicit bootstrap wins; otherwise an IP literal
    // endpoint/Host is dialled directly; a hostname without a bootstrap has no known safe dial address.
    private static IPAddress? TryGetDnsDialAddress(DnsNameserverConfig entry)
    {
        switch (entry.Protocol)
        {
            case DnsTransportProtocol.Udp:
            case DnsTransportProtocol.Tcp:
                return entry.Server?.Address;
            case DnsTransportProtocol.DnsOverHttp:
                if (entry.BootstrapAddress is not null)
                    return entry.BootstrapAddress;
                return entry.Endpoint is not null && IPAddress.TryParse(entry.Endpoint.DnsSafeHost, out IPAddress? endpointAddress)
                    ? endpointAddress
                    : null;
            case DnsTransportProtocol.DnsOverTls:
                if (entry.BootstrapAddress is not null)
                    return entry.BootstrapAddress;
                return entry.Host is not null && IPAddress.TryParse(entry.Host, out IPAddress? hostAddress)
                    ? hostAddress
                    : null;
            default:
                return null;
        }
    }

    /// <summary>
    /// Validates the optional OS DNS sink. The sink must be an address inside the tunnel subnet so the
    /// OS routes queries into the TUN, and it must not collide with the tunnel address or a bypass target.
    /// </summary>
    public static void ValidateSystemDnsServers(TunnelHostOptions options)
    {
        IReadOnlyList<IPAddress>? servers = options.SystemDnsServers;
        if (servers is null)
            return;
        ValidateDnsServers(servers, nameof(TunnelHostOptions.SystemDnsServers));
        var bypass = new HashSet<IPAddress>(EffectiveBypass(options));
        foreach (IPAddress server in servers)
        {
            if (server.AddressFamily == AddressFamily.InterNetworkV6 && !options.EnableIpv6)
                throw new ArgumentException(
                    "SystemDnsServers cannot include an IPv6 address while EnableIpv6 is false.",
                    nameof(TunnelHostOptions.SystemDnsServers));
            if (server.Equals(options.TunnelAddress) || (options.EnableIpv6 && server.Equals(options.Ipv6TunnelAddress)))
                throw new ArgumentException(
                    "SystemDnsServers must not include the tunnel address itself; use an address routed into the TUN.",
                    nameof(TunnelHostOptions.SystemDnsServers));
            if (bypass.Contains(server) || options.RelayBypassAddresses.Contains(server))
                throw new ArgumentException(
                    "SystemDnsServers must not overlap upstream DnsServers or relay bypass addresses; DNS sent over a bypass route cannot reach the TUN.",
                    nameof(TunnelHostOptions.SystemDnsServers));
            if (!IsSystemDnsHost(options, server))
                throw new ArgumentException(
                    "Every SystemDnsServers address must be a usable host address inside its IPv4 or IPv6 tunnel subnet so OS DNS queries are routed to the TUN interface.",
                    nameof(TunnelHostOptions.SystemDnsServers));
        }
    }

    private static bool IsSystemDnsHost(TunnelHostOptions options, IPAddress server)
    {
        if (server.AddressFamily == AddressFamily.InterNetwork)
        {
            uint mask = uint.MaxValue << (32 - options.PrefixLength);
            uint tunnel = BinaryPrimitives.ReadUInt32BigEndian(options.TunnelAddress.GetAddressBytes());
            uint network = tunnel & mask;
            uint broadcast = network | ~mask;
            uint value = BinaryPrimitives.ReadUInt32BigEndian(server.GetAddressBytes());
            return value > network && value < broadcast;
        }
        if (server.AddressFamily == AddressFamily.InterNetworkV6 && options.EnableIpv6 && options.Ipv6PrefixLength is >= 1 and <= 127)
        {
            int prefix = options.Ipv6PrefixLength;
            UInt128 mask = UInt128.MaxValue << (128 - prefix);
            UInt128 tunnel = BinaryPrimitives.ReadUInt128BigEndian(options.Ipv6TunnelAddress.GetAddressBytes());
            UInt128 network = tunnel & mask;
            UInt128 last = network | ~mask;
            UInt128 value = BinaryPrimitives.ReadUInt128BigEndian(server.GetAddressBytes());
            // IPv6 has no broadcast address; a /127 link (RFC 6164) uses both addresses as hosts.
            return prefix == 127 ? value >= network && value <= last : value > network && value <= last;
        }
        return false;
    }

    public static TunDeviceOptions BuildDeviceOptions(TunnelHostOptions options)
    {
        TunDeviceOptions source = options.DeviceOptions;
        return new TunDeviceOptions
        {
            InterfaceName = options.InterfaceName,
            WintunMode = source.WintunMode,
            WintunTunnelType = source.WintunTunnelType,
            WintunRequestedGuid = source.WintunRequestedGuid,
            WintunRingCapacity = source.WintunRingCapacity,
            WintunDllPath = source.WintunDllPath,
            WriteBackpressureTimeout = source.WriteBackpressureTimeout,
        };
    }

    public static TunnelPlatformRequest BuildPlatformRequest(TunnelHostOptions options)
    {
        ValidateInterfaceName(options.InterfaceName, nameof(options.InterfaceName));
        ValidateTunnelAddress(options.TunnelAddress, nameof(options.TunnelAddress));
        if (options.PrefixLength is < 1 or > 30)
            throw new ArgumentOutOfRangeException(nameof(options.PrefixLength), "PrefixLength must be in 1..30.");
        if (options.Mtu is < TunnelHostOptions.MinimumMtu or > TunnelHostOptions.MaximumMtu)
            throw new ArgumentOutOfRangeException(nameof(options.Mtu), "Mtu is out of range.");
        if (options.EnableIpv6)
        {
            ValidateIpv6TunnelAddress(options.Ipv6TunnelAddress, nameof(options.Ipv6TunnelAddress));
            if (options.Ipv6PrefixLength is < 1 or > 127)
                throw new ArgumentOutOfRangeException(nameof(options.Ipv6PrefixLength), options.Ipv6PrefixLength, "Ipv6PrefixLength must be in 1..127.");
        }
        ValidateDnsServers(options.DnsServers, nameof(options.DnsServers));
        ValidateDnsTransportConfig(options);
        ValidateBypassAddresses(options.RelayBypassAddresses, nameof(options.RelayBypassAddresses));
        if (!options.EnableIpv6 && !options.EnableL3Vpn && (options.DnsServers.Any(static a => a.AddressFamily == AddressFamily.InterNetworkV6)
            || options.RelayBypassAddresses.Any(static a => a.AddressFamily == AddressFamily.InterNetworkV6)))
            throw new ArgumentException("IPv6 DNS servers and IPv6 relay bypass addresses require EnableIpv6=true.", nameof(options.EnableIpv6));
        ValidateSystemDnsServers(options);
        return new TunnelPlatformRequest
        {
            InterfaceName = options.InterfaceName,
            TunnelAddress = options.TunnelAddress,
            PrefixLength = options.PrefixLength,
            EnableIpv6 = options.EnableIpv6,
            Ipv6TunnelAddress = options.EnableIpv6 ? options.Ipv6TunnelAddress : null,
            Ipv6PrefixLength = options.EnableIpv6 ? options.Ipv6PrefixLength : 0,
            Mtu = options.Mtu,
            DnsServers = (options.SystemDnsServers ?? options.DnsServers).ToArray(),
            BypassAddresses = EffectiveBypass(options),
            LinuxDnsBackend = options.LinuxDnsBackend,
        };
    }

    public static void ValidatePlatformRequest(TunnelPlatformRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Enum.IsDefined(request.LinuxDnsBackend))
            throw new ArgumentOutOfRangeException(nameof(request.LinuxDnsBackend), request.LinuxDnsBackend, "Unknown Linux DNS backend.");
        ValidateInterfaceName(request.InterfaceName, nameof(request.InterfaceName));
        ValidateTunnelAddress(request.TunnelAddress, nameof(request.TunnelAddress));
        if (request.PrefixLength is < 1 or > 30)
            throw new ArgumentOutOfRangeException(nameof(request.PrefixLength), "PrefixLength must be in 1..30.");
        if (request.EnableIpv6)
        {
            ValidateIpv6TunnelAddress(request.Ipv6TunnelAddress, nameof(request.Ipv6TunnelAddress));
            if (request.Ipv6PrefixLength is < 1 or > 127)
                throw new ArgumentOutOfRangeException(nameof(request.Ipv6PrefixLength), request.Ipv6PrefixLength, "Ipv6PrefixLength must be in 1..127.");
        }
        else if (request.Ipv6TunnelAddress is not null || request.Ipv6PrefixLength != 0)
        {
            throw new ArgumentException("Ipv6TunnelAddress and Ipv6PrefixLength must be unset when EnableIpv6 is false.", nameof(request));
        }
        if (request.BlockIpv6 && !request.EnableIpv6)
            throw new ArgumentException("BlockIpv6 requires EnableIpv6=true so existing IPv6 state is captured and restored.", nameof(request));
        if (request.Mtu is < TunnelHostOptions.MinimumMtu or > TunnelHostOptions.MaximumMtu)
            throw new ArgumentOutOfRangeException(nameof(request.Mtu), "Mtu is out of range.");
        ValidateDnsServers(request.DnsServers, nameof(request.DnsServers));
        if (!request.EnableIpv6 && request.DnsServers.Any(static a => a.AddressFamily == AddressFamily.InterNetworkV6))
            throw new ArgumentException("IPv6 DNS servers require EnableIpv6=true.", nameof(request));
        if (request.BypassAddresses is null)
            throw new ArgumentException("BypassAddresses is required.", nameof(request));
        var seen = new HashSet<IPAddress>();
        foreach (IPAddress? address in request.BypassAddresses)
        {
            if (address is null || address.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6) || !IsUsableUnicast(address) || IsLinkLocal(address))
                throw new ArgumentException("BypassAddresses must contain only usable, non-loopback IPv4 or IPv6 unicast addresses.", nameof(request));
            if (address.AddressFamily == AddressFamily.InterNetworkV6 && !request.EnableIpv6)
                throw new ArgumentException("IPv6 bypass addresses require EnableIpv6=true.", nameof(request));
            if (!seen.Add(address))
                throw new ArgumentException("BypassAddresses must not contain duplicates.", nameof(request));
        }
    }

    public static RuleEngine CompileRules(string ruleText)
    {
        if (string.IsNullOrWhiteSpace(ruleText))
            throw new TunnelHostException(TunnelHostErrorCode.InvalidRules, "RuleText must contain at least one rule.");
        RuleCompileResult compiled = RuleEngine.Compile(ruleText);
        if (!compiled.Success || compiled.Engine is null)
        {
            string detail = string.Join("; ", compiled.Diagnostics.Take(4).Select(static d => $"line {d.Line}, column {d.Column}: {d.Code}"));
            throw new TunnelHostException(
                TunnelHostErrorCode.InvalidRules,
                $"RuleText is invalid ({compiled.Diagnostics.Count} diagnostic(s)): {detail}");
        }
        return compiled.Engine;
    }

    public static string ResolveJournalPath(string? configuredPath)
    {
        string candidate = configuredPath ?? TunnelJournalStore.GetDefaultPath();
        if (string.IsNullOrWhiteSpace(candidate) || candidate.Contains('\0'))
            throw new ArgumentException("JournalPath must be a non-empty path without NUL characters.", nameof(configuredPath));
        try
        {
            return Path.GetFullPath(candidate);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ArgumentException("JournalPath is not a valid file path.", nameof(configuredPath), ex);
        }
    }

    private static bool IsUsableUnicast(IPAddress address)
    {
        byte[] bytes = address.GetAddressBytes();
        byte first = bytes[0];
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv4MappedToIPv6 || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.IPv6Loopback))
                return false;
            if (IsMulticast(address) || IsLinkLocal(address))
                return false;
            if (first == 0xfe && (bytes[1] & 0xc0) == 0xc0)
                return false; // fec0::/10 deprecated site-local range
            return first != 0;
        }
        if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.Broadcast) || IsMulticast(address))
            return false;
        if (IPAddress.IsLoopback(address) || IsLinkLocal(address))
            return false;
        return !(first == 0);
    }

    private static bool IsMulticast(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetworkV6 ? address.IsIPv6Multicast : address.GetAddressBytes()[0] is >= 224 and <= 239;

    private static bool IsLinkLocal(IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return address.IsIPv6LinkLocal;
        byte[] bytes = address.GetAddressBytes();
        return bytes[0] == 169 && bytes[1] == 254;
    }
}
