using System.Net;
using System.Net.Sockets;
using TsubasaSharp.Cli;
using TsubasaSharp.Dns;
using TsubasaSharp.Routing;
using TsubasaSharp.Rules;
using TsubasaSharp.TunnelHost;
using Xunit;
using ClientFlowKey = TsubasaSharp.Client.Net.FlowKey;
using ClientIpAddress = TsubasaSharp.Client.Net.IpAddress;
using FlowDecision = TsubasaSharp.Client.Net.FlowDecision;

namespace TsubasaSharp.Protocol.Tests;

public sealed partial class CliServerProductTests
{
    [Fact]
    public async Task Tun_RuleManifest_HelpAndParse_AreStableAndRejectBadArguments()
    {
        var writer = new StringWriter();
        TunCommand.WriteHelp(writer);
        string help = writer.ToString();
        Assert.Contains("--rule-manifest PATH", help);
        Assert.Contains("rule-data bundle manifest", help);
        Assert.Contains("DOMAIN-KEYWORD", help);
        Assert.Contains("GEOSITE", help);
        Assert.Contains("RULE-SET", help);
        Assert.Contains("domain-only", help);
        Assert.Contains("DOMAIN-REGEX", help);
        Assert.Contains("E_TUN_RULE_DATA_INVALID", help);
        Assert.Contains("Non-MATCH DIRECT is refused", help);
        Assert.Contains("MATCH,DIRECT is accepted only", help);

        TunCliOptions defaults = TunCommand.Parse(new[] { "--profile", "p.json" });
        Assert.Null(defaults.RuleManifestPath);
        string manifest = Path.Combine("data", "rule-data", "manifest.json");
        TunCliOptions parsed = TunCommand.Parse(new[] { "--profile", "p.json", "--rule-manifest", manifest });
        Assert.Equal(manifest, parsed.RuleManifestPath);
        TunCliOptions inline = TunCommand.Parse(new[] { "--profile", "p.json", "--rule-manifest=" + manifest });
        Assert.Equal(manifest, inline.RuleManifestPath);

        CommandLineException missingValue = Assert.Throws<CommandLineException>(() =>
            TunCommand.Parse(new[] { "--profile", "p.json", "--rule-manifest" }));
        Assert.Contains("--rule-manifest", missingValue.Message);
        CommandLineException empty = Assert.Throws<CommandLineException>(() =>
            TunCommand.Parse(new[] { "--profile", "p.json", "--rule-manifest=" }));
        Assert.Contains("non-empty path", empty.Message);
        CommandLineException blank = Assert.Throws<CommandLineException>(() =>
            TunCommand.Parse(new[] { "--profile", "p.json", "--rule-manifest", "   " }));
        Assert.Contains("non-empty path", blank.Message);

        CliResult usage = await RunCliAsync(new[] { "tun", "--profile", "p.json", "--rule-manifest=" });
        Assert.Equal(2, usage.ExitCode);
        Assert.Contains("--rule-manifest", usage.Stderr);
        Assert.Contains("non-empty path", usage.Stderr);
        Assert.DoesNotContain("tun: running", usage.Stdout);
    }

    [Fact]
    public async Task Tun_Prepare_Validates_Shipped_GeositeAndDomainRuleSets_ThroughPolicyAndFakeIpFlowRouter()
    {
        string manifest = FindRuleManifestForCliTests();
        using var dir = new TempDir();
        string profilePath = SaveTunSampleProfile(dir, serverHost: "relay.tun.example");
        string rulesPath = WriteTunRuleFile(dir,
            "GROUP g type=manual nodes=relay selected=relay\n" +
            "RULE DOMAIN-KEYWORD,tracker,REJECT\n" +
            "RULE GEOSITE,0x0,REJECT\n" +
            "RULE RULE-SET,metacubex-private-domain,REJECT\n" +
            "RULE RULE-SET,metacubex-ads,PROXY(g)\n" +
            "RULE MATCH,REJECT\n");
        TunCliOptions parsed = TunCommand.Parse(new[] { "--profile", profilePath, "--rules", rulesPath, "--rule-manifest", manifest });
        Assert.Equal(manifest, parsed.RuleManifestPath);
        var platform = new CliTunFakePlatform(supportsSocketProtection: true);
        int resolveCalls = 0;
        using TunPreparedHost prepared = await TunCommand.PrepareAsync(
            parsed, CancellationToken.None,
            resolveHost: _ => { resolveCalls++; return new[] { IPAddress.Parse("192.0.2.44") }; },
            environment: _ => "tun-sample-credential-55f1",
            platform: platform);
        Assert.Equal(1, resolveCalls);
        Assert.Equal(0, platform.CaptureCalls);

        TunnelHostOptions options = prepared.Options;
        RuleEngine engine = options.RuleEngine!;
        Assert.Equal(new[]
        {
            RuleType.DomainKeyword, RuleType.GeoSite, RuleType.RuleSet, RuleType.RuleSet, RuleType.Match,
        }, engine.Rules.Select(static rule => rule.Type).ToArray());
        Assert.Contains(engine.GeoSiteDatasets, static dataset => dataset.Metadata.Name == "builtin-geosite");
        Assert.Contains(engine.GeoSiteDatasets, static dataset => dataset.Metadata.Name == "v2fly-geosite");
        Assert.Contains(engine.RuleSets, static dataset => dataset.Metadata.Name == "metacubex-ads");
        Assert.Contains(engine.RuleSets, static dataset => dataset.Metadata.Name == "metacubex-private-domain");
        Assert.Equal(DnsPolicyAction.Block, options.DnsPolicyDefaultAction);

        var policy = new DnsPolicy(options.DnsPolicyRules!, options.DnsPolicyDefaultAction);
        var cases = new (string Domain, DnsPolicyAction DnsAction, bool IsDefault, string FakeIp, TsubasaSharp.Client.Net.FlowAction FlowAction, string RuleType, int RuleIndex)[]
        {
            ("tracker-host.example", DnsPolicyAction.Block, false, "198.18.0.10", TsubasaSharp.Client.Net.FlowAction.Reject, nameof(RuleType.DomainKeyword), 0),
            ("0x0.st", DnsPolicyAction.Block, false, "198.18.0.11", TsubasaSharp.Client.Net.FlowAction.Reject, nameof(RuleType.GeoSite), 1),
            ("host.10.in-addr.arpa", DnsPolicyAction.Block, false, "198.18.0.12", TsubasaSharp.Client.Net.FlowAction.Reject, nameof(RuleType.RuleSet), 2),
            ("1rx.io", DnsPolicyAction.Proxy, false, "198.18.0.13", TsubasaSharp.Client.Net.FlowAction.Proxy, nameof(RuleType.RuleSet), 3),
            ("unmatched-rule-probe.example.net", DnsPolicyAction.Block, true, "198.18.0.14", TsubasaSharp.Client.Net.FlowAction.Reject, nameof(RuleType.Match), 4),
        };

        var lookup = new CliRuleFakeIpLookup(cases.ToDictionary(static item => item.FakeIp, static item => item.Domain, StringComparer.Ordinal));
        RuleRuntimeState runtime = RuleRuntimeState.Empty.WithNode("relay", true).WithManualSelection("g", "relay");
        var router = new RuleFlowRouter(engine, RoutingMode.Rule, runtime, lookup);
        FlowDecision Decide(string fakeIp)
        {
            var flow = new ClientFlowKey(
                AddressFamily.InterNetwork, 6,
                ClientIpAddress.Parse("10.111.222.2"), 50000,
                ClientIpAddress.Parse(fakeIp), 443);
            return router.Decide(flow, null);
        }

        foreach (var item in cases)
        {
            DnsPolicyDecision dns = policy.Evaluate(item.Domain);
            Assert.Equal(item.DnsAction, dns.Action);
            Assert.Equal(item.IsDefault, dns.IsDefault);

            FlowDecision decision = Decide(item.FakeIp);
            Assert.Equal(item.FlowAction, decision.Action);
            Assert.NotNull(decision.Reason);
            Assert.Contains("Domain restored from fake-IP mapping", decision.Reason);
            Assert.Contains($"rule #{item.RuleIndex} ({item.RuleType})", decision.Reason);
        }

        FlowDecision unmapped = Decide("198.18.0.15");
        Assert.Equal(TsubasaSharp.Client.Net.FlowAction.Reject, unmapped.Action);
        Assert.NotNull(unmapped.Reason);
        Assert.Contains("No domain available", unmapped.Reason);
        Assert.Contains("rule #4 (Match)", unmapped.Reason);
        Assert.Equal(cases.Length + 1, lookup.Calls);
        Assert.Equal(0, platform.CaptureCalls);
    }

    [Theory]
    [InlineData(false, "RULE-SET,builtin-example,PROXY(g)", "non-domain", "domain-only")]
    [InlineData(true, "RULE-SET,metacubex-cn-ip,PROXY(g)", "non-domain", "domain-only")]
    [InlineData(true, "GEOSITE,google,PROXY(g)", "DOMAIN-REGEX", "regex-free")]
    [InlineData(true, "IP-CIDR,203.0.113.0/24,PROXY(g)", "not representable", "IP-CIDR")]
    [InlineData(true, "GEOIP,CN,PROXY(g)", "not representable", "GEOIP")]
    [InlineData(true, "PROCESS-NAME,example.exe,PROXY(g)", "not representable", "PROCESS-NAME")]
    [InlineData(true, "RULE-SET,metacubex-ads,DIRECT", "domain-dependent DIRECT is not supported", "No tunnel was started")]
    public async Task Tun_Prepare_Refuses_Unsupported_RuleShapes_BeforeResolvingOrStarting(
        bool useManifest,
        string ruleLine,
        string expectedMessage,
        string secondExpectedMessage)
    {
        using var dir = new TempDir();
        string profilePath = SaveTunSampleProfile(dir, serverHost: "relay.tun.example");
        string rulesPath = WriteTunRuleFile(dir,
            "GROUP g type=manual nodes=relay selected=relay\nRULE " + ruleLine + "\nRULE MATCH,PROXY(g)\n");
        var args = new List<string> { "--profile", profilePath, "--rules", rulesPath };
        if (useManifest)
        {
            args.Add("--rule-manifest");
            args.Add(FindRuleManifestForCliTests());
        }

        TunCliOptions parsed = TunCommand.Parse(args.ToArray());
        var platform = new CliTunFakePlatform(supportsSocketProtection: true);
        int resolveCalls = 0;
        CliOperationException error = await Assert.ThrowsAsync<CliOperationException>(() => TunCommand.PrepareAsync(
            parsed, CancellationToken.None,
            resolveHost: _ => { resolveCalls++; return new[] { IPAddress.Parse("192.0.2.44") }; },
            environment: _ => "tun-sample-credential-55f1",
            platform: platform));
        Assert.Equal("E_TUN_RULES_UNSUPPORTED", error.Code);
        Assert.Contains(expectedMessage, error.Message);
        Assert.Contains(secondExpectedMessage, error.Message);
        Assert.Contains("No tunnel was started", error.Message);
        Assert.Equal(0, resolveCalls);
        Assert.Equal(0, platform.CaptureCalls);
    }

    [Fact]
    public async Task Tun_Prepare_Maps_MissingAndInvalid_RuleManifests_ToStableErrors_BeforeHostWork()
    {
        using var dir = new TempDir();
        string profilePath = SaveTunSampleProfile(dir, serverHost: "relay.tun.example");
        var platform = new CliTunFakePlatform(supportsSocketProtection: true);
        int resolveCalls = 0;
        IPAddress[] Resolve(string _)
        {
            resolveCalls++;
            return new[] { IPAddress.Parse("192.0.2.44") };
        }

        string missingManifest = Path.Combine(dir.Path, "missing-manifest.json");
        TunCliOptions missingParsed = TunCommand.Parse(new[] { "--profile", profilePath, "--rule-manifest", missingManifest });
        CliOperationException missing = await Assert.ThrowsAsync<CliOperationException>(() => TunCommand.PrepareAsync(
            missingParsed, CancellationToken.None, resolveHost: Resolve,
            environment: _ => "tun-sample-credential-55f1", platform: platform));
        Assert.Equal("E_TUN_RULES_UNREADABLE", missing.Code);
        Assert.Contains("--rule-manifest", missing.Message);
        Assert.Contains("does not exist", missing.Message);
        Assert.Contains("No tunnel was started", missing.Message);
        Assert.Equal(0, resolveCalls);
        Assert.Equal(0, platform.CaptureCalls);

        string invalidManifest = Path.Combine(dir.Path, "invalid-manifest.json");
        File.WriteAllText(invalidManifest, "{ this is not a valid rule-data manifest");
        TunCliOptions invalidParsed = TunCommand.Parse(new[] { "--profile", profilePath, "--rule-manifest", invalidManifest });
        CliOperationException invalid = await Assert.ThrowsAsync<CliOperationException>(() => TunCommand.PrepareAsync(
            invalidParsed, CancellationToken.None, resolveHost: Resolve,
            environment: _ => "tun-sample-credential-55f1", platform: platform));
        Assert.Equal("E_TUN_RULE_DATA_INVALID", invalid.Code);
        Assert.Contains("--rule-manifest: rule data is invalid", invalid.Message);
        Assert.Contains("No tunnel was started", invalid.Message);
        Assert.Equal(0, resolveCalls);
        Assert.Equal(0, platform.CaptureCalls);

        TunCliOptions directoryParsed = TunCommand.Parse(new[] { "--profile", profilePath, "--rule-manifest", dir.Path });
        CliOperationException directory = await Assert.ThrowsAsync<CliOperationException>(() => TunCommand.PrepareAsync(
            directoryParsed, CancellationToken.None, resolveHost: Resolve,
            environment: _ => "tun-sample-credential-55f1", platform: platform));
        Assert.Equal("E_TUN_RULES_UNREADABLE", directory.Code);
        Assert.Equal(0, resolveCalls);
        Assert.Equal(0, platform.CaptureCalls);
    }

    [Fact]
    public async Task Tun_Prepare_Without_RuleManifest_KeepsBuiltinDatasetsAndAcceptsKeywordAndGeosite()
    {
        using var dir = new TempDir();
        string profilePath = SaveTunSampleProfile(dir, serverHost: "relay.tun.example");
        string rulesPath = WriteTunRuleFile(dir,
            "GROUP g type=manual nodes=relay selected=relay\n" +
            "RULE DOMAIN-KEYWORD,example-docs,REJECT\n" +
            "RULE GEOSITE,example,PROXY(g)\n" +
            "RULE MATCH,REJECT\n");
        TunCliOptions parsed = TunCommand.Parse(new[] { "--profile", profilePath, "--rules", rulesPath });
        Assert.Null(parsed.RuleManifestPath);
        var platform = new CliTunFakePlatform(supportsSocketProtection: true);
        using TunPreparedHost prepared = await TunCommand.PrepareAsync(
            parsed, CancellationToken.None,
            resolveHost: _ => new[] { IPAddress.Parse("192.0.2.44") },
            environment: _ => "tun-sample-credential-55f1",
            platform: platform);
        TunnelHostOptions options = prepared.Options;
        RuleEngine engine = options.RuleEngine!;
        Assert.Equal(new[] { "builtin-geosite" }, engine.GeoSiteDatasets.Select(static dataset => dataset.Metadata.Name).ToArray());
        Assert.Equal(new[] { RuleType.DomainKeyword, RuleType.GeoSite, RuleType.Match }, engine.Rules.Select(static rule => rule.Type).ToArray());
        var policy = new DnsPolicy(options.DnsPolicyRules!, options.DnsPolicyDefaultAction);
        Assert.Equal(DnsPolicyAction.Block, policy.Evaluate("docs.example-docs.test").Action);
        Assert.Equal(DnsPolicyAction.Proxy, policy.Evaluate("sub.example.org").Action);
        DnsPolicyDecision unmatched = policy.Evaluate("unmatched-rule-probe.example.net");
        Assert.Equal(DnsPolicyAction.Block, unmatched.Action);
        Assert.True(unmatched.IsDefault);
        Assert.Equal(0, platform.CaptureCalls);
    }

    private static string FindRuleManifestForCliTests()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null)
        {
            string candidate = Path.Combine(current.FullName, "data", "rule-data", "manifest.json");
            if (File.Exists(candidate))
                return candidate;
            current = current.Parent;
        }
        throw new Xunit.Sdk.XunitException("Could not locate data/rule-data/manifest.json from " + AppContext.BaseDirectory);
    }

    private static string WriteTunRuleFile(TempDir dir, string rules)
    {
        string path = Path.Combine(dir.Path, "rules-" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(path, rules);
        return path;
    }

    private sealed class CliRuleFakeIpLookup : IFakeIpDomainLookup
    {
        private readonly IReadOnlyDictionary<string, string> _domains;

        public CliRuleFakeIpLookup(IReadOnlyDictionary<string, string> domains) => _domains = domains;

        public int Calls { get; private set; }

        public bool TryGetDomain(ClientIpAddress address, out string domain)
        {
            Calls++;
            if (_domains.TryGetValue(address.ToString(), out string? mapped))
            {
                domain = mapped;
                return true;
            }
            domain = string.Empty;
            return false;
        }
    }
}
