using System.Net;
using TsubasaSharp.Client.Net;
using TsubasaSharp.Dns;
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
    public static TunDataPlaneOptions CreateOptions(TunnelHostOptions options, ITunDevice device)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(device);

        ITunDevice dataPlaneDevice = device as NonOwningTunDevice ?? new NonOwningTunDevice(device);
        IFlowRouter? router = options.Router;
        RuleEngine? ruleEngine = options.RuleEngine;
        if (router is null && ruleEngine is null && options.RuleText is not null)
            ruleEngine = TunnelHostValidation.CompileRules(options.RuleText);

        DnsResolver? resolver = options.DnsResolver;
        IDnsInterceptor? interceptor = options.DnsInterceptor;
        if (resolver is null && interceptor is null)
        {
            IDnsTransport[] directTransports = options.DnsServers
                .Select(static server => (IDnsTransport)new UdpDnsTransport(new UdpDnsTransportOptions
                {
                    Server = new IPEndPoint(server, 53),
                    Tier = DnsTransportTier.Direct,
                    Name = "udp:" + server,
                }))
                .ToArray();
            resolver = new DnsResolver(new DnsResolverOptions
            {
                FakeIpEnabled = options.EnableFakeIp,
                Ipv6Enabled = options.EnableIpv6,
                PolicyRules = options.DnsPolicyRules ?? Array.Empty<DnsPolicyRule>(),
                DirectTransports = directTransports,
                ProxyTransports = Array.Empty<IDnsTransport>(),
            });
        }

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
            PipelineOptions = options.PipelineOptions,
            TcpTerminatorOptions = options.TcpTerminatorOptions,
            SocketProtector = options.SocketProtector,
            DirectTcpConnector = options.DirectTcpConnector,
            ProxyTcpConnector = options.ProxyTcpConnector,
            RelayClientFactory = options.RelayClientFactory,
            DirectUdpTransport = options.DirectUdpTransport,
            ProxyUdpTransport = options.ProxyUdpTransport,
            DirectUdpOptions = options.DirectUdpOptions,
            EnableDirectTcp = options.EnableDirectTcp,
            EnableDirectUdpTransport = options.EnableDirectUdpTransport,
            Clock = options.Clock,
        };
    }
}
