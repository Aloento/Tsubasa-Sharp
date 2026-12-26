using System.Net;
using System.Net.Sockets;
using Android.Content;

namespace TsubasaSharp.App.Avalonia.Platforms.Android;

/// <summary>
/// Reads and writes the dual-stack VPN interface options in private SharedPreferences.
/// Missing keys fall back to safe defaults (including IPv6 enabled for configurations saved before
/// IPv6 support existed); present but invalid values raise <see cref="TsubasaVpnConfigurationException"/>.
/// </summary>
public static class TsubasaVpnOptionsStore
{
    public const string PreferencesName = "tsubasa_vpn";
    public const string SessionNameKey = "session_name";
    public const string AddressKey = "address";
    public const string AddressPrefixLengthKey = "address_prefix_length";
    public const string RoutesKey = "routes";
    public const string EnableIpv6Key = "enable_ipv6";
    public const string Ipv6AddressKey = "ipv6_address";
    public const string Ipv6PrefixLengthKey = "ipv6_address_prefix_length";
    public const string Ipv6RoutesKey = "ipv6_routes";
    public const string DnsServersKey = "dns_servers";
    public const string AllowedPackagesKey = "allowed_packages";
    public const string DisallowedPackagesKey = "disallowed_packages";
    public const string MtuKey = "mtu";
    public const string BlockingIoKey = "blocking_io";
    public const string RoutingRulesKey = "routing_rules";

    /// <summary>Loads and validates the configuration. Throws <see cref="TsubasaVpnConfigurationException"/> on invalid data.</summary>
    public static TsubasaVpnOptions Load(Context context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var preferences = context.GetSharedPreferences(PreferencesName, FileCreationMode.Private)
            ?? throw new TsubasaVpnConfigurationException("VPN preferences are unavailable.");
        try
        {
            var sessionName = (preferences.Contains(SessionNameKey)
                ? preferences.GetString(SessionNameKey, string.Empty)
                : context.GetString(Resource.String.vpn_session_name)) ?? string.Empty;
            var addressText = (preferences.Contains(AddressKey)
                ? preferences.GetString(AddressKey, string.Empty)
                : TsubasaVpnOptions.DefaultIpv4Address) ?? string.Empty;
            if (!TsubasaVpnOptions.TryParseIPv4Literal(addressText, out var address))
                throw new TsubasaVpnConfigurationException("The configured VPN IPv4 address is not a valid IPv4 literal.");
            var prefixLength = preferences.GetInt(AddressPrefixLengthKey, TsubasaVpnOptions.DefaultIpv4PrefixLength);
            var routesText = (preferences.Contains(RoutesKey)
                ? preferences.GetString(RoutesKey, string.Empty)
                : TsubasaVpnOptions.DefaultRoutes) ?? string.Empty;
            var routes = ParseRoutes(routesText, "IPv4", AddressFamily.InterNetwork);
            var enableIpv6 = preferences.GetBoolean(EnableIpv6Key, TsubasaVpnOptions.DefaultEnableIpv6);
            var ipv6AddressText = (preferences.Contains(Ipv6AddressKey)
                ? preferences.GetString(Ipv6AddressKey, string.Empty)
                : TsubasaVpnOptions.DefaultIpv6Address) ?? string.Empty;
            if (!TsubasaVpnOptions.TryParseIPv6Literal(ipv6AddressText, out var ipv6Address))
                throw new TsubasaVpnConfigurationException("The configured VPN IPv6 address is not a valid IPv6 literal.");
            var ipv6PrefixLength = preferences.GetInt(Ipv6PrefixLengthKey, TsubasaVpnOptions.DefaultIpv6PrefixLength);
            var ipv6RoutesText = (preferences.Contains(Ipv6RoutesKey)
                ? preferences.GetString(Ipv6RoutesKey, string.Empty)
                : TsubasaVpnOptions.DefaultIpv6Routes) ?? string.Empty;
            var ipv6Routes = ParseRoutes(ipv6RoutesText, "IPv6", AddressFamily.InterNetworkV6);
            var dnsText = (preferences.Contains(DnsServersKey)
                ? preferences.GetString(DnsServersKey, string.Empty)
                : TsubasaVpnOptions.DefaultDnsServers) ?? string.Empty;
            var dnsServers = ParseDnsServers(dnsText);
            var allowedPackages = ReadPackageSet(preferences, AllowedPackagesKey);
            var disallowedPackages = ReadPackageSet(preferences, DisallowedPackagesKey);
            var mtu = preferences.GetInt(MtuKey, TsubasaVpnOptions.DefaultMtu);
            var blockingIo = preferences.GetBoolean(BlockingIoKey, TsubasaVpnOptions.DefaultBlockingIo);
            var routingRules = TsubasaVpnRoutingRules.Normalize(preferences.Contains(RoutingRulesKey)
                ? preferences.GetString(RoutingRulesKey, string.Empty)
                : TsubasaVpnOptions.DefaultRoutingRules);
            var options = new TsubasaVpnOptions
            {
                SessionName = sessionName.Trim(),
                Ipv4Address = address,
                Ipv4PrefixLength = prefixLength,
                Routes = routes,
                EnableIpv6 = enableIpv6,
                Ipv6Address = ipv6Address,
                Ipv6PrefixLength = ipv6PrefixLength,
                Ipv6Routes = ipv6Routes,
                DnsServers = dnsServers,
                AllowedPackages = allowedPackages,
                DisallowedPackages = disallowedPackages,
                Mtu = mtu,
                BlockingIo = blockingIo,
                RoutingRules = routingRules,
            };
            options.Validate();
            return options;
        }
        catch (TsubasaVpnConfigurationException)
        {
            throw;
        }
        catch (Java.Lang.Exception ex)
        {
            // A preference stored with an unexpected type is a configuration error, not a reason to guess defaults.
            throw new TsubasaVpnConfigurationException("The stored VPN configuration could not be read: " + ex.Message);
        }
    }

    /// <summary>Validates and persists the configuration for the next service start.</summary>
    public static void Save(Context context, TsubasaVpnOptions options)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        var preferences = context.GetSharedPreferences(PreferencesName, FileCreationMode.Private)
            ?? throw new TsubasaVpnConfigurationException("VPN preferences are unavailable.");
        var editor = preferences.Edit()
            ?? throw new TsubasaVpnConfigurationException("VPN preferences can't be edited.");
        editor.PutString(SessionNameKey, options.SessionName.Trim());
        editor.PutString(AddressKey, options.Ipv4Address.ToString());
        editor.PutInt(AddressPrefixLengthKey, options.Ipv4PrefixLength);
        editor.PutString(RoutesKey, string.Join("\n", options.Routes.Select(route => route.ToString())));
        editor.PutBoolean(EnableIpv6Key, options.EnableIpv6);
        editor.PutString(Ipv6AddressKey, options.Ipv6Address.ToString());
        editor.PutInt(Ipv6PrefixLengthKey, options.Ipv6PrefixLength);
        editor.PutString(Ipv6RoutesKey, string.Join("\n", options.Ipv6Routes.Select(route => route.ToString())));
        editor.PutString(DnsServersKey, string.Join(",", options.DnsServers.Select(server => server.ToString())));
        editor.PutStringSet(AllowedPackagesKey, new List<string>(options.AllowedPackages));
        editor.PutStringSet(DisallowedPackagesKey, new List<string>(options.DisallowedPackages));
        editor.PutInt(MtuKey, options.Mtu);
        editor.PutBoolean(BlockingIoKey, options.BlockingIo);
        editor.PutString(RoutingRulesKey, TsubasaVpnRoutingRules.Normalize(options.RoutingRules));
        editor.Apply();
    }

    private static IReadOnlyList<TsubasaVpnRoute> ParseRoutes(string text, string familyName, AddressFamily family)
    {
        var parts = text.Split(new[] { ',', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
            throw new TsubasaVpnConfigurationException($"At least one {familyName} route must be configured.");
        var routes = new List<TsubasaVpnRoute>(parts.Length);
        foreach (var part in parts)
        {
            if (!TsubasaVpnRoute.TryParse(part, out var route, out var error))
                throw new TsubasaVpnConfigurationException(error);
            if (route.NetworkAddress.AddressFamily != family)
                throw new TsubasaVpnConfigurationException($"Route '{part}' is not an {familyName} route.");
            routes.Add(route);
        }
        return routes;
    }

    private static IReadOnlyList<IPAddress> ParseDnsServers(string text)
    {
        var parts = text.Split(new[] { ',', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
            throw new TsubasaVpnConfigurationException("At least one DNS server must be configured.");
        var dnsServers = new List<IPAddress>(parts.Length);
        foreach (var part in parts)
        {
            if (!TsubasaVpnOptions.TryParseIPLiteral(part, out var address))
                throw new TsubasaVpnConfigurationException($"DNS server '{part}' is not a valid IPv4 or IPv6 literal.");
            dnsServers.Add(address);
        }
        return dnsServers;
    }

    private static IReadOnlyList<string> ReadPackageSet(ISharedPreferences preferences, string key)
    {
        var values = preferences.GetStringSet(key, null);
        if (values is null)
            return Array.Empty<string>();
        var packages = new List<string>(values.Count);
        foreach (var value in values)
        {
            if (value is null)
                throw new TsubasaVpnConfigurationException($"The per-app VPN setting '{key}' contains an empty package name.");
            packages.Add(value);
        }
        packages.Sort(StringComparer.Ordinal);
        return packages;
    }
}
