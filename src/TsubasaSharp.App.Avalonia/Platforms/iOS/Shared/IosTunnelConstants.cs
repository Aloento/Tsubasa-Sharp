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
    internal const string AppGroupTunnelStatusKey = "tunnel.status";
    internal const string ErrorDomain = "io.github.aloento.tsubasharp.PacketTunnel";
    internal const int ConfigurationSchemaVersion = 2;
    internal const int DefaultMtu = TsubasaSharp.Client.Core.Tunneling.TunnelInterfacePlanner.DefaultMtu;
    internal const int MinMtu = TsubasaSharp.Client.Core.Tunneling.TunnelInterfacePlanner.MinimumMtu;
    internal const int MaxMtu = TsubasaSharp.Client.Core.Tunneling.TunnelInterfacePlanner.MaximumMtu;
    internal const string TunnelIpv4Address = "10.111.222.1";
    internal const int TunnelIpv4PrefixLength = 30;
    internal const string TunnelIpv6Address = "fd74:7375:6261::1";
    internal const int TunnelIpv6PrefixLength = 64;
    internal const string DefaultTunAddr = TunnelIpv4Address + "/30," + TunnelIpv6Address + "/64";
    internal const int MaxProfileIdLength = 40;
    internal const int MaxProfileNameLength = 64;
    internal const int MaxServerHostLength = 255;
}
