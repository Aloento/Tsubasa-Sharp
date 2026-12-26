using System.Text.Json;
using System.Text.Json.Serialization;

namespace TsubasaSharp.TunnelHost;

internal sealed record TunnelPlatformRequestDocument
{
    public required string InterfaceName { get; init; }
    public required string TunnelAddress { get; init; }
    public required int PrefixLength { get; init; }
    public bool EnableIpv6 { get; init; }
    public bool BlockIpv6 { get; init; }
    public string? Ipv6TunnelAddress { get; init; }
    public int Ipv6PrefixLength { get; init; }
    public required int Mtu { get; init; }
    public required string[] DnsServers { get; init; }
    public required string[] BypassAddresses { get; init; }
    public LinuxDnsBackend LinuxDnsBackend { get; init; }
}

internal sealed record TunnelPlatformSnapshotDocument
{
    public required string PlatformId { get; init; }
    public required string InterfaceName { get; init; }
    public required JsonElement OriginalState { get; init; }
}

internal sealed record TunnelJournalDocument
{
    public required string Schema { get; init; }
    public required int Version { get; init; }
    public required DateTimeOffset CreatedAtUtc { get; init; }
    public required TunnelPlatformSnapshotDocument PlatformSnapshot { get; init; }
    public required TunnelPlatformRequestDocument Request { get; init; }
}

internal sealed record LinuxDefaultRouteState
{
    public required string Gateway { get; init; }
    public required string Interface { get; init; }
    public required int Metric { get; init; }
}

internal sealed record LinuxBypassState
{
    public required string Address { get; init; }
    public required bool Covered { get; init; }
}

internal sealed record LinuxPlatformState
{
    public required string InterfaceName { get; init; }
    public required string[] Addresses { get; init; }
    public required string[] InterfaceRoutes { get; init; }
    public required string[] DnsServers { get; init; }
    public required string[] DnsDomains { get; init; }
    public required LinuxDefaultRouteState[] DefaultRoutes { get; init; }
    public required string UpstreamGateway { get; init; }
    public required string UpstreamInterface { get; init; }
    public required LinuxBypassState[] Bypass { get; init; }
    public LinuxDnsBackend DnsBackend { get; init; }
    public LinuxResolvConfState? OriginalResolvConf { get; init; }
    public LinuxDefaultRouteState[]? Ipv6DefaultRoutes { get; init; }
    public string? Ipv6UpstreamGateway { get; init; }
    public string? Ipv6UpstreamInterface { get; init; }
}

internal sealed record WindowsDefaultRouteState
{
    public required string Gateway { get; init; }
    public required int InterfaceIndex { get; init; }
    public required string InterfaceAlias { get; init; }
    public required int RouteMetric { get; init; }
    public required int InterfaceMetric { get; init; }
    public required string ConnectionState { get; init; }
    public string[]? LocalIPv4Addresses { get; init; }
    public string[]? LocalIPv6Addresses { get; init; }
}

internal sealed record WindowsAddressState
{
    public required string Address { get; init; }
    public required int PrefixLength { get; init; }
}

internal sealed record WindowsPlatformState
{
    public required string InterfaceName { get; init; }
    public required int InterfaceIndex { get; init; }
    public required string Dhcp { get; init; }
    public required int Mtu { get; init; }
    public required WindowsAddressState[] Addresses { get; init; }
    public required string[] InterfaceRoutes { get; init; }
    public required string[] DnsServers { get; init; }
    public required WindowsDefaultRouteState[] DefaultRoutes { get; init; }
    public required string UpstreamGateway { get; init; }
    public required int UpstreamInterfaceIndex { get; init; }
    public required string[] BypassAddresses { get; init; }
    public required string[] CoveredBypass { get; init; }
    public string[]? UpstreamLocalIPv4Addresses { get; init; }
    public string[]? UpstreamLocalIPv6Addresses { get; init; }
    public string? Ipv6Dhcp { get; init; }
    public int? Ipv6Mtu { get; init; }
    public string[]? Ipv6Addresses { get; init; }
    public string[]? Ipv6InterfaceRoutes { get; init; }
    public string[]? Ipv6DnsServers { get; init; }
    public WindowsDefaultRouteState[]? Ipv6DefaultRoutes { get; init; }
    public string? Ipv6UpstreamGateway { get; init; }
    public int Ipv6UpstreamInterfaceIndex { get; init; }
}

internal sealed record MacOsRouteNextHopState
{
    public required string Gateway { get; init; }
    public required string Interface { get; init; }
}

internal sealed record MacOsBypassRouteState
{
    public required string Address { get; init; }
    public required bool NeedsPinnedRoute { get; init; }
}

internal sealed record MacOsServiceDnsState
{
    public required string Service { get; init; }
    public required bool HadExplicitServers { get; init; }
    public required string[] Servers { get; init; }
}

internal sealed record MacOsDnsState
{
    public required MacOsServiceDnsState[] Services { get; init; }
    public required string[] AppliedServers { get; init; }
}

internal sealed record MacOsPlatformState
{
    public required string InterfaceName { get; init; }
    public required MacOsRouteNextHopState UpstreamIpv4 { get; init; }
    public MacOsRouteNextHopState? UpstreamIpv6 { get; init; }
    public required MacOsBypassRouteState[] BypassRoutes { get; init; }
    public MacOsDnsState? Dns { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(TunnelJournalDocument))]
[JsonSerializable(typeof(LinuxPlatformState))]
[JsonSerializable(typeof(WindowsPlatformState))]
[JsonSerializable(typeof(MacOsPlatformState))]
[JsonSerializable(typeof(string[]))]
internal sealed partial class TunnelHostJsonContext : JsonSerializerContext;
