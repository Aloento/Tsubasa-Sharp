using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Android.OS;
using TsubasaSharp.Carrier;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Client.Net;
using TsubasaSharp.Client.Relay;
using TsubasaSharp.Crypto;
using TsubasaSharp.Dns;
using TsubasaSharp.Obfs;
using TsubasaSharp.Presentation;
using TsubasaSharp.Rules;
using TsubasaSharp.Routing;
using TsubasaSharp.Tun.Runtime;
using DnsResolver = TsubasaSharp.Dns.DnsResolver;
using DnsResolverOptions = TsubasaSharp.Dns.DnsResolverOptions;
using OperationCanceledException = System.OperationCanceledException;

namespace TsubasaSharp.App.Avalonia.Platforms.Android;

/// <summary>
/// Production Android engine factory. It reads the active client profile and the process-local password
/// provider, derives the relay PSK in memory, and prepares protected relay and direct-socket paths. The
/// service calls it only after VpnService consent has been verified and before the platform TUN exists.
/// </summary>
public sealed class TsubasaVpnAndroidEngineFactory : ITsubasaVpnEngineFactory
{
    /// <inheritdoc />
    public async Task<ITsubasaVpnEngine?> CreateAsync(TsubasaVpnEngineContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        TsubasaVpnOptions options = context.Options;
        options.Validate();

        ClientProfileActiveState active;
        try
        {
            var catalog = new ClientProfileCatalog(AppPaths.ProfilesDirectory);
            active = await catalog.GetActiveAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            throw new TsubasaVpnConfigurationException("The active client profile could not be read.");
        }

        if (active.Status == ClientProfileActiveStatus.None)
            return null;
        if (!active.IsActive || active.Profile is not { } profile)
            throw new TsubasaVpnConfigurationException("The active client profile is missing or invalid.");
        try
        {
            profile.Validate();
        }
        catch (ClientProfileValidationException ex)
        {
            throw new TsubasaVpnConfigurationException("The active client profile is invalid (" + ex.Field + ").");
        }
        if (profile.Carrier == CarrierSelectionMode.FakeTcp)
            throw new TsubasaVpnConfigurationException("The Android VPN engine does not support the fake-TCP carrier; use udp or auto.");

        string? password = TsubasaVpnAndroidHost.ResolvePassword(active.Id, profile);
        if (string.IsNullOrEmpty(password))
            throw new TsubasaVpnConfigurationException("No password is available for the active client profile.");

        IPAddress relayAddress = await ResolveRelayAddressAsync(profile, cancellationToken).ConfigureAwait(false);
        var engine = new TsubasaVpnAndroidEngine(context);
        try
        {
            engine.Prepare(options, profile, password, relayAddress);
            return engine;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            engine.Dispose();
            throw;
        }
        catch
        {
            engine.Dispose();
            throw;
        }
    }

    private static async Task<IPAddress> ResolveRelayAddressAsync(ClientProfile profile, CancellationToken cancellationToken)
    {
        // Resolution happens before the TUN is established, so the bootstrap query cannot be captured
        // by our own VPN. After Running, relay traffic uses protected sockets and never uses this path.
        if (IPAddress.TryParse(profile.ServerHost, out IPAddress? literal))
        {
            IPAddress normalized = literal.IsIPv4MappedToIPv6 ? literal.MapToIPv4() : literal;
            if (normalized.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6) ||
                (normalized.AddressFamily == AddressFamily.InterNetworkV6 && normalized.ScopeId != 0))
                throw new TsubasaVpnConfigurationException("The relay server must use an IPv4 or IPv6 address.");
            return normalized;
        }

        IPAddress[] addresses;
        try
        {
            addresses = await System.Net.Dns.GetHostAddressesAsync(profile.ServerHost, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException or IOException)
        {
            throw new TsubasaVpnConfigurationException("The relay server address could not be resolved.");
        }
        IPAddress? ipv6 = null;
        foreach (IPAddress raw in addresses)
        {
            IPAddress address = raw.IsIPv4MappedToIPv6 ? raw.MapToIPv4() : raw;
            if (address.AddressFamily == AddressFamily.InterNetwork)
                return address;
            if (ipv6 is null && address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId == 0)
                ipv6 = address;
        }
        if (ipv6 is not null)
            return ipv6;
        throw new TsubasaVpnConfigurationException("The relay server must resolve to an IPv4 or IPv6 address.");
    }
}

internal sealed class TsubasaVpnAndroidEngine : ITsubasaVpnEngine
{
    private readonly TsubasaVpnEngineContext _context;
    private byte[]? _psk;
    private ObfsCodec? _obfs;
    private RuleEngine? _ruleEngine;
    private DnsResolver? _resolver;
    private TsubasaVpnAndroidSocketProtector? _protector;
    private TsubasaVpnRelayUdpShim? _tcpShim;
    private TsubasaVpnRelayUdpShim? _udpShim;
    private RelayProxyTcpConnector? _proxyTcp;
    private RelayProxyUdpTransport? _proxyUdp;
    private TsubasaVpnAndroidTunDevice? _device;
    private TunDataPlane? _plane;
    private bool _ipv6Enabled;
    private int _ready;
    private int _attached;
    private int _disposed;

    public TsubasaVpnAndroidEngine(TsubasaVpnEngineContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    public bool IsReady => Volatile.Read(ref _ready) == 1 && Volatile.Read(ref _disposed) == 0;

    /// <summary>Builds the protected transports and tunnels without touching the platform TUN yet.</summary>
    public void Prepare(TsubasaVpnOptions options, ClientProfile profile, string password, IPAddress relayAddress)
    {
        byte[] psk = PasswordKeyDerivation.DerivePsk(password);
        _psk = psk;

        ObfsPrefixStyle? obfsStyle = profile.ObfsPrefix switch
        {
            TsubasaSharp.Client.Core.ObfsPrefix.Tls => ObfsPrefixStyle.TlsRecord,
            TsubasaSharp.Client.Core.ObfsPrefix.Random => ObfsPrefixStyle.Random,
            _ => null,
        };
        ObfsCodec? obfs = obfsStyle is { } style ? new ObfsCodec(psk, style) : null;
        _obfs = obfs;

        // Compile and guard once. The same RuleEngine drives the flow router (RuleEngine option)
        // and the DNS policy below; TunDataPlane wraps our single resolver in ResolverDnsInterceptor.
        TsubasaVpnRoutingPlan routing = TsubasaVpnRoutingRules.Compile(options.RoutingRules);
        if (options.EnableIpv6)
            TsubasaVpnRoutingRules.ValidateRealAddressFlows(routing);
        RuleEngine ruleEngine = routing.Engine;
        DnsPolicyBridgeResult bridge = routing.Bridge;
        _ruleEngine = ruleEngine;
        _ipv6Enabled = options.EnableIpv6;

        var protector = new TsubasaVpnAndroidSocketProtector(_context);
        _protector = protector;
        var directTransports = new List<IDnsTransport>(options.DnsServers.Count);
        foreach (IPAddress dns in options.DnsServers)
        {
            var dnsOptions = new UdpDnsTransportOptions
            {
                Server = new IPEndPoint(dns, 53),
                Tier = DnsTransportTier.Direct,
                Name = "android-direct-" + dns,
            };
            directTransports.Add(new UdpDnsTransport(dnsOptions,
                () => new TsubasaVpnProtectedDnsDatagramSocket(protector, dns.AddressFamily)));
        }

        var relayEndPoint = new IPEndPoint(relayAddress, profile.ServerPort);
        RelayStreamClientOptions relayOptions = TsubasaVpnAndroidRelayOptions.Create(profile);
        TsubasaVpnRelayUdpShim tcpShim = TsubasaVpnRelayUdpShim.Create(relayEndPoint, _context.ProtectSocket);
        _tcpShim = tcpShim;
        TsubasaVpnRelayUdpShim udpShim = TsubasaVpnRelayUdpShim.Create(relayEndPoint, _context.ProtectSocket);
        _udpShim = udpShim;

        // Both relay clients reach only their loopback shim. The shims' upstream sockets are the
        // protected carriers, so no relay client creates an unprotected off-device UDP socket.
        RelayProxyTcpConnector proxyTcp = RelayProxyTcpConnector.FromRelayClient(ct =>
            RelayStreamClient.ConnectAsync(tcpShim.LocalEndPoint, psk, obfs, options: relayOptions, ct));
        _proxyTcp = proxyTcp;
        _proxyUdp = RelayProxyUdpTransport.FromRelayClient(ct =>
            RelayStreamClient.ConnectAsync(udpShim.LocalEndPoint, psk, obfs, options: relayOptions, ct));

        // IPv6 mode resolves real A and AAAA answers. Proxy-policy DNS must therefore use the relay
        // tier instead of fake-IP or direct DNS: each configured resolver is reached over a
        // RelayProxyTcpConnector stream, so the resolver shares the protected proxy path with flows.
        var proxyDnsTransports = new List<IDnsTransport>();
        if (options.EnableIpv6)
        {
            foreach (IPAddress dns in options.DnsServers)
            {
                var dnsEndPoint = new IPEndPoint(dns, 53);
                proxyDnsTransports.Add(new TcpDnsTransport(new TcpDnsTransportOptions
                {
                    Server = dnsEndPoint,
                    Tier = DnsTransportTier.Proxy,
                    Name = "android-relay-dns-" + dns,
                }, (endpoint, cancellationToken) => proxyTcp.OpenTcpAsync(endpoint.Address.ToString(), endpoint.Port, cancellationToken)));
            }
        }
        _resolver = new DnsResolver(new DnsResolverOptions
        {
            FakeIpEnabled = !options.EnableIpv6,
            Ipv6Enabled = options.EnableIpv6,
            DefaultPolicyAction = bridge.DefaultAction,
            PolicyRules = bridge.Rules,
            DirectTransports = directTransports,
            ProxyTransports = proxyDnsTransports,
        });
    }

    public async Task AttachAsync(TsubasaVpnTunnel tunnel, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tunnel);
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.Exchange(ref _attached, 1) != 0)
            throw new InvalidOperationException("The Android VPN engine can be attached only once.");

        RuleEngine ruleEngine = _ruleEngine ?? throw new InvalidOperationException("The engine is not prepared.");
        DnsResolver resolver = _resolver ?? throw new InvalidOperationException("The engine is not prepared.");
        TsubasaVpnAndroidSocketProtector protector = _protector ?? throw new InvalidOperationException("The engine is not prepared.");
        RelayProxyTcpConnector proxyTcp = _proxyTcp ?? throw new InvalidOperationException("The engine is not prepared.");
        RelayProxyUdpTransport proxyUdp = _proxyUdp ?? throw new InvalidOperationException("The engine is not prepared.");
        TsubasaVpnRelayUdpShim tcpShim = _tcpShim ?? throw new InvalidOperationException("The engine is not prepared.");
        TsubasaVpnRelayUdpShim udpShim = _udpShim ?? throw new InvalidOperationException("The engine is not prepared.");

        ParcelFileDescriptor? readDescriptor = null;
        ParcelFileDescriptor? writeDescriptor = null;
        try
        {
            // The service owns the original descriptor. The device gets private duplicates so the
            // service can close its own descriptor without invalidating an in-flight poll.
            readDescriptor = tunnel.Descriptor.Dup() ?? throw new IOException("Android could not duplicate the TUN read descriptor.");
            writeDescriptor = tunnel.Descriptor.Dup() ?? throw new IOException("Android could not duplicate the TUN write descriptor.");
            TsubasaVpnAndroidTunDevice device = TsubasaVpnAndroidTunDevice.Create(readDescriptor, writeDescriptor);
            readDescriptor = null;
            writeDescriptor = null;
            _device = device;

            var planeOptions = new TunDataPlaneOptions
            {
                Device = device,
                RuleEngine = ruleEngine,
                DnsResolver = resolver,
                SocketProtector = protector,
                ProxyTcpConnector = proxyTcp,
                ProxyUdpTransport = proxyUdp,
                EnableDirectTcp = true,
                EnableDirectUdpTransport = true,
                PipelineOptions = new TunPipelineOptions
                {
                    AllowIpv6 = _ipv6Enabled,
                    InterceptDns = true,
                },
            };

            TunDataPlane plane;
            try
            {
                plane = new TunDataPlane(planeOptions);
            }
            catch
            {
                // TunDataPlane disposes the device and both proxy connectors on constructor failure.
                _device = null;
                _proxyTcp = null;
                _proxyUdp = null;
                throw;
            }

            // Ownership moved into the running data plane; DisposeAsync releases them in order.
            _device = null;
            _proxyTcp = null;
            _proxyUdp = null;
            _plane = plane;
            await plane.StartAsync(cancellationToken).ConfigureAwait(false);
            if (plane.Completion.IsCompleted)
                throw new IOException("The Android TUN data plane stopped during startup.");
            if (tcpShim.Completion.IsCompleted || udpShim.Completion.IsCompleted)
                throw new IOException("A protected Android relay bridge stopped during startup.");

            Volatile.Write(ref _ready, 1);
            _ = ObserveCompletionAsync(plane.Completion);
            _ = ObserveCompletionAsync(tcpShim.Completion);
            _ = ObserveCompletionAsync(udpShim.Completion);
        }
        catch
        {
            try
            {
                readDescriptor?.Close();
            }
            catch (Exception)
            {
            }
            try
            {
                writeDescriptor?.Close();
            }
            catch (Exception)
            {
            }
            TsubasaVpnAndroidTunDevice? partialDevice = Interlocked.Exchange(ref _device, null);
            if (partialDevice is not null)
            {
                try
                {
                    await partialDevice.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
            }
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        Volatile.Write(ref _ready, 0);
        try
        {
            // Run the asynchronous shutdown on a free thread so a UI-thread caller cannot deadlock
            // on a synchronization context captured by a cleanup continuation.
            Task.Run(DisposeCoreAsync).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
        }
    }

    private async Task DisposeCoreAsync()
    {
        TunDataPlane? plane = Interlocked.Exchange(ref _plane, null);
        if (plane is not null)
        {
            try
            {
                await plane.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
        TsubasaVpnAndroidTunDevice? device = Interlocked.Exchange(ref _device, null);
        if (device is not null)
        {
            try
            {
                await device.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
        RelayProxyTcpConnector? proxyTcp = Interlocked.Exchange(ref _proxyTcp, null);
        if (proxyTcp is not null)
        {
            try
            {
                await proxyTcp.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
        RelayProxyUdpTransport? proxyUdp = Interlocked.Exchange(ref _proxyUdp, null);
        if (proxyUdp is not null)
        {
            try
            {
                await proxyUdp.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
        TsubasaVpnRelayUdpShim? tcpShim = Interlocked.Exchange(ref _tcpShim, null);
        if (tcpShim is not null)
        {
            try
            {
                await tcpShim.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
        TsubasaVpnRelayUdpShim? udpShim = Interlocked.Exchange(ref _udpShim, null);
        if (udpShim is not null)
        {
            try
            {
                await udpShim.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
        ObfsCodec? obfs = Interlocked.Exchange(ref _obfs, null);
        if (obfs is not null)
        {
            try
            {
                obfs.Dispose();
            }
            catch (Exception)
            {
            }
        }
        byte[]? psk = Interlocked.Exchange(ref _psk, null);
        if (psk is not null)
            CryptographicOperations.ZeroMemory(psk);
    }

    private async Task ObserveCompletionAsync(Task completion)
    {
        try
        {
            await completion.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
        if (Volatile.Read(ref _disposed) == 0)
            _context.ReportFault();
    }
}
