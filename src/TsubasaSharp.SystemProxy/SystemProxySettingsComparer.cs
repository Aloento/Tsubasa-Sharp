namespace TsubasaSharp.SystemProxy;

/// <summary>Value-based comparisons of captured settings; arrays are compared by content, not by reference.</summary>
internal static class SystemProxySettingsComparer
{
    public static bool WindowsEquals(WindowsProxySettings left, WindowsProxySettings right) =>
        RegistryValueEquals(left.ProxyEnable, right.ProxyEnable) &&
        RegistryValueEquals(left.ProxyServer, right.ProxyServer) &&
        RegistryValueEquals(left.ProxyOverride, right.ProxyOverride) &&
        RegistryValueEquals(left.AutoConfigUrl, right.AutoConfigUrl);

    private static bool RegistryValueEquals(WindowsRegistryValue? left, WindowsRegistryValue? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left is null || right is null)
        {
            return false;
        }

        return left.Kind == right.Kind &&
               string.Equals(left.StringValue, right.StringValue, StringComparison.Ordinal) &&
               left.DWordValue == right.DWordValue;
    }

    public static bool LinuxEquals(LinuxProxySettings left, LinuxProxySettings right) =>
        string.Equals(left.Mode, right.Mode, StringComparison.Ordinal) &&
        left.IgnoreHosts.AsSpan().SequenceEqual(right.IgnoreHosts) &&
        LinuxProtocolEquals(left.Http, right.Http) &&
        LinuxProtocolEquals(left.Https, right.Https) &&
        LinuxProtocolEquals(left.Socks, right.Socks);

    private static bool LinuxProtocolEquals(LinuxProxyProtocolSettings left, LinuxProxyProtocolSettings right) =>
        left.Port == right.Port && string.Equals(left.Host, right.Host, StringComparison.Ordinal);

    public static bool MacOsEquals(MacOsProxySettings left, MacOsProxySettings right)
    {
        if (left.Services.Length != right.Services.Length)
        {
            return false;
        }

        foreach (var service in left.Services)
        {
            MacOsServiceProxySettings? other = null;
            foreach (var candidate in right.Services)
            {
                if (string.Equals(candidate.ServiceName, service.ServiceName, StringComparison.Ordinal))
                {
                    other = candidate;
                    break;
                }
            }

            if (other is null || !MacOsServiceEquals(service, other))
            {
                return false;
            }
        }

        return true;
    }

    public static bool MacOsServiceEquals(MacOsServiceProxySettings left, MacOsServiceProxySettings right) =>
        string.Equals(left.ServiceName, right.ServiceName, StringComparison.Ordinal) &&
        MacOsProxyEquals(left.Web, right.Web) &&
        MacOsProxyEquals(left.SecureWeb, right.SecureWeb) &&
        MacOsProxyEquals(left.Socks, right.Socks) &&
        left.AutoProxy.Enabled == right.AutoProxy.Enabled &&
        string.Equals(left.AutoProxy.Url, right.AutoProxy.Url, StringComparison.Ordinal) &&
        left.BypassDomains.AsSpan().SequenceEqual(right.BypassDomains);

    // networksetup cannot clear a disabled proxy's server without turning it on. Restore therefore only
    // switches an originally disabled proxy off and may leave the endpoint written by Apply behind, so an
    // inactive proxy is compared by its Enabled flag alone; server and port only matter while enabled.
    public static bool MacOsProxyEquals(MacOsProxyEndpointSettings left, MacOsProxyEndpointSettings right) =>
        left.Enabled == right.Enabled &&
        (!left.Enabled || (left.Port == right.Port && string.Equals(left.Server, right.Server, StringComparison.Ordinal)));
}
