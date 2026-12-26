using System.Diagnostics;
using System.Net;
using System.Text;
using TsubasaSharp.Cli;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Dns;
using TsubasaSharp.L3Vpn;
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
        Assert.Contains("--linux-dns-backend resolvectl|resolvconf", help.Stdout);
        Assert.Contains("--run-seconds", help.Stdout);
        Assert.Contains("--stop-on-stdin-eof", help.Stdout);
        Assert.Contains("--pq off|auto|require", help.Stdout);
        Assert.Contains("--l3 auto|require", help.Stdout);
        Assert.Contains("--ipv6 [auto|off|require]", help.Stdout);
        Assert.Contains("TUN is always Layer 3", help.Stdout);
        Assert.Contains("--l3-vpn is accepted as a no-op", help.Stdout);
        Assert.Contains("--pq off is refused while auto and require", help.Stdout);
        Assert.Contains("IPv6 leak block", help.Stdout);
        Assert.Contains("wintun.dll next to tsubasa-sharp.exe", help.Stdout);
        Assert.Contains("Legacy local-pipeline options", help.Stdout);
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

        CliResult removed = await RunCliAsync(new[] { "tun", "--profile", "missing.json", "--rules", "rules.txt" });
        Assert.Equal(2, removed.ExitCode);
        Assert.Contains("--rules is not supported", removed.Stderr);
        Assert.Contains("No tunnel was started", removed.Stderr);
        Assert.DoesNotContain("tun: running", removed.Stdout);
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

        var negotiation = new TunnelHostException(
            TunnelHostErrorCode.L3VpnNegotiationFailed,
            "The Layer 3 VPN session could not be negotiated before OS tunnel state was applied.",
            new InvalidOperationException("The server offered Layer 3 but the datagram channel is unavailable."));
        Assert.Contains("datagram channel is unavailable", TunCommand.FormatRunFailure(negotiation));
        Assert.Contains("L3VpnNegotiationFailed", TunCommand.FormatRunFailure(negotiation));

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
    public async Task Tun_Prepare_ComposesLayer3Options_WithoutOpeningAnyDevice()
    {
        using var dir = new TempDir();
        string profilePath = SaveTunSampleProfile(dir);
        TunCliOptions parsed = TunCommand.Parse(new[]
        {
            "--profile", profilePath, "--relay-ip", "192.0.2.10",
            "--interface", "tsutest0", "--mtu", "1380", "--journal", Path.Combine(dir.Path, "journal.json"),
            "--wintun-dll", Path.Combine(dir.Path, "wintun.dll"), "--create-adapter",
        });
        using TunPreparedHost prepared = await TunCommand.PrepareAsync(parsed, CancellationToken.None, environment: _ => "tun-sample-credential-9c4e");
        TunnelHostOptions options = prepared.Options;
        Assert.Equal("tsutest0", options.InterfaceName);
        Assert.Equal(1380, options.Mtu);
        Assert.Equal(new[] { "1.1.1.1", "9.9.9.9" }, options.DnsServers.Select(a => a.ToString()).ToArray());
        Assert.Equal(new[] { "192.0.2.10" }, options.RelayBypassAddresses.Select(a => a.ToString()).ToArray());
        Assert.True(options.EnableL3Vpn);
        Assert.False(options.RequireL3Vpn);
        Assert.True(options.EnableFakeIp);
        Assert.False(options.EnableIpv6);
        Assert.Equal(TsubasaSharp.L3Vpn.L3VpnIpv6Mode.Auto, options.L3VpnIpv6Mode);
        Assert.Equal("10.111.222.1", options.TunnelAddress.ToString());
        Assert.Equal("fd74:7375:6261::1", options.L3VpnIpv6Address.ToString());
        Assert.Equal(64, options.L3VpnIpv6PrefixLength);
        Assert.NotNull(options.L3VpnTransportFactory);
        Assert.NotNull(options.RelayClientFactory);
        Assert.NotNull(options.ProxyUdpTransport);
        Assert.Null(options.DnsResolver);
        Assert.Null(options.DnsInterceptor);
        Assert.Null(options.DnsTransportConfig);
        Assert.Empty(options.DnsPolicyRules!);
        CompiledRule onlyRule = Assert.Single(options.RuleEngine!.Rules);
        Assert.Equal(RuleType.Match, onlyRule.Type);
        Assert.Equal(RuleActionKind.Proxy, onlyRule.Action.Kind);
        Assert.Equal(DnsPolicyAction.Proxy, options.DnsPolicyDefaultAction);
        Assert.Equal(new[] { "10.111.222.2" }, options.SystemDnsServers!.Select(static a => a.ToString()).ToArray());
        Assert.Equal(Path.GetFullPath(Path.Combine(dir.Path, "wintun.dll")), options.DeviceOptions.WintunDllPath);
        Assert.Equal(WintunAdapterMode.Create, options.DeviceOptions.WintunMode);
        Assert.Equal(Path.GetFullPath(Path.Combine(dir.Path, "journal.json")), options.JournalPath);
        Assert.Equal(32, prepared.Psk.Length);
        Assert.Equal(LinuxDnsBackend.Resolvectl, options.LinuxDnsBackend);
        Assert.NotNull(options.Platform);
        Assert.True(options.Platform!.SupportsSocketProtection);
        options.Validate();

        Assert.Throws<CommandLineException>(() => TunCommand.Parse(new[] { "--profile", profilePath, "--relay-ip", "not-an-ip" }));
        Assert.Throws<CommandLineException>(() => TunCommand.Parse(new[] { "--profile", profilePath, "--mtu", "100" }));
    }

    [Fact]
    public async Task Tun_Prepare_ResolvesRelayOnce_AndKeepsDefaultRulesOnlyForManagedFallback()
    {
        using var dir = new TempDir();
        string profilePath = SaveTunSampleProfile(dir, serverHost: "relay.tun.example");
        TunCliOptions parsed = TunCommand.Parse(new[] { "--profile", profilePath });
        int resolveCalls = 0;
        using TunPreparedHost prepared = await TunCommand.PrepareAsync(
            parsed, CancellationToken.None,
            resolveHost: _ => { resolveCalls++; return new[] { IPAddress.IPv6Loopback, IPAddress.Parse("192.0.2.44") }; },
            environment: _ => "tun-sample-credential-55f1");
        Assert.Equal(1, resolveCalls);
        TunnelHostOptions options = prepared.Options;
        Assert.Equal(new[] { "192.0.2.44" }, options.RelayBypassAddresses.Select(a => a.ToString()).ToArray());
        Assert.Empty(options.DnsPolicyRules!);
        Assert.Equal(DnsPolicyAction.Proxy, options.DnsPolicyDefaultAction);
        Assert.Equal(RuleActionKind.Proxy, Assert.Single(options.RuleEngine!.Rules).Action.Kind);
        Assert.True(options.EnableL3Vpn);
        Assert.NotNull(options.L3VpnTransportFactory);
    }

    [Fact]
    public async Task Tun_ParsesAndForwardsLinuxDnsBackendAndRunSecondsOptions()
    {
        TunCliOptions defaults = TunCommand.Parse(new[] { "--profile", "profile.json" });
        Assert.Equal(LinuxDnsBackend.Resolvectl, defaults.LinuxDnsBackend);
        Assert.Null(defaults.RunSeconds);
        Assert.Equal(L3VpnIpv6Mode.Auto, defaults.Ipv6Mode);

        TunCliOptions parsed = TunCommand.Parse(new[]
        {
            "--profile", "profile.json", "--linux-dns-backend", "ResolvConf", "--run-seconds", "120",
        });
        Assert.Equal(LinuxDnsBackend.ResolvConf, parsed.LinuxDnsBackend);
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

        using var dir = new TempDir();
        string profilePath = SaveTunSampleProfile(dir);
        var platform = new CliTunFakePlatform(supportsSocketProtection: true);
        using (TunPreparedHost prepared = await TunCommand.PrepareAsync(
            TunCommand.Parse(new[] { "--profile", profilePath, "--relay-ip", "192.0.2.10", "--run-seconds", "5", "--linux-dns-backend", "resolvectl" }),
            CancellationToken.None, environment: _ => "tun-sample-credential-55f1", platform: platform))
        {
            TunnelHostOptions options = prepared.Options;
            Assert.Equal(LinuxDnsBackend.Resolvectl, options.LinuxDnsBackend);
            Assert.Equal(new[] { "192.0.2.10" }, options.RelayBypassAddresses.Select(static a => a.ToString()).ToArray());
            Assert.Same(platform, options.Platform);
        }

        if (!OperatingSystem.IsLinux())
        {
            int resolveCalls = 0;
            CommandLineException nonLinux = await Assert.ThrowsAsync<CommandLineException>(() => TunCommand.PrepareAsync(
                TunCommand.Parse(new[] { "--profile", profilePath, "--relay-ip", "192.0.2.10", "--linux-dns-backend", "resolvconf" }),
                CancellationToken.None,
                resolveHost: _ => { resolveCalls++; return new[] { IPAddress.Parse("192.0.2.44") }; },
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
