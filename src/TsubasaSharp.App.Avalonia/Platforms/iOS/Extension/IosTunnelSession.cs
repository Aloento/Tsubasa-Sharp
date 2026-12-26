using System.Net;
using System.Security.Cryptography;
using Foundation;
using NetworkExtension;
using TsubasaSharp.Client.Net;
using TsubasaSharp.Client.Relay;
using TsubasaSharp.Carrier;
using TsubasaSharp.Crypto;
using TsubasaSharp.Dns;
using TsubasaSharp.Obfs;
using TsubasaSharp.Rules;
using TsubasaSharp.Routing;
using TsubasaSharp.Tun.Runtime;
using DnsResolver = TsubasaSharp.Dns.DnsResolver;
using DnsResolverOptions = TsubasaSharp.Dns.DnsResolverOptions;

namespace TsubasaSharp.App.Avalonia.Platforms.iOS.Extension;

/// <summary>Error codes used for the NSError handed back to iOS (they are also logged by the system).</summary>
internal static class IosTunnelErrorCodes
{
    internal const int Configuration = 1;
    internal const int PasswordMissing = 2;
    internal const int Keychain = 3;
    internal const int RelayResolution = 4;
    internal const int RuleEngine = 5;
    internal const int NetworkSettings = 6;
    internal const int DataPlane = 7;
    internal const int StoppedDuringStart = 8;
    internal const int DataPlaneStopped = 9;
}

/// <summary>Setup failure carrying an NSError code and a fixed, user-safe description.</summary>
internal sealed class IosTunnelSetupException : Exception
{
    internal IosTunnelSetupException(int code, string message)
        : base(message)
    {
        Code = code;
    }

    internal int Code { get; }
}

/// <summary>
/// One running packet-tunnel session inside the Network Extension process: the shared <see cref="TunDataPlane"/>
/// over an <see cref="IosPacketTunnelDevice"/> flow, wired to the same relay client, DNS resolver and rule
/// engine the desktop TUN host and Android VPN service use. The extension has no loopback proxy and no
/// desktop process host: relay TCP and UDP flows leave the extension's own sockets, which iOS does not route
/// back into its own tunnel.
/// </summary>
/// <remarks>
/// IPv4 and IPv6 are carried end to end. The tunnel settings install a ULA IPv6 address and a default
/// IPv6 route, the shared pipeline runs with AllowIpv6=true, and the resolver answers real A and AAAA
/// questions with Ipv6Enabled=true. Fake-IP stays disabled: proxy-policy DNS is resolved over TCP through
/// the relay connector, and TCP/UDP flows are opened by their literal destination addresses. Relay
/// endpoints and configured DNS servers may be IPv4 or IPv6 literals; a hostname relay is resolved to
/// either family before the tunnel is installed.
/// </remarks>
internal sealed class IosTunnelSession : IAsyncDisposable
{
    internal const string DefaultRulesText = "GROUP g type=manual nodes=relay selected=relay\nRULE MATCH,PROXY(g)";

    private IosPacketTunnelDevice? _device;
    private NEPacketTunnelNetworkSettings? _settings;
    private TunDataPlane? _plane;
    private ObfsCodec? _obfs;
    private RelayProxyTcpConnector? _proxyTcp;
    private RelayProxyUdpTransport? _proxyUdp;
    private byte[]? _psk;
    private int _disposed;

    private IosTunnelSession()
    {
    }

    internal NEPacketTunnelNetworkSettings Settings =>
        _settings ?? throw new InvalidOperationException("The tunnel session is not built.");

    internal Task Completion => _plane?.Completion ?? Task.CompletedTask;

    /// <summary>Builds the relay transports, DNS resolver, data plane and network settings. Never touches the flow yet.</summary>
    internal static IosTunnelSession Create(
        IosTunnelConfiguration configuration,
        string password,
        IPAddress relayAddress,
        NEPacketTunnelFlow flow)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrEmpty(password);
        ArgumentNullException.ThrowIfNull(relayAddress);
        ArgumentNullException.ThrowIfNull(flow);

        var session = new IosTunnelSession();
        try
        {
            session.Build(configuration, password, relayAddress, flow);
            return session;
        }
        catch
        {
            session.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }
    }

    private void Build(IosTunnelConfiguration configuration, string password, IPAddress relayAddress, NEPacketTunnelFlow flow)
    {
        byte[] psk = PasswordKeyDerivation.DerivePsk(password);
        _psk = psk;

        ObfsPrefixStyle? style = configuration.ObfsPrefix switch
        {
            1 => ObfsPrefixStyle.TlsRecord,
            2 => ObfsPrefixStyle.Random,
            _ => null,
        };
        ObfsCodec? obfs = style is { } obfsStyle ? new ObfsCodec(psk, obfsStyle) : null;
        _obfs = obfs;

        RuleCompileResult compiled = RuleEngine.Compile(DefaultRulesText);
        if (!compiled.Success || compiled.Engine is null)
            throw new IosTunnelSetupException(IosTunnelErrorCodes.RuleEngine, "The built-in iOS routing rules could not be compiled.");
        RuleEngine ruleEngine = compiled.Engine;
        DnsPolicyBridgeResult bridge = DnsPolicyRoutingBridge.Build(ruleEngine);
        if (bridge.StopGap is not null)
            throw new IosTunnelSetupException(IosTunnelErrorCodes.RuleEngine, "The built-in iOS routing rules are not supported by the DNS policy bridge.");

        var directTransports = new List<IDnsTransport>(configuration.DnsServers.Length);
        foreach (string server in configuration.DnsServers)
        {
            var dnsOptions = new UdpDnsTransportOptions
            {
                Server = new IPEndPoint(IPAddress.Parse(server), 53),
                Tier = DnsTransportTier.Direct,
                Name = "ios-direct-" + server,
            };
            directTransports.Add(new UdpDnsTransport(dnsOptions));
        }

        var relayEndPoint = new IPEndPoint(relayAddress, configuration.ServerPort);
        var relayOptions = new RelayStreamClientOptions
        {
            Carrier = (CarrierSelectionMode)configuration.Carrier,
            UseUpstreamStreams = configuration.UpstreamStreams,
            LookName = configuration.LookName,
        };
        RelayProxyTcpConnector proxyTcp = RelayProxyTcpConnector.FromRelayClient(ct =>
            RelayStreamClient.ConnectAsync(relayEndPoint, psk, obfs, options: relayOptions, ct));
        _proxyTcp = proxyTcp;
        RelayProxyUdpTransport proxyUdp = RelayProxyUdpTransport.FromRelayClient(ct =>
            RelayStreamClient.ConnectAsync(relayEndPoint, psk, obfs, options: relayOptions, ct));
        _proxyUdp = proxyUdp;

        // Real-address mode cannot use fake-IP lookups. Proxy-policy A and AAAA questions therefore
        // use configured resolvers over TCP through the same relay connector as proxy flows; configured
        // direct UDP transports remain available only to an explicitly Direct policy tier (unused by
        // the built-in all-proxy rule).
        var proxyTransports = new List<IDnsTransport>(configuration.DnsServers.Length);
        foreach (string server in configuration.DnsServers)
        {
            var dnsOptions = new TcpDnsTransportOptions
            {
                Server = new IPEndPoint(IPAddress.Parse(server), 53),
                Tier = DnsTransportTier.Proxy,
                Name = "ios-relay-dns-" + server,
            };
            proxyTransports.Add(new TcpDnsTransport(dnsOptions,
                (endpoint, cancellationToken) => proxyTcp.OpenTcpAsync(endpoint.Address.ToString(), endpoint.Port, cancellationToken)));
        }
        var resolver = new DnsResolver(new DnsResolverOptions
        {
            FakeIpEnabled = false,
            Ipv6Enabled = true,
            DefaultPolicyAction = bridge.DefaultAction,
            PolicyRules = bridge.Rules,
            DirectTransports = directTransports,
            ProxyTransports = proxyTransports,
        });

        var device = new IosPacketTunnelDevice(flow);
        _device = device;

        var options = new TunDataPlaneOptions
        {
            Device = device,
            RuleEngine = ruleEngine,
            DnsResolver = resolver,
            ProxyTcpConnector = proxyTcp,
            ProxyUdpTransport = proxyUdp,
            EnableDirectTcp = true,
            EnableDirectUdpTransport = true,
            PipelineOptions = new TunPipelineOptions
            {
                AllowIpv6 = true,
                InterceptDns = true,
            },
        };

        // Ownership of the device and both proxy connectors moves to the data plane, which disposes them on
        // shutdown. DisposeAsync below must not dispose them a second time once _plane is set.
        _plane = new TunDataPlane(options);
        _settings = CreateSettings(configuration, relayAddress);
    }

    private static NEPacketTunnelNetworkSettings CreateSettings(IosTunnelConfiguration configuration, IPAddress relayAddress)
    {
        var settings = new NEPacketTunnelNetworkSettings(relayAddress.ToString())
        {
            Mtu = NSNumber.FromInt32(configuration.Mtu),
            IPv4Settings = new NEIPv4Settings(
                new[] { IosTunnelConstants.TunnelIpv4Address },
                new[] { IosTunnelConstants.TunnelIpv4SubnetMask })
            {
                IncludedRoutes = new[] { NEIPv4Route.DefaultRoute },
            },
            // A unique-local IPv6 address plus a default IPv6 route hands IPv6 packets to the shared
            // pipeline, which forwards them through the same relay as IPv4 traffic.
            IPv6Settings = new NEIPv6Settings(
                new[] { IosTunnelConstants.TunnelIpv6Address },
                new[] { NSNumber.FromInt32(IosTunnelConstants.TunnelIpv6PrefixLength) })
            {
                IncludedRoutes = new[] { NEIPv6Route.DefaultRoute },
            },
            DnsSettings = new NEDnsSettings(configuration.DnsServers),
        };
        return settings;
    }

    /// <summary>Starts the packet flow and the shared data plane. The caller applies the returned settings first.</summary>
    internal async Task StartAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        IosPacketTunnelDevice device = _device ?? throw new InvalidOperationException("The tunnel session is not built.");
        TunDataPlane plane = _plane ?? throw new InvalidOperationException("The tunnel session is not built.");

        device.Start();
        await plane.StartAsync(cancellationToken).ConfigureAwait(false);
        if (plane.Completion.IsCompleted)
            throw new IosTunnelSetupException(IosTunnelErrorCodes.DataPlane, "The iOS tunnel data plane stopped during startup.");
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        TunDataPlane? plane = _plane;
        _plane = null;
        if (plane is not null)
        {
            // The plane owns and disposes the packet device and both relay proxy connectors.
            try
            {
                await plane.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
        else
        {
            // The plane was never constructed: release whatever was built. Every step is idempotent.
            if (_device is { } device)
            {
                try { await device.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
            }
            if (_proxyTcp is { } proxyTcp)
            {
                try { await proxyTcp.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
            }
            if (_proxyUdp is { } proxyUdp)
            {
                try { await proxyUdp.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
            }
        }

        _device = null;
        _proxyTcp = null;
        _proxyUdp = null;

        if (_obfs is { } obfs)
        {
            try { obfs.Dispose(); } catch (Exception) { }
            _obfs = null;
        }

        byte[]? psk = _psk;
        _psk = null;
        if (psk is not null)
            CryptographicOperations.ZeroMemory(psk);
    }
}
