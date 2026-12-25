using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Channels;
using TsubasaSharp.Client.Net;
using TsubasaSharp.Dns;
using TsubasaSharp.Rules;
using TsubasaSharp.Tun;
using TsubasaSharp.Tun.Runtime;
using Xunit;
using DnsResolver = TsubasaSharp.Dns.DnsResolver;
using DnsResolverOptions = TsubasaSharp.Dns.DnsResolverOptions;

namespace TsubasaSharp.TunnelHost.Tests;

public sealed class EncryptedDnsHostTests
{
    private static readonly IPAddress DnsServer = IPAddress.Parse("192.0.2.53");
    private static readonly IPAddress DohBootstrap = IPAddress.Parse("192.0.2.253");
    private static readonly IPAddress DotBootstrap = IPAddress.Parse("198.51.100.253");
    private static readonly IPAddress AnswerAddress = IPAddress.Parse("192.0.2.123");

    private sealed class TrackingTransport : IDnsTransport, IDisposable
    {
        private readonly object _gate = new();
        private readonly Func<DnsMessage, DnsMessage>? _handler;
        private readonly bool _throwOnDispose;
        private readonly List<DnsMessage> _queries = new();
        private int _disposeCount;

        public TrackingTransport(string name, DnsTransportTier tier, Func<DnsMessage, DnsMessage>? handler = null, bool throwOnDispose = false)
        {
            Name = name;
            Tier = tier;
            _handler = handler;
            _throwOnDispose = throwOnDispose;
        }

        public string Name { get; }
        public DnsTransportTier Tier { get; }
        public DnsTransportProtocol Protocol => DnsTransportProtocol.DnsOverHttp;
        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public DnsMessage[] Queries { get { lock (_gate) return _queries.ToArray(); } }

        public ValueTask<DnsMessage> SendAsync(DnsMessage query, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
                _queries.Add(query);
            if (_handler is null)
                return ValueTask.FromException<DnsMessage>(new DnsTransportException(DnsTransportError.ConnectionFailed, "test transport has no handler"));
            return ValueTask.FromResult(_handler(query));
        }

        public void Dispose()
        {
            if (Interlocked.Increment(ref _disposeCount) == 1 && _throwOnDispose)
                throw new IOException("test transport dispose failed");
        }
    }

    private sealed class StubInterceptor : IDnsInterceptor
    {
        public ValueTask<ReadOnlyMemory<byte>?> InterceptAsync(DnsInterceptRequest request, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
    }

    private sealed class ChannelTunDevice : ITunDevice
    {
        private readonly Channel<byte[]?> _reads = Channel.CreateUnbounded<byte[]?>();
        private readonly Channel<byte[]> _writes = Channel.CreateUnbounded<byte[]>();
        private int _disposed;

        public int DisposeCount => Volatile.Read(ref _disposed);
        public void Enqueue(byte[] packet) => _reads.Writer.TryWrite(packet);

        public async ValueTask<int> ReadPacketAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            byte[]? packet = await _reads.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (packet is null) return 0;
            if (packet.Length > buffer.Length) return -1;
            packet.CopyTo(buffer.Span[..packet.Length]);
            return packet.Length;
        }

        public ValueTask WritePacketAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default)
        {
            _writes.Writer.TryWrite(packet.ToArray());
            return ValueTask.CompletedTask;
        }

        public async Task<byte[]> ReadWrittenAsync(int timeoutMs = 5000)
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            return await _writes.Reader.ReadAsync(cts.Token).ConfigureAwait(false);
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Increment(ref _disposed) == 1)
            {
                _reads.Writer.TryWrite(null);
                _reads.Writer.TryComplete();
                _writes.Writer.TryComplete();
            }
            return ValueTask.CompletedTask;
        }
    }

    private static DnsNameserverConfig Doh(IPAddress? bootstrap = null) => new()
    {
        Protocol = DnsTransportProtocol.DnsOverHttp,
        Endpoint = new Uri("https://dns.example.test/dns-query"),
        BootstrapAddress = bootstrap ?? DohBootstrap,
    };

    private static DnsNameserverConfig Dot(IPAddress? bootstrap = null) => new()
    {
        Protocol = DnsTransportProtocol.DnsOverTls,
        Host = "dot.example.test",
        BootstrapAddress = bootstrap ?? DotBootstrap,
    };

    private static TunnelHostOptions CreateOptions(
        FakeTunnelPlatform platform,
        string journalPath,
        DnsTransportStackConfig? dnsConfig,
        Func<TunDeviceOptions, ITunDevice>? deviceFactory = null,
        string ruleText = "RULE MATCH,REJECT",
        Func<DnsTransportStackConfig, DnsTransportStack>? stackFactory = null,
        IReadOnlyList<IPAddress>? systemDnsServers = null,
        DnsPolicyAction dnsPolicyDefaultAction = DnsPolicyAction.Proxy,
        bool enableFakeIp = true,
        bool platformSocketProtection = true,
        DnsResolver? dnsResolver = null,
        IDnsInterceptor? dnsInterceptor = null)
    {
        return new TunnelHostOptions
        {
            InterfaceName = "tsubasa0",
            TunnelAddress = IPAddress.Parse("10.111.222.1"),
            PrefixLength = 30,
            Mtu = 1400,
            DnsServers = [DnsServer],
            RelayBypassAddresses = [TestOptions.RelayAddress],
            SystemDnsServers = systemDnsServers,
            RuleText = ruleText,
            Platform = platform,
            DeviceFactory = deviceFactory ?? (static _ => new FakeTunDevice()),
            JournalPath = journalPath,
            EnablePlatformSocketProtection = platformSocketProtection,
            DnsTransportConfig = dnsConfig,
            DnsTransportStackFactory = stackFactory,
            DnsPolicyDefaultAction = dnsPolicyDefaultAction,
            EnableFakeIp = enableFakeIp,
            DnsResolver = dnsResolver,
            DnsInterceptor = dnsInterceptor,
        };
    }

    [Fact]
    public void Host_validation_adds_encrypted_dns_bootstraps_to_bypass_without_changing_the_os_sink()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        var sink = IPAddress.Parse("10.111.222.2");
        DnsTransportStackConfig config = new() { Direct = [Doh()], Proxy = [Dot()] };
        TunnelHostOptions options = CreateOptions(platform, folder.JournalPath, config, systemDnsServers: [sink]);

        options.Validate();
        TunnelPlatformRequest request = options.CreatePlatformRequest();

        Assert.Equal([sink], request.DnsServers);
        string[] bypass = request.BypassAddresses.Select(static address => address.ToString()).ToArray();
        Assert.Contains(DnsServer.ToString(), bypass);
        Assert.Contains(DohBootstrap.ToString(), bypass);
        Assert.Contains(DotBootstrap.ToString(), bypass);
        Assert.Contains(TestOptions.RelayAddress.ToString(), bypass);
        Assert.DoesNotContain(sink.ToString(), bypass);
        Assert.Equal([DnsServer], options.DnsServers);
    }

    [Fact]
    public void Host_validation_rejects_unresolvable_or_unsafe_encrypted_dns_configuration()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        TunnelHostOptions Valid(DnsTransportStackConfig config) => CreateOptions(platform, folder.JournalPath, config);

        // Hostname-only DoH/DoT has no known safe dial address before the TUN exists.
        DnsNameserverConfig noBootstrap = Doh() with { BootstrapAddress = null };
        ArgumentException missing = Assert.Throws<ArgumentException>(() => Valid(new DnsTransportStackConfig { Direct = [noBootstrap] }).Validate());
        Assert.Equal("DnsTransportConfig", missing.ParamName);
        Assert.Contains("no known IPv4 dial address", missing.Message);
        Assert.Contains("BootstrapAddress", missing.Message);
        DnsNameserverConfig dotNoBootstrap = Dot() with { BootstrapAddress = null };
        ArgumentException missingDot = Assert.Throws<ArgumentException>(() => Valid(new DnsTransportStackConfig { Direct = [dotNoBootstrap] }).Validate());
        Assert.Equal("DnsTransportConfig", missingDot.ParamName);

        ArgumentException empty = Assert.Throws<ArgumentException>(() => Valid(new DnsTransportStackConfig()).Validate());
        Assert.Contains("Direct must contain at least one nameserver", empty.Message);

        DnsNameserverConfig badTls = Doh() with { Tls = new DnsTlsOptions { TrustedRoots = new X509Certificate2Collection() } };
        ArgumentException tls = Assert.Throws<ArgumentException>(() => Valid(new DnsTransportStackConfig { Direct = [badTls] }).Validate());
        Assert.Contains("DnsTransportConfig.Direct[0] is invalid", tls.Message);

        DnsNameserverConfig ipv6Bootstrap = Doh(IPAddress.Parse("2001:db8::53"));
        ArgumentException v6 = Assert.Throws<ArgumentException>(() => Valid(new DnsTransportStackConfig { Direct = [ipv6Bootstrap] }).Validate());
        Assert.Contains("requires EnableIpv6", v6.Message);

        DnsNameserverConfig tunnelBootstrap = Doh(IPAddress.Parse("10.111.222.1"));
        ArgumentException tunnel = Assert.Throws<ArgumentException>(() => Valid(new DnsTransportStackConfig { Direct = [tunnelBootstrap] }).Validate());
        Assert.Contains("must not equal the tunnel address", tunnel.Message);

        foreach (string unsafeDial in new[] { "0.0.0.0", "255.255.255.255", "224.0.0.251", "169.254.1.1", "0.1.2.3" })
        {
            DnsNameserverConfig unsafeBootstrap = Doh(IPAddress.Parse(unsafeDial));
            ArgumentException invalidDial = Assert.Throws<ArgumentException>(() => Valid(new DnsTransportStackConfig { Direct = [unsafeBootstrap] }).Validate());
            Assert.Equal("DnsTransportConfig", invalidDial.ParamName);
            Assert.Contains("usable IPv4 or IPv6 unicast", invalidDial.Message);
        }

        TunnelHostOptions withResolver = CreateOptions(
            platform, folder.JournalPath, new DnsTransportStackConfig { Direct = [Doh()] },
            dnsResolver: new DnsResolver(new DnsResolverOptions()));
        ArgumentException resolverConflict = Assert.Throws<ArgumentException>(() => withResolver.Validate());
        Assert.Equal("DnsTransportConfig", resolverConflict.ParamName);
        Assert.Contains("mutually exclusive", resolverConflict.Message);

        TunnelHostOptions withInterceptor = CreateOptions(
            platform, folder.JournalPath, new DnsTransportStackConfig { Direct = [Doh()] },
            dnsInterceptor: new StubInterceptor());
        ArgumentException interceptorConflict = Assert.Throws<ArgumentException>(() => withInterceptor.Validate());
        Assert.Equal("DnsTransportConfig", interceptorConflict.ParamName);
        Assert.Contains("mutually exclusive", interceptorConflict.Message);

        // Separate Direct and Proxy tiers are valid; loopback is a declared local test dial address and is simply not bypassed.
        Valid(new DnsTransportStackConfig { Direct = [Doh()], Proxy = [Dot()] }).Validate();
        TunnelHostOptions loopback = Valid(new DnsTransportStackConfig { Direct = [Doh(IPAddress.Loopback)] });
        loopback.Validate();
        TunnelPlatformRequest loopbackRequest = loopback.CreatePlatformRequest();
        Assert.DoesNotContain(loopbackRequest.BypassAddresses, address => IPAddress.IsLoopback(address));
    }

    private static (TunnelHostOptions Options, List<TrackingTransport> Created, Func<DnsTransportStackConfig, DnsTransportStack> Factory) CreateOwnedStack(
        FakeTunnelPlatform platform, string journalPath, bool throwOnDirectDispose = false, bool serverMismatch = false)
    {
        var created = new List<TrackingTransport>();
        var config = new DnsTransportStackConfig { Direct = [Doh()], Proxy = [Dot()] };
        DnsTransportStack Factory(DnsTransportStackConfig requested)
        {
            Assert.Same(config, requested);
            var direct = new TrackingTransport("direct-doh", serverMismatch ? DnsTransportTier.Proxy : DnsTransportTier.Direct, throwOnDispose: throwOnDirectDispose);
            var proxy = new TrackingTransport("proxy-dot", DnsTransportTier.Proxy);
            created.Add(direct);
            created.Add(proxy);
            return new DnsTransportStack(new IDnsTransport[] { direct }, new IDnsTransport[] { proxy });
        }
        return (CreateOptions(platform, journalPath, config, stackFactory: Factory), created, Factory);
    }

    [Fact]
    public async Task Host_owns_encrypted_dns_stack_and_disposes_it_once_on_stop_restart_and_final_dispose()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        (TunnelHostOptions options, List<TrackingTransport> created, _) = CreateOwnedStack(platform, folder.JournalPath);
        var firstHost = new TunnelHost(options);

        await firstHost.StartAsync();
        Assert.Equal(TunnelHostState.Running, firstHost.GetSnapshot().State);
        Assert.Equal(2, created.Count);
        Assert.All(created, transport => Assert.Equal(0, transport.DisposeCount));
        Assert.Contains(firstHost.GetLogs(), entry => entry.Code == "DnsTransportResolved" && entry.Level == TunnelHostLogLevel.Debug);

        await firstHost.StopAsync();
        Assert.Equal(TunnelHostState.Stopped, firstHost.GetSnapshot().State);
        Assert.All(created, transport => Assert.Equal(1, transport.DisposeCount));
        Assert.Equal(1, platform.RestoreCalls);
        await firstHost.DisposeAsync();
        Assert.All(created, transport => Assert.Equal(1, transport.DisposeCount));

        await using var secondHost = new TunnelHost(options);
        await secondHost.StartAsync();
        Assert.Equal(TunnelHostState.Running, secondHost.GetSnapshot().State);
        Assert.Equal(4, created.Count);
        Assert.All(created.GetRange(2, 2), transport => Assert.Equal(0, transport.DisposeCount));
        await secondHost.DisposeAsync();
        Assert.All(created, transport => Assert.Equal(1, transport.DisposeCount));
        Assert.Equal(2, platform.RestoreCalls);
        Assert.Equal(TunnelHostState.Stopped, secondHost.GetSnapshot().State);
        Assert.Equal(4, created.Count(transport => transport.DisposeCount == 1));
    }

    [Fact]
    public async Task Host_disposes_encrypted_dns_stack_once_when_apply_fails_or_restore_needs_retry()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        platform.ApplyFailuresRemaining = 1;
        (TunnelHostOptions options, List<TrackingTransport> created, _) = CreateOwnedStack(platform, folder.JournalPath);
        await using (var host = new TunnelHost(options))
        {
            TunnelHostException error = await Assert.ThrowsAsync<TunnelHostException>(() => host.StartAsync());
            Assert.Equal(TunnelHostErrorCode.PlatformApplyFailed, error.Code);
            Assert.Equal(TunnelHostState.Stopped, host.GetSnapshot().State);
            Assert.False(host.GetSnapshot().OsStateApplied);
            Assert.Equal(1, platform.ApplyCalls);
            Assert.Equal(1, platform.RestoreCalls);
            Assert.All(created, transport => Assert.Equal(1, transport.DisposeCount));
            Assert.False(File.Exists(folder.JournalPath));
        }
        Assert.All(created, transport => Assert.Equal(1, transport.DisposeCount));

        using var retryFolder = new TempFolder();
        var retryPlatform = new FakeTunnelPlatform(retryFolder.JournalPath);
        (TunnelHostOptions retryOptions, List<TrackingTransport> retryCreated, _) = CreateOwnedStack(retryPlatform, retryFolder.JournalPath);
        await using var retryHost = new TunnelHost(retryOptions);
        await retryHost.StartAsync();
        retryPlatform.RestoreFailuresRemaining = 1;
        TunnelHostException stopError = await Assert.ThrowsAsync<TunnelHostException>(() => retryHost.StopAsync());
        Assert.Equal(TunnelHostErrorCode.RestoreFailed, stopError.Code);
        Assert.Equal(TunnelHostState.Blocked, retryHost.GetSnapshot().State);
        Assert.True(retryHost.GetSnapshot().PendingRestore);
        Assert.All(retryCreated, transport => Assert.Equal(1, transport.DisposeCount));
        await retryHost.StopAsync();
        Assert.Equal(TunnelHostState.Stopped, retryHost.GetSnapshot().State);
        Assert.Equal(2, retryPlatform.RestoreCalls);
        Assert.All(retryCreated, transport => Assert.Equal(1, transport.DisposeCount));
        await retryHost.DisposeAsync();
        Assert.All(retryCreated, transport => Assert.Equal(1, transport.DisposeCount));
    }

    [Fact]
    public async Task Host_factory_or_resolver_failures_dispose_the_stack_and_never_mutate_os_state()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        var config = new DnsTransportStackConfig { Direct = [Doh()] };
        var factoryCalls = 0;
        TunnelHostOptions factoryOptions = CreateOptions(platform, folder.JournalPath, config, stackFactory: _ =>
        {
            factoryCalls++;
            throw new InvalidOperationException("raw factory detail 9191");
        });
        await using (var host = new TunnelHost(factoryOptions))
        {
            TunnelHostException error = await Assert.ThrowsAsync<TunnelHostException>(() => host.StartAsync());
            Assert.Equal(TunnelHostErrorCode.DnsTransportInitFailed, error.Code);
            Assert.Equal(1, factoryCalls);
            Assert.Equal(0, platform.ApplyCalls);
            Assert.Equal(0, platform.RestoreCalls);
            Assert.False(File.Exists(folder.JournalPath));
            Assert.Equal(TunnelHostState.Stopped, host.GetSnapshot().State);
            Assert.DoesNotContain(host.GetLogs(), entry => entry.Message.Contains("raw factory detail 9191", StringComparison.Ordinal));
        }

        using var resolverFolder = new TempFolder();
        var resolverPlatform = new FakeTunnelPlatform(resolverFolder.JournalPath);
        (TunnelHostOptions resolverOptions, List<TrackingTransport> created, _) = CreateOwnedStack(resolverPlatform, resolverFolder.JournalPath, serverMismatch: true);
        await using var resolverHost = new TunnelHost(resolverOptions);
        TunnelHostException resolverError = await Assert.ThrowsAsync<TunnelHostException>(() => resolverHost.StartAsync());
        Assert.Equal(TunnelHostErrorCode.DnsTransportInitFailed, resolverError.Code);
        Assert.Equal(0, resolverPlatform.ApplyCalls);
        Assert.Equal(0, resolverPlatform.RestoreCalls);
        Assert.False(File.Exists(resolverFolder.JournalPath));
        Assert.Equal(TunnelHostState.Stopped, resolverHost.GetSnapshot().State);
        Assert.All(created, transport => Assert.Equal(1, transport.DisposeCount));
        await resolverHost.DisposeAsync();
        Assert.All(created, transport => Assert.Equal(1, transport.DisposeCount));
    }

    [Fact]
    public async Task Host_still_restores_os_state_when_transport_dispose_throws_and_reports_no_raw_detail()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        (TunnelHostOptions options, List<TrackingTransport> created, _) = CreateOwnedStack(platform, folder.JournalPath, throwOnDirectDispose: true);
        await using var host = new TunnelHost(options);
        await host.StartAsync();

        await host.StopAsync();
        Assert.Equal(TunnelHostState.Stopped, host.GetSnapshot().State);
        Assert.Equal(1, platform.RestoreCalls);
        Assert.False(File.Exists(folder.JournalPath));
        Assert.All(created, transport => Assert.Equal(1, transport.DisposeCount));
        Assert.Contains(host.GetLogs(), entry => entry.Code == "DnsDisposeFailed" && entry.Level == TunnelHostLogLevel.Warning);
        Assert.DoesNotContain(host.GetLogs(), entry => entry.Message.Contains("test transport dispose failed", StringComparison.Ordinal));
        await host.DisposeAsync();
        Assert.All(created, transport => Assert.Equal(1, transport.DisposeCount));
    }

    [Fact]
    public async Task Encrypted_dns_transport_is_used_by_the_running_host_for_a_tun_dns_query_and_owned_until_stop()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        int protectionCalls = 0;
        platform.SupportsSocketProtection = true;
        platform.SocketProtectorFactory = (_, _) => new DelegateSocketProtector(socket =>
        {
            Assert.Equal(System.Net.Sockets.AddressFamily.InterNetwork, socket.AddressFamily);
            Interlocked.Increment(ref protectionCalls);
        });
        var device = new ChannelTunDevice();
        var direct = new TrackingTransport("host-direct-doh", DnsTransportTier.Direct, query =>
        {
            return DnsMessage.CreateResponse(query, DnsRCode.NoError,
                [DnsResourceRecord.A(query.Questions[0].Name, 60, AnswerAddress)]);
        });
        var proxy = new TrackingTransport("host-proxy-dot", DnsTransportTier.Proxy);
        var config = new DnsTransportStackConfig { Direct = [Doh()] };
        TunnelHostOptions options = CreateOptions(
            platform, folder.JournalPath, config,
            deviceFactory: _ => device,
            ruleText: "RULE MATCH,DIRECT",
            stackFactory: _ => new DnsTransportStack(new IDnsTransport[] { direct }, new IDnsTransport[] { proxy }),
            dnsPolicyDefaultAction: DnsPolicyAction.Direct,
            enableFakeIp: false);
        await using var host = new TunnelHost(options);
        await host.StartAsync();
        Assert.Equal(TunnelHostState.Running, host.GetSnapshot().State);
        Assert.True(host.GetSnapshot().SocketProtectionActive);

        const string name = "direct.example.test";
        byte[] query = DnsCodec.Serialize(DnsMessage.CreateQuery(name, DnsType.A, id: 0x4321));
        byte[] packet = IpPacketWriter.BuildUdp(
            IpVersion.IPv4, IpAddress.Parse("10.111.222.2"), 53000, IpAddress.Parse("192.0.2.53"), 53, query);
        device.Enqueue(packet);

        DnsMessage answer = null!;
        long deadline = Environment.TickCount64 + 5000;
        while (Environment.TickCount64 < deadline)
        {
            byte[] written = await device.ReadWrittenAsync((int)Math.Max(1, deadline - Environment.TickCount64));
            Assert.True(IpPacketCodec.TryParse(written, out ParsedIpPacket ip, out _));
            if (ip.Protocol != IpProtocol.Udp) continue;
            Assert.True(UdpCodec.TryParse(written, ip, out ParsedUdpDatagram udp, out _));
            if (udp.SourcePort != 53 || udp.DestinationPort != 53000) continue;
            answer = DnsCodec.Parse(udp.GetPayload(written).ToArray());
            break;
        }
        Assert.NotNull(answer);
        Assert.True(answer.IsResponse);
        Assert.Equal(0x4321, answer.Id);
        Assert.Equal(DnsRCode.NoError, answer.RCode);
        Assert.Equal(AnswerAddress, Assert.Single(answer.GetAddresses(DnsType.A)));
        DnsMessage seen = Assert.Single(direct.Queries);
        Assert.Equal(name, seen.Questions[0].Name.TrimEnd('.'), ignoreCase: true);
        Assert.Empty(proxy.Queries);
        Assert.Equal(0, protectionCalls);
        Assert.Equal(0, direct.DisposeCount);
        Assert.Equal(0, proxy.DisposeCount);
        Assert.Equal(1, platform.CaptureCalls);
        Assert.Equal(1, platform.ApplyCalls);

        await host.StopAsync();
        Assert.Equal(TunnelHostState.Stopped, host.GetSnapshot().State);
        Assert.Equal(1, direct.DisposeCount);
        Assert.Equal(1, proxy.DisposeCount);
        Assert.Equal(1, device.DisposeCount);
        Assert.Equal(1, platform.RestoreCalls);
        Assert.False(host.GetSnapshot().SocketProtectionActive);
        await host.DisposeAsync();
        Assert.Equal(1, direct.DisposeCount);
        Assert.Equal(1, proxy.DisposeCount);
        Assert.Equal(1, device.DisposeCount);
    }
}
