using System.Net;
using TsubasaSharp.Client.Net;
using TsubasaSharp.Dns;
using TsubasaSharp.L3Vpn;
using TsubasaSharp.Rules;
using TsubasaSharp.Tun.Runtime;
using DnsResolver = TsubasaSharp.Dns.DnsResolver;
using DnsResolverOptions = TsubasaSharp.Dns.DnsResolverOptions;

namespace TsubasaSharp.TunnelHost;

/// <summary>
/// Wraps the real platform device while the data plane is running. The data plane disposes
/// the device it is handed; this wrapper deliberately does not, because the host must keep the
/// TUN interface alive until after OS routes and DNS have been restored.
/// </summary>
internal sealed class NonOwningTunDevice(ITunDevice inner) : ITunDevice
{
    private readonly ITunDevice _inner = inner ?? throw new ArgumentNullException(nameof(inner));

    public ValueTask<int> ReadPacketAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        _inner.ReadPacketAsync(buffer, cancellationToken);

    public ValueTask WritePacketAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default) =>
        _inner.WritePacketAsync(packet, cancellationToken);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal static class TunnelDataPlaneComposer
{
    public static TunDataPlaneOptions CreateOptions(TunnelHostOptions options, ITunDevice device) =>
        CreateOptionsCore(options, device, options.SocketProtector, gateDirectOnProtector: false, resolvedResolver: null);

    public static TunDataPlaneOptions CreateOptions(TunnelHostOptions options, ITunDevice device, ISocketProtector? resolvedProtector) =>
        CreateOptionsCore(options, device, resolvedProtector, gateDirectOnProtector: true, resolvedResolver: null);

    public static TunDataPlaneOptions CreateOptions(
        TunnelHostOptions options,
        ITunDevice device,
        ISocketProtector? resolvedProtector,
        DnsResolver? resolvedResolver,
        L3VpnClientConnection? l3Connection = null,
        bool fallbackPipeline = false) =>
        CreateOptionsCore(options, device, resolvedProtector, gateDirectOnProtector: true, resolvedResolver, l3Connection, fallbackPipeline);

    private static TunDataPlaneOptions CreateOptionsCore(
        TunnelHostOptions options,
        ITunDevice device,
        ISocketProtector? resolvedProtector,
        bool gateDirectOnProtector,
        DnsResolver? resolvedResolver,
        L3VpnClientConnection? l3Connection = null,
        bool fallbackPipeline = false)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(device);

        ITunDevice dataPlaneDevice = device as NonOwningTunDevice ?? new NonOwningTunDevice(device);
        bool l3Mode = options.EnableL3Vpn && !fallbackPipeline;
        IFlowRouter? router = options.Router;
        RuleEngine? ruleEngine = options.RuleEngine;
        if (router is null && ruleEngine is null && options.RuleText is not null)
            ruleEngine = TunnelHostValidation.CompileRules(options.RuleText);

        if (!l3Mode && resolvedResolver is null && options.DnsTransportConfig is not null)
            throw new InvalidOperationException("DnsTransportConfig requires the host-managed resolver and transport stack; the host must create them before composing the data plane.");
        DnsResolver? resolver = resolvedResolver ?? options.DnsResolver;
        IDnsInterceptor? interceptor = options.DnsInterceptor;
        if (!l3Mode && resolver is null && interceptor is null)
        {
            IDnsTransport[] directTransports = options.DnsServers
                .Select(static server => (IDnsTransport)new UdpDnsTransport(new UdpDnsTransportOptions
                {
                    Server = new IPEndPoint(server, 53),
                    Tier = DnsTransportTier.Direct,
                    Name = "udp:" + server,
                }))
                .ToArray();
            resolver = CreateResolver(options, directTransports, Array.Empty<IDnsTransport>());
        }

        TunPipelineOptions pipelineOptions = options.PipelineOptions ?? new TunPipelineOptions();
        bool pipelineIpv6 = options.EnableIpv6 && !options.EnableL3Vpn;
        if (pipelineOptions.AllowIpv6 != pipelineIpv6)
        {
            pipelineOptions = new TunPipelineOptions
            {
                MaxPacketLength = pipelineOptions.MaxPacketLength,
                VerifyIpv4HeaderChecksum = pipelineOptions.VerifyIpv4HeaderChecksum,
                VerifyTransportChecksums = pipelineOptions.VerifyTransportChecksums,
                AllowIpv6 = pipelineIpv6,
                InterceptDns = pipelineOptions.InterceptDns,
                ReplyHopLimit = pipelineOptions.ReplyHopLimit,
                Nat = pipelineOptions.Nat,
                AllowProtectedDestinations = pipelineOptions.AllowProtectedDestinations,
            };
        }

        L3VpnTunnelOptions? l3Vpn = l3Mode
            ? new L3VpnTunnelOptions
            {
                Client = new L3VpnClientOptions
                {
                    IPv4Address = options.TunnelAddress,
                    IPv6Address = options.L3VpnIpv6Mode == L3VpnIpv6Mode.Disabled ? null : options.L3VpnIpv6Address,
                    Ipv6Mode = options.L3VpnIpv6Mode,
                    Mtu = options.Mtu,
                },
            }
            : null;

        return new TunDataPlaneOptions
        {
            Device = dataPlaneDevice,
            Router = router,
            RuleEngine = ruleEngine,
            RoutingMode = options.RoutingMode,
            RuntimeState = options.RuntimeState,
            RoutingStateProvider = options.RoutingStateProvider,
            FakeIpLookup = options.FakeIpLookup,
            DnsResolver = resolver,
            DnsInterceptor = interceptor,
            PipelineOptions = pipelineOptions,
            TcpTerminatorOptions = options.TcpTerminatorOptions,
            SocketProtector = resolvedProtector,
            DirectTcpConnector = options.DirectTcpConnector,
            ProxyTcpConnector = options.ProxyTcpConnector,
            RelayClientFactory = options.RelayClientFactory,
            DirectUdpTransport = options.DirectUdpTransport,
            ProxyUdpTransport = options.ProxyUdpTransport,
            DirectUdpOptions = options.DirectUdpOptions,
            EnableDirectTcp = !l3Mode && options.EnableDirectTcp
                && (!gateDirectOnProtector || resolvedProtector is not null || options.DirectTcpConnector is not null),
            EnableDirectUdpTransport = !l3Mode && options.EnableDirectUdpTransport
                && (!gateDirectOnProtector || resolvedProtector is not null || options.DirectUdpTransport is not null),
            Clock = options.Clock,
            L3Vpn = l3Connection is null ? l3Vpn : null,
            L3VpnConnection = l3Connection,
        };
    }

    internal static DnsResolver CreateResolver(
        TunnelHostOptions options,
        IReadOnlyList<IDnsTransport> directTransports,
        IReadOnlyList<IDnsTransport> proxyTransports)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(directTransports);
        ArgumentNullException.ThrowIfNull(proxyTransports);
        return new DnsResolver(new DnsResolverOptions
        {
            FakeIpEnabled = options.EnableFakeIp,
            Ipv6Enabled = options.EnableIpv6,
            PolicyRules = options.DnsPolicyRules ?? Array.Empty<DnsPolicyRule>(),
            DefaultPolicyAction = options.DnsPolicyDefaultAction,
            DirectTransports = directTransports,
            ProxyTransports = proxyTransports,
        });
    }
}
