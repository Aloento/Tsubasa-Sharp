namespace TsubasaSharp.App.Avalonia.Platforms.iOS;

/// <summary>
/// Build-time and runtime identifiers shared verbatim by the iOS host app and its packet-tunnel extension.
/// The App Group must also be listed in both Entitlements.plist files and the provisioning profiles, and the
/// extension bundle id must match the extension's CFBundleIdentifier and the ProviderBundleIdentifier that
/// the host app writes into its NETunnelProviderProtocol.
/// </summary>
internal static class IosTunnelConstants
{
    internal const string AppGroupId = "group.io.github.aloento.tsubasharp";
    internal const string ExtensionBundleId = "io.github.aloento.tsubasharp.PacketTunnel";
    internal const string KeychainService = "io.github.aloento.tsubasharp.tunnel";
    internal const string ProviderConfigurationKey = "tunnel.configuration";
    internal const string ErrorDomain = "io.github.aloento.tsubasharp.PacketTunnel";
    internal const int ConfigurationSchemaVersion = 1;
    internal const int DefaultMtu = 1400;
    internal const int MinMtu = 1280;
    internal const int MaxMtu = 1500;
    internal const int MaxDnsServers = 4;
    internal const string TunnelIpv4Address = "10.111.222.1";
    internal const string TunnelIpv4SubnetMask = "255.255.255.0";
    internal const string TunnelIpv6Address = "fd74:7375:6261::1";
    internal const int TunnelIpv6PrefixLength = 64;
    internal const int MaxProfileIdLength = 40;
    internal const int MaxProfileNameLength = 64;
    internal const int MaxServerHostLength = 255;

    /// <summary>Dual-stack DNS servers pushed to the tunnel interface, including IPv6 literal resolvers.</summary>
    internal static string[] CreateDefaultDnsServers() => new[]
    {
        "1.1.1.1",
        "9.9.9.9",
        "2606:4700:4700::1111",
        "2620:fe::fe",
    };
}
