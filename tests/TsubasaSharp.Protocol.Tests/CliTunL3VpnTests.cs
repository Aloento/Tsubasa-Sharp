using System.Net;
using TsubasaSharp.Cli;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Dns;
using TsubasaSharp.Protocol;
using TsubasaSharp.Tun.Runtime;
using TsubasaSharp.TunnelHost;

namespace TsubasaSharp.Protocol.Tests;

public sealed partial class CliServerProductTests
{
    [Fact]
    public async Task Tun_L3Vpn_Prepare_ProducesManagedRawPacketTunnelOptions()
    {
        using var dir = new TempDir();
        string profilePath = SaveTunSampleProfile(dir);
        TunCliOptions parsed = TunCommand.Parse(new[]
        {
            "--profile", profilePath, "--relay-ip", "192.0.2.10", "--l3-vpn",
            "--l3-address", "10.44.0.2", "--ipv6", "--l3-ipv6-address", "fd44::2", "--mtu", "1280",
        });

        using TunPreparedHost prepared = await TunCommand.PrepareAsync(
            parsed, CancellationToken.None, environment: _ => "tun-l3-sample-credential-01");
        TunnelHostOptions options = prepared.Options;

        Assert.True(options.EnableL3Vpn);
        Assert.Equal("10.44.0.2", options.TunnelAddress.ToString());
        Assert.Equal("fd44::2", options.Ipv6TunnelAddress.ToString());
        Assert.True(options.EnableIpv6);
        Assert.Equal(1280, options.Mtu);
        Assert.False(options.EnableFakeIp);
        Assert.Equal(TunNetstack.Managed, options.Netstack);
        Assert.Null(options.RuleEngine);
        Assert.Null(options.RuleText);
        Assert.Null(options.DnsTransportConfig);
        Assert.Null(options.DnsInterceptor);
        Assert.Null(options.DnsResolver);
        Assert.Null(options.ProxyUdpTransport);
        Assert.Null(options.GvisorHelperPath);
        Assert.Null(options.DnsPolicyRules);
        Assert.Equal(DnsPolicyAction.Direct, options.DnsPolicyDefaultAction);
        Assert.NotNull(options.RelayClientFactory);
        Assert.Equal(new[] { "192.0.2.10" }, options.RelayBypassAddresses.Select(a => a.ToString()).ToArray());
        options.Validate();
    }

    [Fact]
    public void Tun_L3Vpn_Parse_RejectsUnsafeOrConflictingFlags()
    {
        using var dir = new TempDir();
        string profilePath = SaveTunSampleProfile(dir);
        TunCliOptions legacy = TunCommand.Parse(new[] { "--profile", profilePath });
        Assert.False(legacy.L3Vpn);

        CommandLineException noOptIn = Assert.Throws<CommandLineException>(() =>
            TunCommand.Parse(new[] { "--profile", profilePath, "--l3-address", "10.44.0.2" }));
        Assert.Contains("require --l3-vpn", noOptIn.Message);

        (string[] Extra, string Expected)[] cases =
        [
            (new[] { "--l3-vpn", "--rules", Path.Combine(dir.Path, "rules.txt") }, "cannot be combined with --rules"),
            (new[] { "--l3-vpn", "--netstack", "gvisor" }, "managed data plane"),
            (new[] { "--l3-vpn", "--l3-ipv6-address", "fd44::2" }, "requires --ipv6"),
            (new[] { "--l3-vpn", "--dns-protocol", "tcp" }, "only --dns-protocol udp"),
            (new[] { "--l3-vpn", "--l3-address", "fd44::2" }, "expected a unicast IPv4"),
            (new[] { "--l3-vpn", "--l3-address", "0.0.0.0" }, "expected a unicast IPv4"),
            (new[] { "--l3-vpn", "--l3-address", "224.0.0.1" }, "expected a unicast IPv4"),
            (new[] { "--l3-vpn", "--ipv6", "--l3-ipv6-address", "::" }, "expected a unicast IPv6"),
            (new[] { "--l3-vpn", "--ipv6", "--l3-ipv6-address", "not-an-ip" }, "expected a unicast IPv6"),
        ];
        foreach ((string[] extra, string expected) in cases)
        {
            string[] args = new[] { "--profile", profilePath }.Concat(extra).ToArray();
            CommandLineException ex = Assert.Throws<CommandLineException>(() => TunCommand.Parse(args));
            Assert.Contains(expected, ex.Message);
        }
    }

    private static string SaveTunProfile(TempDir dir, ClientProfile profile)
    {
        profile.Validate();
        string path = Path.Combine(dir.Path, "tun-profile.json");
        new ProfileStore(path).Save(profile);
        return path;
    }

    [Fact]
    public async Task Tun_L3Vpn_RejectsUpstreamStreamsProfileBeforeResolvingOrOpeningAnyDevice()
    {
        using var dir = new TempDir();
        string profilePath = SaveTunProfile(dir, ClientProfile.Basic with
        {
            Name = "tun-l3-upstream-profile",
            ServerHost = "192.0.2.10",
            UpstreamStreams = true,
        });
        TunCliOptions parsed = TunCommand.Parse(new[] { "--profile", profilePath, "--l3-vpn" });
        var platform = new CliTunFakePlatform(supportsSocketProtection: true);
        int resolveCalls = 0;

        CommandLineException error = await Assert.ThrowsAsync<CommandLineException>(() => TunCommand.PrepareAsync(
            parsed, CancellationToken.None,
            resolveHost: _ => { resolveCalls++; return new[] { IPAddress.Parse("192.0.2.44") }; },
            environment: _ => "tun-l3-upstream-credential-71",
            platform: platform));

        Assert.Contains("--l3-vpn requires the TSMS/1 stream layer", error.Message);
        Assert.Contains("upstreamStreams=true", error.Message);
        Assert.Contains("No tunnel was started", error.Message);
        Assert.Equal(0, resolveCalls);
        Assert.Equal(0, platform.CaptureCalls);
    }

    [Fact]
    public void Tun_Parse_PostQuantumPolicy_DefaultsToAutoAndAcceptsAllValues()
    {
        using var dir = new TempDir();
        string profilePath = SaveTunSampleProfile(dir);
        Assert.Equal(PostQuantumPolicy.Opportunistic, TunCommand.Parse(new[] { "--profile", profilePath }).PostQuantum);
        Assert.Equal(PostQuantumPolicy.Disabled, TunCommand.Parse(new[] { "--profile", profilePath, "--pq", "off" }).PostQuantum);
        Assert.Equal(PostQuantumPolicy.Opportunistic, TunCommand.Parse(new[] { "--profile", profilePath, "--pq", "auto" }).PostQuantum);
        Assert.Equal(PostQuantumPolicy.Required, TunCommand.Parse(new[] { "--profile", profilePath, "--pq", "require" }).PostQuantum);
        Assert.Equal(PostQuantumPolicy.Required, TunCommand.Parse(new[] { "--profile", profilePath, "--pq=REQUIRE" }).PostQuantum);

        CommandLineException invalid = Assert.Throws<CommandLineException>(() =>
            TunCommand.Parse(new[] { "--profile", profilePath, "--pq", "always" }));
        Assert.Contains("--pq: expected off, auto or require, got 'always'", invalid.Message);
    }

    [Fact]
    public async Task Tun_LookProfile_RejectsPostQuantumOffAndL3AcceptsAutoOrRequire()
    {
        using var dir = new TempDir();
        string profilePath = SaveTunProfile(dir, ClientProfile.Basic with
        {
            Name = "tun-look-profile",
            ServerHost = "192.0.2.10",
            LookName = "www.example.test",
        });
        var platform = new CliTunFakePlatform(supportsSocketProtection: true);
        int resolveCalls = 0;

        TunCliOptions off = TunCommand.Parse(new[] { "--profile", profilePath, "--pq", "off" });
        CommandLineException error = await Assert.ThrowsAsync<CommandLineException>(() => TunCommand.PrepareAsync(
            off, CancellationToken.None,
            resolveHost: _ => { resolveCalls++; return new[] { IPAddress.Parse("192.0.2.44") }; },
            environment: _ => "tun-look-credential-19",
            platform: platform));
        Assert.Contains("--pq off cannot be used", error.Message);
        Assert.Contains("inherently hybrid post-quantum QUIC look handshake", error.Message);
        Assert.Contains("use --pq auto or require", error.Message);
        Assert.Contains("No tunnel was started", error.Message);
        Assert.Equal(0, resolveCalls);
        Assert.Equal(0, platform.CaptureCalls);

        foreach ((string mode, PostQuantumPolicy expected, bool l3) in new[]
        {
            ("auto", PostQuantumPolicy.Opportunistic, false),
            ("require", PostQuantumPolicy.Required, false),
            ("require", PostQuantumPolicy.Required, true),
        })
        {
            string[] args = new[] { "--profile", profilePath, "--relay-ip", "192.0.2.10", "--pq", mode };
            if (l3) args = [.. args, "--l3-vpn"];
            TunCliOptions options = TunCommand.Parse(args);
            Assert.Equal(expected, options.PostQuantum);
            using TunPreparedHost prepared = await TunCommand.PrepareAsync(
                options, CancellationToken.None,
                resolveHost: _ => throw new Xunit.Sdk.XunitException("literal relay IP must not resolve"),
                environment: _ => "tun-look-credential-19",
                platform: platform);
            Assert.NotNull(prepared.Options.RelayClientFactory);
            Assert.Equal(l3, prepared.Options.EnableL3Vpn);
        }
    }
}
