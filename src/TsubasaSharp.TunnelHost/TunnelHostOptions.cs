using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using TsubasaSharp.Client.Net;
using TsubasaSharp.Client.Relay;
using TsubasaSharp.Dns;
using TsubasaSharp.L3Vpn;
using TsubasaSharp.Routing;
using TsubasaSharp.Rules;
using TsubasaSharp.TcpStack;
using TsubasaSharp.Tun;
using TsubasaSharp.Tun.Runtime;
using DnsResolver = TsubasaSharp.Dns.DnsResolver;

namespace TsubasaSharp.TunnelHost;

/// <summary>
/// Complete composition inputs for a desktop TUN session: IPv4 interface/routes/DNS ownership, routing
/// and DNS policy, the packet data plane, and injectable platform/test seams. No resolver address,
/// relay key or Wintun driver is embedded. The target TUN interface must be clean before start.
/// </summary>
public sealed class TunnelHostOptions
{
    public const int DefaultMtu = 1400;
    public const int DefaultIpv6PrefixLength = 126;
    public const int MinimumMtu = 576;
    public const int MaximumMtu = 65535;
    public const int DefaultLogCapacity = 256;
    public const int MaximumLogCapacity = 10_000;
    public const string SchemaName = "tsubasa.tunnel-host.options";

    /// <summary>Simple ASCII interface name, at most 15 characters. Used for both the TUN device and OS tools.</summary>
    public string InterfaceName { get; init; } = "tsubasa0";

    /// <summary>Local IPv4 address assigned to the TUN interface. Defaults to 10.111.222.1.</summary>
    public IPAddress TunnelAddress { get; init; } = IPAddress.Parse("10.111.222.1");

    /// <summary>Prefix length for <see cref="TunnelAddress"/>. Supported range is 1..30.</summary>
    public int PrefixLength { get; init; } = 30;

    /// <summary>TUN MTU. Defaults to 1400.</summary>
    public int Mtu { get; init; } = DefaultMtu;

    /// <summary>
    /// Upstream IPv4 DNS servers used by the built-in direct resolver and kept in the OS bypass. When
    /// <see cref="SystemDnsServers"/> is set, these are not the servers written to the OS.
    /// </summary>
    public IReadOnlyList<IPAddress> DnsServers { get; init; } = Array.Empty<IPAddress>();

    /// <summary>
    /// Optional IPv4 DNS sink written to the OS instead of <see cref="DnsServers"/>. Every address must be
    /// a usable host inside the tunnel subnet and must not equal the tunnel address or any bypass address,
    /// so OS DNS queries enter the TUN and are handled by the DNS interceptor and fake-IP allocator. The
    /// upstream <see cref="DnsServers"/> stay the direct resolver targets and remain bypassed. Null (the
    /// default) preserves the legacy behavior of writing <see cref="DnsServers"/> to the OS.
    /// </summary>
    public IReadOnlyList<IPAddress>? SystemDnsServers { get; init; }

    /// <summary>
    /// IPv4 addresses of relay endpoints that must keep using the pre-existing route. Required when a relay
    /// factory or proxy connector is configured; there is no way to infer the address from those delegates.
    /// </summary>
    public IReadOnlyList<IPAddress> RelayBypassAddresses { get; init; } = Array.Empty<IPAddress>();

    /// <summary>Rule text parsed with <see cref="RuleEngine.Compile"/>. Mutually exclusive with <see cref="RuleEngine"/>.</summary>
    public string? RuleText { get; init; }

    /// <summary>Pre-compiled rule engine. Mutually exclusive with <see cref="RuleText"/>.</summary>
    public RuleEngine? RuleEngine { get; init; }

    /// <summary>Explicit router; when set, RuleEngine, RuleText and RoutingStateProvider must be absent.</summary>
    public IFlowRouter? Router { get; init; }

    public RoutingMode RoutingMode { get; init; } = RoutingMode.Rule;
    public RuleRuntimeState? RuntimeState { get; init; }
    public Func<FlowRoutingSnapshot>? RoutingStateProvider { get; init; }

    /// <summary>Explicit resolver. When null, <see cref="DnsInterceptor"/> is null and <see cref="DnsTransportConfig"/> is null, one is built from <see cref="DnsServers"/> as plain UDP.</summary>
    public DnsResolver? DnsResolver { get; init; }

    /// <summary>
    /// Optional transport declarations for a host-owned resolver, for example DoH, DoT or TCP. The host
    /// builds and owns the resulting <see cref="DnsTransportStack"/> and resolver from this configuration
    /// until session teardown, so it is mutually exclusive with <see cref="DnsResolver"/> and
    /// <see cref="DnsInterceptor"/>. Every direct/proxy transport must have a known IPv4 dial address;
    /// specify <see cref="DnsNameserverConfig.BootstrapAddress"/> for hostnames so the host can bypass the
    /// dial address before any query is sent. Null preserves the legacy resolver built from DnsServers.
    /// </summary>
    public DnsTransportStackConfig? DnsTransportConfig { get; init; }

    /// <summary>Test seam for the host-owned DNS transport stack; defaults to <see cref="DnsTransportFactory.CreateStack"/>.</summary>
    internal Func<DnsTransportStackConfig, DnsTransportStack>? DnsTransportStackFactory { get; init; }

    public IDnsInterceptor? DnsInterceptor { get; init; }
    public IFakeIpDomainLookup? FakeIpLookup { get; init; }

    /// <summary>Optional DNS policy rules for the built-in resolver.</summary>
    public IReadOnlyList<DnsPolicyRule>? DnsPolicyRules { get; init; }

    /// <summary>
    /// Action for DNS questions not matched by <see cref="DnsPolicyRules"/>. Defaults to the
    /// fail-closed <see cref="DnsPolicyAction.Proxy"/>; a routing rule set ending in MATCH,DIRECT
    /// must pass <see cref="DnsPolicyAction.Direct"/> here so unmatched names resolve to real
    /// addresses instead of fake-IP answers that a direct socket cannot connect to.
    /// </summary>
    public DnsPolicyAction DnsPolicyDefaultAction { get; init; } = DnsPolicyAction.Proxy;

    public bool EnableFakeIp { get; init; } = true;
    public bool EnableIpv6 { get; init; }

    /// <summary>
    /// Local IPv6 address assigned to the TUN interface when <see cref="EnableIpv6"/> is true.
    /// Defaults to the unique-local address fd00:111:222::1; it is ignored while IPv6 is disabled.
    /// </summary>
    public IPAddress Ipv6TunnelAddress { get; init; } = IPAddress.Parse("fd00:111:222::1");

    /// <summary>Prefix length for <see cref="Ipv6TunnelAddress"/>. Supported range is 1..127 while IPv6 is enabled.</summary>
    public int Ipv6PrefixLength { get; init; } = DefaultIpv6PrefixLength;

    /// <summary>Platform device settings except the interface name, which comes from <see cref="InterfaceName"/>.</summary>
    public TunDeviceOptions DeviceOptions { get; init; } = new();

    /// <summary>Device opener seam; defaults to <see cref="TunDeviceFactory.Create"/>.</summary>
    public Func<TunDeviceOptions, ITunDevice>? DeviceFactory { get; init; }

    /// <summary>OS ownership seam; defaults to the Linux/Windows implementation selected by <see cref="TunnelPlatformFactory"/>.</summary>
    public ITunnelPlatform? Platform { get; init; }

    /// <summary>Process seam used by the default Linux/Windows platform.</summary>
    public ITunnelProcessRunner? ProcessRunner { get; init; }

    public Func<CancellationToken, ValueTask<RelayStreamClient>>? RelayClientFactory { get; init; }
    public IProxyTcpConnector? ProxyTcpConnector { get; init; }
    public IDirectTcpConnector? DirectTcpConnector { get; init; }
    public IDatagramTransport? DirectUdpTransport { get; init; }
    public IDatagramTransport? ProxyUdpTransport { get; init; }
    public DirectUdpTransportOptions? DirectUdpOptions { get; init; }
    public ISocketProtector? SocketProtector { get; init; }
    /// <summary>When true (default), the host asks the platform to construct a protector from captured upstream state.</summary>
    public bool EnablePlatformSocketProtection { get; init; } = true;
    /// <summary>Linux DNS backend. Defaults to resolvectl; ResolvConf atomically manages /etc/resolv.conf and is Linux-only.</summary>
    public LinuxDnsBackend LinuxDnsBackend { get; init; } = LinuxDnsBackend.Resolvectl;
    public bool EnableDirectTcp { get; init; } = true;
    public bool EnableDirectUdpTransport { get; init; } = true;
    public TunPipelineOptions? PipelineOptions { get; init; }
    public VpnHoodTcpTerminatorOptions? TcpTerminatorOptions { get; init; }

    /// <summary>
    /// <summary>
    /// Opt in to the raw IP Layer 3 tunnel instead of the proxy pipeline. Requires
    /// EnableFakeIp=false, an L3 transport and no router/rules/DNS
    /// interceptor or legacy flow transports. Packet admission is enforced by the server gateway,
    /// not by local rule or destination filters; the desktop CLI always enables this mode.
    /// </summary>
    public bool EnableL3Vpn { get; init; }

    /// <summary>
    /// Opens the already authenticated Layer 3 datagram transport used for one session: a control
    /// stream for the TSLV/1 hello/ack/bye exchange and the datagram channel that carries every raw
    /// IP packet. The returned transport is owned and disposed by the session. The factory's token
    /// cancels negotiation.
    /// <para>
    /// Returning null means the authenticated server does not offer the Layer 3 gateway: when
    /// <see cref="EnableL3Vpn"/> is set and <see cref="RequireL3Vpn"/> is false, the host falls back
    /// to client-local termination with the existing managed pipeline; when <see cref="RequireL3Vpn"/>
    /// is set, startup fails closed. Any thrown exception is a visible failure and never triggers the
    /// fallback. This factory takes precedence over <see cref="RelayClientFactory"/> for the Layer 3 path.
    /// </para>
    /// </summary>
    public Func<CancellationToken, ValueTask<L3VpnDatagramSessionTransport?>>? L3VpnTransportFactory { get; init; }

    /// <summary>
    /// When <see cref="EnableL3Vpn"/> is set, refuse to start unless the server offers the Layer 3
    /// gateway and the TSLV/1 handshake succeeds. When false (the default), a server without the
    /// Layer 3 capability uses client-local termination with the managed pipeline instead.
    /// </summary>
    public bool RequireL3Vpn { get; init; }

    /// <summary>
    /// Explicit opt-in to the legacy reliable-stream binding for Layer 3 packet frames. It is never
    /// selected implicitly: the final TUN data path must use the negotiated datagram channel, so
    /// this is intended only for compatibility tests and for servers that predate the datagram rail.
    /// </summary>
    public bool AllowLegacyL3VpnStream { get; init; }

    /// <summary>
    /// IPv6 policy requested during the Layer 3 handshake. Auto (default) offers IPv6 and enables it
    /// only when the gateway grants it; Require refuses to start when IPv6 is not granted; Disabled
    /// never offers IPv6 and installs no IPv6 leak block.
    /// </summary>
    public L3VpnIpv6Mode L3VpnIpv6Mode { get; init; } = L3VpnIpv6Mode.Auto;

    /// <summary>IPv6 client identity offered by the Layer 3 handshake. Defaults to fd74:7375:6261::1.</summary>
    public IPAddress L3VpnIpv6Address { get; init; } = IPAddress.Parse("fd74:7375:6261::1");

    /// <summary>Prefix length for <see cref="L3VpnIpv6Address"/> when IPv6 is negotiated or blocked. Defaults to 64.</summary>
    public int L3VpnIpv6PrefixLength { get; init; } = 64;

    public IClock? Clock { get; init; }

    /// <summary>Recovery journal path. Null uses <see cref="TunnelJournalStore.GetDefaultPath"/>.</summary>
    public string? JournalPath { get; init; }
    public int LogCapacity { get; init; } = DefaultLogCapacity;
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>
    /// Returns the other usable host address of an IPv4 or IPv6 tunnel subnet, preferring the tunnel
    /// address + 1. The CLI uses this as its default in-tunnel DNS sink. Returns null when no usable
    /// peer host exists. IPv4 prefixes are 1..30 and IPv6 prefixes are 1..127; IPv6 /127 treats both
    /// addresses as usable on-link endpoints, while other IPv6 prefixes reserve the all-zero network address.
    /// </summary>
    public static IPAddress? GetTunnelPeerAddress(IPAddress tunnelAddress, int prefixLength)
    {
        ArgumentNullException.ThrowIfNull(tunnelAddress);
        if (tunnelAddress.AddressFamily == AddressFamily.InterNetwork)
        {
            if (prefixLength is < 1 or > 30)
                throw new ArgumentOutOfRangeException(nameof(prefixLength), prefixLength, "PrefixLength must be in 1..30.");
            uint value = BinaryPrimitives.ReadUInt32BigEndian(tunnelAddress.GetAddressBytes());
            uint mask = uint.MaxValue << (32 - prefixLength);
            uint network = value & mask;
            uint broadcast = network | ~mask;
            if (value == network || value == broadcast)
                return null;
            uint candidate = value + 1;
            if (candidate >= broadcast)
                candidate = value - 1;
            if (candidate <= network || candidate >= broadcast)
                return null;
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(bytes, candidate);
            return new IPAddress(bytes);
        }
        if (tunnelAddress.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (prefixLength is < 1 or > 127)
                throw new ArgumentOutOfRangeException(nameof(prefixLength), prefixLength, "IPv6 PrefixLength must be in 1..127.");
            UInt128 value = BinaryPrimitives.ReadUInt128BigEndian(tunnelAddress.GetAddressBytes());
            UInt128 mask = UInt128.MaxValue << (128 - prefixLength);
            UInt128 network = value & mask;
            UInt128 last = network | ~mask;
            bool IsUsableHost(UInt128 candidate) =>
                candidate != UInt128.Zero
                && candidate >= network
                && candidate <= last
                && (prefixLength == 127 || candidate != network);
            if (!IsUsableHost(value))
                return null;
            UInt128 other = value < last ? value + 1 : value - 1;
            if (!IsUsableHost(other))
                return null;
            Span<byte> bytes = stackalloc byte[16];
            BinaryPrimitives.WriteUInt128BigEndian(bytes, other);
            return new IPAddress(bytes);
        }
        throw new ArgumentException("An IPv4 or IPv6 tunnel address is required.", nameof(tunnelAddress));
    }

    /// <summary>Validates all option invariants. Throws <see cref="ArgumentException"/> or <see cref="TunnelHostException"/>.</summary>
    public void Validate()
    {
        TunnelHostValidation.ValidateInterfaceName(InterfaceName, nameof(InterfaceName));
        TunnelHostValidation.ValidateTunnelAddress(TunnelAddress, nameof(TunnelAddress));
        if (PrefixLength is < 1 or > 30)
            throw new ArgumentOutOfRangeException(nameof(PrefixLength), PrefixLength, "PrefixLength must be in 1..30.");
        if (Mtu is < MinimumMtu or > MaximumMtu)
            throw new ArgumentOutOfRangeException(nameof(Mtu), Mtu, $"Mtu must be in {MinimumMtu}..{MaximumMtu}.");
        if (EnableIpv6)
        {
            if (EnableFakeIp)
                throw new ArgumentException("EnableIpv6 cannot be combined with EnableFakeIp: fake-IP allocation is IPv4-only. Set EnableFakeIp=false when IPv6 TUN is enabled.", nameof(EnableFakeIp));
            TunnelHostValidation.ValidateIpv6TunnelAddress(Ipv6TunnelAddress, nameof(Ipv6TunnelAddress));
            if (Ipv6PrefixLength is < 1 or > 127)
                throw new ArgumentOutOfRangeException(nameof(Ipv6PrefixLength), Ipv6PrefixLength, "Ipv6PrefixLength must be in 1..127.");
        }
        if (EnableL3Vpn)
        {
            if (L3VpnTransportFactory is null && !(AllowLegacyL3VpnStream && RelayClientFactory is not null))
                throw new ArgumentException("EnableL3Vpn requires L3VpnTransportFactory for the negotiated Layer 3 datagram channel; the legacy reliable-stream binding is available only with AllowLegacyL3VpnStream=true and RelayClientFactory.", nameof(L3VpnTransportFactory));
            if (!Enum.IsDefined(L3VpnIpv6Mode))
                throw new ArgumentOutOfRangeException(nameof(L3VpnIpv6Mode), L3VpnIpv6Mode, "Unknown Layer 3 IPv6 mode.");
            if (L3VpnIpv6Mode != L3VpnIpv6Mode.Disabled)
            {
                TunnelHostValidation.ValidateIpv6TunnelAddress(L3VpnIpv6Address, nameof(L3VpnIpv6Address));
                if (L3VpnIpv6PrefixLength is < 1 or > 127)
                    throw new ArgumentOutOfRangeException(nameof(L3VpnIpv6PrefixLength), L3VpnIpv6PrefixLength, "L3VpnIpv6PrefixLength must be in 1..127.");
                if (RelayBypassAddresses.Any(a => a.Equals(L3VpnIpv6Address)) || DnsServers.Any(a => a.Equals(L3VpnIpv6Address)))
                    throw new ArgumentException("The Layer 3 IPv6 client address must not also be a DNS server or relay bypass address.", nameof(L3VpnIpv6Address));
            }
            if (RequireL3Vpn)
            {
                if (EnableFakeIp)
                    throw new ArgumentException("RequireL3Vpn requires EnableFakeIp=false: raw IP packets bypass fake-IP allocation and there is no fallback pipeline.", nameof(EnableFakeIp));
                if (ProxyTcpConnector is not null || DirectTcpConnector is not null || DirectUdpTransport is not null || ProxyUdpTransport is not null)
                    throw new ArgumentException("RequireL3Vpn cannot be combined with proxy/direct TCP or UDP flow transports.", nameof(RequireL3Vpn));
                if (Router is not null || RuleEngine is not null || RuleText is not null || RoutingStateProvider is not null || RuntimeState is not null)
                    throw new ArgumentException("RequireL3Vpn does not use flow routing rules; omit Router, RuleEngine, RuleText, RuntimeState and RoutingStateProvider.", nameof(RequireL3Vpn));
                if (DnsResolver is not null || DnsInterceptor is not null || DnsTransportConfig is not null)
                    throw new ArgumentException("RequireL3Vpn does not use the in-process DNS interceptor or transport stack; omit DnsResolver, DnsInterceptor and DnsTransportConfig.", nameof(RequireL3Vpn));
            }
        }

        TunnelHostValidation.ValidateDnsServers(DnsServers, nameof(DnsServers));
        TunnelHostValidation.ValidateDnsTransportConfig(this);
        TunnelHostValidation.ValidateBypassAddresses(RelayBypassAddresses, nameof(RelayBypassAddresses));
        if (!EnableIpv6 && !EnableL3Vpn && (DnsServers.Any(static a => a.AddressFamily == AddressFamily.InterNetworkV6)
            || RelayBypassAddresses.Any(static a => a.AddressFamily == AddressFamily.InterNetworkV6)))
            throw new ArgumentException("IPv6 DNS servers and IPv6 relay bypass addresses require EnableIpv6=true.", nameof(EnableIpv6));
        TunnelHostValidation.ValidateSystemDnsServers(this);
        if (!Enum.IsDefined(DnsPolicyDefaultAction))
            throw new ArgumentException("DnsPolicyDefaultAction must be a defined DNS policy action.", nameof(DnsPolicyDefaultAction));
        if (RelayBypassAddresses.Any(a => a.Equals(TunnelAddress)) || DnsServers.Any(a => a.Equals(TunnelAddress)))
            throw new ArgumentException("The tunnel address must not also be a DNS server or relay bypass address.", nameof(TunnelAddress));
        if (EnableIpv6 && (RelayBypassAddresses.Any(a => a.Equals(Ipv6TunnelAddress)) || DnsServers.Any(a => a.Equals(Ipv6TunnelAddress))))
            throw new ArgumentException("The IPv6 tunnel address must not also be a DNS server or relay bypass address.", nameof(Ipv6TunnelAddress));
        if ((RelayClientFactory is not null || ProxyTcpConnector is not null || L3VpnTransportFactory is not null) && RelayBypassAddresses.Count == 0)
            throw new ArgumentException("RelayBypassAddresses must list the relay endpoint address(es) when a relay transport, relay factory or proxy connector is configured.", nameof(RelayBypassAddresses));
        if (RelayClientFactory is not null && ProxyTcpConnector is not null)
            throw new ArgumentException("RelayClientFactory and ProxyTcpConnector are mutually exclusive.", nameof(ProxyTcpConnector));

        if (EnableL3Vpn && RequireL3Vpn)
        {
            // Rules are intentionally absent in strict Layer 3 mode; gateway allowlists govern forwarding.
        }
        else if (Router is not null)
        {
            if (RuleEngine is not null || RuleText is not null)
                throw new ArgumentException("Router is mutually exclusive with RuleEngine and RuleText.", nameof(Router));
            if (RoutingStateProvider is not null)
                throw new ArgumentException("RoutingStateProvider belongs to the built-in rule router and cannot be combined with Router.", nameof(RoutingStateProvider));
        }
        else
        {
            if (RuleEngine is not null && RuleText is not null)
                throw new ArgumentException("RuleEngine and RuleText are mutually exclusive.", nameof(RuleText));
            if (RuleEngine is null && RuleText is null)
                throw new ArgumentException("Either Router, RuleEngine or RuleText is required.", nameof(RuleText));
            if (RuleText is not null)
                TunnelHostValidation.CompileRules(RuleText);
        }

        if (!Enum.IsDefined(RoutingMode))
            throw new ArgumentOutOfRangeException(nameof(RoutingMode), RoutingMode, "Unknown routing mode.");
        if (!Enum.IsDefined(LinuxDnsBackend))
            throw new ArgumentOutOfRangeException(nameof(LinuxDnsBackend), LinuxDnsBackend, "Unknown Linux DNS backend.");
        if (LinuxDnsBackend != LinuxDnsBackend.Resolvectl && !OperatingSystem.IsLinux())
            throw new ArgumentException("LinuxDnsBackend other than Resolvectl is only supported on Linux.", nameof(LinuxDnsBackend));

        ArgumentNullException.ThrowIfNull(DeviceOptions);
        if (DeviceOptions.InterfaceName is not null && !string.Equals(DeviceOptions.InterfaceName, InterfaceName, StringComparison.Ordinal))
            throw new ArgumentException("DeviceOptions.InterfaceName must be null or equal InterfaceName; the host owns one canonical interface name.", nameof(DeviceOptions));
        TunnelHostValidation.BuildDeviceOptions(this).Validate();

        ArgumentNullException.ThrowIfNull(TimeProvider);
        if (LogCapacity is < 1 or > MaximumLogCapacity)
            throw new ArgumentOutOfRangeException(nameof(LogCapacity), LogCapacity, $"LogCapacity must be in 1..{MaximumLogCapacity}.");

        TunnelHostValidation.ResolveJournalPath(JournalPath);
        TunnelHostValidation.BuildPlatformRequest(this);
    }

    internal IReadOnlyList<IPAddress> EffectiveBypassAddresses => TunnelHostValidation.EffectiveBypass(this);

    internal TunDeviceOptions CreateDeviceOptions() => TunnelHostValidation.BuildDeviceOptions(this);

    internal TunnelPlatformRequest CreatePlatformRequest() => TunnelHostValidation.BuildPlatformRequest(this);
}
