using System.Net;
using TsubasaSharp.Client.Net;
using TsubasaSharp.Client.Relay;
using TsubasaSharp.Dns;
using TsubasaSharp.Rules;
using TsubasaSharp.Tun.Runtime;
using Xunit;
using DnsResolver = TsubasaSharp.Dns.DnsResolver;
using DnsResolverOptions = TsubasaSharp.Dns.DnsResolverOptions;

namespace TsubasaSharp.TunnelHost.Tests;

public sealed class ComposerAndOptionsTests
{
    private sealed class StubRouter : IFlowRouter
    {
        public FlowDecision Decide(FlowKey flow, string? domain) => FlowDecision.Reject("stub");
    }

    private sealed class StubDnsInterceptor : IDnsInterceptor
    {
        public ValueTask<ReadOnlyMemory<byte>?> InterceptAsync(DnsInterceptRequest request, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
    }

    [Fact]
    public void Valid_options_build_platform_request_with_dns_and_relay_bypass()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        var options = TestOptions.Create(platform, folder.JournalPath);

        options.Validate();
        TunnelPlatformRequest request = options.CreatePlatformRequest();

        Assert.Equal("tsubasa0", request.InterfaceName);
        Assert.Equal("10.111.222.1", request.TunnelAddress.ToString());
        Assert.Equal(30, request.PrefixLength);
        Assert.Equal(1400, request.Mtu);
        Assert.Equal(new[] { "192.0.2.53" }, request.DnsServers.Select(address => address.ToString()).ToArray());
        Assert.Equal(new[] { "192.0.2.53", "203.0.113.10" }, request.BypassAddresses.Select(address => address.ToString()).ToArray());
        TunnelHostOptions validated = options;
        Assert.Equal(TunnelHostOptions.DefaultMtu, validated.Mtu);
        Assert.Same(platform, validated.Platform);
    }

    [Fact]
    public void Missing_or_invalid_dns_is_rejected()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        var noDns = new TunnelHostOptions
        {
            DnsServers = [],
            RuleText = TestOptions.RejectAllRules,
            Platform = platform,
            JournalPath = folder.JournalPath,
        };
        Assert.Throws<ArgumentException>("DnsServers", noDns.Validate);

        var loopbackDns = new TunnelHostOptions
        {
            DnsServers = [IPAddress.Loopback],
            RuleText = TestOptions.RejectAllRules,
            Platform = platform,
            JournalPath = folder.JournalPath,
        };
        Assert.Throws<ArgumentException>("DnsServers", loopbackDns.Validate);

        var duplicateDns = new TunnelHostOptions
        {
            DnsServers = [TestOptions.DnsPrimary, TestOptions.DnsPrimary],
            RuleText = TestOptions.RejectAllRules,
            Platform = platform,
            JournalPath = folder.JournalPath,
        };
        Assert.Throws<ArgumentException>("DnsServers", duplicateDns.Validate);
    }

    [Fact]
    public void Invalid_rule_text_is_a_typed_failure_and_missing_rule_source_is_rejected()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        var invalid = new TunnelHostOptions
        {
            DnsServers = [TestOptions.DnsPrimary],
            RuleText = "RULE MATCH,NOPE",
            Platform = platform,
            JournalPath = folder.JournalPath,
        };
        TunnelHostException error = Assert.Throws<TunnelHostException>(invalid.Validate);
        Assert.Equal(TunnelHostErrorCode.InvalidRules, error.Code);

        var missing = new TunnelHostOptions
        {
            DnsServers = [TestOptions.DnsPrimary],
            Platform = platform,
            JournalPath = folder.JournalPath,
        };
        Assert.Throws<ArgumentException>("RuleText", missing.Validate);

        RuleEngine engine = RuleEngine.Compile(TestOptions.RejectAllRules).Engine!;
        var validEngine = new TunnelHostOptions
        {
            DnsServers = [TestOptions.DnsPrimary],
            RuleEngine = engine,
            Platform = platform,
            JournalPath = folder.JournalPath,
        };
        validEngine.Validate();
    }

    [Fact]
    public void Invalid_interface_address_mtu_prefix_and_log_capacity_are_rejected()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath);

        var badName = new TunnelHostOptions
        {
            InterfaceName = "bad name",
            DnsServers = [TestOptions.DnsPrimary],
            RuleText = TestOptions.RejectAllRules,
            Platform = platform,
            JournalPath = folder.JournalPath,
        };
        Assert.Throws<ArgumentException>("InterfaceName", badName.Validate);

        var tooLong = new TunnelHostOptions
        {
            InterfaceName = "abcdefghijklmnop",
            DnsServers = [TestOptions.DnsPrimary],
            RuleText = TestOptions.RejectAllRules,
            Platform = platform,
            JournalPath = folder.JournalPath,
        };
        Assert.Throws<ArgumentException>("InterfaceName", tooLong.Validate);

        var lowMtu = new TunnelHostOptions
        {
            DnsServers = [TestOptions.DnsPrimary],
            RuleText = TestOptions.RejectAllRules,
            Mtu = 575,
            Platform = platform,
            JournalPath = folder.JournalPath,
        };
        Assert.Throws<ArgumentOutOfRangeException>("Mtu", lowMtu.Validate);

        var widePrefix = new TunnelHostOptions
        {
            DnsServers = [TestOptions.DnsPrimary],
            RuleText = TestOptions.RejectAllRules,
            PrefixLength = 31,
            Platform = platform,
            JournalPath = folder.JournalPath,
        };
        Assert.Throws<ArgumentOutOfRangeException>("PrefixLength", widePrefix.Validate);

        var zeroLog = new TunnelHostOptions
        {
            DnsServers = [TestOptions.DnsPrimary],
            RuleText = TestOptions.RejectAllRules,
            LogCapacity = 0,
            Platform = platform,
            JournalPath = folder.JournalPath,
        };
        Assert.Throws<ArgumentOutOfRangeException>("LogCapacity", zeroLog.Validate);
    }

    [Fact]
    public void Tunnel_address_collision_relay_without_bypass_and_mismatched_device_name_are_rejected()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath);

        var collidingAddress = new TunnelHostOptions
        {
            TunnelAddress = TestOptions.DnsPrimary,
            DnsServers = [TestOptions.DnsPrimary],
            RuleText = TestOptions.RejectAllRules,
            Platform = platform,
            JournalPath = folder.JournalPath,
        };
        Assert.Throws<ArgumentException>("TunnelAddress", collidingAddress.Validate);

        var relayWithoutBypass = new TunnelHostOptions
        {
            DnsServers = [TestOptions.DnsPrimary],
            RuleText = TestOptions.RejectAllRules,
            RelayClientFactory = _ => throw new NotSupportedException("not invoked"),
            Platform = platform,
            JournalPath = folder.JournalPath,
        };
        Assert.Throws<ArgumentException>("RelayBypassAddresses", relayWithoutBypass.Validate);

        var mismatchedDevice = new TunnelHostOptions
        {
            DnsServers = [TestOptions.DnsPrimary],
            RuleText = TestOptions.RejectAllRules,
            DeviceOptions = new Tun.TunDeviceOptions { InterfaceName = "other0" },
            Platform = platform,
            JournalPath = folder.JournalPath,
        };
        Assert.Throws<ArgumentException>("DeviceOptions", mismatchedDevice.Validate);
    }

    [Fact]
    public void Explicit_router_must_not_be_combined_with_rule_inputs_or_state_provider()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        var router = new StubRouter();
        var validRouter = new TunnelHostOptions
        {
            DnsServers = [TestOptions.DnsPrimary],
            Router = router,
            Platform = platform,
            JournalPath = folder.JournalPath,
        };
        validRouter.Validate();

        var routerWithRules = new TunnelHostOptions
        {
            DnsServers = [TestOptions.DnsPrimary],
            Router = router,
            RuleText = TestOptions.RejectAllRules,
            Platform = platform,
            JournalPath = folder.JournalPath,
        };
        Assert.Throws<ArgumentException>("Router", routerWithRules.Validate);

        var routerWithProvider = new TunnelHostOptions
        {
            DnsServers = [TestOptions.DnsPrimary],
            Router = router,
            RoutingStateProvider = () => throw new NotSupportedException("not invoked"),
            Platform = platform,
            JournalPath = folder.JournalPath,
        };
        Assert.Throws<ArgumentException>("RoutingStateProvider", routerWithProvider.Validate);
    }

    [Fact]
    public async Task Composer_builds_rule_engine_and_default_dns_resolver_and_uses_non_owning_device_wrapper()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        var device = new FakeTunDevice();
        Func<CancellationToken, ValueTask<RelayStreamClient>> relay = _ => throw new NotSupportedException("not invoked");
        var options = new TunnelHostOptions
        {
            DnsServers = [TestOptions.DnsPrimary],
            RelayBypassAddresses = [TestOptions.RelayAddress],
            RuleText = TestOptions.RejectAllRules,
            Platform = platform,
            DeviceFactory = _ => device,
            JournalPath = folder.JournalPath,
            RelayClientFactory = relay,
            EnableDirectTcp = false,
            EnableDirectUdpTransport = false,
        };
        options.Validate();

        Tun.Runtime.TunDataPlaneOptions composed = TunnelDataPlaneComposer.CreateOptions(options, device);

        Assert.Null(composed.Router);
        Assert.NotNull(composed.RuleEngine);
        Assert.NotNull(composed.DnsResolver);
        Assert.Null(composed.DnsInterceptor);
        Assert.Null(composed.DeviceOptions);
        Assert.Same(relay, composed.RelayClientFactory);
        Assert.False(composed.EnableDirectTcp);
        Assert.False(composed.EnableDirectUdpTransport);
        Assert.IsType<NonOwningTunDevice>(composed.Device);
        await composed.Device!.DisposeAsync();
        Assert.Equal(0, device.DisposeCount);
    }

    [Fact]
    public void Composer_preserves_explicit_router_resolver_and_interceptor_and_skips_default_resolver()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        var device = new FakeTunDevice();
        var router = new StubRouter();
        var resolver = new DnsResolver(new DnsResolverOptions { FakeIpEnabled = false });
        var interceptor = new StubDnsInterceptor();
        var options = new TunnelHostOptions
        {
            DnsServers = [TestOptions.DnsPrimary],
            Router = router,
            DnsResolver = resolver,
            DnsInterceptor = interceptor,
            Platform = platform,
            DeviceFactory = _ => device,
            JournalPath = folder.JournalPath,
        };
        options.Validate();

        Tun.Runtime.TunDataPlaneOptions composed = TunnelDataPlaneComposer.CreateOptions(options, device);

        Assert.Same(router, composed.Router);
        Assert.Null(composed.RuleEngine);
        Assert.Same(resolver, composed.DnsResolver);
        Assert.Same(interceptor, composed.DnsInterceptor);

        var interceptorOnlyOptions = new TunnelHostOptions
        {
            DnsServers = [TestOptions.DnsPrimary],
            RuleText = TestOptions.RejectAllRules,
            DnsInterceptor = interceptor,
            Platform = platform,
            JournalPath = folder.JournalPath,
        };
        interceptorOnlyOptions.Validate();
        Tun.Runtime.TunDataPlaneOptions interceptorOnly = TunnelDataPlaneComposer.CreateOptions(interceptorOnlyOptions, new FakeTunDevice());
        Assert.Null(interceptorOnly.DnsResolver);
        Assert.Same(interceptor, interceptorOnly.DnsInterceptor);
        Assert.NotNull(interceptorOnly.RuleEngine);
    }

    [Fact]
    public void Options_default_to_gvisor_and_composer_threads_netstack_and_ipv6_into_the_data_plane()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        TunnelHostOptions options = TestOptions.Create(platform, folder.JournalPath);
        options.Validate();
        Assert.Equal(TunNetstack.Gvisor, options.Netstack);
        Assert.Null(options.GvisorHelperPath);
        Assert.False(options.EnableIpv6);

        var device = new FakeTunDevice();
        Tun.Runtime.TunDataPlaneOptions gvisor = TunnelDataPlaneComposer.CreateOptions(options, device);
        Assert.NotNull(gvisor.GvisorNetstack);
        Assert.Null(gvisor.GvisorNetstack!.HelperPath);
        Assert.Equal(options.Mtu, gvisor.GvisorNetstack.Mtu);
        Assert.False(gvisor.PipelineOptions!.AllowIpv6);

        var managedOptions = new TunnelHostOptions
        {
            DnsServers = [TestOptions.DnsPrimary],
            RuleText = TestOptions.RejectAllRules,
            Platform = platform,
            DeviceFactory = _ => device,
            JournalPath = folder.JournalPath,
            Netstack = TunNetstack.Managed,
        };
        managedOptions.Validate();
        Tun.Runtime.TunDataPlaneOptions managed = TunnelDataPlaneComposer.CreateOptions(managedOptions, device);
        Assert.Null(managed.GvisorNetstack);
        Assert.False(managed.PipelineOptions!.AllowIpv6);

        var ipv6Options = new TunnelHostOptions
        {
            DnsServers = [TestOptions.DnsPrimary],
            RuleText = TestOptions.RejectAllRules,
            Platform = platform,
            DeviceFactory = _ => device,
            JournalPath = folder.JournalPath,
            Netstack = TunNetstack.Gvisor,
            GvisorHelperPath = "C:/tools/gvisor-helper.exe",
            EnableIpv6 = true,
            EnableFakeIp = false,
        };
        ipv6Options.Validate();
        Tun.Runtime.TunDataPlaneOptions ipv6 = TunnelDataPlaneComposer.CreateOptions(ipv6Options, device);
        Assert.NotNull(ipv6.GvisorNetstack);
        Assert.Equal("C:/tools/gvisor-helper.exe", ipv6.GvisorNetstack!.HelperPath);
        Assert.True(ipv6.PipelineOptions!.AllowIpv6);

        var invalid = new TunnelHostOptions
        {
            DnsServers = [TestOptions.DnsPrimary],
            RuleText = TestOptions.RejectAllRules,
            Platform = platform,
            JournalPath = folder.JournalPath,
            Netstack = TunNetstack.Managed,
            GvisorHelperPath = "helper",
        };
        Assert.Throws<ArgumentException>(invalid.Validate);
    }
}
