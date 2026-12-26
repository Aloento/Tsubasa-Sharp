using System.Diagnostics;
using System.Text;
using TsubasaSharp.Cli;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Dns;
using TsubasaSharp.Rules;
using TsubasaSharp.Tun;
using TsubasaSharp.Tun.Runtime;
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
        Assert.Contains("--linux-dns-backend resolvectl|resolvconf", help.Stdout);
        Assert.Contains("--system-dns", help.Stdout);
        Assert.Contains("--run-seconds", help.Stdout);
        Assert.Contains("--stop-on-stdin-eof", help.Stdout);
        Assert.Contains("MATCH,DIRECT is accepted only", help.Stdout);
        Assert.Contains("Non-MATCH DIRECT is refused", help.Stdout);
        Assert.Contains("resolvconf is Linux-only", help.Stdout);
        Assert.Contains("--pq off|auto|require", help.Stdout);
        Assert.Contains("--l3-vpn requires the TSMS/1 stream layer", help.Stdout);
        Assert.Contains("--pq off is refused while auto and require are satisfied by look", help.Stdout);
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
        Assert.Contains("wintun.dll bundled next to tsubasa-sharp.exe", help.Stdout);
    }

    [Fact]
    public void Tun_RunFailure_SurfacesDeviceOpenDetail_ForGuiAndInteractiveUsers()
    {
        var missing = new TunnelHostException(
            TunnelHostErrorCode.DeviceOpenFailed,
            "The TUN device could not be opened.",
            new DllNotFoundException("Could not find 'wintun.dll' next to the application at 'C:\\app\\'."));
        string line = TunCommand.FormatRunFailure(missing);
        Assert.Equal(
            "tsubasa-sharp: E_TUN_RUN_FAILED: DeviceOpenFailed: The TUN device could not be opened. Could not find 'wintun.dll' next to the application at 'C:\\app\\'.",
            line);
        Assert.DoesNotContain("\n", line);

        var denied = new TunnelHostException(
            TunnelHostErrorCode.DeviceOpenFailed,
            "The TUN device could not be opened.",
            new TunDeviceException("WintunCreateAdapter(\"tsubasa0\", tunnelType=\"TsubasaSharp\") failed: Windows error 5 (Access is denied)."));
        Assert.Contains("WintunCreateAdapter", TunCommand.FormatRunFailure(denied));
        Assert.Contains("Windows error 5", TunCommand.FormatRunFailure(denied));

        var unrelated = new TunnelHostException(
            TunnelHostErrorCode.PlatformApplyFailed,
            "The OS interface, route and DNS changes could not be applied.",
            new InvalidOperationException("internal detail"));
        Assert.DoesNotContain("internal detail", TunCommand.FormatRunFailure(unrelated));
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
        Assert.Equal(LinuxDnsBackend.Resolvectl, options.LinuxDnsBackend);
        Assert.Equal(new[] { "10.111.222.2" }, options.SystemDnsServers!.Select(static a => a.ToString()).ToArray());
        Assert.Equal(DnsPolicyAction.Proxy, options.DnsPolicyDefaultAction);
        Assert.True(options.EnablePlatformSocketProtection);
        Assert.NotNull(options.Platform);
        Assert.True(options.Platform!.SupportsSocketProtection);

        Assert.Throws<CommandLineException>(() => TunCommand.Parse(new[] { "--profile", profilePath, "--relay-ip", "not-an-ip" }));
        Assert.Throws<CommandLineException>(() => TunCommand.Parse(new[] { "--profile", profilePath, "--mtu", "100" }));
        Assert.Throws<CommandLineException>(() => TunCommand.Parse(new[] { "--profile", profilePath, "--dns", "dns.example" }));
    }

    [Fact]
    public async Task Tun_RejectsDomainDirectRulesBeforeResolvingOrOpeningDeviceEvenWithSocketProtection()
    {
        using var dir = new TempDir();
        string profilePath = SaveTunSampleProfile(dir, serverHost: "relay.tun.example");
        string rulesPath = Path.Combine(dir.Path, "direct-rules.txt");
        File.WriteAllText(rulesPath, "GROUP g type=manual nodes=relay selected=relay\nRULE DOMAIN-SUFFIX,direct.example,DIRECT\nRULE MATCH,PROXY(g)\n");
        TunCliOptions parsed = TunCommand.Parse(new[] { "--profile", profilePath, "--rules", rulesPath });
        int resolveCalls = 0;
        var platform = new CliTunFakePlatform(supportsSocketProtection: true);
        CliOperationException error = await Assert.ThrowsAsync<CliOperationException>(() => TunCommand.PrepareAsync(
            parsed, CancellationToken.None,
            resolveHost: _ => { resolveCalls++; return new[] { System.Net.IPAddress.Parse("192.0.2.44") }; },
            environment: _ => "tun-sample-credential-55f1",
            platform: platform));
        Assert.Equal("E_TUN_RULES_UNSUPPORTED", error.Code);
        Assert.Contains("domain-dependent DIRECT is not supported", error.Message);
        Assert.Contains("No tunnel was started", error.Message);
        Assert.Equal(0, resolveCalls);
        Assert.Equal(0, platform.CaptureCalls);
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

    [Fact]
    public async Task Tun_AcceptsFinalMatchDirectOnlyWhenPlatformSupportsSocketProtection()
    {
        using var dir = new TempDir();
        string profilePath = SaveTunSampleProfile(dir, serverHost: "relay.tun.example");
        string rulesPath = Path.Combine(dir.Path, "match-direct-rules.txt");
        File.WriteAllText(rulesPath, "GROUP g type=manual nodes=relay selected=relay\nRULE MATCH,DIRECT\n");
        TunCliOptions parsed = TunCommand.Parse(new[] { "--profile", profilePath, "--rules", rulesPath });

        var supporting = new CliTunFakePlatform(supportsSocketProtection: true);
        int resolveCalls = 0;
        using (TunPreparedHost prepared = await TunCommand.PrepareAsync(
            parsed, CancellationToken.None,
            resolveHost: _ => { resolveCalls++; return new[] { System.Net.IPAddress.Parse("192.0.2.44") }; },
            environment: _ => "tun-sample-credential-55f1",
            platform: supporting))
        {
            TunnelHostOptions options = prepared.Options;
            Assert.Equal(1, resolveCalls);
            Assert.Same(supporting, options.Platform);
            Assert.True(options.EnablePlatformSocketProtection);
            Assert.True(options.EnableDirectTcp);
            Assert.True(options.EnableDirectUdpTransport);
            Assert.Equal(DnsPolicyAction.Direct, options.DnsPolicyDefaultAction);
            Assert.Empty(options.DnsPolicyRules!);
            CompiledRule rule = Assert.Single(options.RuleEngine!.Rules);
            Assert.Equal(RuleType.Match, rule.Type);
            Assert.Equal(RuleActionKind.Direct, rule.Action.Kind);
            Assert.Equal(new[] { "192.0.2.44" }, options.RelayBypassAddresses.Select(static a => a.ToString()).ToArray());
        }
        Assert.Equal(0, supporting.CaptureCalls);

        var unsupported = new CliTunFakePlatform(supportsSocketProtection: false);
        int refusedResolveCalls = 0;
        CliOperationException error = await Assert.ThrowsAsync<CliOperationException>(() => TunCommand.PrepareAsync(
            parsed, CancellationToken.None,
            resolveHost: _ => { refusedResolveCalls++; return new[] { System.Net.IPAddress.Parse("192.0.2.44") }; },
            environment: _ => "tun-sample-credential-55f1",
            platform: unsupported));
        Assert.Equal("E_TUN_RULES_UNSUPPORTED", error.Code);
        Assert.Contains("cannot construct captured-upstream socket protection", error.Message);
        Assert.Contains("No tunnel was started", error.Message);
        Assert.Equal(0, refusedResolveCalls);
        Assert.Equal(0, unsupported.CaptureCalls);
    }

    [Fact]
    public async Task Tun_AcceptsMatchDirectOnTheDefaultRealPlatformWithoutStartingAProcess()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
            return;
        using var dir = new TempDir();
        string profilePath = SaveTunSampleProfile(dir, serverHost: "relay.tun.example");
        string rulesPath = Path.Combine(dir.Path, "match-direct-rules.txt");
        File.WriteAllText(rulesPath, "GROUP g type=manual nodes=relay selected=relay\nRULE MATCH,DIRECT\n");
        TunCliOptions parsed = TunCommand.Parse(new[] { "--profile", profilePath, "--rules", rulesPath });
        using TunPreparedHost prepared = await TunCommand.PrepareAsync(
            parsed, CancellationToken.None,
            resolveHost: _ => new[] { System.Net.IPAddress.Parse("192.0.2.44") },
            environment: _ => "tun-sample-credential-55f1");
        TunnelHostOptions options = prepared.Options;
        Assert.NotNull(options.Platform);
        Assert.True(options.Platform!.SupportsSocketProtection);
        Assert.Equal(LinuxDnsBackend.Resolvectl, options.LinuxDnsBackend);
        Assert.Equal(DnsPolicyAction.Direct, options.DnsPolicyDefaultAction);
        Assert.Empty(options.DnsPolicyRules!);
        Assert.Equal(RuleActionKind.Direct, Assert.Single(options.RuleEngine!.Rules).Action.Kind);
        Assert.Equal(new[] { "10.111.222.2" }, options.SystemDnsServers!.Select(static a => a.ToString()).ToArray());
    }

    [Fact]
    public async Task Tun_ParsesAndForwardsResolvConfSystemDnsAndRunSecondsOptions()
    {
        TunCliOptions defaults = TunCommand.Parse(new[] { "--profile", "profile.json" });
        Assert.Equal(LinuxDnsBackend.Resolvectl, defaults.LinuxDnsBackend);
        Assert.Null(defaults.SystemDnsServers);
        Assert.Null(defaults.RunSeconds);

        TunCliOptions parsed = TunCommand.Parse(new[]
        {
            "--profile", "profile.json", "--linux-dns-backend", "ResolvConf",
            "--system-dns", "10.111.222.2", "--run-seconds", "120",
        });
        Assert.Equal(LinuxDnsBackend.ResolvConf, parsed.LinuxDnsBackend);
        Assert.Equal(new[] { "10.111.222.2" }, parsed.SystemDnsServers!.Select(static a => a.ToString()).ToArray());
        Assert.Equal(120, parsed.RunSeconds);

        TunCliOptions defaultStdin = TunCommand.Parse(new[] { "--profile", "profile.json" });
        Assert.False(defaultStdin.StopOnStdinEof);
        TunCliOptions optInStdin = TunCommand.Parse(new[] { "--profile", "profile.json", "--stop-on-stdin-eof" });
        Assert.True(optInStdin.StopOnStdinEof);
        Assert.Throws<CommandLineException>(() => TunCommand.Parse(new[] { "--profile", "profile.json", "--stop-on-stdin-eof=1" }));

        foreach (string invalid in new[] { "bogus", "0", "99", "1", "" })
            Assert.Throws<CommandLineException>(() => TunCommand.Parse(new[] { "--profile", "profile.json", "--linux-dns-backend", invalid }));
        foreach (string invalid in new[] { "0", "-1", "86401", "abc", "1.5", "" })
            Assert.Throws<CommandLineException>(() => TunCommand.Parse(new[] { "--profile", "profile.json", "--run-seconds", invalid }));
        Assert.Throws<CommandLineException>(() => TunCommand.Parse(new[] { "--profile", "profile.json", "--system-dns", "2001:db8::1" }));
        Assert.Throws<CommandLineException>(() => TunCommand.Parse(new[] { "--profile", "profile.json", "--system-dns", "" }));

        using var dir = new TempDir();
        string profilePath = SaveTunSampleProfile(dir);
        var platform = new CliTunFakePlatform(supportsSocketProtection: true);
        using (TunPreparedHost prepared = await TunCommand.PrepareAsync(
            TunCommand.Parse(new[] { "--profile", profilePath, "--relay-ip", "192.0.2.10", "--system-dns", "10.111.222.2", "--run-seconds", "5", "--linux-dns-backend", "resolvectl" }),
            CancellationToken.None, environment: _ => "tun-sample-credential-55f1", platform: platform))
        {
            TunnelHostOptions options = prepared.Options;
            Assert.Equal(LinuxDnsBackend.Resolvectl, options.LinuxDnsBackend);
            Assert.Equal(new[] { "10.111.222.2" }, options.SystemDnsServers!.Select(static a => a.ToString()).ToArray());
            Assert.Equal(new[] { "1.1.1.1", "9.9.9.9" }, options.DnsServers.Select(static a => a.ToString()).ToArray());
            Assert.Equal(new[] { "192.0.2.10" }, options.RelayBypassAddresses.Select(static a => a.ToString()).ToArray());
            Assert.Same(platform, options.Platform);
        }

        CommandLineException outsideSubnet = await Assert.ThrowsAsync<CommandLineException>(() => TunCommand.PrepareAsync(
            TunCommand.Parse(new[] { "--profile", profilePath, "--relay-ip", "192.0.2.10", "--system-dns", "192.0.2.53" }),
            CancellationToken.None, environment: _ => "tun-sample-credential-55f1", platform: platform));
        Assert.Contains("invalid tun options", outsideSubnet.Message);
        Assert.Contains("SystemDnsServers", outsideSubnet.Message);

        if (!OperatingSystem.IsLinux())
        {
            int resolveCalls = 0;
            CommandLineException nonLinux = await Assert.ThrowsAsync<CommandLineException>(() => TunCommand.PrepareAsync(
                TunCommand.Parse(new[] { "--profile", profilePath, "--relay-ip", "192.0.2.10", "--linux-dns-backend", "resolvconf" }),
                CancellationToken.None,
                resolveHost: _ => { resolveCalls++; return new[] { System.Net.IPAddress.Parse("192.0.2.44") }; },
                environment: _ => "tun-sample-credential-55f1", platform: platform));
            Assert.Contains("only supported on Linux", nonLinux.Message);
            Assert.Contains("No tunnel was started", nonLinux.Message);
            Assert.Equal(0, resolveCalls);
        }
        else
        {
            using TunPreparedHost prepared = await TunCommand.PrepareAsync(
                TunCommand.Parse(new[] { "--profile", profilePath, "--relay-ip", "192.0.2.10", "--linux-dns-backend", "resolvconf" }),
                CancellationToken.None, environment: _ => "tun-sample-credential-55f1", platform: platform);
            Assert.Equal(LinuxDnsBackend.ResolvConf, prepared.Options.LinuxDnsBackend);
            Assert.Same(platform, prepared.Options.Platform);
        }
    }

    [Fact]
    public async Task Tun_Run_seconds_links_a_timeout_and_rejects_out_of_range_values()
    {
        using var outer = new CancellationTokenSource();
        Assert.Null(TunCommand.CreateRunCancellation(outer.Token, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => TunCommand.CreateRunCancellation(outer.Token, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => TunCommand.CreateRunCancellation(outer.Token, 86401));

        using CancellationTokenSource finite = TunCommand.CreateRunCancellation(outer.Token, 1)!;
        using var other = new CancellationTokenSource();
        using CancellationTokenSource linkedToOuter = TunCommand.CreateRunCancellation(other.Token, 60)!;
        Assert.False(finite.IsCancellationRequested);
        other.Cancel();
        Assert.True(linkedToOuter.IsCancellationRequested);
        for (int i = 0; i < 50 && !finite.IsCancellationRequested; i++)
            await Task.Delay(100);
        Assert.True(finite.IsCancellationRequested);
    }

    [Fact]
    public void Tun_Parse_DefaultsToManagedDataPlane_AndRejectsRemovedNetstackOptions()
    {
        TunCliOptions defaults = TunCommand.Parse(["--profile", "profile.json"]);
        Assert.False(defaults.EnableIpv6);

        TunCliOptions ipv6 = TunCommand.Parse(["--profile", "profile.json", "--ipv6"]);
        Assert.True(ipv6.EnableIpv6);

        (string[] Args, string Option)[] removed =
        [
            (new[] { "--netstack", "gvisor" }, "--netstack"),
            (new[] { "--netstack", "managed" }, "--netstack"),
            (new[] { "--netstack=lwip" }, "--netstack"),
            (new[] { "--gvisor-helper", "C:/tools/gvisor-helper.exe" }, "--gvisor-helper"),
            (new[] { "--gvisor-helper=helper" }, "--gvisor-helper"),
        ];
        foreach ((string[] extra, string option) in removed)
        {
            string[] args = new[] { "--profile", "profile.json" }.Concat(extra).ToArray();
            CommandLineException ex = Assert.Throws<CommandLineException>(() => TunCommand.Parse(args));
            Assert.Contains(option + ": this option was removed", ex.Message, StringComparison.Ordinal);
            Assert.Contains("built-in in-process managed netstack", ex.Message, StringComparison.Ordinal);
            Assert.Contains("No tunnel was started", ex.Message, StringComparison.Ordinal);
        }

        Assert.Throws<CommandLineException>(() => TunCommand.Parse(["--profile", "profile.json", "--ipv6", "true"]));
    }

    [Fact]
    public async Task Tun_StdinWatcher_StopsOnlyOnEofOrItsOwnCancellation()
    {
        using var eofSession = new CancellationTokenSource();
        await TunCommand.WatchStandardInputEofAsync(new StringReader("ignored stdin data\n"), eofSession, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(eofSession.IsCancellationRequested);

        using var liveSession = new CancellationTokenSource();
        using var readCancellation = new CancellationTokenSource();
        Task watch = TunCommand.WatchStandardInputEofAsync(new SilentTextReader(), liveSession, readCancellation.Token);
        await readCancellation.CancelAsync();
        await watch.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(liveSession.IsCancellationRequested);
    }

    private sealed class SilentTextReader : TextReader
    {
        public override async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return 0;
        }
    }

    [Fact]
    public async Task Tun_RunAsync_FailedPreparation_CancelsPendingStdinRead()
    {
        var reader = new PendingTextReader();
        string missing = Path.Combine(Path.GetTempPath(), "tsubasa-tun-missing-" + Guid.NewGuid().ToString("N") + ".json");
        await Assert.ThrowsAnyAsync<Exception>(() => TunCommand.RunAsync(
            new[] { "--profile", missing, "--stop-on-stdin-eof" },
            TextWriter.Null, TextWriter.Null, CancellationToken.None, standardInput: reader)).WaitAsync(TimeSpan.FromSeconds(5));
        await reader.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await reader.ReadCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    private sealed class PendingTextReader : TextReader
    {
        public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReadCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            ReadStarted.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                ReadCancelled.TrySetResult();
                throw;
            }
            return 0;
        }
    }

    [Fact]
    public async Task Tun_Subprocess_OpenStdinWithStopFlag_DoesNotBlockPreparationFailure()
    {
        string executable = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "TsubasaSharp.Cli.exe" : "TsubasaSharp.Cli");
        Assert.True(File.Exists(executable), $"CLI host not found next to the test assembly: {executable}");
        string missing = Path.Combine(Path.GetTempPath(), "tsubasa-tun-missing-" + Guid.NewGuid().ToString("N") + ".json");
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        };
        info.ArgumentList.Add("tun");
        info.ArgumentList.Add("--profile");
        info.ArgumentList.Add(missing);
        info.ArgumentList.Add("--stop-on-stdin-eof");
        using Process process = Process.Start(info) ?? throw new InvalidOperationException("failed to spawn the CLI process");
        try
        {
            // Deliberately keep the stdin pipe open: Console.In.ReadAsync blocks synchronously on
            // redirected console input in the BCL. A configuration failure must still exit promptly.
            Task exit = process.WaitForExitAsync();
            try { await exit.WaitAsync(TimeSpan.FromSeconds(15)); }
            catch (TimeoutException)
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception) { }
                throw new Xunit.Sdk.XunitException("TUN process blocked on standard input before reporting a configuration failure.");
            }
            string stderr = await process.StandardError.ReadToEndAsync();
            Assert.NotEqual(0, process.ExitCode);
            Assert.DoesNotContain("Unhandled exception", stderr, StringComparison.Ordinal);
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception) { }
            }
        }
    }

    private sealed class CliTunFakePlatform : ITunnelPlatform
    {
        public CliTunFakePlatform(bool supportsSocketProtection) => SupportsSocketProtection = supportsSocketProtection;
        public string Id => "cli-tun-fake-platform";
        public bool SupportsSocketProtection { get; }
        public int CaptureCalls { get; private set; }

        public ValueTask<TunnelPlatformSnapshot> CaptureAsync(TunnelPlatformRequest request, CancellationToken cancellationToken = default)
        {
            CaptureCalls++;
            throw new InvalidOperationException("Prepare must not capture or mutate OS state.");
        }

        public ValueTask ApplyAsync(TunnelPlatformSnapshot original, TunnelPlatformRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Prepare must not capture or mutate OS state.");

        public ValueTask RestoreAsync(TunnelPlatformSnapshot original, TunnelPlatformRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Prepare must not capture or mutate OS state.");
    }
}
