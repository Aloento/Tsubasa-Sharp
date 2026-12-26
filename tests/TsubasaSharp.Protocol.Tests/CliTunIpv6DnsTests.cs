using System.Net;
using System.Net.Sockets;
using TsubasaSharp.Cli;
using TsubasaSharp.Dns;
using TsubasaSharp.TunnelHost;
using Xunit;
using DnsResolver = TsubasaSharp.Dns.DnsResolver;
using DnsResolverOptions = TsubasaSharp.Dns.DnsResolverOptions;

namespace TsubasaSharp.Protocol.Tests;

public sealed partial class CliServerProductTests
{
    [Theory]
    [InlineData("udp")]
    [InlineData("tcp")]
    [InlineData("doh")]
    [InlineData("dot")]
    public async Task Tun_Ipv6_Prepare_Populates_Direct_And_Proxy_Dns_Tiers_For_All_Protocols(string protocol)
    {
        using var dir = new TempDir();
        string profilePath = SaveTunSampleProfile(dir);
        string[] args = protocol switch
        {
            "udp" =>
            [
                "--profile", profilePath, "--relay-ip", "192.0.2.10", "--ipv6",
            ],
            "tcp" =>
            [
                "--profile", profilePath, "--relay-ip", "192.0.2.10", "--dns-protocol", "tcp",
                "--dns", "1.1.1.1,9.9.9.9", "--ipv6",
            ],
            "doh" =>
            [
                "--profile", profilePath, "--relay-ip", "192.0.2.10", "--dns-protocol", "doh",
                "--doh-url", "https://cloudflare-dns.com/dns-query",
                "--dns-bootstrap", "1.1.1.1,1.0.0.1", "--dns-server-name", "cloudflare-dns.com", "--ipv6",
            ],
            "dot" =>
            [
                "--profile", profilePath, "--relay-ip", "192.0.2.10", "--dns-protocol", "dot",
                "--dot-host", "dns.quad9.net", "--dns-bootstrap", "9.9.9.9,149.112.112.112", "--ipv6",
            ],
            _ => throw new ArgumentOutOfRangeException(nameof(protocol)),
        };
        DnsTransportProtocol expectedProtocol = protocol switch
        {
            "udp" => DnsTransportProtocol.Udp,
            "tcp" => DnsTransportProtocol.Tcp,
            "doh" => DnsTransportProtocol.DnsOverHttp,
            "dot" => DnsTransportProtocol.DnsOverTls,
            _ => throw new ArgumentOutOfRangeException(nameof(protocol)),
        };
        string[] expectedServers = protocol switch
        {
            "udp" or "tcp" => ["1.1.1.1", "9.9.9.9"],
            "doh" => ["1.1.1.1", "1.0.0.1"],
            "dot" => ["9.9.9.9", "149.112.112.112"],
            _ => throw new ArgumentOutOfRangeException(nameof(protocol)),
        };
        var platform = new CliTunFakePlatform(supportsSocketProtection: false);
        using TunPreparedHost prepared = await TunCommand.PrepareAsync(
            TunCommand.Parse(args), CancellationToken.None,
            resolveHost: _ => throw new InvalidOperationException("pinned DNS literals must not be resolved"),
            environment: _ => "tun-sample-credential-55f1", platform: platform);
        TunnelHostOptions options = prepared.Options;
        Assert.False(options.EnableFakeIp);
        Assert.True(options.EnableIpv6);
        Assert.Equal(DnsPolicyAction.Proxy, options.DnsPolicyDefaultAction);
        Assert.Empty(options.DnsPolicyRules ?? []);
        Assert.Equal(expectedServers, options.DnsServers.Select(static server => server.ToString()).ToArray());
        DnsTransportStackConfig config = Assert.IsType<DnsTransportStackConfig>(options.DnsTransportConfig);
        Assert.Equal(2, config.Direct.Count);
        Assert.Equal(2, config.Proxy.Count);
        for (int i = 0; i < 2; i++)
        {
            DnsNameserverConfig direct = config.Direct[i];
            DnsNameserverConfig proxy = config.Proxy[i];
            Assert.Equal(expectedProtocol, direct.Protocol);
            Assert.Equal(expectedProtocol, proxy.Protocol);
            Assert.Equal(direct with { Name = null }, proxy with { Name = null });
            Assert.False(string.IsNullOrWhiteSpace(direct.Name));
            Assert.False(string.IsNullOrWhiteSpace(proxy.Name));
            Assert.NotEqual(direct.Name, proxy.Name);
        }
        using DnsTransportStack stack = DnsTransportFactory.CreateStack(config);
        Assert.Equal(2, stack.Direct.Count);
        Assert.Equal(2, stack.Proxy.Count);
        Assert.All(stack.Direct, transport =>
        {
            Assert.Equal(expectedProtocol, transport.Protocol);
            Assert.Equal(DnsTransportTier.Direct, transport.Tier);
        });
        Assert.All(stack.Proxy, transport =>
        {
            Assert.Equal(expectedProtocol, transport.Protocol);
            Assert.Equal(DnsTransportTier.Proxy, transport.Tier);
        });
        // Both tiers dial only the bootstrap addresses recorded in DnsServers, which are validated onto
        // the OS bypass by TunnelHost/Platform request construction (covered by TunnelHost tests).
        if (expectedProtocol is DnsTransportProtocol.DnsOverHttp or DnsTransportProtocol.DnsOverTls)
            Assert.All(config.Proxy, server => Assert.Contains(server.BootstrapAddress, options.DnsServers));
        Assert.Equal(0, platform.CaptureCalls);
    }

    [Fact]
    public async Task Tun_Ipv6_DefaultMatchProxy_Resolves_Real_A_And_Aaaa_Through_The_Proxy_Tier_On_Loopback()
    {
        using var dir = new TempDir();
        string profilePath = SaveTunSampleProfile(dir);
        var platform = new CliTunFakePlatform(supportsSocketProtection: false);
        TunCliOptions parsed = TunCommand.Parse([
            "--profile", profilePath, "--relay-ip", "192.0.2.10", "--ipv6",
        ]);
        using TunPreparedHost prepared = await TunCommand.PrepareAsync(
            parsed, CancellationToken.None,
            resolveHost: _ => throw new InvalidOperationException("literal relay and DNS servers must not be resolved"),
            environment: _ => "tun-sample-credential-55f1", platform: platform);
        TunnelHostOptions options = prepared.Options;
        DnsTransportStackConfig config = Assert.IsType<DnsTransportStackConfig>(options.DnsTransportConfig);
        Assert.False(options.EnableFakeIp);
        Assert.True(options.EnableIpv6);
        Assert.Equal(DnsPolicyAction.Proxy, options.DnsPolicyDefaultAction);
        Assert.Empty(options.DnsPolicyRules ?? []);
        Assert.NotEmpty(config.Direct);
        Assert.NotEmpty(config.Proxy);

        using Socket server = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        server.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var localEndpoint = (IPEndPoint)server.LocalEndPoint!;
        var loopbackConfig = new DnsTransportStackConfig
        {
            Direct = [config.Direct[0] with { Server = localEndpoint }],
            Proxy = [config.Proxy[0] with { Server = localEndpoint }],
        };
        using DnsTransportStack stack = DnsTransportFactory.CreateStack(loopbackConfig);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<DnsMessage[]> serverTask = Task.Run(async () =>
        {
            var seen = new List<DnsMessage>(2);
            try
            {
                for (int i = 0; i < 2; i++)
                {
                    byte[] buffer = new byte[2048];
                    SocketReceiveFromResult received = await server.ReceiveFromAsync(
                        buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), timeout.Token);
                    DnsMessage request = DnsCodec.Parse(buffer.AsSpan(0, received.ReceivedBytes));
                    seen.Add(request);
                    DnsQuestion question = request.Questions[0];
                    DnsResourceRecord answer = question.Type switch
                    {
                        DnsType.A => DnsResourceRecord.A(question.Name, 60, IPAddress.Parse("203.0.113.77")),
                        DnsType.AAAA => DnsResourceRecord.Aaaa(question.Name, 60, IPAddress.Parse("2001:db8::77")),
                        _ => throw new InvalidOperationException("Unexpected DNS query type " + question.Type),
                    };
                    DnsMessage response = DnsMessage.CreateResponse(request, DnsRCode.NoError, [answer]);
                    await server.SendToAsync(DnsCodec.Serialize(response), SocketFlags.None, received.RemoteEndPoint, timeout.Token);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return seen.ToArray();
            }
            return seen.ToArray();
        });
        try
        {
            var resolver = new DnsResolver(new DnsResolverOptions
            {
                FakeIpEnabled = options.EnableFakeIp,
                Ipv6Enabled = options.EnableIpv6,
                PolicyRules = options.DnsPolicyRules ?? Array.Empty<DnsPolicyRule>(),
                DefaultPolicyAction = options.DnsPolicyDefaultAction,
                DirectTransports = stack.Direct,
                ProxyTransports = stack.Proxy,
            });
            DnsMessage queryA = DnsMessage.CreateQuery("dual-stack.example.test", DnsType.A, DnsClass.IN, 0x5a01, recursionDesired: true);
            DnsResolution answerA = await resolver.ResolveAsync(queryA, timeout.Token);
            Assert.Equal(DnsQueryOutcome.Success, answerA.Outcome);
            Assert.Equal(DnsQuerySource.Proxy, answerA.Source);
            Assert.Equal(DnsRCode.NoError, answerA.RCode);
            Assert.Equal([IPAddress.Parse("203.0.113.77")], answerA.Response.GetAddresses(DnsType.A));

            DnsMessage queryAaaa = DnsMessage.CreateQuery("dual-stack.example.test", DnsType.AAAA, DnsClass.IN, 0x5a02, recursionDesired: true);
            DnsResolution answerAaaa = await resolver.ResolveAsync(queryAaaa, timeout.Token);
            Assert.Equal(DnsQueryOutcome.Success, answerAaaa.Outcome);
            Assert.Equal(DnsQuerySource.Proxy, answerAaaa.Source);
            Assert.Equal(DnsRCode.NoError, answerAaaa.RCode);
            Assert.Equal([IPAddress.Parse("2001:db8::77")], answerAaaa.Response.GetAddresses(DnsType.AAAA));

            DnsResolverStatistics stats = resolver.GetStatistics();
            Assert.Equal(2, stats.ProxyAnswers);
            Assert.Equal(0, stats.DirectAnswers);
            Assert.Equal(0, stats.FakeIpAnswers);
            Assert.Equal(0, stats.Failures);

            DnsMessage[] seen = await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, seen.Length);
            Assert.Equal([DnsType.A, DnsType.AAAA], seen.Select(static message => message.Questions[0].Type).ToArray());
            Assert.All(seen, message => Assert.Equal("dual-stack.example.test.", message.Questions[0].Name));
        }
        finally
        {
            timeout.Cancel();
            server.Dispose();
        }
    }

    [Theory]
    [InlineData(false, "DOMAIN,blocked.example,PROXY(g)", "Domain")]
    [InlineData(false, "DOMAIN-SUFFIX,blocked.example,PROXY(g)", "DomainSuffix")]
    [InlineData(false, "DOMAIN-KEYWORD,tracker,PROXY(g)", "DomainKeyword")]
    [InlineData(false, "GEOSITE,example,PROXY(g)", "GeoSite")]
    [InlineData(true, "RULE-SET,metacubex-ads,PROXY(g)", "RuleSet")]
    public async Task Tun_Ipv6_Prepare_Refuses_NonMatch_Proxy_Rules_Before_Resolution_Or_Device_Use(
        bool useManifest, string ruleLine, string ruleType)
    {
        using var dir = new TempDir();
        string profilePath = SaveTunSampleProfile(dir, serverHost: "relay.tun.example");
        string rulesPath = WriteTunRuleFile(dir,
            "GROUP g type=manual nodes=relay selected=relay\nRULE " + ruleLine + "\nRULE MATCH,PROXY(g)\n");
        var args = new List<string> { "--profile", profilePath, "--rules", rulesPath, "--ipv6" };
        if (useManifest)
        {
            args.Add("--rule-manifest");
            args.Add(FindRuleManifestForCliTests());
        }
        var platform = new CliTunFakePlatform(supportsSocketProtection: true);
        int resolveCalls = 0;
        CliOperationException error = await Assert.ThrowsAsync<CliOperationException>(() => TunCommand.PrepareAsync(
            TunCommand.Parse(args.ToArray()), CancellationToken.None,
            resolveHost: _ => { resolveCalls++; return [IPAddress.Parse("192.0.2.44")]; },
            environment: _ => "tun-sample-credential-55f1", platform: platform));
        Assert.Equal("E_TUN_RULES_UNSUPPORTED", error.Code);
        Assert.Contains($"rule 0 ({ruleType},PROXY) is refused with --ipv6", error.Message);
        Assert.Contains("non-MATCH domain-scoped PROXY rule", error.Message);
        Assert.Contains("fake-IP", error.Message);
        Assert.Contains("No tunnel was started", error.Message);
        Assert.Equal(0, resolveCalls);
        Assert.Equal(0, platform.CaptureCalls);
    }

    [Fact]
    public async Task Tun_Ipv6_Allows_Domain_Reject_With_Default_MatchProxy_And_Dual_Tier_Dns()
    {
        using var dir = new TempDir();
        string profilePath = SaveTunSampleProfile(dir, serverHost: "relay.tun.example");
        string rulesPath = WriteTunRuleFile(dir,
            "GROUP g type=manual nodes=relay selected=relay\n" +
            "RULE DOMAIN,blocked.example,REJECT\n" +
            "RULE MATCH,PROXY(g)\n");
        var platform = new CliTunFakePlatform(supportsSocketProtection: false);
        using TunPreparedHost prepared = await TunCommand.PrepareAsync(
            TunCommand.Parse(["--profile", profilePath, "--rules", rulesPath, "--relay-ip", "192.0.2.44", "--ipv6"]),
            CancellationToken.None, environment: _ => "tun-sample-credential-55f1", platform: platform);
        TunnelHostOptions options = prepared.Options;
        Assert.False(options.EnableFakeIp);
        Assert.True(options.EnableIpv6);
        Assert.Equal(DnsPolicyAction.Proxy, options.DnsPolicyDefaultAction);
        var policy = new DnsPolicy(options.DnsPolicyRules!, options.DnsPolicyDefaultAction);
        Assert.Equal(DnsPolicyAction.Block, policy.Evaluate("blocked.example").Action);
        DnsPolicyDecision unmatched = policy.Evaluate("allowed.example");
        Assert.Equal(DnsPolicyAction.Proxy, unmatched.Action);
        Assert.True(unmatched.IsDefault);
        DnsTransportStackConfig config = Assert.IsType<DnsTransportStackConfig>(options.DnsTransportConfig);
        Assert.NotEmpty(config.Direct);
        Assert.NotEmpty(config.Proxy);
        Assert.Equal(0, platform.CaptureCalls);
    }

    [Fact]
    public async Task Tun_Default_Udp_Without_Ipv6_Keeps_Legacy_FakeIp_Resolver_Mode()
    {
        using var dir = new TempDir();
        string profilePath = SaveTunSampleProfile(dir);
        var platform = new CliTunFakePlatform(supportsSocketProtection: false);
        using TunPreparedHost prepared = await TunCommand.PrepareAsync(
            TunCommand.Parse(["--profile", profilePath, "--relay-ip", "192.0.2.10"]),
            CancellationToken.None, environment: _ => "tun-sample-credential-55f1", platform: platform);
        TunnelHostOptions options = prepared.Options;
        Assert.True(options.EnableFakeIp);
        Assert.False(options.EnableIpv6);
        Assert.Null(options.DnsTransportConfig);
        Assert.Equal(DnsPolicyAction.Proxy, options.DnsPolicyDefaultAction);
        Assert.Empty(options.DnsPolicyRules ?? []);
        Assert.Equal(["1.1.1.1", "9.9.9.9"], options.DnsServers.Select(static server => server.ToString()).ToArray());

        var resolver = new DnsResolver(new DnsResolverOptions
        {
            FakeIpEnabled = options.EnableFakeIp,
            Ipv6Enabled = options.EnableIpv6,
            PolicyRules = options.DnsPolicyRules ?? Array.Empty<DnsPolicyRule>(),
            DefaultPolicyAction = options.DnsPolicyDefaultAction,
        });
        DnsResolution a = await resolver.ResolveAsync(
            DnsMessage.CreateQuery("legacy-fake.example.test", DnsType.A, DnsClass.IN, 0x5a11, recursionDesired: true));
        Assert.Equal(DnsQueryOutcome.Success, a.Outcome);
        Assert.Equal(DnsQuerySource.FakeIp, a.Source);
        Assert.Equal(DnsRCode.NoError, a.RCode);
        Assert.NotEmpty(a.Response.GetAddresses(DnsType.A));
        DnsResolution aaaa = await resolver.ResolveAsync(
            DnsMessage.CreateQuery("legacy-fake.example.test", DnsType.AAAA, DnsClass.IN, 0x5a12, recursionDesired: true));
        Assert.Equal(DnsQueryOutcome.Empty, aaaa.Outcome);
        Assert.Equal(DnsQuerySource.Local, aaaa.Source);
        Assert.Empty(aaaa.Response.Answers);
        Assert.Equal(1, resolver.GetStatistics().FakeIpAnswers);
        Assert.Equal(0, resolver.GetStatistics().ProxyAnswers);
        Assert.Equal(0, platform.CaptureCalls);
    }
}
