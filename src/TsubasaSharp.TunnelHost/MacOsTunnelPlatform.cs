using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace TsubasaSharp.TunnelHost;

/// <summary>
/// macOS TUN ownership built on utun, <c>ifconfig</c>, <c>route</c> and <c>networksetup</c>. Capture is
/// read-only and requires a clean utunN interface. Apply assigns MTU/addresses, pins bypass endpoints
/// through the captured upstream path, installs half-default IPv4 and scoped IPv6 routes, and moves
/// every enabled DNS service to the tunnel servers. Restore moves DNS back for captured services that
/// still exist (including services disabled during the session) and still hold the applied servers,
/// removes pinned routes only while they still match the captured upstream path, removes tunnel
/// routes only while the named interface still carries this session's tunnel address, and tolerates
/// already-removed state after the interface or process has gone away. The utun descriptor owns the interface lifetime, so its close
/// removes the interface and interface-bound routes after OS state has been restored.
/// </summary>
public sealed class MacOsTunnelPlatform : ITunnelPlatform
{
    public const string PlatformName = "macos-utun-route-networksetup";
    public const string IfconfigExecutable = "/sbin/ifconfig";
    public const string RouteExecutable = "/sbin/route";
    public const string NetworkSetupExecutable = "/usr/sbin/networksetup";

    private readonly ITunnelProcessRunner _runner;

    private sealed record PlannedRoute(string Cidr, IPAddress Network, int PrefixLength, AddressFamily Family)
    {
        public string FamilyFlag => Family == AddressFamily.InterNetworkV6 ? "-inet6" : "-inet";
    }

    private static readonly PlannedRoute[] PlannedRoutes =
    [
        new("0.0.0.0/1", IPAddress.Parse("0.0.0.0"), 1, AddressFamily.InterNetwork),
        new("128.0.0.0/1", IPAddress.Parse("128.0.0.0"), 1, AddressFamily.InterNetwork),
        new("::/1", IPAddress.Parse("::"), 1, AddressFamily.InterNetworkV6),
        new("8000::/1", IPAddress.Parse("8000::"), 1, AddressFamily.InterNetworkV6),
        new("2000::/4", IPAddress.Parse("2000::"), 4, AddressFamily.InterNetworkV6),
        new("3000::/4", IPAddress.Parse("3000::"), 4, AddressFamily.InterNetworkV6),
        new("fc00::/7", IPAddress.Parse("fc00::"), 7, AddressFamily.InterNetworkV6),
    ];

    private sealed record RouteEntry(IPAddress Network, int PrefixLength, string? Gateway, string Interface, string Flags)
    {
        public bool IsKernelSynthesized => HasFlag("WASCLONED") || HasFlag("LLINFO") || HasFlag("DYNAMIC");

        private bool HasFlag(string wanted)
        {
            string flags = Flags.Trim().Trim('<', '>');
            foreach (string part in flags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (string.Equals(part, wanted, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
    }

    public MacOsTunnelPlatform(ITunnelProcessRunner runner)
    {
        ArgumentNullException.ThrowIfNull(runner);
        _runner = runner;
    }

    public string Id => PlatformName;

    /// <summary>Captures utun cleanliness, upstream default paths, bypass coverage and every enabled service's DNS servers.</summary>
    public async ValueTask<TunnelPlatformSnapshot> CaptureAsync(TunnelPlatformRequest request, CancellationToken cancellationToken = default)
    {
        TunnelHostValidation.ValidatePlatformRequest(request);
        cancellationToken.ThrowIfCancellationRequested();
        string iface = request.InterfaceName;
        if (!TryParseCanonicalUtun(iface))
            throw Failure("capture failed: macOS requires a canonical utunN interface name (for example utun4).");

        string interfaceOutput = await RunCheckedAsync(IfconfigExecutable, [iface], "capture", cancellationToken).ConfigureAwait(false);
        ValidateCleanInterface(interfaceOutput, iface);

        RouteEntry ipv4Default = await GetRouteAsync(AddressFamily.InterNetwork, "default", "capture", cancellationToken).ConfigureAwait(false)
            ?? throw Failure("capture failed: no IPv4 default route is available to carry upstream traffic.");
        if (ipv4Default.PrefixLength != 0 || !ipv4Default.Network.Equals(IPAddress.Any))
            throw Failure("capture failed: the IPv4 default route query did not return a default prefix.");
        var upstreamIpv4 = new MacOsRouteNextHopState
        {
            Gateway = ipv4Default.Gateway ?? throw Failure("capture failed: the IPv4 default route has no gateway or interface next hop."),
            Interface = ValidateUpstreamInterface(ipv4Default.Interface),
        };
        if (string.Equals(upstreamIpv4.Interface, iface, StringComparison.Ordinal))
            throw Failure("capture failed: the IPv4 default route already points at the target utun interface.");
        _ = BuildNextHopArguments(upstreamIpv4, AddressFamily.InterNetwork);

        MacOsRouteNextHopState? upstreamIpv6 = null;
        if (request.EnableIpv6)
        {
            RouteEntry? ipv6Default = await GetRouteAsync(AddressFamily.InterNetworkV6, "default", "capture", cancellationToken, allowMissing: request.BlockIpv6).ConfigureAwait(false);
            if (ipv6Default is null)
            {
                // Leak-block capture is valid without an upstream IPv6 route: the platform still
                // installs the IPv6 tunnel routes and the client drops every packet they carry.
                if (!request.BlockIpv6)
                    throw Failure("capture failed: EnableIpv6 requires an IPv6 default route to carry upstream traffic.");
            }
            else
            {
                if (ipv6Default.PrefixLength != 0 || !ipv6Default.Network.Equals(IPAddress.IPv6Any))
                    throw Failure("capture failed: the IPv6 default route query did not return a default prefix.");
                upstreamIpv6 = new MacOsRouteNextHopState
                {
                    Gateway = ipv6Default.Gateway ?? throw Failure("capture failed: the IPv6 default route has no gateway or interface next hop."),
                    Interface = ValidateUpstreamInterface(ipv6Default.Interface),
                };
                if (string.Equals(upstreamIpv6.Interface, iface, StringComparison.Ordinal))
                    throw Failure("capture failed: the IPv6 default route already points at the target utun interface.");
                _ = BuildNextHopArguments(upstreamIpv6, AddressFamily.InterNetworkV6);
            }
        }

        foreach (PlannedRoute planned in PlannedRoutes)
        {
            if (planned.Family == AddressFamily.InterNetworkV6 && !request.EnableIpv6)
                continue;
            // With IPv6 denied there may be no IPv6 routing table entry at all; a missing probe
            // simply means no conflicting route, while an existing entry is still validated.
            bool allowMissing = planned.Family == AddressFamily.InterNetworkV6 && upstreamIpv6 is null;
            RouteEntry? probe = await GetRouteAsync(planned.Family, planned.Network.ToString(), "capture", cancellationToken, allowMissing).ConfigureAwait(false);
            if (probe is null)
                continue;
            if (!probe.IsKernelSynthesized && probe.PrefixLength == planned.PrefixLength && probe.Network.Equals(planned.Network))
                throw Failure($"capture failed: route {planned.Cidr} already exists; choose a host without that exact tunnel route.");
        }

        var bypasses = new List<MacOsBypassRouteState>();
        foreach (IPAddress address in request.BypassAddresses)
        {
            RouteEntry probe = await GetRouteAsync(address.AddressFamily, address.ToString(), "capture", cancellationToken).ConfigureAwait(false)
                ?? throw Failure($"capture failed: no route exists for bypass address {address}.");
            if (string.Equals(probe.Interface, iface, StringComparison.Ordinal))
                throw Failure($"capture failed: bypass address {address} already routes through {iface}.");
            int tunnelCover = TunnelPrefixCover(address);
            bool needsPin = probe.IsKernelSynthesized || probe.PrefixLength <= tunnelCover;
            if (needsPin)
            {
                MacOsRouteNextHopState hop = address.AddressFamily == AddressFamily.InterNetwork
                    ? upstreamIpv4
                    : upstreamIpv6 ?? (request.BlockIpv6
                        ? throw Failure($"capture failed: IPv6 bypass address {address} cannot be pinned while IPv6 is denied.")
                        : throw Failure($"capture failed: IPv6 bypass address {address} requires EnableIpv6=true."));
                _ = BuildNextHopArguments(hop, address.AddressFamily);
            }
            bypasses.Add(new MacOsBypassRouteState { Address = address.ToString(), NeedsPinnedRoute = needsPin });
        }

        MacOsDnsState dns = await CaptureDnsAsync(request.DnsServers, cancellationToken).ConfigureAwait(false);
        var state = new MacOsPlatformState
        {
            InterfaceName = iface,
            UpstreamIpv4 = upstreamIpv4,
            UpstreamIpv6 = upstreamIpv6,
            BypassRoutes = bypasses.ToArray(),
            Dns = dns,
        };
        return new TunnelPlatformSnapshot
        {
            PlatformId = PlatformName,
            InterfaceName = iface,
            OriginalState = JsonSerializer.SerializeToElement(state, TunnelHostJsonContext.Default.MacOsPlatformState),
        };
    }

    /// <summary>Installs interface settings, pinned bypass routes, tunnel routes and DNS in that order.</summary>
    public async ValueTask ApplyAsync(TunnelPlatformSnapshot original, TunnelPlatformRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(original);
        TunnelHostValidation.ValidatePlatformRequest(request);
        ValidateOriginal(original, request);
        MacOsPlatformState state = ReadState(original);
        ValidateStateAgainstRequest(state, request);
        cancellationToken.ThrowIfCancellationRequested();

        string[] enabledServices = await ListEnabledServicesAsync("apply", cancellationToken).ConfigureAwait(false);
        ValidateEnabledServices(state.Dns!, enabledServices);
        MacOsRouteNextHopState ipv4Hop = state.UpstreamIpv4;
        MacOsRouteNextHopState? ipv6Hop = state.UpstreamIpv6;
        string iface = request.InterfaceName;

        await RunCheckedAsync(
            IfconfigExecutable,
            [iface, "mtu", request.Mtu.ToString(CultureInfo.InvariantCulture)],
            "apply",
            cancellationToken).ConfigureAwait(false);
        string netmask = PrefixToNetmask(request.PrefixLength);
        await RunCheckedAsync(
            IfconfigExecutable,
            [iface, "inet", request.TunnelAddress.ToString(), request.TunnelAddress.ToString(), "netmask", netmask, "up"],
            "apply",
            cancellationToken).ConfigureAwait(false);
        if (request.EnableIpv6 && !request.BlockIpv6)
        {
            await RunCheckedAsync(
                IfconfigExecutable,
                [iface, "inet6", request.Ipv6TunnelAddress!.ToString(), "prefixlen", request.Ipv6PrefixLength.ToString(CultureInfo.InvariantCulture), "alias", "up"],
                "apply",
                cancellationToken).ConfigureAwait(false);
        }

        foreach (MacOsBypassRouteState bypass in state.BypassRoutes)
        {
            if (!bypass.NeedsPinnedRoute)
                continue;
            IPAddress address = IPAddress.Parse(bypass.Address);
            MacOsRouteNextHopState hop = address.AddressFamily == AddressFamily.InterNetwork
                ? ipv4Hop
                : ipv6Hop ?? throw Failure($"apply failed: no captured IPv6 upstream path for bypass address {address}.");
            await EnsurePinnedRouteAsync(address, hop, iface, cancellationToken).ConfigureAwait(false);
        }

        foreach (PlannedRoute planned in PlannedRoutes)
        {
            if (planned.Family == AddressFamily.InterNetworkV6 && !request.EnableIpv6)
                continue;
            await EnsureTunnelRouteAsync(planned, iface, cancellationToken).ConfigureAwait(false);
        }

        foreach (MacOsBypassRouteState bypass in state.BypassRoutes)
        {
            IPAddress address = IPAddress.Parse(bypass.Address);
            RouteEntry probe = await GetRouteAsync(address.AddressFamily, address.ToString(), "apply", cancellationToken).ConfigureAwait(false)
                ?? throw Failure($"apply failed: cannot verify bypass route {address}.");
            if (string.Equals(probe.Interface, iface, StringComparison.Ordinal))
                throw Failure($"apply failed: bypass address {address} still routes through {iface}.");
        }

        await ApplyDnsAsync(state.Dns!, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Restores DNS, tunnel routes and owned bypass routes; repeated calls tolerate partial apply and crash recovery.</summary>
    public async ValueTask RestoreAsync(TunnelPlatformSnapshot original, TunnelPlatformRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(original);
        TunnelHostValidation.ValidatePlatformRequest(request);
        ValidateOriginal(original, request);
        MacOsPlatformState state = ReadState(original);
        ValidateStateAgainstRequest(state, request);
        cancellationToken.ThrowIfCancellationRequested();

        await RestoreDnsAsync(state.Dns!, cancellationToken).ConfigureAwait(false);
        string iface = request.InterfaceName;
        if (await IsSessionTunnelInterfaceAsync(iface, request.TunnelAddress, cancellationToken).ConfigureAwait(false))
        {
            for (int i = PlannedRoutes.Length - 1; i >= 0; i--)
            {
                PlannedRoute planned = PlannedRoutes[i];
                if (planned.Family == AddressFamily.InterNetworkV6 && !request.EnableIpv6)
                    continue;
                await RemoveTunnelRouteIfOwnedAsync(planned, iface, cancellationToken).ConfigureAwait(false);
            }
        }
        foreach (MacOsBypassRouteState bypass in state.BypassRoutes)
        {
            if (!bypass.NeedsPinnedRoute)
                continue;
            IPAddress address = IPAddress.Parse(bypass.Address);
            MacOsRouteNextHopState hop = address.AddressFamily == AddressFamily.InterNetwork
                ? state.UpstreamIpv4
                : state.UpstreamIpv6 ?? throw Failure($"restore failed: no captured IPv6 upstream path for bypass address {address}.");
            await RemovePinnedRouteIfOwnedAsync(address, hop, cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask<MacOsDnsState> CaptureDnsAsync(IReadOnlyList<IPAddress> appliedServers, CancellationToken cancellationToken)
    {
        string[] services = await ListEnabledServicesAsync("capture", cancellationToken).ConfigureAwait(false);
        var saved = new List<MacOsServiceDnsState>();
        foreach (string service in services)
        {
            string[] servers = await GetDnsServersAsync(service, "capture", cancellationToken).ConfigureAwait(false);
            saved.Add(new MacOsServiceDnsState
            {
                Service = service,
                HadExplicitServers = servers.Length != 0,
                Servers = servers,
            });
        }
        return new MacOsDnsState
        {
            Services = saved.ToArray(),
            AppliedServers = appliedServers.Select(static a => a.ToString()).ToArray(),
        };
    }

    private async ValueTask<string[]> ListEnabledServicesAsync(string stage, CancellationToken cancellationToken)
    {
        string[] services = await ListServicesAsync(stage, includeDisabled: false, cancellationToken).ConfigureAwait(false);
        if (services.Length == 0)
            throw Failure($"{stage} failed: networksetup reported no enabled network services; DNS ownership cannot cover all resolvers.");
        return services;
    }

    private async ValueTask<string[]> ListServicesAsync(string stage, bool includeDisabled, CancellationToken cancellationToken)
    {
        string output = await RunCheckedAsync(NetworkSetupExecutable, ["-listallnetworkservices"], stage, cancellationToken).ConfigureAwait(false);
        string[] lines = output.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var services = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            if (i == 0 && line.StartsWith("An asterisk", StringComparison.Ordinal))
                continue;
            if (line.Length == 0)
                continue;
            if (line[0] == '*')
            {
                if (!includeDisabled)
                    continue;
                line = line[1..];
                if (line.Length == 0)
                    throw Failure($"{stage} failed: networksetup returned a disabled network service without a name.");
            }
            if (line.Any(static c => c == '\0' || char.IsControl(c)))
                throw Failure($"{stage} failed: networksetup returned a network service name containing a control character.");
            if (!seen.Add(line))
                throw Failure($"{stage} failed: networksetup returned duplicate network service '{line}'.");
            services.Add(line);
        }
        return services.ToArray();
    }

    private async ValueTask<string[]> GetDnsServersAsync(string service, string stage, CancellationToken cancellationToken)
    {
        string output = await RunCheckedAsync(NetworkSetupExecutable, ["-getdnsservers", service], stage, cancellationToken).ConfigureAwait(false);
        string trimmed = output.Trim();
        if (trimmed.Length == 0)
            throw Failure($"{stage} failed: networksetup returned no DNS state for service '{service}'.");
        if (trimmed.StartsWith("There aren't any DNS Servers set on ", StringComparison.Ordinal))
            return Array.Empty<string>();

        var servers = new List<string>();
        foreach (string raw in trimmed.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0)
                continue;
            if (!IPAddress.TryParse(line, out IPAddress? address)
                || address.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
                || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.IsIPv4MappedToIPv6)
                throw Failure($"{stage} failed: networksetup returned an unrecognized DNS server '{Sanitize(line)}' for service '{service}'.");
            servers.Add(address.ToString());
        }
        if (servers.Count == 0)
            throw Failure($"{stage} failed: networksetup returned an empty DNS server list for service '{service}'.");
        return servers.ToArray();
    }

    private async ValueTask ApplyDnsAsync(MacOsDnsState dns, CancellationToken cancellationToken)
    {
        string[] applied = dns.AppliedServers;
        foreach (MacOsServiceDnsState saved in dns.Services)
        {
            string[] current = await GetDnsServersAsync(saved.Service, "apply", cancellationToken).ConfigureAwait(false);
            if (current.AsSpan().SequenceEqual(applied))
                continue;
            if (!current.AsSpan().SequenceEqual(saved.Servers))
                throw Failure($"apply failed: DNS servers for service '{saved.Service}' changed since capture; no further DNS writes were made.");
            string[] arguments = ["-setdnsservers", saved.Service, .. applied];
            await RunCheckedAsync(NetworkSetupExecutable, arguments, "apply", cancellationToken).ConfigureAwait(false);
            string[] after = await GetDnsServersAsync(saved.Service, "apply", cancellationToken).ConfigureAwait(false);
            if (!after.AsSpan().SequenceEqual(applied))
                throw Failure($"apply failed: networksetup did not retain the tunnel DNS servers for service '{saved.Service}'.");
        }
    }

    private async ValueTask RestoreDnsAsync(MacOsDnsState dns, CancellationToken cancellationToken)
    {
        string[] applied = dns.AppliedServers;
        string[] existing = await ListServicesAsync("restore", includeDisabled: true, cancellationToken).ConfigureAwait(false);
        var existingSet = new HashSet<string>(existing, StringComparer.Ordinal);
        foreach (MacOsServiceDnsState saved in dns.Services)
        {
            if (!existingSet.Contains(saved.Service))
                continue;
            string[] current = await GetDnsServersAsync(saved.Service, "restore", cancellationToken).ConfigureAwait(false);
            if (current.AsSpan().SequenceEqual(saved.Servers))
                continue;
            if (!current.AsSpan().SequenceEqual(applied))
                continue;
            var arguments = new List<string> { "-setdnsservers", saved.Service };
            if (saved.HadExplicitServers)
                arguments.AddRange(saved.Servers);
            else
                arguments.Add("empty");
            await RunCheckedAsync(NetworkSetupExecutable, arguments, "restore", cancellationToken).ConfigureAwait(false);
        }

        foreach (MacOsServiceDnsState saved in dns.Services)
        {
            if (!existingSet.Contains(saved.Service))
                continue;
            string[] after = await GetDnsServersAsync(saved.Service, "restore", cancellationToken).ConfigureAwait(false);
            if (after.AsSpan().SequenceEqual(applied) && !saved.Servers.AsSpan().SequenceEqual(applied))
                throw Failure($"restore failed: DNS servers for service '{saved.Service}' still equal the tunnel values.");
        }
    }

    private static void ValidateEnabledServices(MacOsDnsState dns, string[] current)
    {
        var expected = new HashSet<string>(dns.Services.Select(static s => s.Service), StringComparer.Ordinal);
        if (!expected.SetEquals(current))
            throw Failure("apply failed: enabled network services changed between capture and apply; no interface, route or DNS changes were made.");
    }

    private async ValueTask EnsurePinnedRouteAsync(IPAddress address, MacOsRouteNextHopState hop, string iface, CancellationToken cancellationToken)
    {
        string family = address.AddressFamily == AddressFamily.InterNetworkV6 ? "-inet6" : "-inet";
        string[] nextHop = BuildNextHopArguments(hop, address.AddressFamily);
        var arguments = new List<string> { "-n", "add", family, "-host", address.ToString() };
        arguments.AddRange(nextHop);
        TunnelProcessResult add = await RunRawAsync(RouteExecutable, arguments, "apply", cancellationToken).ConfigureAwait(false);
        if (add.ExitCode == 0)
            return;
        RouteEntry? probe = await GetRouteAsync(address.AddressFamily, address.ToString(), "apply", cancellationToken, allowMissing: true).ConfigureAwait(false);
        int hostPrefix = address.AddressFamily == AddressFamily.InterNetworkV6 ? 128 : 32;
        if (probe is not null && !probe.IsKernelSynthesized && probe.PrefixLength == hostPrefix && RouteMatchesNextHop(probe, hop, address.AddressFamily))
            return;
        throw Failure($"apply failed: could not pin bypass route {address} via {hop.Interface} (route exited {add.ExitCode}): {CommandDetail(add)}.");
    }

    private async ValueTask EnsureTunnelRouteAsync(PlannedRoute planned, string iface, CancellationToken cancellationToken)
    {
        TunnelProcessResult add = await RunRawAsync(
            RouteExecutable,
            ["-n", "add", planned.FamilyFlag, "-net", planned.Cidr, "-interface", iface],
            "apply",
            cancellationToken).ConfigureAwait(false);
        if (add.ExitCode == 0)
            return;
        RouteEntry? probe = await GetRouteAsync(planned.Family, planned.Network.ToString(), "apply", cancellationToken, allowMissing: true).ConfigureAwait(false);
        if (probe is not null && !probe.IsKernelSynthesized && probe.PrefixLength == planned.PrefixLength
            && probe.Network.Equals(planned.Network) && string.Equals(probe.Interface, iface, StringComparison.Ordinal))
            return;
        throw Failure($"apply failed: could not add route {planned.Cidr} via {iface} (route exited {add.ExitCode}): {CommandDetail(add)}.");
    }

    private async ValueTask RemoveTunnelRouteIfOwnedAsync(PlannedRoute planned, string iface, CancellationToken cancellationToken)
    {
        TunnelProcessResult delete = await RunRawAsync(
            RouteExecutable,
            ["-n", "delete", planned.FamilyFlag, "-net", planned.Cidr, "-interface", iface],
            "restore",
            cancellationToken).ConfigureAwait(false);
        if (delete.ExitCode == 0 || IsRouteMissing(delete))
            return;
        throw Failure($"restore failed: could not remove route {planned.Cidr} from {iface} (delete exited {delete.ExitCode}): {CommandDetail(delete)}.");
    }

    private async ValueTask<bool> IsSessionTunnelInterfaceAsync(string iface, IPAddress tunnelAddress, CancellationToken cancellationToken)
    {
        TunnelProcessResult probe = await RunRawAsync(IfconfigExecutable, [iface], "restore", cancellationToken).ConfigureAwait(false);
        if (probe.ExitCode != 0)
        {
            if (IsInterfaceMissing(probe))
                return false;
            throw Failure($"restore failed: ifconfig {iface} exited with code {probe.ExitCode}: {CommandDetail(probe)}.");
        }
        foreach (string raw in probe.StandardOutput.Split('\n'))
        {
            string[] fields = raw.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length >= 2 && fields[0] == "inet"
                && IPAddress.TryParse(StripGatewayZone(fields[1]), out IPAddress? current)
                && current.Equals(tunnelAddress))
                return true;
        }
        return false;
    }

    private async ValueTask RemovePinnedRouteIfOwnedAsync(IPAddress address, MacOsRouteNextHopState hop, CancellationToken cancellationToken)
    {
        RouteEntry? probe = await GetRouteAsync(address.AddressFamily, address.ToString(), "restore", cancellationToken, allowMissing: true).ConfigureAwait(false);
        int hostPrefix = address.AddressFamily == AddressFamily.InterNetworkV6 ? 128 : 32;
        if (probe is null || probe.IsKernelSynthesized || probe.PrefixLength != hostPrefix || !RouteMatchesNextHop(probe, hop, address.AddressFamily))
            return;
        string family = address.AddressFamily == AddressFamily.InterNetworkV6 ? "-inet6" : "-inet";
        var arguments = new List<string> { "-n", "delete", family, "-host", address.ToString() };
        arguments.AddRange(BuildNextHopArguments(hop, address.AddressFamily));
        TunnelProcessResult delete = await RunRawAsync(RouteExecutable, arguments, "restore", cancellationToken).ConfigureAwait(false);
        RouteEntry? after = await GetRouteAsync(address.AddressFamily, address.ToString(), "restore", cancellationToken, allowMissing: true).ConfigureAwait(false);
        if (after is not null && !after.IsKernelSynthesized && after.PrefixLength == hostPrefix && RouteMatchesNextHop(after, hop, address.AddressFamily))
            throw Failure($"restore failed: pinned bypass route {address} still uses {hop.Interface} (delete exited {delete.ExitCode}): {CommandDetail(delete)}.");
    }

    private static bool RouteMatchesNextHop(RouteEntry entry, MacOsRouteNextHopState hop, AddressFamily family)
    {
        if (!string.Equals(entry.Interface, hop.Interface, StringComparison.Ordinal))
            return false;
        if (hop.Gateway.StartsWith("link#", StringComparison.Ordinal))
            return entry.Gateway is null || entry.Gateway.StartsWith("link#", StringComparison.Ordinal);
        string expected = StripGatewayZone(hop.Gateway);
        string? actual = entry.Gateway is null ? null : StripGatewayZone(entry.Gateway);
        return IPAddress.TryParse(expected, out IPAddress? expectedAddress)
            && expectedAddress.AddressFamily == family
            && IPAddress.TryParse(actual, out IPAddress? actualAddress)
            && expectedAddress.Equals(actualAddress);
    }

    private static string StripGatewayZone(string gateway)
    {
        int percent = gateway.IndexOf('%');
        return percent < 0 ? gateway : gateway[..percent];
    }

    private static string[] BuildNextHopArguments(MacOsRouteNextHopState hop, AddressFamily family)
    {
        string iface = ValidateUpstreamInterface(hop.Interface);
        if (hop.Gateway.StartsWith("link#", StringComparison.Ordinal))
        {
            ReadOnlySpan<char> index = hop.Gateway.AsSpan(5);
            if (index.IsEmpty || !index.ContainsAnyExceptInRange('0', '9'))
                throw Failure($"snapshot upstream link-layer gateway '{Sanitize(hop.Gateway)}' is invalid.");
            return ["-interface", iface];
        }
        string[] gatewayParts = hop.Gateway.Split('%');
        if (gatewayParts.Length > 2 || !IPAddress.TryParse(gatewayParts[0], out IPAddress? gateway)
            || gateway.AddressFamily != family || gateway.Equals(IPAddress.Any) || gateway.Equals(IPAddress.IPv6Any))
            throw Failure($"snapshot upstream gateway '{Sanitize(hop.Gateway)}' is not a valid {FamilyName(family)} address.");
        if (gatewayParts.Length == 2 && !string.Equals(gatewayParts[1], iface, StringComparison.Ordinal))
            throw Failure("snapshot upstream gateway scope does not match its interface.");
        string literal = gateway.ToString();
        if (family == AddressFamily.InterNetworkV6 && gateway.IsIPv6LinkLocal)
            literal += "%" + iface;
        return [literal];
    }

    private static string FamilyName(AddressFamily family) => family == AddressFamily.InterNetworkV6 ? "IPv6" : "IPv4";

    private async ValueTask<RouteEntry?> GetRouteAsync(
        AddressFamily family,
        string destination,
        string stage,
        CancellationToken cancellationToken,
        bool allowMissing = false)
    {
        string flag = family == AddressFamily.InterNetworkV6 ? "-inet6" : "-inet";
        TunnelProcessResult result = await RunRawAsync(RouteExecutable, ["-n", "get", flag, destination], stage, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            if (allowMissing && IsRouteMissing(result))
                return null;
            throw Failure($"{stage} failed: route -n get {flag} {destination} exited with code {result.ExitCode}: {CommandDetail(result)}.");
        }
        try
        {
            return ParseRoute(result.StandardOutput, family);
        }
        catch (FormatException ex)
        {
            throw Failure($"{stage} failed: route -n get {flag} {destination} returned unparseable output: {ex.Message}", ex);
        }
    }

    private static bool IsRouteMissing(TunnelProcessResult result)
    {
        string detail = result.StandardError + "\n" + result.StandardOutput;
        return detail.Contains("not in table", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("not found", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("no such", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsInterfaceMissing(TunnelProcessResult result)
    {
        string detail = result.StandardError + "\n" + result.StandardOutput;
        return detail.Contains("does not exist", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("not found", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("no such", StringComparison.OrdinalIgnoreCase);
    }

    private static RouteEntry ParseRoute(string output, AddressFamily expectedFamily)
    {
        string? destination = null, mask = null, gateway = null, iface = null, flags = null;
        foreach (string raw in output.Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith("destination:", StringComparison.Ordinal))
                destination = line["destination:".Length..].Trim();
            else if (line.StartsWith("mask:", StringComparison.Ordinal))
                mask = line["mask:".Length..].Trim();
            else if (line.StartsWith("gateway:", StringComparison.Ordinal))
                gateway = line["gateway:".Length..].Trim();
            else if (line.StartsWith("interface:", StringComparison.Ordinal))
                iface = line["interface:".Length..].Trim();
            else if (line.StartsWith("flags:", StringComparison.Ordinal))
                flags = line["flags:".Length..].Trim();
        }
        if (string.IsNullOrWhiteSpace(destination) || string.IsNullOrWhiteSpace(iface))
            throw new FormatException("output is missing destination or interface.");
        flags ??= string.Empty;
        var flagSet = new HashSet<string>(flags.Trim().Trim('<', '>').Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.OrdinalIgnoreCase);
        int maxPrefix = expectedFamily == AddressFamily.InterNetworkV6 ? 128 : 32;
        IPAddress networkAddress;
        int embeddedPrefix = -1;
        if (string.Equals(destination, "default", StringComparison.OrdinalIgnoreCase))
        {
            networkAddress = expectedFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any;
            embeddedPrefix = 0;
        }
        else
        {
            string literal = destination;
            int slash = literal.IndexOf('/');
            if (slash >= 0)
            {
                if (!int.TryParse(literal[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out embeddedPrefix))
                    throw new FormatException($"invalid destination prefix '{destination}'.");
                literal = literal[..slash];
            }
            if (!IPAddress.TryParse(StripGatewayZone(literal), out IPAddress? address) || address.AddressFamily != expectedFamily)
                throw new FormatException($"invalid {FamilyName(expectedFamily)} destination '{destination}'.");
            networkAddress = address;
        }

        int prefix = embeddedPrefix;
        if (!string.IsNullOrWhiteSpace(mask) && !string.Equals(mask, "default", StringComparison.OrdinalIgnoreCase))
        {
            int maskPrefix = ParseMaskPrefix(mask, expectedFamily);
            if (prefix >= 0 && prefix != maskPrefix)
                throw new FormatException($"destination prefix {prefix} disagrees with mask prefix {maskPrefix}.");
            prefix = maskPrefix;
        }
        else if (prefix < 0 && flagSet.Contains("HOST"))
        {
            prefix = maxPrefix;
        }
        if (prefix is < 0 || prefix > maxPrefix)
            throw new FormatException("output has no usable destination mask or host flag.");
        if (prefix == 0)
            networkAddress = expectedFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any;
        else
            networkAddress = MaskAddress(networkAddress, prefix);
        if (string.IsNullOrWhiteSpace(iface))
            throw new FormatException("output has no interface.");
        if (gateway is not null && gateway.Length == 0)
            gateway = null;
        return new RouteEntry(networkAddress, prefix, gateway, iface, flags);
    }

    private static int ParseMaskPrefix(string mask, AddressFamily family)
    {
        if (family == AddressFamily.InterNetwork)
        {
            if (mask.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                && uint.TryParse(mask.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint value))
            {
                Span<byte> bytes = stackalloc byte[4];
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
                return CountPrefixBits(bytes, family);
            }
            if (IPAddress.TryParse(mask, out IPAddress? dotted) && dotted.AddressFamily == AddressFamily.InterNetwork)
                return CountPrefixBits(dotted.GetAddressBytes(), family);
            throw new FormatException($"invalid IPv4 mask '{mask}'.");
        }
        if (IPAddress.TryParse(mask, out IPAddress? maskAddress) && maskAddress.AddressFamily == AddressFamily.InterNetworkV6)
            return CountPrefixBits(maskAddress.GetAddressBytes(), family);
        throw new FormatException($"invalid IPv6 mask '{mask}'.");
    }

    private static int CountPrefixBits(ReadOnlySpan<byte> bytes, AddressFamily family)
    {
        int total = 0;
        bool zeroSeen = false;
        foreach (byte b in bytes)
        {
            for (int bit = 7; bit >= 0; bit--)
            {
                bool set = ((b >> bit) & 1) != 0;
                if (set)
                {
                    if (zeroSeen)
                        throw new FormatException($"{FamilyName(family)} mask is not contiguous.");
                    total++;
                }
                else
                {
                    zeroSeen = true;
                }
            }
        }
        return total;
    }

    private static IPAddress MaskAddress(IPAddress address, int prefix)
    {
        byte[] bytes = address.GetAddressBytes();
        int remaining = prefix;
        for (int i = 0; i < bytes.Length; i++)
        {
            if (remaining >= 8)
            {
                remaining -= 8;
                continue;
            }
            bytes[i] = remaining <= 0 ? (byte)0 : (byte)(bytes[i] & (0xFF << (8 - remaining)));
            remaining = 0;
        }
        return new IPAddress(bytes);
    }

    private static int TunnelPrefixCover(IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetwork)
            return 1;
        byte[] bytes = address.GetAddressBytes();
        if ((bytes[0] & 0xFE) == 0xFC)
            return 7;
        if ((bytes[0] & 0xF0) is 0x20 or 0x30)
            return 4;
        return 1;
    }

    private static void ValidateCleanInterface(string output, string iface)
    {
        foreach (string raw in output.Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith("inet ", StringComparison.Ordinal))
                throw Failure($"capture failed: TUN interface '{iface}' already has an IPv4 address; choose a fresh utun unit.");
            if (!line.StartsWith("inet6 ", StringComparison.Ordinal))
                continue;
            string[] fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length >= 2 && IPAddress.TryParse(StripGatewayZone(fields[1]), out IPAddress? address) && address.IsIPv6LinkLocal)
                continue;
            throw Failure($"capture failed: TUN interface '{iface}' already has a non-link-local IPv6 address; choose a fresh utun unit.");
        }
    }

    private static string ValidateUpstreamInterface(string? name)
    {
        try
        {
            TunnelHostValidation.ValidateInterfaceName(name, nameof(name));
            return name!;
        }
        catch (ArgumentException ex)
        {
            throw Failure("snapshot upstream interface name is invalid.", ex);
        }
    }

    private static string Sanitize(string text)
    {
        char[] chars = text.Trim().Select(static c => char.IsControl(c) ? ' ' : c).ToArray();
        string cleaned = new string(chars);
        return cleaned.Length <= 120 ? cleaned : cleaned[..120];
    }

    private static string CommandDetail(TunnelProcessResult result)
    {
        string detail = Sanitize(result.StandardError);
        if (detail.Length == 0)
            detail = Sanitize(result.StandardOutput);
        return detail.Length == 0 ? "no command output" : detail;
    }

    private static string PrefixToNetmask(int prefix)
    {
        uint mask = uint.MaxValue << (32 - prefix);
        return $"{mask >> 24}.{(mask >> 16) & 0xFF}.{(mask >> 8) & 0xFF}.{mask & 0xFF}";
    }

    private static bool TryParseCanonicalUtun(string name)
    {
        if (!name.StartsWith("utun", StringComparison.Ordinal) || name.Length == 4 || name.Length > 14)
            return false;
        ReadOnlySpan<char> digits = name.AsSpan(4);
        foreach (char c in digits)
        {
            if (c is < '0' or > '9')
                return false;
        }
        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int unit)
            && unit is >= 0 and <= 65534
            && string.Equals(name, "utun" + unit.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    private void ValidateOriginal(TunnelPlatformSnapshot original, TunnelPlatformRequest request)
    {
        if (!string.Equals(original.PlatformId, PlatformName, StringComparison.Ordinal))
            throw Failure("snapshot platform does not match the macOS utun/route/networksetup platform.");
        if (!string.Equals(original.InterfaceName, request.InterfaceName, StringComparison.Ordinal))
            throw Failure("snapshot interface does not match the request interface.");
        if (original.OriginalState.ValueKind != JsonValueKind.Object)
            throw Failure("snapshot original state must be a JSON object.");
    }

    private static MacOsPlatformState ReadState(TunnelPlatformSnapshot original)
    {
        try
        {
            MacOsPlatformState? state = original.OriginalState.Deserialize(TunnelHostJsonContext.Default.MacOsPlatformState);
            return state ?? throw Failure("snapshot original state is empty.");
        }
        catch (JsonException ex)
        {
            throw Failure("snapshot original state is malformed: " + ex.Message, ex);
        }
    }

    private static void ValidateStateAgainstRequest(MacOsPlatformState state, TunnelPlatformRequest request)
    {
        if (!string.Equals(state.InterfaceName, request.InterfaceName, StringComparison.Ordinal) || !TryParseCanonicalUtun(state.InterfaceName))
            throw Failure("snapshot state interface does not match a canonical utunN in the request.");
        if (state.UpstreamIpv4 is null || state.BypassRoutes is null || state.Dns is null)
            throw Failure("snapshot state is missing required upstream, bypass or DNS data.");
        ValidateNextHop(state.UpstreamIpv4, AddressFamily.InterNetwork, state.InterfaceName);
        if (request.EnableIpv6)
        {
            if (state.UpstreamIpv6 is null)
            {
                if (!request.BlockIpv6)
                    throw Failure("snapshot state is missing the captured IPv6 upstream path.");
            }
            else
            {
                ValidateNextHop(state.UpstreamIpv6, AddressFamily.InterNetworkV6, state.InterfaceName);
            }
        }
        else if (state.UpstreamIpv6 is not null)
        {
            throw Failure("snapshot state contains IPv6 upstream data but the request has EnableIpv6=false.");
        }
        var expectedBypass = new HashSet<string>(request.BypassAddresses.Select(static a => a.ToString()), StringComparer.Ordinal);
        var capturedBypass = new HashSet<string>(StringComparer.Ordinal);
        foreach (MacOsBypassRouteState? saved in state.BypassRoutes)
        {
            if (saved is null || !IPAddress.TryParse(saved.Address, out IPAddress? address))
                throw Failure("snapshot bypass routes contain an invalid address.");
            if (!capturedBypass.Add(saved.Address))
                throw Failure("snapshot bypass routes contain a duplicate address.");
            if (saved.NeedsPinnedRoute && address.AddressFamily == AddressFamily.InterNetworkV6 && state.UpstreamIpv6 is null)
                throw Failure("snapshot pins an IPv6 bypass route without an IPv6 upstream path.");
        }
        if (!expectedBypass.SetEquals(capturedBypass))
            throw Failure("snapshot bypass routes do not match the request bypass addresses.");

        MacOsDnsState dns = state.Dns;
        if (dns.Services is null || dns.AppliedServers is null || dns.Services.Length == 0)
            throw Failure("snapshot DNS state is missing enabled services or applied servers.");
        string[] expectedServers = request.DnsServers.Select(static a => a.ToString()).ToArray();
        if (!dns.AppliedServers.AsSpan().SequenceEqual(expectedServers))
            throw Failure("snapshot applied DNS servers do not match the request DNS servers.");
        var services = new HashSet<string>(StringComparer.Ordinal);
        foreach (MacOsServiceDnsState? saved in dns.Services)
        {
            if (saved is null || string.IsNullOrWhiteSpace(saved.Service) || saved.Service.Any(static c => c == '\0' || char.IsControl(c)))
                throw Failure("snapshot DNS state contains an invalid network service name.");
            if (!services.Add(saved.Service))
                throw Failure("snapshot DNS state contains duplicate network services.");
            if (saved.Servers is null || (saved.Servers.Length != 0) != saved.HadExplicitServers)
                throw Failure("snapshot DNS state has inconsistent original DNS server data.");
            foreach (string? server in saved.Servers)
            {
                if (server is null || !IPAddress.TryParse(server, out IPAddress? parsed)
                    || parsed.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
                    || parsed.Equals(IPAddress.Any) || parsed.Equals(IPAddress.IPv6Any) || parsed.IsIPv4MappedToIPv6)
                    throw Failure("snapshot DNS state contains an invalid original DNS server.");
            }
        }
    }

    private static void ValidateNextHop(MacOsRouteNextHopState hop, AddressFamily family, string iface)
    {
        if (string.IsNullOrWhiteSpace(hop.Gateway))
            throw Failure("snapshot upstream path is missing its gateway.");
        if (string.Equals(hop.Interface, iface, StringComparison.Ordinal))
            throw Failure("snapshot upstream path cannot use the target utun interface.");
        _ = BuildNextHopArguments(hop, family);
    }

    private async ValueTask<string> RunCheckedAsync(string file, IReadOnlyList<string> arguments, string stage, CancellationToken cancellationToken)
    {
        TunnelProcessResult result = await RunRawAsync(file, arguments, stage, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw Failure($"{stage} failed: '{file}' {string.Join(' ', arguments)} exited with code {result.ExitCode}: {CommandDetail(result)}.");
        return result.StandardOutput;
    }

    private async ValueTask<TunnelProcessResult> RunRawAsync(string file, IReadOnlyList<string> arguments, string stage, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await _runner.RunAsync(file, arguments, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw Failure($"{stage} failed: could not run '{file}' ({ex.GetType().Name}).", ex);
        }
    }

    private static TunnelPlatformException Failure(string message, Exception? inner = null) =>
        new(PlatformName, message, inner);
}
