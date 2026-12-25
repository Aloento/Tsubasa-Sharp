using TsubasaSharp.Cli;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Dns;
using TsubasaSharp.Rules;
using TsubasaSharp.Tun;
using TsubasaSharp.TunnelHost;

namespace TsubasaSharp.Protocol.Tests;

public sealed partial class CliServerProductTests
{
    private static string SaveTunSampleProfile(TempDir dir, string? environmentName = null, string serverHost = "192.0.2.10")
    {
        ClientProfile profile = ClientProfile.Basic with
        {
            Name = "tun-sample-profile",
            ServerHost = serverHost,
            ServerPort = 443,
            PasswordEnvironmentVariable = environmentName ?? "TSUBASA_TUN_SAMPLE_ENV",
        };
        profile.Validate();
        string path = Path.Combine(dir.Path, "tun-profile.json");
        new ProfileStore(path).Save(profile);
        return path;
    }

    [Fact]
    public async Task Tun_HelpAndUsageErrors_AreStableAndSecretFree()
    {
        CliResult help = await RunCliAsync(new[] { "tun", "--help" });
        Assert.Equal(0, help.ExitCode);
        Assert.Contains("tsubasa-sharp tun --profile PATH", help.Stdout);
        Assert.Contains("E_TUN_RULES_UNSUPPORTED", help.Stdout);
        Assert.Equal(string.Empty, help.Stderr);

        CliResult general = await RunCliAsync(new[] { "--help" });
        Assert.Equal(0, general.ExitCode);
        Assert.Contains("tsubasa-sharp tun --profile PATH", general.Stdout);

        CliResult missing = await RunCliAsync(new[] { "tun" });
        Assert.Equal(2, missing.ExitCode);
        Assert.Contains("--profile", missing.Stderr);
        Assert.Contains("tun --help", missing.Stderr);

        const string sampleValue = "tun-sample-never-print-4a8c";
        CliResult unknown = await RunCliAsync(new[] { "tun", "--password", sampleValue, "--bogus" });
        Assert.Equal(2, unknown.ExitCode);
        Assert.Contains("unknown option '--bogus'", unknown.Stderr);
        Assert.DoesNotContain(sampleValue, unknown.Stdout);
        Assert.DoesNotContain(sampleValue, unknown.Stderr);
    }

    [Fact]
    public async Task Tun_MissingEnvironmentCredential_IsUsageErrorWithoutStarting()
    {
        using var dir = new TempDir();
        string environmentName = "TSUBASA_TUN_ABSENT_" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        string profilePath = SaveTunSampleProfile(dir, environmentName);
        CliResult result = await RunCliAsync(new[] { "tun", "--profile", profilePath, "--relay-ip", "192.0.2.10" });
        Assert.Equal(2, result.ExitCode);
        Assert.Contains(environmentName, result.Stderr);
        Assert.Contains("missing password", result.Stderr);
        Assert.DoesNotContain("tun: running", result.Stdout);
    }

    [Fact]
    public async Task Tun_RejectsRulesTheDnsBridgeCannotRepresent_AndStartsNothing()
    {
        using var dir = new TempDir();
        string profilePath = SaveTunSampleProfile(dir);
        string rulesPath = Path.Combine(dir.Path, "rules.txt");
        string sampleValue = "tun-invalid-rules-sample-71b2";

        File.WriteAllText(rulesPath, "GROUP g type=manual nodes=relay selected=relay\nRULE DOMAIN-KEYWORD,sample,DIRECT\nRULE MATCH,PROXY(g)\n");
        CliResult unsupported = await RunCliAsync(new[] { "tun", "--profile", profilePath, "--password", sampleValue, "--rules", rulesPath, "--relay-ip", "192.0.2.10" });
        Assert.Equal(1, unsupported.ExitCode);
        Assert.Contains("E_TUN_RULES_UNSUPPORTED", unsupported.Stderr);
        Assert.Contains("No tunnel was started", unsupported.Stderr);
        Assert.DoesNotContain(sampleValue, unsupported.Stdout);
        Assert.DoesNotContain(sampleValue, unsupported.Stderr);
        Assert.DoesNotContain("tun: running", unsupported.Stdout);

        File.WriteAllText(rulesPath, "THIS IS NOT A RULE\n");
        CliResult invalid = await RunCliAsync(new[] { "tun", "--profile", profilePath, "--password", sampleValue, "--rules", rulesPath, "--relay-ip", "192.0.2.10" });
        Assert.Equal(1, invalid.ExitCode);
        Assert.Contains("E_TUN_RULES_INVALID", invalid.Stderr);
        Assert.DoesNotContain(sampleValue, invalid.Stdout);
        Assert.DoesNotContain(sampleValue, invalid.Stderr);
        Assert.DoesNotContain("tun: running", invalid.Stdout);

        CliResult missing = await RunCliAsync(new[] { "tun", "--profile", profilePath, "--password", sampleValue, "--rules", Path.Combine(dir.Path, "absent.txt"), "--relay-ip", "192.0.2.10" });
        Assert.Equal(1, missing.ExitCode);
        Assert.Contains("E_TUN_RULES_UNREADABLE", missing.Stderr);
        Assert.DoesNotContain(sampleValue, missing.Stdout);
        Assert.DoesNotContain(sampleValue, missing.Stderr);
    }

    [Fact]
    public async Task Tun_Prepare_ComposesFailClosedOptions_WithoutOpeningAnyDevice()
    {
        using var dir = new TempDir();
        string profilePath = SaveTunSampleProfile(dir);
        TunCliOptions parsed = TunCommand.Parse(new[]
        {
            "--profile", profilePath, "--relay-ip", "192.0.2.10", "--dns", "1.1.1.1, 9.9.9.9,1.1.1.1",
            "--interface", "tsutest0", "--mtu", "1380", "--journal", Path.Combine(dir.Path, "journal.json"),
            "--wintun-dll", Path.Combine(dir.Path, "wintun.dll"), "--create-adapter",
        });
        using TunPreparedHost prepared = await TunCommand.PrepareAsync(parsed, CancellationToken.None, environment: _ => "tun-sample-credential-9c4e");
        TunnelHostOptions options = prepared.Options;
        Assert.Equal("tsutest0", options.InterfaceName);
        Assert.Equal(1380, options.Mtu);
        Assert.Equal(new[] { "1.1.1.1", "9.9.9.9" }, options.DnsServers.Select(a => a.ToString()).ToArray());
        Assert.Equal(new[] { "192.0.2.10" }, options.RelayBypassAddresses.Select(a => a.ToString()).ToArray());
        Assert.True(options.EnableFakeIp);
        Assert.Null(options.DnsResolver);
        Assert.Null(options.DnsInterceptor);
        Assert.Empty(options.DnsPolicyRules!);
        CompiledRule onlyRule = Assert.Single(options.RuleEngine!.Rules);
        Assert.Equal(RuleType.Match, onlyRule.Type);
        Assert.Equal(RuleActionKind.Proxy, onlyRule.Action.Kind);
        Assert.NotNull(options.RelayClientFactory);
        Assert.Equal(Path.GetFullPath(Path.Combine(dir.Path, "wintun.dll")), options.DeviceOptions.WintunDllPath);
        Assert.Equal(WintunAdapterMode.Create, options.DeviceOptions.WintunMode);
        Assert.Equal(Path.GetFullPath(Path.Combine(dir.Path, "journal.json")), options.JournalPath);
        Assert.Equal(32, prepared.Psk.Length);

        Assert.Throws<CommandLineException>(() => TunCommand.Parse(new[] { "--profile", profilePath, "--relay-ip", "not-an-ip" }));
        Assert.Throws<CommandLineException>(() => TunCommand.Parse(new[] { "--profile", profilePath, "--mtu", "100" }));
        Assert.Throws<CommandLineException>(() => TunCommand.Parse(new[] { "--profile", profilePath, "--dns", "dns.example" }));
    }

    [Fact]
    public async Task Tun_RejectsDirectRulesBeforeResolvingOrOpeningDevice()
    {
        using var dir = new TempDir();
        string profilePath = SaveTunSampleProfile(dir, serverHost: "relay.tun.example");
        string rulesPath = Path.Combine(dir.Path, "direct-rules.txt");
        File.WriteAllText(rulesPath, "GROUP g type=manual nodes=relay selected=relay\nRULE DOMAIN-SUFFIX,direct.example,DIRECT\nRULE MATCH,PROXY(g)\n");
        TunCliOptions parsed = TunCommand.Parse(new[] { "--profile", profilePath, "--rules", rulesPath });
        int resolveCalls = 0;
        CliOperationException error = await Assert.ThrowsAsync<CliOperationException>(() => TunCommand.PrepareAsync(
            parsed, CancellationToken.None,
            resolveHost: _ => { resolveCalls++; return new[] { System.Net.IPAddress.Parse("192.0.2.44") }; },
            environment: _ => "tun-sample-credential-55f1"));
        Assert.Equal("E_TUN_RULES_UNSUPPORTED", error.Code);
        Assert.Contains("no socket protector", error.Message);
        Assert.Equal(0, resolveCalls);
    }

    [Fact]
    public async Task Tun_Prepare_TranslatesProxyAndRejectRulesAndResolvesRelayOnce()
    {
        using var dir = new TempDir();
        string profilePath = SaveTunSampleProfile(dir, serverHost: "relay.tun.example");
        string rulesPath = Path.Combine(dir.Path, "proxied-rules.txt");
        File.WriteAllText(rulesPath, "GROUP g type=manual nodes=relay selected=relay\nRULE DOMAIN,proxied.example,PROXY(g)\nRULE DOMAIN,blocked.example,REJECT\nRULE MATCH,REJECT\n");
        TunCliOptions parsed = TunCommand.Parse(new[] { "--profile", profilePath, "--rules", rulesPath });
        int resolveCalls = 0;
        using TunPreparedHost prepared = await TunCommand.PrepareAsync(
            parsed, CancellationToken.None,
            resolveHost: _ => { resolveCalls++; return new[] { System.Net.IPAddress.IPv6Loopback, System.Net.IPAddress.Parse("192.0.2.44") }; },
            environment: _ => "tun-sample-credential-55f1");
        Assert.Equal(1, resolveCalls);
        TunnelHostOptions options = prepared.Options;
        Assert.Equal(new[] { "192.0.2.44" }, options.RelayBypassAddresses.Select(a => a.ToString()).ToArray());
        Assert.Equal(3, options.RuleEngine!.Rules.Count);
        Assert.NotNull(options.DnsPolicyRules);
        Assert.Equal(2, options.DnsPolicyRules!.Count);
        Assert.Equal(DnsPolicyAction.Proxy, options.DnsPolicyRules[0].Action);
        Assert.Equal(DnsPolicyAction.Block, options.DnsPolicyRules[1].Action);
        Assert.Equal("proxied.example", options.DnsPolicyRules[0].Pattern);
        Assert.Equal("blocked.example", options.DnsPolicyRules[1].Pattern);
    }
}
