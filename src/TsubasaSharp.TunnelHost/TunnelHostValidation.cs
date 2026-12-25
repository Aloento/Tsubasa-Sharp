using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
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
            throw new ArgumentException("InterfaceName is limited to 15 characters so it is valid on both Linux and Windows.", paramName);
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

    public static void ValidateDnsServers(IReadOnlyList<IPAddress>? servers, string paramName)
    {
        if (servers is null || servers.Count == 0)
            throw new ArgumentException("At least one upstream IPv4 DNS server is required.", paramName);
        if (servers.Count > 8)
            throw new ArgumentException("At most 8 DNS servers are supported.", paramName);
        var seen = new HashSet<IPAddress>();
        foreach (IPAddress? server in servers)
        {
            if (server is null || server.AddressFamily != AddressFamily.InterNetwork)
                throw new ArgumentException("Every DNS server must be a non-null IPv4 address.", paramName);
            if (!IsUsableUnicast(server))
                throw new ArgumentException("DNS servers must be usable IPv4 unicast addresses (not unspecified, loopback, multicast, link-local or broadcast).", paramName);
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
            if (address is null || address.AddressFamily != AddressFamily.InterNetwork)
                throw new ArgumentException("Every relay bypass address must be a non-null IPv4 address.", paramName);
            if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.Broadcast) || IsMulticast(address))
                throw new ArgumentException("Relay bypass addresses must be unicast IPv4 addresses.", paramName);
            if (!seen.Add(address))
                throw new ArgumentException("Relay bypass addresses must not contain duplicates.", paramName);
        }
    }

    public static IReadOnlyList<IPAddress> EffectiveBypass(TunnelHostOptions options)
    {
        var seen = new HashSet<IPAddress>();
        var result = new List<IPAddress>();
        foreach (IPAddress address in options.DnsServers.Concat(options.RelayBypassAddresses))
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
    /// Validates the optional OS DNS sink. The sink must be an address inside the tunnel subnet so the
    /// OS routes queries into the TUN, and it must not collide with the tunnel address or a bypass target.
    /// </summary>
    public static void ValidateSystemDnsServers(TunnelHostOptions options)
    {
        IReadOnlyList<IPAddress>? servers = options.SystemDnsServers;
        if (servers is null)
            return;
        ValidateDnsServers(servers, nameof(TunnelHostOptions.SystemDnsServers));
        uint mask = uint.MaxValue << (32 - options.PrefixLength);
        uint tunnel = BinaryPrimitives.ReadUInt32BigEndian(options.TunnelAddress.GetAddressBytes());
        uint network = tunnel & mask;
        uint broadcast = network | ~mask;
        var bypass = new HashSet<IPAddress>(EffectiveBypass(options));
        foreach (IPAddress server in servers)
        {
            if (server.Equals(options.TunnelAddress))
                throw new ArgumentException(
                    "SystemDnsServers must not include the tunnel address itself; use an address routed into the TUN.",
                    nameof(TunnelHostOptions.SystemDnsServers));
            if (bypass.Contains(server) || options.RelayBypassAddresses.Contains(server))
                throw new ArgumentException(
                    "SystemDnsServers must not overlap upstream DnsServers or relay bypass addresses; DNS sent over a bypass route cannot reach the TUN.",
                    nameof(TunnelHostOptions.SystemDnsServers));
            uint value = BinaryPrimitives.ReadUInt32BigEndian(server.GetAddressBytes());
            if (value <= network || value >= broadcast)
                throw new ArgumentException(
                    "Every SystemDnsServers address must be a usable host address inside the tunnel subnet so OS DNS queries are routed to the TUN interface.",
                    nameof(TunnelHostOptions.SystemDnsServers));
        }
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
        ValidateDnsServers(options.DnsServers, nameof(options.DnsServers));
        ValidateBypassAddresses(options.RelayBypassAddresses, nameof(options.RelayBypassAddresses));
        ValidateSystemDnsServers(options);
        return new TunnelPlatformRequest
        {
            InterfaceName = options.InterfaceName,
            TunnelAddress = options.TunnelAddress,
            PrefixLength = options.PrefixLength,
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
        if (request.Mtu is < TunnelHostOptions.MinimumMtu or > TunnelHostOptions.MaximumMtu)
            throw new ArgumentOutOfRangeException(nameof(request.Mtu), "Mtu is out of range.");
        ValidateDnsServers(request.DnsServers, nameof(request.DnsServers));
        if (request.BypassAddresses is null)
            throw new ArgumentException("BypassAddresses is required.", nameof(request));
        var seen = new HashSet<IPAddress>();
        foreach (IPAddress? address in request.BypassAddresses)
        {
            if (address is null || address.AddressFamily != AddressFamily.InterNetwork || !IsUsableUnicast(address) || IsLinkLocal(address))
                throw new ArgumentException("BypassAddresses must contain only usable, non-loopback IPv4 unicast addresses.", nameof(request));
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
        byte first = address.GetAddressBytes()[0];
        if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.Broadcast) || IsMulticast(address))
            return false;
        if (IPAddress.IsLoopback(address) || IsLinkLocal(address))
            return false;
        return !(first == 0);
    }

    private static bool IsMulticast(IPAddress address) => address.GetAddressBytes()[0] is >= 224 and <= 239;

    private static bool IsLinkLocal(IPAddress address)
    {
        byte[] bytes = address.GetAddressBytes();
        return bytes[0] == 169 && bytes[1] == 254;
    }
}
