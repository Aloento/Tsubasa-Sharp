using System.Net;
using TsubasaSharp.Client.Net;
using TsubasaSharp.Client.Relay;
using TsubasaSharp.Dns;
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

    /// <summary>Upstream IPv4 DNS servers set on the TUN interface and used by the built-in direct DNS resolver.</summary>
    public IReadOnlyList<IPAddress> DnsServers { get; init; } = Array.Empty<IPAddress>();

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

    /// <summary>Explicit resolver. When null and <see cref="DnsInterceptor"/> is null, one is built from <see cref="DnsServers"/>.</summary>
    public DnsResolver? DnsResolver { get; init; }

    public IDnsInterceptor? DnsInterceptor { get; init; }
    public IFakeIpDomainLookup? FakeIpLookup { get; init; }

    /// <summary>Optional DNS policy rules for the built-in resolver.</summary>
    public IReadOnlyList<DnsPolicyRule>? DnsPolicyRules { get; init; }

    public bool EnableFakeIp { get; init; } = true;
    public bool EnableIpv6 { get; init; }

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
    public bool EnableDirectTcp { get; init; } = true;
    public bool EnableDirectUdpTransport { get; init; } = true;
    public TunPipelineOptions? PipelineOptions { get; init; }
    public VpnHoodTcpTerminatorOptions? TcpTerminatorOptions { get; init; }
    public IClock? Clock { get; init; }

    /// <summary>Recovery journal path. Null uses <see cref="TunnelJournalStore.GetDefaultPath"/>.</summary>
    public string? JournalPath { get; init; }
    public int LogCapacity { get; init; } = DefaultLogCapacity;
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Validates all option invariants. Throws <see cref="ArgumentException"/> or <see cref="TunnelHostException"/>.</summary>
    public void Validate()
    {
        TunnelHostValidation.ValidateInterfaceName(InterfaceName, nameof(InterfaceName));
        TunnelHostValidation.ValidateTunnelAddress(TunnelAddress, nameof(TunnelAddress));
        if (PrefixLength is < 1 or > 30)
            throw new ArgumentOutOfRangeException(nameof(PrefixLength), PrefixLength, "PrefixLength must be in 1..30.");
        if (Mtu is < MinimumMtu or > MaximumMtu)
            throw new ArgumentOutOfRangeException(nameof(Mtu), Mtu, $"Mtu must be in {MinimumMtu}..{MaximumMtu}.");

        TunnelHostValidation.ValidateDnsServers(DnsServers, nameof(DnsServers));
        TunnelHostValidation.ValidateBypassAddresses(RelayBypassAddresses, nameof(RelayBypassAddresses));
        if (RelayBypassAddresses.Any(a => a.Equals(TunnelAddress)) || DnsServers.Any(a => a.Equals(TunnelAddress)))
            throw new ArgumentException("The tunnel address must not also be a DNS server or relay bypass address.", nameof(TunnelAddress));
        if ((RelayClientFactory is not null || ProxyTcpConnector is not null) && RelayBypassAddresses.Count == 0)
            throw new ArgumentException("RelayBypassAddresses must list the relay endpoint IPv4 address(es) when a relay factory or proxy connector is configured.", nameof(RelayBypassAddresses));
        if (RelayClientFactory is not null && ProxyTcpConnector is not null)
            throw new ArgumentException("RelayClientFactory and ProxyTcpConnector are mutually exclusive.", nameof(ProxyTcpConnector));

        if (Router is not null)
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
