using Android.Content;

namespace TsubasaSharp.App.Avalonia.Platforms.Android;

/// <summary>
/// Reads and writes the local Layer 3 interface options in private SharedPreferences. Missing keys
/// fall back to safe defaults; present but invalid values raise <see cref="TsubasaVpnConfigurationException"/>.
/// </summary>
public static class TsubasaVpnOptionsStore
{
    public const string PreferencesName = "tsubasa_vpn";
    public const string SessionNameKey = "session_name";
    public const string AddressKey = "address";
    public const string AddressPrefixLengthKey = "address_prefix_length";
    public const string EnableIpv6Key = "enable_ipv6";
    public const string Ipv6AddressKey = "ipv6_address";
    public const string Ipv6PrefixLengthKey = "ipv6_address_prefix_length";
    public const string AllowedPackagesKey = "allowed_packages";
    public const string DisallowedPackagesKey = "disallowed_packages";
    public const string MtuKey = "mtu";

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
            var enableIpv6 = preferences.GetBoolean(EnableIpv6Key, TsubasaVpnOptions.DefaultEnableIpv6);
            var ipv6AddressText = (preferences.Contains(Ipv6AddressKey)
                ? preferences.GetString(Ipv6AddressKey, string.Empty)
                : TsubasaVpnOptions.DefaultIpv6Address) ?? string.Empty;
            if (!TsubasaVpnOptions.TryParseIPv6Literal(ipv6AddressText, out var ipv6Address))
                throw new TsubasaVpnConfigurationException("The configured VPN IPv6 address is not a valid IPv6 literal.");
            var ipv6PrefixLength = preferences.GetInt(Ipv6PrefixLengthKey, TsubasaVpnOptions.DefaultIpv6PrefixLength);
            var allowedPackages = ReadPackageSet(preferences, AllowedPackagesKey);
            var disallowedPackages = ReadPackageSet(preferences, DisallowedPackagesKey);
            var mtu = preferences.GetInt(MtuKey, TsubasaVpnOptions.DefaultMtu);
            var options = new TsubasaVpnOptions
            {
                SessionName = sessionName.Trim(),
                Ipv4Address = address,
                Ipv4PrefixLength = prefixLength,
                EnableIpv6 = enableIpv6,
                Ipv6Address = ipv6Address,
                Ipv6PrefixLength = ipv6PrefixLength,
                AllowedPackages = allowedPackages,
                DisallowedPackages = disallowedPackages,
                Mtu = mtu,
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
            // A stored preference with an unexpected type is a configuration error, not a reason to guess defaults.
            throw new TsubasaVpnConfigurationException("The stored VPN configuration could not be read: " + ex.Message);
        }
    }

    /// <summary>Validates and persists the local interface settings for the next service start.</summary>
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
        editor.PutBoolean(EnableIpv6Key, options.EnableIpv6);
        editor.PutString(Ipv6AddressKey, options.Ipv6Address.ToString());
        editor.PutInt(Ipv6PrefixLengthKey, options.Ipv6PrefixLength);
        editor.PutStringSet(AllowedPackagesKey, new List<string>(options.AllowedPackages));
        editor.PutStringSet(DisallowedPackagesKey, new List<string>(options.DisallowedPackages));
        editor.PutInt(MtuKey, options.Mtu);
        editor.Apply();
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
