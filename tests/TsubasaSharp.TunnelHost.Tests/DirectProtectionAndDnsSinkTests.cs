using System.Net;
using TsubasaSharp.Client.Net;
using TsubasaSharp.Dns;
using TsubasaSharp.Rules;
using TsubasaSharp.Tun;
using TsubasaSharp.Tun.Runtime;
using Xunit;

namespace TsubasaSharp.TunnelHost.Tests;

public sealed class DirectProtectionAndDnsSinkTests
{
    private const string DirectRules = "RULE MATCH,DIRECT";

    private sealed class StubDirectTcpConnector : IDirectTcpConnector
    {
        public ValueTask<Stream> ConnectAsync(IPEndPoint destination, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class StubDatagramTransport : IDatagramTransport
    {
        public ValueTask SendAsync(int localPort, DatagramEndpoint remote, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask<UpstreamDatagram?> ReceiveAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<UpstreamDatagram?>(null);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static TunnelHostOptions CreateOptions(
        FakeTunnelPlatform platform,
        string journalPath,
        Func<TunDeviceOptions, ITunDevice>? deviceFactory = null,
        string ruleText = DirectRules,
        bool enablePlatformSocketProtection = true,
        ISocketProtector? socketProtector = null,
        RoutingMode routingMode = RoutingMode.Rule,
        IReadOnlyList<IPAddress>? systemDnsServers = null,
        bool enableDirectTcp = true,
        bool enableDirectUdpTransport = true,
        IDirectTcpConnector? directTcpConnector = null,
        IDatagramTransport? directUdpTransport = null,
        DnsPolicyAction dnsPolicyDefaultAction = DnsPolicyAction.Proxy)
    {
        return new TunnelHostOptions
        {
            InterfaceName = "tsubasa0",
            TunnelAddress = IPAddress.Parse("10.111.222.1"),
            PrefixLength = 30,
            Mtu = 1400,
            DnsServers = [TestOptions.DnsPrimary],
            RelayBypassAddresses = [TestOptions.RelayAddress],
            SystemDnsServers = systemDnsServers,
            RuleText = ruleText,
            RoutingMode = routingMode,
            Platform = platform,
            DeviceFactory = deviceFactory ?? (static _ => new FakeTunDevice()),
            JournalPath = journalPath,
            SocketProtector = socketProtector,
            EnablePlatformSocketProtection = enablePlatformSocketProtection,
            EnableDirectTcp = enableDirectTcp,
            EnableDirectUdpTransport = enableDirectUdpTransport,
            DirectTcpConnector = directTcpConnector,
            DirectUdpTransport = directUdpTransport,
            DnsPolicyDefaultAction = dnsPolicyDefaultAction,
        };
    }

    private static string[] AddressStrings(IEnumerable<IPAddress> addresses) =>
        addresses.Select(static address => address.ToString()).ToArray();

    [Fact]
    public void System_dns_servers_are_written_to_the_os_without_entering_bypass()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        TunnelHostOptions options = CreateOptions(
            platform, folder.JournalPath,
            ruleText: TestOptions.RejectAllRules,
            systemDnsServers: [IPAddress.Parse("10.111.222.2")]);

        options.Validate();
        TunnelPlatformRequest request = options.CreatePlatformRequest();

        Assert.Equal(new[] { "10.111.222.2" }, AddressStrings(request.DnsServers));
        Assert.Equal(new[] { "192.0.2.53", "203.0.113.10" }, AddressStrings(request.BypassAddresses));
        Assert.Equal(new[] { "192.0.2.53" }, AddressStrings(options.DnsServers));

        TunnelHostOptions legacy = CreateOptions(platform, folder.JournalPath, ruleText: TestOptions.RejectAllRules);
        Assert.Null(legacy.SystemDnsServers);
        Assert.Equal(new[] { "192.0.2.53" }, AddressStrings(legacy.CreatePlatformRequest().DnsServers));
    }

    [Fact]
    public void System_dns_servers_must_be_usable_hosts_inside_the_tunnel_subnet()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        IPAddress[] invalid =
        [
            IPAddress.Parse("10.111.222.1"),
            IPAddress.Parse("192.0.2.53"),
            IPAddress.Parse("203.0.113.10"),
            IPAddress.Parse("10.111.223.2"),
            IPAddress.Parse("10.111.222.0"),
            IPAddress.Parse("10.111.222.3"),
            IPAddress.Parse("2001:db8::53"),
            IPAddress.Parse("224.0.0.251"),
            IPAddress.Parse("10.111.222.2"),
        ];
        foreach (IPAddress server in invalid)
        {
            TunnelHostOptions options = CreateOptions(
                platform, folder.JournalPath,
                ruleText: TestOptions.RejectAllRules,
                systemDnsServers: [server, IPAddress.Parse("10.111.222.2")]);
            Assert.Throws<ArgumentException>("SystemDnsServers", options.Validate);
        }

        TunnelHostOptions empty = CreateOptions(
            platform, folder.JournalPath,
            ruleText: TestOptions.RejectAllRules,
            systemDnsServers: []);
        Assert.Throws<ArgumentException>("SystemDnsServers", empty.Validate);

        TunnelHostOptions duplicate = CreateOptions(
            platform, folder.JournalPath,
            ruleText: TestOptions.RejectAllRules,
            systemDnsServers: [IPAddress.Parse("10.111.222.2"), IPAddress.Parse("10.111.222.2")]);
        Assert.Throws<ArgumentException>("SystemDnsServers", duplicate.Validate);
    }

    [Fact]
    public void Tunnel_peer_address_is_derived_only_for_usable_ipv4_and_ipv6_prefixes()
    {
        IPAddress tunnel = IPAddress.Parse("10.111.222.1");
        Assert.Equal("10.111.222.2", TunnelHostOptions.GetTunnelPeerAddress(tunnel, 30)!.ToString());
        Assert.Equal("10.111.222.1", TunnelHostOptions.GetTunnelPeerAddress(IPAddress.Parse("10.111.222.2"), 30)!.ToString());
        Assert.Equal("10.111.222.2", TunnelHostOptions.GetTunnelPeerAddress(tunnel, 24)!.ToString());
        Assert.Equal("10.111.223.201", TunnelHostOptions.GetTunnelPeerAddress(IPAddress.Parse("10.111.223.200"), 24)!.ToString());
        Assert.Null(TunnelHostOptions.GetTunnelPeerAddress(IPAddress.Parse("10.111.222.0"), 24));
        Assert.Null(TunnelHostOptions.GetTunnelPeerAddress(IPAddress.Parse("10.111.222.255"), 24));
        Assert.Null(TunnelHostOptions.GetTunnelPeerAddress(IPAddress.Parse("0.0.0.0"), 24));
        Assert.Throws<ArgumentNullException>(() => TunnelHostOptions.GetTunnelPeerAddress(null!, 24));
        Assert.Equal("::2", TunnelHostOptions.GetTunnelPeerAddress(IPAddress.IPv6Loopback, 24)!.ToString());
        Assert.Equal("fd00:111:222::2", TunnelHostOptions.GetTunnelPeerAddress(IPAddress.Parse("fd00:111:222::1"), 126)!.ToString());
        Assert.Equal("fd00:111:222::3", TunnelHostOptions.GetTunnelPeerAddress(IPAddress.Parse("fd00:111:222::2"), 126)!.ToString());
        Assert.Equal("fd00:111:222::2", TunnelHostOptions.GetTunnelPeerAddress(IPAddress.Parse("fd00:111:222::3"), 126)!.ToString());
        Assert.Null(TunnelHostOptions.GetTunnelPeerAddress(IPAddress.Parse("fd00:111:222::"), 64));
        Assert.Null(TunnelHostOptions.GetTunnelPeerAddress(IPAddress.IPv6Any, 64));
        Assert.Throws<ArgumentOutOfRangeException>(() => TunnelHostOptions.GetTunnelPeerAddress(IPAddress.Parse("fd00::1"), 128));
        Assert.Throws<ArgumentOutOfRangeException>(() => TunnelHostOptions.GetTunnelPeerAddress(IPAddress.Parse("fd00::1"), 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => TunnelHostOptions.GetTunnelPeerAddress(tunnel, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => TunnelHostOptions.GetTunnelPeerAddress(tunnel, 31));
    }

    [Fact]
    public async Task Host_accepts_direct_rules_only_after_building_the_platform_protector_from_captured_state()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath) { SupportsSocketProtection = true };
        var device = new FakeTunDevice();
        var protector = new DelegateSocketProtector(static _ => { });
        TunnelPlatformSnapshot? snapshotAtFactory = null;
        TunnelPlatformRequest? requestAtFactory = null;
        int factoryCalls = 0;
        platform.SocketProtectorFactory = (snapshot, request) =>
        {
            factoryCalls++;
            snapshotAtFactory = snapshot;
            requestAtFactory = request;
            Assert.Equal(1, platform.CaptureCalls);
            Assert.Equal(0, platform.ApplyCalls);
            return protector;
        };
        TunnelHostOptions options = CreateOptions(platform, folder.JournalPath, _ => device);
        await using var host = new TunnelHost(options);

        await host.StartAsync();
        TunnelHostSnapshot running = host.GetSnapshot();

        Assert.Equal(TunnelHostState.Running, running.State);
        Assert.True(running.SocketProtectionActive);
        Assert.True(running.OsStateApplied);
        Assert.True(running.JournalPresent);
        Assert.Equal(1, factoryCalls);
        Assert.Equal(1, platform.CreateSocketProtectorCalls);
        Assert.Equal(1, platform.ApplyCalls);
        Assert.True(platform.JournalExistedAtApply);
        Assert.NotNull(snapshotAtFactory);
        Assert.Equal("captured-original", snapshotAtFactory!.OriginalState.GetProperty("marker").GetString());
        Assert.Same(platform.LastCaptureRequest, requestAtFactory);
        Assert.Contains(host.GetLogs(), entry => entry.Code == "SocketProtectionResolved" && entry.Level == TunnelHostLogLevel.Debug);
        Assert.DoesNotContain(host.GetLogs(), entry => entry.Code == "SocketProtectionUnavailable");

        await host.StopAsync();
        TunnelHostSnapshot stopped = host.GetSnapshot();
        Assert.Equal(TunnelHostState.Stopped, stopped.State);
        Assert.False(stopped.SocketProtectionActive);
        Assert.False(stopped.OsStateApplied);
        Assert.Equal(1, platform.RestoreCalls);
        Assert.Equal(1, device.DisposeCount);
        Assert.False(File.Exists(folder.JournalPath));
    }

    [Fact]
    public async Task Explicit_socket_protector_is_used_without_invoking_the_platform_factory()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath) { SupportsSocketProtection = true };
        platform.SocketProtectorFactory = (_, _) => throw new InvalidOperationException("platform factory must not be called");
        var protector = new DelegateSocketProtector(static _ => { });
        TunnelHostOptions options = CreateOptions(
            platform, folder.JournalPath,
            enablePlatformSocketProtection: false,
            socketProtector: protector);
        await using var host = new TunnelHost(options);

        await host.StartAsync();
        Assert.True(host.GetSnapshot().SocketProtectionActive);
        Assert.Equal(0, platform.CreateSocketProtectorCalls);

        await host.StopAsync();
        Assert.False(host.GetSnapshot().SocketProtectionActive);
    }

    [Fact]
    public async Task Host_refuses_direct_rules_without_a_protector_before_journal_or_os_mutation()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath) { SupportsSocketProtection = true };
        var device = new FakeTunDevice();
        TunnelHostOptions options = CreateOptions(platform, folder.JournalPath, _ => device);
        await using var host = new TunnelHost(options);

        TunnelHostException error = await Assert.ThrowsAsync<TunnelHostException>(() => host.StartAsync());

        Assert.Equal(TunnelHostErrorCode.SocketProtectionUnavailable, error.Code);
        Assert.Contains("DIRECT traffic needs an active socket protector", error.Message);
        Assert.Contains("captured upstream state", error.Message);
        TunnelHostSnapshot snapshot = host.GetSnapshot();
        Assert.Equal(TunnelHostState.Stopped, snapshot.State);
        Assert.False(snapshot.OsStateApplied);
        Assert.False(snapshot.SocketProtectionActive);
        Assert.False(snapshot.JournalPresent);
        Assert.Equal(TunnelHostErrorCode.SocketProtectionUnavailable, snapshot.LastErrorCode);
        Assert.False(File.Exists(folder.JournalPath));
        Assert.Equal(1, platform.CaptureCalls);
        Assert.Equal(1, platform.CreateSocketProtectorCalls);
        Assert.Equal(0, platform.ApplyCalls);
        Assert.Equal(0, platform.RestoreCalls);
        Assert.Equal(1, device.DisposeCount);
        Assert.Contains(host.GetLogs(), entry => entry.Code == "SocketProtectionUnavailable" && entry.Level == TunnelHostLogLevel.Error);
    }

    [Fact]
    public async Task Host_refuses_routing_mode_direct_when_platform_cannot_produce_a_protector()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath) { SupportsSocketProtection = true };
        TunnelHostOptions options = CreateOptions(
            platform, folder.JournalPath,
            ruleText: TestOptions.RejectAllRules,
            routingMode: RoutingMode.Direct);
        await using var host = new TunnelHost(options);

        TunnelHostException error = await Assert.ThrowsAsync<TunnelHostException>(() => host.StartAsync());

        Assert.Equal(TunnelHostErrorCode.SocketProtectionUnavailable, error.Code);
        Assert.Equal(1, platform.CreateSocketProtectorCalls);
        Assert.Equal(0, platform.ApplyCalls);
        Assert.False(File.Exists(folder.JournalPath));
    }

    [Fact]
    public async Task Protector_factory_failure_is_a_typed_socket_protection_failure_and_raw_detail_is_not_logged()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath) { SupportsSocketProtection = true };
        platform.SocketProtectorFactory = (_, _) => throw new InvalidOperationException("raw-protector-detail-8241");
        var device = new FakeTunDevice();
        TunnelHostOptions options = CreateOptions(platform, folder.JournalPath, _ => device);
        await using var host = new TunnelHost(options);

        TunnelHostException error = await Assert.ThrowsAsync<TunnelHostException>(() => host.StartAsync());

        Assert.Equal(TunnelHostErrorCode.SocketProtectionUnavailable, error.Code);
        Assert.IsType<TunnelPlatformException>(error.InnerException);
        Assert.Contains("Socket protection could not be constructed", error.InnerException!.Message);
        Assert.Equal(1, platform.CreateSocketProtectorCalls);
        Assert.Equal(0, platform.ApplyCalls);
        Assert.Equal(0, platform.RestoreCalls);
        Assert.False(File.Exists(folder.JournalPath));
        Assert.False(host.GetSnapshot().SocketProtectionActive);
        Assert.Equal(1, device.DisposeCount);
        Assert.DoesNotContain(host.GetLogs(), entry => entry.Message.Contains("raw-protector-detail-8241", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Disabling_platform_protection_skips_the_factory_and_still_fails_closed_for_direct_rules()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath) { SupportsSocketProtection = true };
        platform.SocketProtectorFactory = (_, _) => new DelegateSocketProtector(static _ => { });
        TunnelHostOptions options = CreateOptions(
            platform, folder.JournalPath,
            enablePlatformSocketProtection: false);
        await using var host = new TunnelHost(options);

        TunnelHostException error = await Assert.ThrowsAsync<TunnelHostException>(() => host.StartAsync());

        Assert.Equal(TunnelHostErrorCode.SocketProtectionUnavailable, error.Code);
        Assert.Equal(0, platform.CreateSocketProtectorCalls);
        Assert.Equal(0, platform.ApplyCalls);
        Assert.False(File.Exists(folder.JournalPath));
    }

    [Fact]
    public async Task Host_without_direct_rules_runs_without_a_protector_but_logs_a_warning()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath) { SupportsSocketProtection = true };
        TunnelHostOptions options = CreateOptions(platform, folder.JournalPath, ruleText: TestOptions.RejectAllRules);
        await using var host = new TunnelHost(options);

        await host.StartAsync();
        TunnelHostSnapshot running = host.GetSnapshot();

        Assert.Equal(TunnelHostState.Running, running.State);
        Assert.False(running.SocketProtectionActive);
        Assert.Equal(1, platform.CreateSocketProtectorCalls);
        Assert.Equal(1, platform.ApplyCalls);
        Assert.Contains(host.GetLogs(), entry => entry.Code == "SocketProtectionUnavailable" && entry.Level == TunnelHostLogLevel.Warning);

        await host.StopAsync();
        Assert.False(host.GetSnapshot().SocketProtectionActive);
        Assert.Equal(1, platform.RestoreCalls);
    }

    [Fact]
    public async Task Platform_returning_no_protector_starts_reject_only_rules_without_enabling_protection()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        TunnelHostOptions options = CreateOptions(platform, folder.JournalPath, ruleText: TestOptions.RejectAllRules);
        await using var host = new TunnelHost(options);

        await host.StartAsync();
        Assert.Equal(TunnelHostState.Running, host.State);
        Assert.False(host.GetSnapshot().SocketProtectionActive);
        Assert.Equal(1, platform.CreateSocketProtectorCalls);
        Assert.Contains(host.GetLogs(), entry => entry.Code == "SocketProtectionUnavailable" && entry.Level == TunnelHostLogLevel.Warning);
        await host.StopAsync();
    }

    [Fact]
    public void Composer_gates_builtin_direct_transports_on_the_resolved_protector_only_for_host_composition()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        var device = new FakeTunDevice();
        TunnelHostOptions options = CreateOptions(platform, folder.JournalPath, ruleText: TestOptions.RejectAllRules);

        TunDataPlaneOptions legacy = TunnelDataPlaneComposer.CreateOptions(options, device);
        Assert.True(legacy.EnableDirectTcp);
        Assert.True(legacy.EnableDirectUdpTransport);
        Assert.Null(legacy.SocketProtector);

        TunDataPlaneOptions gated = TunnelDataPlaneComposer.CreateOptions(options, device, null);
        Assert.False(gated.EnableDirectTcp);
        Assert.False(gated.EnableDirectUdpTransport);
        Assert.Null(gated.SocketProtector);

        var protector = new DelegateSocketProtector(static _ => { });
        TunDataPlaneOptions active = TunnelDataPlaneComposer.CreateOptions(options, device, protector);
        Assert.True(active.EnableDirectTcp);
        Assert.True(active.EnableDirectUdpTransport);
        Assert.Same(protector, active.SocketProtector);

        var tcp = new StubDirectTcpConnector();
        var udp = new StubDatagramTransport();
        TunnelHostOptions explicitOptions = CreateOptions(
            platform, folder.JournalPath,
            ruleText: TestOptions.RejectAllRules,
            directTcpConnector: tcp,
            directUdpTransport: udp);
        TunDataPlaneOptions explicitComposed = TunnelDataPlaneComposer.CreateOptions(explicitOptions, device, null);
        Assert.True(explicitComposed.EnableDirectTcp);
        Assert.True(explicitComposed.EnableDirectUdpTransport);
        Assert.Null(explicitComposed.SocketProtector);
        Assert.Same(tcp, explicitComposed.DirectTcpConnector);
        Assert.Same(udp, explicitComposed.DirectUdpTransport);

        TunnelHostOptions disabledOptions = CreateOptions(
            platform, folder.JournalPath,
            ruleText: TestOptions.RejectAllRules,
            enableDirectTcp: false,
            enableDirectUdpTransport: false);
        TunDataPlaneOptions disabled = TunnelDataPlaneComposer.CreateOptions(disabledOptions, device, protector);
        Assert.False(disabled.EnableDirectTcp);
        Assert.False(disabled.EnableDirectUdpTransport);
        Assert.Same(protector, disabled.SocketProtector);
    }

    [Fact]
    public void Composer_forwards_dns_policy_default_action_to_the_built_resolver()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        var device = new FakeTunDevice();
        TunnelHostOptions defaultOptions = CreateOptions(platform, folder.JournalPath, ruleText: TestOptions.RejectAllRules);
        TunDataPlaneOptions defaulted = TunnelDataPlaneComposer.CreateOptions(defaultOptions, device, null);
        Assert.NotNull(defaulted.DnsResolver);
        Assert.Equal(DnsPolicyAction.Proxy, defaulted.DnsResolver!.Policy.DefaultAction);
        Assert.Empty(defaulted.DnsResolver.Policy.Rules);

        TunnelHostOptions directOptions = CreateOptions(
            platform, folder.JournalPath,
            ruleText: TestOptions.RejectAllRules,
            dnsPolicyDefaultAction: DnsPolicyAction.Direct);
        directOptions.Validate();
        TunDataPlaneOptions direct = TunnelDataPlaneComposer.CreateOptions(directOptions, device, null);
        Assert.NotNull(direct.DnsResolver);
        Assert.Equal(DnsPolicyAction.Direct, direct.DnsResolver!.Policy.DefaultAction);
        Assert.Equal(DnsPolicyAction.Direct, direct.DnsResolver.Policy.Evaluate("unmatched.example").Action);

        TunnelHostOptions invalid = CreateOptions(
            platform, folder.JournalPath,
            ruleText: TestOptions.RejectAllRules,
            dnsPolicyDefaultAction: (DnsPolicyAction)99);
        Assert.Throws<ArgumentException>("DnsPolicyDefaultAction", invalid.Validate);
    }
}
