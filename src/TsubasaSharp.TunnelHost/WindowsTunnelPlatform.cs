using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using TsubasaSharp.Tun.Runtime;

namespace TsubasaSharp.TunnelHost;

/// <summary>
/// Windows OS ownership through Windows PowerShell NetTCPIP/NetAdapter cmdlets. Every invocation
/// uses a constant script and passes interface names, addresses and lists as base64 data inside
/// that script; the script path itself is passed via ProcessStartInfo.ArgumentList by
/// <see cref="TunnelProcessRunner"/>. The target Wintun adapter must be clean before start.
/// </summary>
public sealed class WindowsTunnelPlatform : ITunnelPlatform
{
    public const string PlatformName = "windows-powershell-nettcpip";
    public const string DefaultPowerShellExecutable = "powershell.exe";

    private const string CaptureTemplate = """
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        function Decode-B64([string]$value) { return [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($value)) }
        function Decode-B64StringArray([string]$encoded) {
            # Windows PowerShell 5.1 returns a JSON array as one non-enumerated object; foreach
            # flattens it without treating two entries as one space-joined destination string.
            $parsed = ConvertFrom-Json -InputObject (Decode-B64 $encoded)
            $items = @()
            if ($null -ne $parsed) { foreach ($item in $parsed) { $items += [string]$item } }
            return ,$items
        }
        $name = Decode-B64 '__NAME_B64__'
        $bypass = Decode-B64StringArray '__BYPASS_B64__'
        # A newly created Wintun adapter becomes visible to the network stack a little after
        # WintunCreateAdapter returns. Wait briefly for the exact cmdlet used to capture it so
        # startup does not fail on that visibility race.
        $adapter = @()
        $deadline = [DateTime]::UtcNow.AddSeconds(10)
        while ($true) {
            $adapter = @(Get-NetAdapter -Name $name -ErrorAction SilentlyContinue)
            if ($adapter.Count -gt 0 -or [DateTime]::UtcNow -ge $deadline) { break }
            Start-Sleep -Milliseconds 150
        }
        if ($adapter.Count -eq 0) { throw ('TUN interface not found: ' + $name) }
        $ifIndex = [int]$adapter[0].ifIndex
        $addresses = @(Get-NetIPAddress -InterfaceIndex $ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue | ForEach-Object {
            [ordered]@{ address = [string]$_.IPAddress; prefixLength = [int]$_.PrefixLength }
        })
        # Every Windows IPv4 interface, including a fresh Wintun adapter, has these two
        # link-local protocol routes. They are not configured tunnel state and must not make
        # a clean adapter look dirty; any other active route still causes capture to fail.
        $interfaceRoutes = @(Get-NetRoute -InterfaceIndex $ifIndex -AddressFamily IPv4 -PolicyStore ActiveStore -ErrorAction SilentlyContinue | Where-Object {
            $entry = $_
            -not ([string]$entry.Protocol -eq 'Local' -and [string]$entry.DestinationPrefix -in @('224.0.0.0/4', '255.255.255.255/32'))
        } | ForEach-Object { [string]$_.DestinationPrefix })
        $dns = @((Get-DnsClientServerAddress -InterfaceIndex $ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue).ServerAddresses | Where-Object { $_ })
        $ipInterface = Get-NetIPInterface -InterfaceIndex $ifIndex -AddressFamily IPv4 -ErrorAction Stop | Select-Object -First 1
        if ($null -eq $ipInterface) { throw 'IPv4 interface state is unavailable.' }
        $defaults = @()
        foreach ($route in @(Get-NetRoute -DestinationPrefix '0.0.0.0/0' -AddressFamily IPv4 -PolicyStore ActiveStore -ErrorAction SilentlyContinue)) {
            if ([int]$route.InterfaceIndex -eq $ifIndex) { continue }
            $other = Get-NetIPInterface -InterfaceIndex ([int]$route.InterfaceIndex) -AddressFamily IPv4 -ErrorAction SilentlyContinue | Select-Object -First 1
            $stateText = ''
            $interfaceMetric = 0
            if ($null -ne $other) { $stateText = [string]$other.ConnectionState; $interfaceMetric = [int]$other.InterfaceMetric }
            [string[]]$localIPv4 = @(Get-NetIPAddress -InterfaceIndex ([int]$route.InterfaceIndex) -AddressFamily IPv4 -ErrorAction SilentlyContinue | Where-Object { [string]$_.AddressState -eq 'Preferred' } | ForEach-Object { [string]$_.IPAddress })
            [string[]]$localIPv6 = @(Get-NetIPAddress -InterfaceIndex ([int]$route.InterfaceIndex) -AddressFamily IPv6 -ErrorAction SilentlyContinue | Where-Object { [string]$_.AddressState -eq 'Preferred' } | ForEach-Object { [string]$_.IPAddress })
            $defaults += [ordered]@{ gateway = [string]$route.NextHop; interfaceIndex = [int]$route.InterfaceIndex; interfaceAlias = [string]$route.InterfaceAlias; routeMetric = [int]$route.RouteMetric; interfaceMetric = $interfaceMetric; connectionState = $stateText; localIPv4Addresses = $localIPv4; localIPv6Addresses = $localIPv6 }
        }
        $covered = @()
        foreach ($address in $bypass) {
            $existing = @(Get-NetRoute -DestinationPrefix ([string]$address + '/32') -AddressFamily IPv4 -PolicyStore ActiveStore -ErrorAction SilentlyContinue)
            if ($existing.Count -gt 0) { $covered += [string]$address }
        }
        $result = [ordered]@{
            interfaceName = $name
            interfaceIndex = $ifIndex
            dhcp = [string]$ipInterface.Dhcp
            mtu = [int]$ipInterface.NlMtu
            addresses = $addresses
            interfaceRoutes = $interfaceRoutes
            dnsServers = $dns
            defaultRoutes = $defaults
            coveredBypass = $covered
        }
        ConvertTo-Json -InputObject $result -Depth 6 -Compress
        """;

    private const string ApplyTemplate = """
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        function Decode-B64([string]$value) { return [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($value)) }
        function Decode-B64StringArray([string]$encoded) {
            # Windows PowerShell 5.1 returns a JSON array as one non-enumerated object; foreach
            # flattens it without treating two entries as one space-joined destination string.
            $parsed = ConvertFrom-Json -InputObject (Decode-B64 $encoded)
            $items = @()
            if ($null -ne $parsed) { foreach ($item in $parsed) { $items += [string]$item } }
            return ,$items
        }
        $name = Decode-B64 '__NAME_B64__'
        $address = Decode-B64 '__ADDRESS_B64__'
        $prefix = __PREFIX__
        $mtu = __MTU__
        $expectedIndex = __EXPECTED_INDEX__
        $dns = Decode-B64StringArray '__DNS_B64__'
        $addBypass = Decode-B64StringArray '__ADD_BYPASS_B64__'
        $gateway = Decode-B64 '__GATEWAY_B64__'
        $upIndex = __UP_INDEX__
        $tunnelPrefix = '__TUNNEL_PREFIX__'
        $adapter = @(Get-NetAdapter -Name $name -ErrorAction SilentlyContinue)
        if ($adapter.Count -eq 0) { throw ('TUN interface not found: ' + $name) }
        $ifIndex = [int]$adapter[0].ifIndex
        if ($ifIndex -ne $expectedIndex) { throw 'TUN interface index changed since capture.' }
        Set-NetIPInterface -InterfaceIndex $ifIndex -AddressFamily IPv4 -Dhcp Disabled -ErrorAction Stop
        New-NetIPAddress -InterfaceIndex $ifIndex -IPAddress $address -PrefixLength $prefix -AddressFamily IPv4 -ErrorAction Stop | Out-Null
        # Wintun does not create the connected IPv4 subnet route itself. Without this explicit
        # on-link route the DNS peer address leaves through the physical default gateway.
        New-NetRoute -DestinationPrefix $tunnelPrefix -InterfaceIndex $ifIndex -NextHop '0.0.0.0' -AddressFamily IPv4 -RouteMetric 1 -PolicyStore ActiveStore -ErrorAction Stop | Out-Null
        Set-NetIPInterface -InterfaceIndex $ifIndex -AddressFamily IPv4 -NlMtuBytes $mtu -ErrorAction Stop
        Set-DnsClientServerAddress -InterfaceIndex $ifIndex -ServerAddresses $dns -ErrorAction Stop
        foreach ($entry in $addBypass) {
            New-NetRoute -DestinationPrefix ([string]$entry + '/32') -InterfaceIndex $upIndex -NextHop $gateway -AddressFamily IPv4 -RouteMetric 1 -PolicyStore ActiveStore -ErrorAction Stop | Out-Null
        }
        New-NetRoute -DestinationPrefix '0.0.0.0/1' -InterfaceIndex $ifIndex -NextHop '0.0.0.0' -AddressFamily IPv4 -RouteMetric 1 -PolicyStore ActiveStore -ErrorAction Stop | Out-Null
        New-NetRoute -DestinationPrefix '128.0.0.0/1' -InterfaceIndex $ifIndex -NextHop '0.0.0.0' -AddressFamily IPv4 -RouteMetric 1 -PolicyStore ActiveStore -ErrorAction Stop | Out-Null
        '{"ok":true}'
        """;

    private const string RestoreTemplate = """
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        function Decode-B64([string]$value) { return [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($value)) }
        function Decode-B64StringArray([string]$encoded) {
            # Windows PowerShell 5.1 returns a JSON array as one non-enumerated object; foreach
            # flattens it without treating two entries as one space-joined destination string.
            $parsed = ConvertFrom-Json -InputObject (Decode-B64 $encoded)
            $items = @()
            if ($null -ne $parsed) { foreach ($item in $parsed) { $items += [string]$item } }
            return ,$items
        }
        $name = Decode-B64 '__NAME_B64__'
        $tunnelPrefix = '__TUNNEL_PREFIX__'
        $address = Decode-B64 '__ADDRESS_B64__'
        $prefix = __PREFIX__
        $gateway = Decode-B64 '__GATEWAY_B64__'
        $removeBypass = Decode-B64StringArray '__REMOVE_BYPASS_B64__'
        $dhcpOriginal = Decode-B64 '__DHCP_B64__'
        $originalMtu = __ORIGINAL_MTU__
        foreach ($entry in $removeBypass) {
            $prefix32 = [string]$entry + '/32'
            $routes = @(Get-NetRoute -DestinationPrefix $prefix32 -AddressFamily IPv4 -PolicyStore ActiveStore -ErrorAction SilentlyContinue | Where-Object { [string]$_.NextHop -eq $gateway })
            foreach ($route in $routes) {
                Remove-NetRoute -DestinationPrefix $prefix32 -InterfaceIndex ([int]$route.InterfaceIndex) -NextHop $gateway -AddressFamily IPv4 -PolicyStore ActiveStore -Confirm:$false -ErrorAction Stop | Out-Null
            }
        }
        $adapter = @(Get-NetAdapter -Name $name -ErrorAction SilentlyContinue)
        if ($adapter.Count -eq 0) {
            '{"ok":true,"interfacePresent":false}'
            exit 0
        }
        $ifIndex = [int]$adapter[0].ifIndex
        foreach ($destination in @('0.0.0.0/1', '128.0.0.0/1', $tunnelPrefix)) {
            $routes = @(Get-NetRoute -DestinationPrefix $destination -InterfaceIndex $ifIndex -AddressFamily IPv4 -PolicyStore ActiveStore -ErrorAction SilentlyContinue)
            foreach ($route in $routes) {
                Remove-NetRoute -DestinationPrefix $destination -InterfaceIndex $ifIndex -AddressFamily IPv4 -PolicyStore ActiveStore -Confirm:$false -ErrorAction Stop | Out-Null
            }
        }
        $addresses = @(Get-NetIPAddress -InterfaceIndex $ifIndex -AddressFamily IPv4 -IPAddress $address -ErrorAction SilentlyContinue | Where-Object { [int]$_.PrefixLength -eq $prefix })
        foreach ($entry in $addresses) {
            Remove-NetIPAddress -InterfaceIndex $ifIndex -AddressFamily IPv4 -IPAddress $address -PrefixLength $prefix -Confirm:$false -ErrorAction Stop | Out-Null
        }
        Set-DnsClientServerAddress -InterfaceIndex $ifIndex -ResetServerAddresses -ErrorAction Stop
        Set-NetIPInterface -InterfaceIndex $ifIndex -AddressFamily IPv4 -NlMtuBytes $originalMtu -ErrorAction Stop
        if ($dhcpOriginal -eq 'Enabled') {
            Set-NetIPInterface -InterfaceIndex $ifIndex -AddressFamily IPv4 -Dhcp Enabled -ErrorAction Stop
        } else {
            Set-NetIPInterface -InterfaceIndex $ifIndex -AddressFamily IPv4 -Dhcp Disabled -ErrorAction Stop
        }
        '{"ok":true,"interfacePresent":true}'
        """;

    private readonly ITunnelProcessRunner _runner;
    private readonly string _powerShellExecutable;

    public WindowsTunnelPlatform(ITunnelProcessRunner runner, string powerShellExecutable = DefaultPowerShellExecutable)
    {
        ArgumentNullException.ThrowIfNull(runner);
        if (string.IsNullOrWhiteSpace(powerShellExecutable) || powerShellExecutable.Contains('\0'))
            throw new ArgumentException("A non-empty PowerShell executable name is required.", nameof(powerShellExecutable));
        _runner = runner;
        _powerShellExecutable = powerShellExecutable;
    }

    public string Id => PlatformName;
    public bool SupportsSocketProtection => true;

    public ISocketProtector? CreateSocketProtector(TunnelPlatformSnapshot original, TunnelPlatformRequest request)
    {
        ValidateOriginal(original, request);
        WindowsPlatformState state = ReadState(original);
        ValidateStateAgainstRequest(state, request);
        if (state.UpstreamLocalIPv4Addresses is null)
            return null;
        try
        {
            return new WindowsUpstreamSocketProtector(
                state.UpstreamInterfaceIndex,
                state.UpstreamLocalIPv4Addresses.Select(static value => IPAddress.Parse(value)).ToArray(),
                state.UpstreamLocalIPv6Addresses?.Select(static value => IPAddress.Parse(value)).ToArray());
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    public async ValueTask<TunnelPlatformSnapshot> CaptureAsync(TunnelPlatformRequest request, CancellationToken cancellationToken = default)
    {
        TunnelHostValidation.ValidatePlatformRequest(request);
        if (request.LinuxDnsBackend != LinuxDnsBackend.Resolvectl)
            throw Failure("the Linux resolv.conf DNS backend cannot be used on Windows.");
        cancellationToken.ThrowIfCancellationRequested();
        string script = Fill(
            CaptureTemplate,
            ("__NAME_B64__", B64(request.InterfaceName)),
            ("__BYPASS_B64__", B64(JsonSerializer.Serialize(request.BypassAddresses.Select(static a => a.ToString()).ToArray(), TunnelHostJsonContext.Default.StringArray))));
        JsonElement root = await RunJsonScriptAsync(script, "capture", cancellationToken).ConfigureAwait(false);
        try
        {
            string iface = RequiredString(root, "interfaceName");
            if (!string.Equals(iface, request.InterfaceName, StringComparison.Ordinal))
                throw Failure("capture returned a different interface name.");
            int ifIndex = RequiredInt(root, "interfaceIndex");
            if (ifIndex <= 0)
                throw Failure("capture returned an invalid interface index.");
            string dhcp = RequiredString(root, "dhcp");
            if (dhcp is not ("Enabled" or "Disabled"))
                throw Failure("capture returned an unsupported DHCP state '" + dhcp + "'.");
            int mtu = RequiredInt(root, "mtu");
            if (mtu is < TunnelHostOptions.MinimumMtu or > 1_000_000)
                throw Failure("capture returned an invalid original MTU.");

            string[] addresses = ReadStringArray(root, "addresses", allowObjectArray: true, "address");
            string[] interfaceRoutes = ReadStringArray(root, "interfaceRoutes", allowObjectArray: false, null);
            string[] dns = ReadStringArray(root, "dnsServers", allowObjectArray: false, null);
            if (addresses.Length != 0)
                throw Failure($"TUN interface '{iface}' already has IPv4 addresses; choose a fresh adapter.");
            if (interfaceRoutes.Length != 0)
                throw Failure($"TUN interface '{iface}' already has active IPv4 routes; choose a fresh adapter.");
            if (dns.Length != 0)
                throw Failure($"TUN interface '{iface}' already has DNS servers configured; choose a fresh adapter.");

            WindowsDefaultRouteState[] defaultRoutes = ReadDefaultRoutes(root);
            WindowsDefaultRouteState? upstream = defaultRoutes
                .Where(static r => r.ConnectionState == "Connected" && !string.IsNullOrEmpty(r.Gateway) && r.Gateway != "0.0.0.0")
                .OrderBy(static r => r.RouteMetric + r.InterfaceMetric)
                .ThenBy(static r => r.InterfaceIndex)
                .FirstOrDefault();
            if (upstream is null)
                throw Failure("No connected IPv4 default route with an explicit gateway exists; cannot construct loop-free bypass routes.");

            string[] covered = ReadStringArray(root, "coveredBypass", allowObjectArray: false, null);
            var allowed = new HashSet<string>(request.BypassAddresses.Select(static a => a.ToString()), StringComparer.Ordinal);
            if (covered.Any(a => !allowed.Contains(a)) || covered.Distinct(StringComparer.Ordinal).Count() != covered.Length)
                throw Failure("capture returned inconsistent bypass coverage.");
            var bypass = request.BypassAddresses
                .Select(a => (Address: a.ToString(), Covered: covered.Contains(a.ToString(), StringComparer.Ordinal)))
                .ToArray();
            var state = new WindowsPlatformState
            {
                InterfaceName = iface,
                InterfaceIndex = ifIndex,
                Dhcp = dhcp,
                Mtu = mtu,
                Addresses = Array.Empty<WindowsAddressState>(),
                InterfaceRoutes = Array.Empty<string>(),
                DnsServers = Array.Empty<string>(),
                DefaultRoutes = defaultRoutes,
                UpstreamGateway = upstream.Gateway,
                UpstreamInterfaceIndex = upstream.InterfaceIndex,
                UpstreamLocalIPv4Addresses = upstream.LocalIPv4Addresses,
                UpstreamLocalIPv6Addresses = upstream.LocalIPv6Addresses,
                CoveredBypass = bypass.Where(static b => b.Covered).Select(static b => b.Address).ToArray(),
                BypassAddresses = bypass.Select(static b => b.Address).ToArray(),
            };
            return CreateSnapshot(state);
        }
        catch (TunnelPlatformException)
        {
            throw;
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or KeyNotFoundException or ArgumentException)
        {
            throw Failure("capture returned malformed state: " + ex.Message, ex);
        }
    }

    public async ValueTask ApplyAsync(TunnelPlatformSnapshot original, TunnelPlatformRequest request, CancellationToken cancellationToken = default)
    {
        ValidateOriginal(original, request);
        WindowsPlatformState state = ReadState(original);
        ValidateStateAgainstRequest(state, request);
        cancellationToken.ThrowIfCancellationRequested();
        IPAddress gateway = IPAddress.Parse(state.UpstreamGateway);
        string[] toAdd = GetBypassToMutate(state);
        string dnsJson = JsonSerializer.Serialize(request.DnsServers.Select(static a => a.ToString()).ToArray(), TunnelHostJsonContext.Default.StringArray);
        string addJson = JsonSerializer.Serialize(toAdd, TunnelHostJsonContext.Default.StringArray);
        string script = Fill(
            ApplyTemplate,
            ("__NAME_B64__", B64(request.InterfaceName)),
            ("__ADDRESS_B64__", B64(request.TunnelAddress.ToString())),
            ("__PREFIX__", request.PrefixLength.ToString(CultureInfo.InvariantCulture)),
            ("__TUNNEL_PREFIX__", GetTunnelNetworkPrefix(request)),
            ("__MTU__", request.Mtu.ToString(CultureInfo.InvariantCulture)),
            ("__EXPECTED_INDEX__", state.InterfaceIndex.ToString(CultureInfo.InvariantCulture)),
            ("__DNS_B64__", B64(dnsJson)),
            ("__ADD_BYPASS_B64__", B64(addJson)),
            ("__GATEWAY_B64__", B64(gateway.ToString())),
            ("__UP_INDEX__", state.UpstreamInterfaceIndex.ToString(CultureInfo.InvariantCulture)));
        await RunJsonScriptAsync(script, "apply", cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask RestoreAsync(TunnelPlatformSnapshot original, TunnelPlatformRequest request, CancellationToken cancellationToken = default)
    {
        ValidateOriginal(original, request);
        WindowsPlatformState state = ReadState(original);
        ValidateStateAgainstRequest(state, request);
        cancellationToken.ThrowIfCancellationRequested();
        IPAddress gateway = IPAddress.Parse(state.UpstreamGateway);
        string[] toRemove = GetBypassToMutate(state);
        string removeJson = JsonSerializer.Serialize(toRemove, TunnelHostJsonContext.Default.StringArray);
        string script = Fill(
            RestoreTemplate,
            ("__NAME_B64__", B64(request.InterfaceName)),
            ("__ADDRESS_B64__", B64(request.TunnelAddress.ToString())),
            ("__PREFIX__", request.PrefixLength.ToString(CultureInfo.InvariantCulture)),
            ("__TUNNEL_PREFIX__", GetTunnelNetworkPrefix(request)),
            ("__GATEWAY_B64__", B64(gateway.ToString())),
            ("__REMOVE_BYPASS_B64__", B64(removeJson)),
            ("__DHCP_B64__", B64(state.Dhcp)),
            ("__ORIGINAL_MTU__", state.Mtu.ToString(CultureInfo.InvariantCulture)));
        await RunJsonScriptAsync(script, "restore", cancellationToken).ConfigureAwait(false);
    }

    internal static string Fill(string template, params (string Token, string Value)[] replacements)
    {
        string result = template;
        foreach ((string token, string value) in replacements)
        {
            if (value.IndexOfAny(['\r', '\n']) >= 0)
                throw new ArgumentException("Replacement values must be single-line strings.");
            result = result.Replace(token, value, StringComparison.Ordinal);
        }
        return result;
    }

    internal static string B64(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

    internal static string GetTunnelNetworkPrefix(TunnelPlatformRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        byte[] bytes = request.TunnelAddress.GetAddressBytes();
        if (bytes.Length != 4 || request.PrefixLength is < 0 or > 32)
            throw new ArgumentException("A valid IPv4 tunnel address and prefix length are required.", nameof(request));
        for (int bit = request.PrefixLength; bit < 32; bit++)
            bytes[bit / 8] &= (byte)~(1 << (7 - (bit % 8)));
        return new IPAddress(bytes).ToString() + "/" + request.PrefixLength.ToString(CultureInfo.InvariantCulture);
    }

    internal static string BuildCaptureScriptForTest(TunnelPlatformRequest request) =>
        Fill(
            CaptureTemplate,
            ("__NAME_B64__", B64(request.InterfaceName)),
            ("__BYPASS_B64__", B64(JsonSerializer.Serialize(request.BypassAddresses.Select(static a => a.ToString()).ToArray(), TunnelHostJsonContext.Default.StringArray))));

    private TunnelPlatformSnapshot CreateSnapshot(WindowsPlatformState state)
    {
        JsonElement original = JsonSerializer.SerializeToElement(state, TunnelHostJsonContext.Default.WindowsPlatformState);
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
        if (request.LinuxDnsBackend != LinuxDnsBackend.Resolvectl)
            throw Failure("the Linux resolv.conf DNS backend cannot be used on Windows.");
    }

    private WindowsPlatformState ReadState(TunnelPlatformSnapshot original)
    {
        try
        {
            WindowsPlatformState? state = original.OriginalState.Deserialize(TunnelHostJsonContext.Default.WindowsPlatformState);
            return state ?? throw Failure("snapshot original state is empty.");
        }
        catch (JsonException ex)
        {
            throw Failure("snapshot original state is malformed: " + ex.Message, ex);
        }
    }

    private static void ValidateStateAgainstRequest(WindowsPlatformState state, TunnelPlatformRequest request)
    {
        if (request.LinuxDnsBackend != LinuxDnsBackend.Resolvectl)
            throw Failure("the Linux resolv.conf DNS backend cannot be used on Windows.");
        if (!string.Equals(state.InterfaceName, request.InterfaceName, StringComparison.Ordinal))
            throw Failure("snapshot state interface does not match the request interface.");
        if (state.Addresses is null || state.InterfaceRoutes is null || state.DnsServers is null || state.DefaultRoutes is null || state.CoveredBypass is null || state.BypassAddresses is null)
            throw Failure("snapshot state is missing required arrays.");
        if (state.Addresses.Length != 0 || state.InterfaceRoutes.Length != 0 || state.DnsServers.Length != 0)
            throw Failure("snapshot state is not a clean-adapter capture; refusing to apply or restore it.");
        if (state.InterfaceIndex <= 0 || state.UpstreamInterfaceIndex <= 0 || state.Mtu <= 0 || state.Dhcp is not ("Enabled" or "Disabled"))
            throw Failure("snapshot state contains invalid interface metadata.");
        if (!IPAddress.TryParse(state.UpstreamGateway, out IPAddress? gateway) || gateway.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            throw Failure("snapshot upstream gateway is not a valid IPv4 address.");
        ValidateOptionalAddressArray(state.UpstreamLocalIPv4Addresses, AddressFamily.InterNetwork, "upstreamLocalIPv4Addresses");
        ValidateOptionalAddressArray(state.UpstreamLocalIPv6Addresses, AddressFamily.InterNetworkV6, "upstreamLocalIPv6Addresses");
        if (state.DefaultRoutes.Length != 0)
        {
            foreach (WindowsDefaultRouteState? route in state.DefaultRoutes)
            {
                if (route is null)
                    throw Failure("snapshot default routes contain a null entry.");
                ValidateOptionalAddressArray(route.LocalIPv4Addresses, AddressFamily.InterNetwork, "localIPv4Addresses");
                ValidateOptionalAddressArray(route.LocalIPv6Addresses, AddressFamily.InterNetworkV6, "localIPv6Addresses");
            }
        }
        var expected = new HashSet<string>(request.BypassAddresses.Select(static a => a.ToString()), StringComparer.Ordinal);
        var captured = new HashSet<string>(state.BypassAddresses, StringComparer.Ordinal);
        if (!expected.SetEquals(captured))
            throw Failure("snapshot bypass routes do not match the request bypass addresses.");
        var covered = new HashSet<string>(state.CoveredBypass, StringComparer.Ordinal);
        if (!covered.IsSubsetOf(captured) || covered.Count != state.CoveredBypass.Length)
            throw Failure("snapshot covered bypass routes are inconsistent.");
    }

    private static string[] GetBypassToMutate(WindowsPlatformState state)
    {
        var covered = new HashSet<string>(state.CoveredBypass, StringComparer.Ordinal);
        return state.BypassAddresses.Where(a => !covered.Contains(a)).ToArray();
    }

    private static WindowsDefaultRouteState[] ReadDefaultRoutes(JsonElement root)
    {
        if (!root.TryGetProperty("defaultRoutes", out JsonElement array) || array.ValueKind != JsonValueKind.Array)
            throw Failure("capture response is missing defaultRoutes.");
        var result = new List<WindowsDefaultRouteState>();
        foreach (JsonElement item in array.EnumerateArray())
        {
            string gateway = RequiredString(item, "gateway");
            if (!IPAddress.TryParse(gateway, out IPAddress? gatewayAddress) || gatewayAddress.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
                throw Failure("capture returned an invalid default gateway.");
            int interfaceIndex = RequiredInt(item, "interfaceIndex");
            string alias = OptionalString(item, "interfaceAlias") ?? string.Empty;
            int routeMetric = RequiredInt(item, "routeMetric");
            int interfaceMetric = RequiredInt(item, "interfaceMetric");
            string stateText = OptionalString(item, "connectionState") ?? "Unknown";
            string[]? localIPv4 = ReadOptionalAddressArray(item, "localIPv4Addresses", AddressFamily.InterNetwork);
            string[]? localIPv6 = ReadOptionalAddressArray(item, "localIPv6Addresses", AddressFamily.InterNetworkV6);
            if (interfaceIndex <= 0 || routeMetric < 0 || interfaceMetric < 0)
                throw Failure("capture returned invalid default-route metrics.");
            result.Add(new WindowsDefaultRouteState
            {
                Gateway = gatewayAddress.ToString(),
                InterfaceIndex = interfaceIndex,
                InterfaceAlias = alias,
                RouteMetric = routeMetric,
                InterfaceMetric = interfaceMetric,
                ConnectionState = stateText,
                LocalIPv4Addresses = localIPv4,
                LocalIPv6Addresses = localIPv6,
            });
        }
        return result.ToArray();
    }

    private static string[] ReadStringArray(JsonElement root, string name, bool allowObjectArray, string? objectProperty)
    {
        if (!root.TryGetProperty(name, out JsonElement array) || array.ValueKind != JsonValueKind.Array)
            throw Failure($"capture response is missing {name}.");
        var result = new List<string>();
        foreach (JsonElement item in array.EnumerateArray())
        {
            if (allowObjectArray && item.ValueKind == JsonValueKind.Object)
            {
                if (objectProperty is null || !item.TryGetProperty(objectProperty, out JsonElement property) || property.ValueKind != JsonValueKind.String)
                    throw Failure($"capture response has a malformed {name} entry.");
                result.Add(property.GetString()!);
            }
            else if (item.ValueKind == JsonValueKind.String)
            {
                result.Add(item.GetString()!);
            }
            else
            {
                throw Failure($"capture response has a malformed {name} entry.");
            }
        }
        return result.ToArray();
    }

    private static string[]? ReadOptionalAddressArray(JsonElement item, string name, AddressFamily family)
    {
        if (!item.TryGetProperty(name, out JsonElement array) || array.ValueKind == JsonValueKind.Null)
            return null;
        if (array.ValueKind != JsonValueKind.Array)
            throw Failure($"capture response has a malformed {name} array.");
        var result = new List<string>();
        foreach (JsonElement entry in array.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.String
                || !IPAddress.TryParse(entry.GetString(), out IPAddress? address)
                || address.AddressFamily != family)
                throw Failure($"capture response has an invalid {name} entry.");
            result.Add(address.ToString());
        }
        return result.ToArray();
    }

    private static void ValidateOptionalAddressArray(string[]? values, AddressFamily family, string name)
    {
        if (values is null)
            return;
        foreach (string? value in values)
        {
            if (!IPAddress.TryParse(value, out IPAddress? address) || address.AddressFamily != family)
                throw Failure($"snapshot {name} contains an invalid address.");
        }
    }

    private static string RequiredString(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement property) && property.ValueKind == JsonValueKind.String && property.GetString() is { Length: > 0 } value
            ? value
            : throw Failure($"capture response is missing {name}.");

    private static string? OptionalString(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    private static int RequiredInt(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out JsonElement property) || property.ValueKind != JsonValueKind.Number || !property.TryGetInt32(out int value))
            throw Failure($"capture response is missing a numeric {name}.");
        return value;
    }

    private async ValueTask<JsonElement> RunJsonScriptAsync(string script, string stage, CancellationToken cancellationToken)
    {
        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        string[] arguments =
        [
            "-NoLogo",
            "-NoProfile",
            "-NonInteractive",
            "-ExecutionPolicy",
            "Bypass",
            "-EncodedCommand",
            encoded,
        ];
        TunnelProcessResult result;
        try
        {
            result = await _runner.RunAsync(_powerShellExecutable, arguments, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw Failure($"{stage} failed: could not run '{_powerShellExecutable}' ({ex.GetType().Name}).", ex);
        }
        if (result.ExitCode != 0)
        {
            string detail = Sanitize(result.StandardError);
            if (detail.Length == 0)
                detail = Sanitize(result.StandardOutput);
            throw Failure($"{stage} failed: '{_powerShellExecutable}' exited with code {result.ExitCode}" + (detail.Length == 0 ? "." : ": " + detail));
        }

        string output = result.StandardOutput.Trim().TrimStart('\uFEFF');
        string? jsonLine = null;
        foreach (string line in output.Split('\n'))
        {
            string trimmed = line.Trim();
            if (trimmed.StartsWith('{') && trimmed.EndsWith('}'))
                jsonLine = trimmed;
        }
        if (jsonLine is null)
            throw Failure($"{stage} failed: PowerShell returned no JSON object.");
        try
        {
            using JsonDocument document = JsonDocument.Parse(jsonLine);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw Failure($"{stage} failed: PowerShell returned a non-object JSON value.");
            return document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw Failure($"{stage} failed: PowerShell returned invalid JSON.", ex);
        }
    }

    private static string Sanitize(string text)
    {
        var chars = text.Trim().Select(static c => char.IsControl(c) ? ' ' : c).ToArray();
        string cleaned = new string(chars);
        return cleaned.Length <= 400 ? cleaned : cleaned[..400];
    }

    private static TunnelPlatformException Failure(string message, Exception? inner = null) =>
        new(PlatformName, message, inner);
}
