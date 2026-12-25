using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace TsubasaSharp.Cli;

/// <summary>Pure, testable description of one local IPv4 unicast address before default-host selection.</summary>
internal sealed record SetupHostCandidate(
    string InterfaceName,
    bool IsUp,
    bool IsLoopbackInterface,
    bool IsTunnelInterface,
    IPAddress Address);

/// <summary>
/// Defaults for setup server. The listener defaults to a dual-stack wildcard (IPv4 and IPv6); the advertised host is the
/// first usable non-loopback, non-link-local IPv4 unicast address, else a usable IPv6 unicast address, falling back to loopback with a warning.
/// </summary>
internal static class SetupEndpoint
{
    public const string LoopbackFallback = "127.0.0.1";
    public const string WildcardListenHost = "*";

    public static string DefaultListenText(int port) =>
        WildcardListenHost + ":" + port.ToString(CultureInfo.InvariantCulture);

    public static IReadOnlyList<SetupHostCandidate> GetHostCandidates()
    {
        var candidates = new List<SetupHostCandidate>();
        NetworkInterface[] interfaces;
        try
        {
            interfaces = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
        {
            return candidates;
        }

        foreach (NetworkInterface networkInterface in interfaces)
        {
            try
            {
                bool isUp = networkInterface.OperationalStatus == OperationalStatus.Up;
                bool isLoopback = networkInterface.NetworkInterfaceType == NetworkInterfaceType.Loopback;
                bool isTunnel = networkInterface.NetworkInterfaceType == NetworkInterfaceType.Tunnel;
                foreach (UnicastIPAddressInformation unicast in networkInterface.GetIPProperties().UnicastAddresses)
                    candidates.Add(new SetupHostCandidate(networkInterface.Name, isUp, isLoopback, isTunnel, unicast.Address));
            }
            catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException or InvalidOperationException or UnauthorizedAccessException)
            {
                // A disappearing or protected adapter must not prevent selecting another usable address.
            }
        }

        return candidates;
    }

    /// <summary>Selects the first Up, non-loopback, non-tunnel usable IPv4 unicast address, else the first usable IPv6 unicast address.</summary>
    public static string? ChooseAutoHost(IEnumerable<SetupHostCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        IPAddress? ipv6 = null;
        foreach (SetupHostCandidate candidate in candidates)
        {
            if (!candidate.IsUp || candidate.IsLoopbackInterface || candidate.IsTunnelInterface) continue;
            if (IsUsableIPv4Unicast(candidate.Address)) return candidate.Address.ToString();
            if (ipv6 is null && IsUsableIPv6Unicast(candidate.Address)) ipv6 = candidate.Address;
        }
        return ipv6?.ToString();
    }

    public static bool IsUsableIPv4Unicast(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        byte[] bytes = address.GetAddressBytes();
        if (bytes.Length != 4) return false;
        if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.Broadcast)) return false;
        if (bytes[0] == 0 || bytes[0] >= 224) return false;
        if (IPAddress.IsLoopback(address)) return false;
        return !(bytes[0] == 169 && bytes[1] == 254);
    }

    public static bool IsUsableIPv6Unicast(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return false;
        if (address.IsIPv4MappedToIPv6 || address.Equals(IPAddress.IPv6Any)) return false;
        if (IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast) return false;
        return true;
    }

    /// <summary>Explicit --host is preserved verbatim; otherwise probes candidates and falls back to loopback.</summary>
    public static string ResolveAdvertisedHost(string? explicitHost,
        Func<IReadOnlyList<SetupHostCandidate>>? candidateSource = null)
    {
        if (explicitHost is not null) return explicitHost;
        try
        {
            IReadOnlyList<SetupHostCandidate> candidates = (candidateSource ?? GetHostCandidates)();
            return ChooseAutoHost(candidates) ?? LoopbackFallback;
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException or InvalidOperationException)
        {
            return LoopbackFallback;
        }
    }

    public static bool IsLoopbackHost(string host)
    {
        string value = host.Trim();
        if (value.Length > 2 && value[0] == '[' && value[^1] == ']') value = value[1..^1];
        if (string.Equals(value, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
        return IPAddress.TryParse(value, out IPAddress? address) && IPAddress.IsLoopback(address);
    }
}
