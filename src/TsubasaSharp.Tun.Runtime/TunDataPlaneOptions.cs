using TsubasaSharp.Client.Net;
using TsubasaSharp.Client.Relay;
using TsubasaSharp.Dns;
using TsubasaSharp.Rules;
using TsubasaSharp.Routing;
using TsubasaSharp.TcpStack;
using TsubasaSharp.Tun;

namespace TsubasaSharp.Tun.Runtime;

/// <summary>
/// Composition inputs for <see cref="TunDataPlane"/>. All dependencies are explicitly supplied or
/// derived from another supplied dependency; the runtime never embeds DNS servers, relay hosts or
/// credentials and never silently broadens a routing decision.
/// </summary>
public sealed class TunDataPlaneOptions
{
    /// <summary>
    /// Pre-built TUN device. Takes precedence over <see cref="DeviceOptions"/>; the data plane
    /// disposes it when the pipeline shuts down.
    /// </summary>
    public ITunDevice? Device { get; init; }

    /// <summary>Platform options passed to <see cref="TunDeviceFactory.Create"/> when no device is supplied.</summary>
    public TunDeviceOptions? DeviceOptions { get; init; }

    /// <summary>Explicit flow router (takes precedence over <see cref="RuleEngine"/>).</summary>
    public IFlowRouter? Router { get; init; }

    /// <summary>Compiled rule engine used to build a <see cref="RuleFlowRouter"/> when <see cref="Router"/> is null.</summary>
    public RuleEngine? RuleEngine { get; init; }

    /// <summary>Routing mode for the built-in rule router when <see cref="RoutingStateProvider"/> is null. Defaults to Rule.</summary>
    public RoutingMode RoutingMode { get; init; } = RoutingMode.Rule;

    /// <summary>Initial runtime state for the built-in rule router. Null means an empty state.</summary>
    public RuleRuntimeState? RuntimeState { get; init; }

    /// <summary>Optional provider for dynamic mode/runtime state of the built-in rule router. Ignored when <see cref="Router"/> is set.</summary>
    public Func<FlowRoutingSnapshot>? RoutingStateProvider { get; init; }

    /// <summary>Fake-IP reverse lookup used to recover a domain from a destination address. Defaults to the resolver's allocator-backed lookup.</summary>
    public IFakeIpDomainLookup? FakeIpLookup { get; init; }

    /// <summary>
    /// Fully configured DNS resolver. When supplied (and <see cref="DnsInterceptor"/> is null) the
    /// runtime wraps it in <see cref="ResolverDnsInterceptor"/> and, unless an explicit lookup is
    /// given, in a <see cref="FakeIpDomainLookup"/> so DNS and TCP share one fake-IP allocator.
    /// </summary>
    public DnsResolver? DnsResolver { get; init; }

    /// <summary>Explicit DNS interceptor. Takes precedence over <see cref="DnsResolver"/> for port-53 interception.</summary>
    public IDnsInterceptor? DnsInterceptor { get; init; }

    /// <summary>Pipeline options (packet validation, DNS interception toggle, NAT bounds, IPv6 switch).</summary>
    public TunPipelineOptions? PipelineOptions { get; init; }

    /// <summary>Options for the built-in <see cref="VpnHoodTcpTerminator"/>.</summary>
    public VpnHoodTcpTerminatorOptions? TcpTerminatorOptions { get; init; }

    /// <summary>
    /// When set, TCP is terminated by the external gVisor netstack helper instead of the
    /// in-process managed terminator. The helper receives raw TCP packets through a framed stdio
    /// pipe and hands accepted flows back through an authenticated loopback bridge to
    /// <see cref="TunTcpFlowHandler"/>; UDP, DNS interception and the device stay in this process.
    /// </summary>
    public GvisorNetstackOptions? GvisorNetstack { get; init; }

    /// <summary>Socket protection hook applied right after each direct TCP/UDP socket is created, before bind or connect.</summary>
    public ISocketProtector? SocketProtector { get; init; }

    /// <summary>Explicit direct TCP connector. When null and <see cref="EnableDirectTcp"/> is true, a <see cref="ProtectedDirectTcpConnector"/> using <see cref="SocketProtector"/> is created.</summary>
    public IDirectTcpConnector? DirectTcpConnector { get; init; }

    /// <summary>Explicit proxy TCP connector. Mutually exclusive with <see cref="RelayClientFactory"/>.</summary>
    public IProxyTcpConnector? ProxyTcpConnector { get; init; }

    /// <summary>
    /// Lazy authenticated relay client factory. When set (and <see cref="ProxyTcpConnector"/> is null),
    /// a <see cref="RelayProxyTcpConnector"/> opens one <see cref="RelayStreamClient"/> session on first
    /// PROXY flow and disposes it during shutdown. The PSK, endpoint and options are entirely caller
    /// supplied. The factory's cancellation token becomes cancelled at shutdown.
    /// </summary>
    public Func<CancellationToken, ValueTask<RelayStreamClient>>? RelayClientFactory { get; init; }

    /// <summary>Explicit direct UDP transport. Takes precedence over <see cref="EnableDirectUdpTransport"/>; disposed by the pipeline NAT.</summary>
    public IDatagramTransport? DirectUdpTransport { get; init; }

    /// <summary>
    /// Explicit proxy UDP datagram transport, forwarded to the pipeline NAT; when null, proxy UDP is fail-closed
    /// (no direct fallback). A <see cref="RelayProxyUdpTransport"/> without its own <see cref="RelayProxyUdpTransportOptions.FakeIpLookup"/>
    /// receives this data plane's resolver-derived fake-IP lookup before the pipeline starts, so fake-IP UDP
    /// destinations open the relay flow with the original hostname.
    /// </summary>
    public IDatagramTransport? ProxyUdpTransport { get; init; }

    /// <summary>Bounds for the built-in direct UDP datagram transport.</summary>
    public DirectUdpTransportOptions? DirectUdpOptions { get; init; }

    /// <summary>Create the built-in protected direct TCP connector when <see cref="DirectTcpConnector"/> is null. Defaults to true.</summary>
    public bool EnableDirectTcp { get; init; } = true;

    /// <summary>Create the built-in direct UDP datagram transport when <see cref="DirectUdpTransport"/> is null. Defaults to true.</summary>
    public bool EnableDirectUdpTransport { get; init; } = true;

    /// <summary>Optional time source forwarded to the pipeline NAT and TCP terminator defaults.</summary>
    public IClock? Clock { get; init; }

    /// <summary>
    /// When set, the data plane runs the raw-IP Layer 3 tunnel instead of the proxy pipeline.
    /// Requires <see cref="RelayClientFactory"/>; the relay client is owned by this tunnel loop.
    /// Mutually exclusive with <see cref="L3VpnConnection"/>.
    /// </summary>
    public L3VpnTunnelOptions? L3Vpn { get; init; }

    /// <summary>
    /// An already negotiated Layer 3 connection (see <see cref="L3VpnClientConnection.ConnectAsync"/>).
    /// The data plane runs the raw-IP path on it without opening a relay session itself and owns
    /// (and disposes) the connection during shutdown. Mutually exclusive with <see cref="L3Vpn"/> and
    /// with <see cref="GvisorNetstack"/>.
    /// </summary>
    public L3VpnClientConnection? L3VpnConnection { get; init; }
}
