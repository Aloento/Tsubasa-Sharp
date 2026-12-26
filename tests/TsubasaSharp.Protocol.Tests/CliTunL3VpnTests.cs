using System.Net;
using TsubasaSharp.Cli;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Dns;
using TsubasaSharp.L3Vpn;
using TsubasaSharp.Protocol;
using TsubasaSharp.Rules;
using TsubasaSharp.Tun;
using TsubasaSharp.Tun.Runtime;
using TsubasaSharp.TunnelHost;

namespace TsubasaSharp.Protocol.Tests;

public sealed partial class CliServerProductTests
{
    [Fact]
    public void Tun_Parse_DefaultsToLayer3AutoWithAutomaticIpv6Negotiation()
    {
        TunCliOptions options = TunCommand.Parse(new[] { "--profile", "profile.json" });
        Assert.False(options.RequireL3Vpn);
        Assert.Equal(L3VpnIpv6Mode.Auto, options.Ipv6Mode);
        Assert.Null(options.L3Address);
        Assert.Null(options.L3Ipv6Address);
        Assert.False(options.Control);
        Assert.Equal(TunCommand.DefaultMtu, options.Mtu);
        Assert.Equal(PostQuantumPolicy.Opportunistic, options.PostQuantum);
        Assert.Equal(LinuxDnsBackend.Resolvectl, options.LinuxDnsBackend);
    }

    [Fact]
    public async Task Tun_DefaultPrepare_BuildsLayer3AutoWithManagedFallbackConfiguration()
    {
        using var dir = new TempDir();
        string profilePath = SaveTunSampleProfile(dir);
        var platform = new CliTunFakePlatform(supportsSocketProtection: true);
        using TunPreparedHost prepared = await TunCommand.PrepareAsync(
            TunCommand.Parse(new[] { "--profile", profilePath, "--relay-ip", "192.0.2.10" }),
            CancellationToken.None, environment: _ => "tun-l3-auto-credential-01", platform: platform);
        TunnelHostOptions options = prepared.Options;

        Assert.True(options.EnableL3Vpn);
        Assert.False(options.RequireL3Vpn);
        Assert.Equal(L3VpnIpv6Mode.Auto, options.L3VpnIpv6Mode);
        Assert.Equal("fd74:7375:6261::1", options.L3VpnIpv6Address.ToString());
        Assert.Equal(64, options.L3VpnIpv6PrefixLength);
        Assert.Equal("10.111.222.1", options.TunnelAddress.ToString());
        Assert.False(options.EnableIpv6);
        Assert.True(options.EnableFakeIp);
        Assert.NotNull(options.L3VpnTransportFactory);
        Assert.NotNull(options.RelayClientFactory);
        Assert.NotNull(options.ProxyUdpTransport);
        Assert.NotNull(options.RuleEngine);
        Assert.Single(options.RuleEngine!.Rules);
        Assert.Empty(options.DnsPolicyRules!);
        Assert.Equal(DnsPolicyAction.Proxy, options.DnsPolicyDefaultAction);
        Assert.NotNull(options.SystemDnsServers);
        Assert.Equal(new[] { "10.111.222.2" }, options.SystemDnsServers!.Select(static a => a.ToString()).ToArray());
        Assert.Null(options.DnsTransportConfig);
        Assert.Null(options.ProxyTcpConnector);
        Assert.Equal(new[] { "192.0.2.10" }, options.RelayBypassAddresses.Select(static a => a.ToString()).ToArray());
        Assert.Same(platform, options.Platform);
        Assert.Equal(0, platform.CaptureCalls);
        options.Validate();
    }

    [Fact]
    public async Task Tun_L3Require_Prepare_ProducesStrictLayer3OptionsWithoutLocalFallback()
    {
        using var dir = new TempDir();
        string profilePath = SaveTunSampleProfile(dir);
        var platform = new CliTunFakePlatform(supportsSocketProtection: true);
        TunCliOptions parsed = TunCommand.Parse(new[]
        {
            "--profile", profilePath, "--relay-ip", "192.0.2.10", "--l3", "require",
            "--l3-address", "10.44.0.2", "--ipv6", "require", "--l3-ipv6-address", "fd44::2", "--mtu", "1280",
        });
        Assert.True(parsed.RequireL3Vpn);
        Assert.Equal(L3VpnIpv6Mode.Require, parsed.Ipv6Mode);

        using TunPreparedHost prepared = await TunCommand.PrepareAsync(
            parsed, CancellationToken.None, environment: _ => "tun-l3-require-credential-01", platform: platform);
        TunnelHostOptions options = prepared.Options;

        Assert.True(options.EnableL3Vpn);
        Assert.True(options.RequireL3Vpn);
        Assert.Equal("10.44.0.2", options.TunnelAddress.ToString());
        Assert.Equal("fd44::2", options.L3VpnIpv6Address.ToString());
        Assert.Equal(L3VpnIpv6Mode.Require, options.L3VpnIpv6Mode);
        Assert.Equal(1280, options.Mtu);
        Assert.False(options.EnableIpv6);
        Assert.False(options.EnableFakeIp);
        Assert.Null(options.RuleEngine);
        Assert.Null(options.RuleText);
        Assert.Null(options.DnsTransportConfig);
        Assert.Null(options.DnsInterceptor);
        Assert.Null(options.DnsResolver);
        Assert.Null(options.ProxyUdpTransport);
        Assert.Null(options.ProxyTcpConnector);
        Assert.Null(options.RelayClientFactory);
        Assert.Null(options.DnsPolicyRules);
        Assert.Null(options.SystemDnsServers);
        Assert.Equal(DnsPolicyAction.Direct, options.DnsPolicyDefaultAction);
        Assert.NotNull(options.L3VpnTransportFactory);
        Assert.Equal(new[] { "192.0.2.10" }, options.RelayBypassAddresses.Select(a => a.ToString()).ToArray());
        options.Validate();
    }

    [Fact]
    public void Tun_L3VpnFlag_IsNoOp_AndIpv6ModesParseExplicitly()
    {
        TunCliOptions baseline = TunCommand.Parse(new[] { "--profile", "profile.json" });
        Assert.Equal(baseline, TunCommand.Parse(new[] { "--profile", "profile.json", "--l3-vpn" }));
        Assert.Equal(baseline, TunCommand.Parse(new[] { "--profile", "profile.json", "--l3", "auto" }));
        Assert.True(TunCommand.Parse(new[] { "--profile", "profile.json", "--l3", "require" }).RequireL3Vpn);
        Assert.True(TunCommand.Parse(new[] { "--profile", "profile.json", "--l3=require" }).RequireL3Vpn);

        Assert.Equal(L3VpnIpv6Mode.Auto, TunCommand.Parse(new[] { "--profile", "profile.json", "--ipv6" }).Ipv6Mode);
        Assert.Equal(L3VpnIpv6Mode.Auto, TunCommand.Parse(new[] { "--profile", "profile.json", "--ipv6", "auto" }).Ipv6Mode);
        Assert.Equal(L3VpnIpv6Mode.Disabled, TunCommand.Parse(new[] { "--profile", "profile.json", "--ipv6", "off" }).Ipv6Mode);
        Assert.Equal(L3VpnIpv6Mode.Disabled, TunCommand.Parse(new[] { "--profile", "profile.json", "--ipv6=OFF" }).Ipv6Mode);
        Assert.Equal(L3VpnIpv6Mode.Require, TunCommand.Parse(new[] { "--profile", "profile.json", "--ipv6", "require" }).Ipv6Mode);
        // A bare --ipv6 followed by another option never consumes that option.
        TunCliOptions followed = TunCommand.Parse(new[] { "--profile", "profile.json", "--ipv6", "--control" });
        Assert.Equal(L3VpnIpv6Mode.Auto, followed.Ipv6Mode);
        Assert.True(followed.Control);

        Assert.Throws<CommandLineException>(() => TunCommand.Parse(new[] { "--profile", "profile.json", "--l3-vpn=1" }));
        Assert.Throws<CommandLineException>(() => TunCommand.Parse(new[] { "--profile", "profile.json", "--l3" }));
        CommandLineException badL3 = Assert.Throws<CommandLineException>(() => TunCommand.Parse(new[] { "--profile", "profile.json", "--l3", "maybe" }));
        Assert.Contains("--l3: expected auto or require", badL3.Message);
        CommandLineException badIpv6 = Assert.Throws<CommandLineException>(() => TunCommand.Parse(new[] { "--profile", "profile.json", "--ipv6", "true" }));
        Assert.Contains("unknown option 'true'", badIpv6.Message);
        CommandLineException badInline = Assert.Throws<CommandLineException>(() => TunCommand.Parse(new[] { "--profile", "profile.json", "--ipv6=on" }));
        Assert.Contains("--ipv6: expected auto, off or require", badInline.Message);
        CommandLineException offWithAddress = Assert.Throws<CommandLineException>(() => TunCommand.Parse(new[] { "--profile", "profile.json", "--ipv6", "off", "--l3-ipv6-address", "fd44::2" }));
        Assert.Contains("cannot be combined with --ipv6 off", offWithAddress.Message);
    }

    [Fact]
    public async Task Tun_L3Addresses_AreValidatedAsUnicastOfTheRightFamily()
    {
        foreach ((string option, string value) in new[]
        {
            ("--l3-address", "fd44::2"), ("--l3-address", "0.0.0.0"), ("--l3-address", "224.0.0.1"), ("--l3-address", "10.44.0.2/24"),
            ("--l3-ipv6-address", "::"), ("--l3-ipv6-address", "not-an-ip"), ("--l3-ipv6-address", "ff02::1"), ("--l3-ipv6-address", "10.44.0.2"),
        })
        {
            CommandLineException ex = Assert.Throws<CommandLineException>(() => TunCommand.Parse(new[] { "--profile", "profile.json", option, value }));
            Assert.Contains("expected a unicast", ex.Message);
        }

        TunCliOptions valid = TunCommand.Parse(new[] { "--profile", "profile.json", "--l3-address", "10.44.0.2", "--l3-ipv6-address", "fd44::2" });
        Assert.Equal("10.44.0.2", valid.L3Address!.ToString());
        Assert.Equal("fd44::2", valid.L3Ipv6Address!.ToString());
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Tun_LegacyNormalPipelineFlags_AreRejectedWithClearMessage()
    {
        string[] removedValueFlags =
        [
            "--rules", "--rule-manifest", "--dns", "--dns-protocol", "--doh-url", "--dot-host", "--dot-port",
            "--dns-bootstrap", "--dns-server-name", "--system-dns", "--netstack", "--gvisor-helper",
        ];
        foreach (string flag in removedValueFlags)
        {
            CommandLineException ex = Assert.Throws<CommandLineException>(() =>
                TunCommand.Parse(new[] { "--profile", "profile.json", flag, "value" }));
            Assert.Contains(flag + " is not supported", ex.Message);
            Assert.Contains("tun is always the Layer 3 VPN", ex.Message);
            Assert.Contains("No tunnel was started", ex.Message);
        }
        await Task.CompletedTask;
    }

    private static string SaveTunProfile(TempDir dir, ClientProfile profile)
    {
        profile.Validate();
        string path = Path.Combine(dir.Path, "tun-profile.json");
        new ProfileStore(path).Save(profile);
        return path;
    }

    [Fact]
    public async Task Tun_UpstreamStreamsProfile_IsAcceptedForLocalTerminationAutoFallback()
    {
        using var dir = new TempDir();
        string profilePath = SaveTunProfile(dir, ClientProfile.Basic with
        {
            Name = "tun-l3-upstream-profile",
            ServerHost = "192.0.2.10",
            UpstreamStreams = true,
        });
        var platform = new CliTunFakePlatform(supportsSocketProtection: true);
        using TunPreparedHost prepared = await TunCommand.PrepareAsync(
            TunCommand.Parse(new[] { "--profile", profilePath }),
            CancellationToken.None, environment: _ => "tun-l3-upstream-credential-71", platform: platform);

        Assert.True(prepared.Options.EnableL3Vpn);
        Assert.False(prepared.Options.RequireL3Vpn);
        Assert.NotNull(prepared.Options.L3VpnTransportFactory);
        Assert.NotNull(prepared.Options.RelayClientFactory);
        Assert.NotNull(prepared.Options.RuleEngine);
        Assert.True(prepared.Options.EnableFakeIp);
        prepared.Options.Validate();
        await Task.CompletedTask;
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
    public async Task Tun_LookProfile_RejectsPostQuantumOffAndAcceptsAutoOrRequire()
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

        foreach ((string mode, PostQuantumPolicy expected, bool requireL3) in new[]
        {
            ("auto", PostQuantumPolicy.Opportunistic, false),
            ("require", PostQuantumPolicy.Required, false),
            ("require", PostQuantumPolicy.Required, true),
        })
        {
            string[] args = new[] { "--profile", profilePath, "--relay-ip", "192.0.2.10", "--pq", mode };
            if (requireL3) args = [.. args, "--l3", "require"];
            TunCliOptions options = TunCommand.Parse(args);
            Assert.Equal(expected, options.PostQuantum);
            using TunPreparedHost prepared = await TunCommand.PrepareAsync(
                options, CancellationToken.None,
                resolveHost: _ => throw new Xunit.Sdk.XunitException("literal relay IP must not resolve"),
                environment: _ => "tun-look-credential-19",
                platform: platform);
            Assert.NotNull(prepared.Options.L3VpnTransportFactory);
            Assert.True(prepared.Options.EnableL3Vpn);
            Assert.Equal(requireL3, prepared.Options.RequireL3Vpn);
        }
    }
}
