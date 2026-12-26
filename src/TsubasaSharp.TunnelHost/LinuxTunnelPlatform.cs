using System.Net;
using System.Text.Json;
using TsubasaSharp.Tun.Runtime;

namespace TsubasaSharp.TunnelHost;

/// <summary>
/// Linux OS ownership through <c>ip</c> (iproute2 JSON output) and <c>resolvectl</c>. The target
/// interface must be clean (no IPv4 address, main-table route or per-link DNS/domain configuration)
/// before start. The host installs two /1 routes instead of replacing the default route and pins
/// explicit /32 bypass routes for DNS and relay endpoints via the captured default gateway.
/// </summary>
public sealed class LinuxTunnelPlatform : ITunnelPlatform
{
    public const string PlatformName = "linux-iproute2-resolvectl";
    public const string IpExecutable = "ip";
    public const string ResolvectlExecutable = "resolvectl";

    private readonly ITunnelProcessRunner _runner;
    private readonly Func<string, bool> _interfaceExists;
    private readonly LinuxDnsBackend _dnsBackend;
    private readonly ILinuxResolvConfStore? _resolvConf;

    public LinuxTunnelPlatform(
        ITunnelProcessRunner runner,
        Func<string, bool>? interfaceExists = null,
        LinuxDnsBackend dnsBackend = LinuxDnsBackend.Resolvectl)
    {
        ArgumentNullException.ThrowIfNull(runner);
        if (!Enum.IsDefined(dnsBackend))
            throw new ArgumentOutOfRangeException(nameof(dnsBackend), dnsBackend, "Unknown Linux DNS backend.");
        if (dnsBackend == LinuxDnsBackend.ResolvConf && !OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("The resolv.conf DNS backend is only supported on Linux.");
        _runner = runner;
        _interfaceExists = interfaceExists ?? (static name => Directory.Exists("/sys/class/net/" + name));
        _dnsBackend = dnsBackend;
        _resolvConf = dnsBackend == LinuxDnsBackend.ResolvConf ? new LinuxResolvConfFileStore() : null;
    }

    internal LinuxTunnelPlatform(
        ITunnelProcessRunner runner,
        Func<string, bool>? interfaceExists,
        LinuxDnsBackend dnsBackend,
        ILinuxResolvConfStore resolvConfStore)
    {
        ArgumentNullException.ThrowIfNull(runner);
        if (!Enum.IsDefined(dnsBackend))
            throw new ArgumentOutOfRangeException(nameof(dnsBackend), dnsBackend, "Unknown Linux DNS backend.");
        ArgumentNullException.ThrowIfNull(resolvConfStore);
        _runner = runner;
        _interfaceExists = interfaceExists ?? (static name => Directory.Exists("/sys/class/net/" + name));
        _dnsBackend = dnsBackend;
        _resolvConf = resolvConfStore;
    }

    public string Id => PlatformName;
    public bool SupportsSocketProtection => true;

    public ISocketProtector? CreateSocketProtector(TunnelPlatformSnapshot original, TunnelPlatformRequest request)
    {
        ValidateOriginal(original, request);
        LinuxPlatformState state = ReadState(original);
        ValidateStateAgainstRequest(state, request);
        return new LinuxInterfaceSocketProtector(ValidateUpstreamInterface(state.UpstreamInterface));
    }

    public async ValueTask<TunnelPlatformSnapshot> CaptureAsync(TunnelPlatformRequest request, CancellationToken cancellationToken = default)
    {
        TunnelHostValidation.ValidatePlatformRequest(request);
        ValidateBackendRequest(request);
        cancellationToken.ThrowIfCancellationRequested();
        string iface = request.InterfaceName;
        if (!_interfaceExists(iface))
            throw Failure($"TUN interface '{iface}' does not exist in /sys/class/net; capture cannot proceed.");

        JsonElement addresses = await RunJsonAsync(IpExecutable, ["-j", "-4", "address", "show", "dev", iface], "capture", cancellationToken).ConfigureAwait(false);
        string[] addressList = ParseAddressList(addresses);
        if (addressList.Length != 0)
            throw Failure($"TUN interface '{iface}' already has IPv4 addresses; choose a fresh interface.");

        JsonElement routes = await RunJsonAsync(IpExecutable, ["-j", "-4", "route", "show", "dev", iface, "table", "main"], "capture", cancellationToken).ConfigureAwait(false);
        if (routes.GetArrayLength() != 0)
            throw Failure($"TUN interface '{iface}' already has main-table IPv4 routes; choose a fresh interface.");

        if (request.EnableIpv6)
        {
            JsonElement addresses6 = await RunJsonAsync(IpExecutable, ["-j", "-6", "address", "show", "dev", iface], "capture", cancellationToken).ConfigureAwait(false);
            if (ParseAddressList(addresses6).Length != 0)
                throw Failure($"TUN interface '{iface}' already has IPv6 addresses; choose a fresh interface.");
            JsonElement routes6 = await RunJsonAsync(IpExecutable, ["-j", "-6", "route", "show", "dev", iface, "table", "main"], "capture", cancellationToken).ConfigureAwait(false);
            if (routes6.GetArrayLength() != 0)
                throw Failure($"TUN interface '{iface}' already has main-table IPv6 routes; choose a fresh interface.");
        }

        string[] dns = Array.Empty<string>();
        string[] domains = Array.Empty<string>();
        LinuxResolvConfState? originalResolvConf = null;
        if (_dnsBackend == LinuxDnsBackend.Resolvectl)
        {
            string dnsText = await RunRequiredAsync(ResolvectlExecutable, ["dns", iface], "capture", cancellationToken).ConfigureAwait(false);
            dns = ParseResolvectlValues(dnsText);
            if (dns.Length != 0)
                throw Failure($"TUN interface '{iface}' already has per-link DNS servers; choose a fresh interface or clear them first.");
            string domainText = await RunRequiredAsync(ResolvectlExecutable, ["domain", iface], "capture", cancellationToken).ConfigureAwait(false);
            domains = ParseResolvectlValues(domainText);
            if (domains.Length != 0)
                throw Failure($"TUN interface '{iface}' already has per-link DNS domains; choose a fresh interface or clear them first.");
        }
        else
        {
            originalResolvConf = CaptureResolvConf();
        }

        JsonElement defaultsJson = await RunJsonAsync(IpExecutable, ["-j", "-4", "route", "show", "default"], "capture", cancellationToken).ConfigureAwait(false);
        (LinuxDefaultRouteState[] defaults, bool hadUnsuitableDefault) = ParseDefaults(defaultsJson);
        if (defaults.Length == 0)
        {
            throw Failure(hadUnsuitableDefault
                ? "No supported IPv4 default route: the default route must have an explicit gateway and a single non-multipath path."
                : "No IPv4 default route with a gateway exists; cannot construct loop-free bypass routes.");
        }
        LinuxDefaultRouteState upstream = defaults.OrderBy(static r => r.Metric).First();

        LinuxDefaultRouteState[] ipv6Defaults = Array.Empty<LinuxDefaultRouteState>();
        LinuxDefaultRouteState? upstream6 = null;
        if (request.EnableIpv6)
        {
            JsonElement defaults6Json = await RunJsonAsync(IpExecutable, ["-j", "-6", "route", "show", "default"], "capture", cancellationToken).ConfigureAwait(false);
            (ipv6Defaults, bool hadUnsuitableDefault6) = ParseDefaults(defaults6Json, ipv6: true);
            if (ipv6Defaults.Length == 0)
            {
                // With BlockIpv6 there may be no upstream IPv6 route at all; the platform still installs
                // the TUN half-default routes and the client drops everything arriving on them.
                if (!request.BlockIpv6)
                {
                    throw Failure(hadUnsuitableDefault6
                        ? "No supported IPv6 default route: the default route must have an explicit gateway and a single non-multipath path."
                        : "No IPv6 default route with a gateway exists; cannot construct loop-free IPv6 bypass routes.");
                }
            }
            else
            {
                upstream6 = ipv6Defaults.OrderBy(static r => r.Metric).First();
            }
        }

        var bypass = new List<LinuxBypassState>();
        foreach (IPAddress address in request.BypassAddresses)
        {
            string prefix = GetBypassPrefix(address);
            string family = GetFamilyFlag(address);
            JsonElement exact = await RunJsonAsync(IpExecutable, ["-j", family, "route", "show", "exact", prefix], "capture", cancellationToken).ConfigureAwait(false);
            bypass.Add(new LinuxBypassState { Address = address.ToString(), Covered = HasExactRoute(exact, address) });
        }

        var state = new LinuxPlatformState
        {
            InterfaceName = iface,
            Addresses = addressList,
            InterfaceRoutes = Array.Empty<string>(),
            DnsServers = dns,
            DnsDomains = domains,
            DefaultRoutes = defaults,
            UpstreamGateway = upstream.Gateway,
            UpstreamInterface = upstream.Interface,
            Bypass = bypass.ToArray(),
            DnsBackend = _dnsBackend,
            OriginalResolvConf = originalResolvConf,
            Ipv6DefaultRoutes = request.EnableIpv6 ? ipv6Defaults : null,
            Ipv6UpstreamGateway = upstream6?.Gateway,
            Ipv6UpstreamInterface = upstream6?.Interface,
        };
        return CreateSnapshot(state);
    }


    public async ValueTask ApplyAsync(TunnelPlatformSnapshot original, TunnelPlatformRequest request, CancellationToken cancellationToken = default)
    {
        ValidateOriginal(original, request);
        LinuxPlatformState state = ReadState(original);
        ValidateStateAgainstRequest(state, request);
        cancellationToken.ThrowIfCancellationRequested();
        string iface = request.InterfaceName;
        IPAddress gateway = IPAddress.Parse(state.UpstreamGateway);
        string upstreamInterface = ValidateUpstreamInterface(state.UpstreamInterface);
        IPAddress? gateway6 = request.EnableIpv6 && state.Ipv6UpstreamGateway is not null ? IPAddress.Parse(state.Ipv6UpstreamGateway) : null;
        string? upstreamInterface6 = request.EnableIpv6 && state.Ipv6UpstreamInterface is not null ? ValidateUpstreamInterface(state.Ipv6UpstreamInterface) : null;

        await RunRequiredAsync(IpExecutable, ["link", "set", "dev", iface, "mtu", request.Mtu.ToString(System.Globalization.CultureInfo.InvariantCulture)], "apply", cancellationToken).ConfigureAwait(false);
        await RunRequiredAsync(IpExecutable, ["-4", "address", "add", FormatAddressPrefix(request.TunnelAddress, request.PrefixLength), "dev", iface], "apply", cancellationToken).ConfigureAwait(false);
        if (request.EnableIpv6 && !request.BlockIpv6)
            await RunRequiredAsync(IpExecutable, ["-6", "address", "add", FormatAddressPrefix(request.Ipv6TunnelAddress!, request.Ipv6PrefixLength), "dev", iface], "apply", cancellationToken).ConfigureAwait(false);
        await RunRequiredAsync(IpExecutable, ["link", "set", "dev", iface, "up"], "apply", cancellationToken).ConfigureAwait(false);

        foreach (LinuxBypassState bypass in state.Bypass)
        {
            if (bypass.Covered)
                continue;
            IPAddress address = IPAddress.Parse(bypass.Address);
            bool ipv6 = address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
            if (ipv6 && (request.BlockIpv6 || gateway6 is null || upstreamInterface6 is null))
                continue;
            string family = ipv6 ? "-6" : "-4";
            string bypassGateway = (ipv6 ? gateway6! : gateway).ToString();
            string bypassInterface = ipv6 ? upstreamInterface6! : upstreamInterface;
            await RunRequiredAsync(IpExecutable, [family, "route", "add", GetBypassPrefix(address), "via", bypassGateway, "dev", bypassInterface], "apply", cancellationToken).ConfigureAwait(false);
        }

        await RunRequiredAsync(IpExecutable, ["-4", "route", "add", "0.0.0.0/1", "dev", iface], "apply", cancellationToken).ConfigureAwait(false);
        await RunRequiredAsync(IpExecutable, ["-4", "route", "add", "128.0.0.0/1", "dev", iface], "apply", cancellationToken).ConfigureAwait(false);
        if (request.EnableIpv6)
        {
            await RunRequiredAsync(IpExecutable, ["-6", "route", "add", "::/1", "dev", iface], "apply", cancellationToken).ConfigureAwait(false);
            await RunRequiredAsync(IpExecutable, ["-6", "route", "add", "8000::/1", "dev", iface], "apply", cancellationToken).ConfigureAwait(false);
        }

        if (_dnsBackend == LinuxDnsBackend.Resolvectl)
        {
            string[] dnsArgs = ["dns", iface, .. request.DnsServers.Select(static a => a.ToString())];
            await RunRequiredAsync(ResolvectlExecutable, dnsArgs, "apply", cancellationToken).ConfigureAwait(false);
            await RunRequiredAsync(ResolvectlExecutable, ["domain", iface, "~."], "apply", cancellationToken).ConfigureAwait(false);
            await RunRequiredAsync(ResolvectlExecutable, ["default-route", iface, "yes"], "apply", cancellationToken).ConfigureAwait(false);
        }
        else
        {
            WriteResolvConf(request.DnsServers);
        }
    }

    public async ValueTask RestoreAsync(TunnelPlatformSnapshot original, TunnelPlatformRequest request, CancellationToken cancellationToken = default)
    {
        ValidateOriginal(original, request);
        LinuxPlatformState state = ReadState(original);
        ValidateStateAgainstRequest(state, request);
        cancellationToken.ThrowIfCancellationRequested();
        string iface = request.InterfaceName;
        IPAddress gateway = IPAddress.Parse(state.UpstreamGateway);
        string upstreamInterface = ValidateUpstreamInterface(state.UpstreamInterface);
        IPAddress? gateway6 = request.EnableIpv6 && state.Ipv6UpstreamGateway is not null ? IPAddress.Parse(state.Ipv6UpstreamGateway) : null;
        string? upstreamInterface6 = request.EnableIpv6 && state.Ipv6UpstreamInterface is not null ? ValidateUpstreamInterface(state.Ipv6UpstreamInterface) : null;
        bool interfaceExists = _interfaceExists(iface);

        if (interfaceExists)
        {
            foreach (string halfDefault in new[] { "0.0.0.0/1", "128.0.0.0/1" })
            {
                JsonElement existingRoutes = await RunJsonAsync(IpExecutable, ["-j", "-4", "route", "show", "exact", halfDefault], "restore", cancellationToken).ConfigureAwait(false);
                foreach (JsonElement route in existingRoutes.EnumerateArray())
                {
                    if (TryGetString(route, "dev") == iface && IsPrefix(TryGetString(route, "dst"), halfDefault))
                        await RunRequiredAsync(IpExecutable, ["-4", "route", "del", halfDefault, "dev", iface], "restore", cancellationToken).ConfigureAwait(false);
                }
            }
            if (request.EnableIpv6)
            {
                foreach (string halfDefault6 in new[] { "::/1", "8000::/1" })
                {
                    JsonElement existingRoutes = await RunJsonAsync(IpExecutable, ["-j", "-6", "route", "show", "exact", halfDefault6], "restore", cancellationToken).ConfigureAwait(false);
                    foreach (JsonElement route in existingRoutes.EnumerateArray())
                    {
                        if (TryGetString(route, "dev") == iface && IsPrefix(TryGetString(route, "dst"), halfDefault6))
                            await RunRequiredAsync(IpExecutable, ["-6", "route", "del", halfDefault6, "dev", iface], "restore", cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            JsonElement currentAddresses = await RunJsonAsync(IpExecutable, ["-j", "-4", "address", "show", "dev", iface], "restore", cancellationToken).ConfigureAwait(false);
            string wanted = FormatAddressPrefix(request.TunnelAddress, request.PrefixLength);
            if (AddressListContains(currentAddresses, wanted))
                await RunRequiredAsync(IpExecutable, ["-4", "address", "del", wanted, "dev", iface], "restore", cancellationToken).ConfigureAwait(false);
            if (request.EnableIpv6 && !request.BlockIpv6)
            {
                JsonElement currentAddresses6 = await RunJsonAsync(IpExecutable, ["-j", "-6", "address", "show", "dev", iface], "restore", cancellationToken).ConfigureAwait(false);
                string wanted6 = FormatAddressPrefix(request.Ipv6TunnelAddress!, request.Ipv6PrefixLength);
                if (AddressListContains(currentAddresses6, wanted6))
                    await RunRequiredAsync(IpExecutable, ["-6", "address", "del", wanted6, "dev", iface], "restore", cancellationToken).ConfigureAwait(false);
            }

            if (_dnsBackend == LinuxDnsBackend.Resolvectl)
                await RunRequiredAsync(ResolvectlExecutable, ["revert", iface], "restore", cancellationToken).ConfigureAwait(false);
            await RunRequiredAsync(IpExecutable, ["link", "set", "dev", iface, "down"], "restore", cancellationToken).ConfigureAwait(false);
        }

        // The resolver file lives outside the TUN interface and must be restored even after it vanished.
        if (_dnsBackend == LinuxDnsBackend.ResolvConf)
            RestoreResolvConf(state.OriginalResolvConf);

        // Bypass routes live on the physical interface and survive TUN closure, so they must always be removed.
        foreach (LinuxBypassState bypass in state.Bypass)
        {
            if (bypass.Covered)
                continue;
            IPAddress address = IPAddress.Parse(bypass.Address);
            bool ipv6 = address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
            if (ipv6 && (request.BlockIpv6 || gateway6 is null || upstreamInterface6 is null))
                continue;
            string family = ipv6 ? "-6" : "-4";
            string prefix = GetBypassPrefix(address);
            string bypassGateway = (ipv6 ? gateway6! : gateway).ToString();
            string bypassInterface = ipv6 ? upstreamInterface6! : upstreamInterface;
            JsonElement existingRoutes = await RunJsonAsync(IpExecutable, ["-j", family, "route", "show", "exact", prefix], "restore", cancellationToken).ConfigureAwait(false);
            bool ours = false;
            foreach (JsonElement route in existingRoutes.EnumerateArray())
            {
                if (TryGetString(route, "dev") == bypassInterface
                    && GatewayEquals(TryGetString(route, "gateway"), bypassGateway)
                    && IsPrefix(TryGetString(route, "dst"), prefix))
                {
                    ours = true;
                    break;
                }
            }
            if (ours)
                await RunRequiredAsync(IpExecutable, [family, "route", "del", prefix, "via", bypassGateway, "dev", bypassInterface], "restore", cancellationToken).ConfigureAwait(false);
        }
    }


    private TunnelPlatformSnapshot CreateSnapshot(LinuxPlatformState state)
    {
        JsonElement original = JsonSerializer.SerializeToElement(state, TunnelHostJsonContext.Default.LinuxPlatformState);
        return new TunnelPlatformSnapshot
        {
            PlatformId = Id,
            InterfaceName = state.InterfaceName,
            OriginalState = original,
        };
    }

    private static void ValidateOriginal(TunnelPlatformSnapshot original, TunnelPlatformRequest request)
    {
        ArgumentNullException.ThrowIfNull(original);
        TunnelHostValidation.ValidatePlatformRequest(request);
        if (!string.Equals(original.PlatformId, PlatformName, StringComparison.Ordinal))
            throw Failure($"snapshot platform '{original.PlatformId}' does not match '{PlatformName}'.");
        if (!string.Equals(original.InterfaceName, request.InterfaceName, StringComparison.Ordinal))
            throw Failure("snapshot interface does not match the request interface.");
        if (original.OriginalState.ValueKind != JsonValueKind.Object)
            throw Failure("snapshot original state must be a JSON object.");
    }

    private LinuxPlatformState ReadState(TunnelPlatformSnapshot original)
    {
        try
        {
            LinuxPlatformState? state = original.OriginalState.Deserialize(TunnelHostJsonContext.Default.LinuxPlatformState);
            return state ?? throw Failure("snapshot original state is empty.");
        }
        catch (JsonException ex)
        {
            throw Failure("snapshot original state is malformed: " + ex.Message, ex);
        }
    }

    private void ValidateStateAgainstRequest(LinuxPlatformState state, TunnelPlatformRequest request)
    {
        ValidateBackendRequest(request);
        if (!string.Equals(state.InterfaceName, request.InterfaceName, StringComparison.Ordinal))
            throw Failure("snapshot state interface does not match the request interface.");
        if (state.Addresses is null || state.InterfaceRoutes is null || state.DnsServers is null || state.DnsDomains is null || state.DefaultRoutes is null || state.Bypass is null)
            throw Failure("snapshot state is missing required arrays.");
        if (state.Addresses.Length != 0 || state.InterfaceRoutes.Length != 0 || state.DnsServers.Length != 0 || state.DnsDomains.Length != 0)
            throw Failure("snapshot state is not a clean-interface capture; refusing to apply or restore it.");
        if (!IPAddress.TryParse(state.UpstreamGateway, out IPAddress? gateway) || gateway.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            throw Failure("snapshot upstream gateway is not a valid IPv4 address.");
        ValidateUpstreamInterface(state.UpstreamInterface);
        if (request.EnableIpv6)
        {
            if (state.Ipv6DefaultRoutes is null || (state.Ipv6DefaultRoutes.Length == 0 && !request.BlockIpv6))
                throw Failure("snapshot state is missing captured IPv6 default routes.");
            if (state.Ipv6UpstreamGateway is not null || state.Ipv6DefaultRoutes.Length != 0)
            {
                if (!IPAddress.TryParse(state.Ipv6UpstreamGateway, out IPAddress? gateway6)
                    || gateway6.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6
                    || gateway6.Equals(IPAddress.IPv6Any))
                    throw Failure("snapshot IPv6 upstream gateway is not a valid IPv6 address.");
                ValidateUpstreamInterface(state.Ipv6UpstreamInterface);
            }
            foreach (LinuxDefaultRouteState? route in state.Ipv6DefaultRoutes)
            {
                if (route is null || !IPAddress.TryParse(route.Gateway, out IPAddress? routeGateway)
                    || routeGateway.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6
                    || routeGateway.Equals(IPAddress.IPv6Any))
                    throw Failure("snapshot IPv6 default routes contain an invalid gateway.");
                ValidateUpstreamInterface(route.Interface);
            }
        }
        else if (state.Ipv6DefaultRoutes is not null || state.Ipv6UpstreamGateway is not null || state.Ipv6UpstreamInterface is not null)
        {
            throw Failure("snapshot state contains IPv6 data but the request has EnableIpv6=false.");
        }
        if (!Enum.IsDefined(state.DnsBackend) || state.DnsBackend != _dnsBackend)
            throw Failure("snapshot DNS backend does not match the configured platform DNS backend.");
        if (state.DnsBackend != request.LinuxDnsBackend)
            throw Failure("snapshot DNS backend does not match the request DNS backend.");
        if (state.DnsBackend == LinuxDnsBackend.Resolvectl)
        {
            if (state.OriginalResolvConf is not null)
                throw Failure("snapshot state for the resolvectl backend must not contain resolv.conf data.");
        }
        else
        {
            try
            {
                LinuxResolvConfValidation.Validate(state.OriginalResolvConf);
            }
            catch (ArgumentException ex)
            {
                throw Failure("snapshot original resolv.conf state is invalid: " + ex.Message, ex);
            }
        }
        var expected = new HashSet<string>(request.BypassAddresses.Select(static a => a.ToString()), StringComparer.Ordinal);
        var captured = new HashSet<string>(state.Bypass.Select(static b => b.Address), StringComparer.Ordinal);
        if (!expected.SetEquals(captured) || state.Bypass.Any(static b => string.IsNullOrWhiteSpace(b.Address)))
            throw Failure("snapshot bypass routes do not match the request bypass addresses.");
    }

    private static string ValidateUpstreamInterface(string? name)
    {
        try
        {
            return LinuxInterfaceSocketProtector.ValidateInterfaceName(name, nameof(name));
        }
        catch (ArgumentException ex)
        {
            throw Failure("snapshot upstream interface name is invalid.", ex);
        }
    }

    private static string FormatAddressPrefix(IPAddress address, int prefixLength) =>
        address + "/" + prefixLength.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string GetBypassPrefix(IPAddress address) =>
        address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? address + "/128" : address + "/32";

    private static string GetFamilyFlag(IPAddress address) =>
        address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? "-6" : "-4";

    private static bool GatewayEquals(string? actual, string expected) =>
        IPAddress.TryParse(actual, out IPAddress? actualAddress)
        && IPAddress.TryParse(expected, out IPAddress? expectedAddress)
        && actualAddress.Equals(expectedAddress);

    private (LinuxDefaultRouteState[] Routes, bool Unsuitable) ParseDefaults(JsonElement root, bool ipv6 = false)
    {
        var defaults = new List<LinuxDefaultRouteState>();
        bool unsuitable = false;
        foreach (JsonElement route in root.EnumerateArray())
        {
            if (!IsDefaultDestination(TryGetString(route, "dst"), ipv6))
                continue;
            if (route.TryGetProperty("nexthop", out _))
            {
                unsuitable = true;
                continue;
            }
            string? gatewayText = TryGetString(route, "gateway");
            string? dev = TryGetString(route, "dev");
            var expectedFamily = ipv6 ? System.Net.Sockets.AddressFamily.InterNetworkV6 : System.Net.Sockets.AddressFamily.InterNetwork;
            if (string.IsNullOrWhiteSpace(gatewayText) || string.IsNullOrWhiteSpace(dev)
                || !IPAddress.TryParse(gatewayText, out IPAddress? gateway)
                || gateway.AddressFamily != expectedFamily
                || (ipv6 && gateway.Equals(IPAddress.IPv6Any))
                || dev.Any(static c => c == '\0' || char.IsControl(c)))
            {
                unsuitable = true;
                continue;
            }
            int metric = 0;
            if (route.TryGetProperty("metric", out JsonElement metricElement))
            {
                if (metricElement.ValueKind == JsonValueKind.Number && metricElement.TryGetInt32(out int number))
                    metric = number;
                else if (metricElement.ValueKind == JsonValueKind.String && int.TryParse(metricElement.GetString(), out int parsed))
                    metric = parsed;
            }
            defaults.Add(new LinuxDefaultRouteState { Gateway = gateway.ToString(), Interface = dev, Metric = metric });
        }
        return (defaults.ToArray(), unsuitable);
    }

    private string[] ParseAddressList(JsonElement root) =>
        root.EnumerateArray()
            .SelectMany(static item => item.TryGetProperty("addr_info", out JsonElement info) && info.ValueKind == JsonValueKind.Array ? info.EnumerateArray() : Enumerable.Empty<JsonElement>())
            .Where(static info => TryGetString(info, "family") is "inet" or "inet6")
            .Select(static info => (TryGetString(info, "local") ?? string.Empty) + "/" + (info.TryGetProperty("prefixlen", out JsonElement p) && p.ValueKind == JsonValueKind.Number ? p.GetRawText() : "?"))
            .ToArray();

    private static bool AddressListContains(JsonElement root, string wanted)
    {
        foreach (JsonElement item in root.EnumerateArray())
        {
            if (!item.TryGetProperty("addr_info", out JsonElement info) || info.ValueKind != JsonValueKind.Array)
                continue;
            foreach (JsonElement address in info.EnumerateArray())
            {
                if (TryGetString(address, "family") is not ("inet" or "inet6"))
                    continue;
                string? local = TryGetString(address, "local");
                int prefix = address.TryGetProperty("prefixlen", out JsonElement p) && p.TryGetInt32(out int parsed) ? parsed : -1;
                if (local is not null && local + "/" + prefix == wanted)
                    return true;
            }
        }
        return false;
    }

    private static bool HasExactRoute(JsonElement root, IPAddress address)
    {
        string text = address.ToString();
        foreach (JsonElement route in root.EnumerateArray())
        {
            string? dst = TryGetString(route, "dst");
            if (dst is null)
                continue;
            if (string.Equals(dst, text, StringComparison.OrdinalIgnoreCase)
                || string.Equals(dst, GetBypassPrefix(address), StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsPrefix(string? value, string prefix)
    {
        if (value is null)
            return false;
        int slash = prefix.IndexOf('/');
        string addressPart = slash >= 0 ? prefix[..slash] : prefix;
        if (prefix.EndsWith("/32", StringComparison.Ordinal) || prefix.EndsWith("/128", StringComparison.Ordinal))
            return string.Equals(value, addressPart, StringComparison.OrdinalIgnoreCase) || string.Equals(value, prefix, StringComparison.OrdinalIgnoreCase);
        return string.Equals(value, prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsDefaultDestination(string? destination, bool ipv6) =>
        destination is null
        || string.Equals(destination, "default", StringComparison.OrdinalIgnoreCase)
        || string.Equals(destination, ipv6 ? "::/0" : "0.0.0.0/0", StringComparison.OrdinalIgnoreCase);

    private static string? TryGetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string[] ParseResolvectlValues(string text, bool requireHeader = true)
    {
        if (string.IsNullOrWhiteSpace(text))
            return Array.Empty<string>();
        var values = new List<string>();
        bool sawHeader = false;
        foreach (string rawLine in text.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');
            int colon = line.IndexOf(':');
            if (colon < 0)
                continue;
            sawHeader = true;
            string tail = line[(colon + 1)..].Trim();
            if (tail.Length != 0)
                values.AddRange(tail.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        }
        if (!sawHeader && requireHeader)
            throw Failure("resolvectl returned output without a link header; cannot verify the clean interface state.");
        return values.ToArray();
    }

    private async ValueTask<JsonElement> RunJsonAsync(string file, IReadOnlyList<string> arguments, string stage, CancellationToken cancellationToken)
    {
        string stdout = await RunRequiredAsync(file, arguments, stage, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(stdout))
            throw Failure($"{stage} failed: '{file}' returned no JSON output.");
        try
        {
            using JsonDocument document = JsonDocument.Parse(stdout);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw Failure($"{stage} failed: '{file}' returned a non-array JSON value.");
            return document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw Failure($"{stage} failed: '{file}' returned invalid JSON.", ex);
        }
    }

    private async ValueTask<string> RunRequiredAsync(string file, IReadOnlyList<string> arguments, string stage, CancellationToken cancellationToken)
    {
        TunnelProcessResult result;
        try
        {
            result = await _runner.RunAsync(file, arguments, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw Failure($"{stage} failed: could not run '{file}' ({ex.GetType().Name}).", ex);
        }
        if (result.ExitCode != 0)
        {
            string detail = Sanitize(result.StandardError);
            throw Failure($"{stage} failed: '{file}' exited with code {result.ExitCode}" + (detail.Length == 0 ? "." : ": " + detail));
        }
        return result.StandardOutput;
    }

    private static string Sanitize(string text)
    {
        var chars = text.Trim().Select(static c => char.IsControl(c) ? ' ' : c).ToArray();
        string cleaned = new string(chars);
        return cleaned.Length <= 400 ? cleaned : cleaned[..400];
    }

    private static TunnelPlatformException Failure(string message, Exception? inner = null) =>
        new(PlatformName, message, inner);

    private void ValidateBackendRequest(TunnelPlatformRequest request)
    {
        if (!Enum.IsDefined(_dnsBackend))
            throw Failure("platform DNS backend is invalid.");
        if (request.LinuxDnsBackend != _dnsBackend)
            throw Failure("request DNS backend does not match the configured platform DNS backend.");
    }

    private LinuxResolvConfState CaptureResolvConf()
    {
        try
        {
            return RequireResolvConfStore().Capture();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Failure("capture failed: could not capture /etc/resolv.conf: " + ex.Message, ex);
        }
    }

    private void WriteResolvConf(IReadOnlyList<IPAddress> nameservers)
    {
        try
        {
            RequireResolvConfStore().WriteTunnelDns(nameservers);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Failure("apply failed: could not write /etc/resolv.conf: " + ex.Message, ex);
        }
    }

    private void RestoreResolvConf(LinuxResolvConfState? original)
    {
        try
        {
            RequireResolvConfStore().Restore(original!);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Failure("restore failed: could not restore /etc/resolv.conf: " + ex.Message, ex);
        }
    }

    private ILinuxResolvConfStore RequireResolvConfStore() =>
        _resolvConf ?? throw new InvalidOperationException("The resolv.conf DNS store is not configured.");
}
