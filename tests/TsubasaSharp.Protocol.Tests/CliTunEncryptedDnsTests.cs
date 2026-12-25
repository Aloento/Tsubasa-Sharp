using System.Net;
using System.Net.Sockets;
using TsubasaSharp.Cli;
using TsubasaSharp.Dns;
using TsubasaSharp.TunnelHost;
using Xunit;

namespace TsubasaSharp.Protocol.Tests;

public sealed partial class CliServerProductTests
{
    private static IPAddress[] Addresses(IEnumerable<IPAddress> addresses) => addresses.ToArray();

    private static string[] Text(IEnumerable<IPAddress> addresses) => addresses.Select(static a => a.ToString()).ToArray();

    [Fact]
    public void Tun_Help_Documents_Encrypted_Dns_Flags_And_Tls_Requirements()
    {
        var writer = new StringWriter();
        TunCommand.WriteHelp(writer);
        string help = writer.ToString();
        Assert.Contains("--dns-protocol udp|tcp|doh|dot", help);
        Assert.Contains("--doh-url https://HOST/PATH", help);
        Assert.Contains("--dot-host HOST", help);
        Assert.Contains("--dot-port PORT", help);
        Assert.Contains("--dns-bootstrap IP[,IP]", help);
        Assert.Contains("--dns-server-name HOST", help);
        Assert.Contains("TLS certificate and host-name validation are always enabled", help);
        Assert.Contains("there is no plaintext fallback", help);
        Assert.Contains("--dns cannot be combined with DoH or DoT; use --dns-bootstrap instead", help);
        Assert.Contains("1.1.1.1,9.9.9.9", help);
        Assert.Contains("--dns-protocol tcp uses TCP port 53", help);
        Assert.Contains("cloudflare-dns.com/dns-query", help);
        Assert.Contains("dns.google", help);
        Assert.Contains("dns.quad9.net", help);
        Assert.Contains("before routes change; all dial addresses join the OS bypass", help);
        // Earlier documented controls and DIRECT guard text must remain present.
        Assert.Contains("resolvconf is Linux-only", help);
        Assert.Contains("Non-MATCH DIRECT is refused", help);
        Assert.Contains("MATCH,DIRECT is accepted only", help);
    }

    [Fact]
    public void Tun_Parse_Keeps_Plain_UDP_TCP_And_Accepts_Public_DoH_And_DoT_Forms()
    {
        TunCliOptions defaults = TunCommand.Parse(new[] { "--profile", "p.json" });
        Assert.Equal(DnsTransportProtocol.Udp, defaults.DnsProtocol);
        Assert.False(defaults.DnsSpecified);
        Assert.Null(defaults.DohUrl);
        Assert.Null(defaults.DotHost);
        Assert.Null(defaults.DotPort);
        Assert.Null(defaults.DnsBootstrapAddresses);
        Assert.Null(defaults.DnsServerName);
        Assert.Equal(["1.1.1.1", "9.9.9.9"], Text(defaults.DnsServers));

        TunCliOptions udp = TunCommand.Parse(new[] { "--profile", "p.json", "--dns", "8.8.8.8,1.1.1.1" });
        Assert.Equal(DnsTransportProtocol.Udp, udp.DnsProtocol);
        Assert.True(udp.DnsSpecified);
        Assert.Equal(["8.8.8.8", "1.1.1.1"], Text(udp.DnsServers));

        TunCliOptions tcp = TunCommand.Parse(new[] { "--profile", "p.json", "--dns-protocol", "tcp", "--dns", "9.9.9.9" });
        Assert.Equal(DnsTransportProtocol.Tcp, tcp.DnsProtocol);
        Assert.True(tcp.DnsSpecified);
        Assert.Equal(["9.9.9.9"], Text(tcp.DnsServers));
        Assert.Null(tcp.DohUrl);
        Assert.Null(tcp.DotHost);

        TunCliOptions doh = TunCommand.Parse(new[]
        {
            "--profile", "p.json", "--dns-protocol", "doh",
            "--doh-url", "https://cloudflare-dns.com/dns-query",
            "--dns-bootstrap", "1.1.1.1, 1.0.0.1",
            "--dns-server-name", "cloudflare-dns.com",
        });
        Assert.Equal(DnsTransportProtocol.DnsOverHttp, doh.DnsProtocol);
        Assert.Equal(new Uri("https://cloudflare-dns.com/dns-query"), doh.DohUrl);
        Assert.Equal("cloudflare-dns.com", doh.DnsServerName);
        Assert.Equal(["1.1.1.1", "1.0.0.1"], Text(doh.DnsBootstrapAddresses!));
        Assert.False(doh.DnsSpecified);
        Assert.Null(doh.DotHost);
        Assert.Null(doh.DotPort);

        TunCliOptions impliedDoh = TunCommand.Parse(new[] { "--profile", "p.json", "--doh-url", "https://dns.google/dns-query" });
        Assert.Equal(DnsTransportProtocol.DnsOverHttp, impliedDoh.DnsProtocol);
        Assert.Equal(new Uri("https://dns.google/dns-query"), impliedDoh.DohUrl);

        TunCliOptions dot = TunCommand.Parse(new[]
        {
            "--profile", "p.json", "--dns-protocol", "dot",
            "--dot-host", "dns.quad9.net", "--dot-port", "8853",
            "--dns-bootstrap", "9.9.9.9",
        });
        Assert.Equal(DnsTransportProtocol.DnsOverTls, dot.DnsProtocol);
        Assert.Equal("dns.quad9.net", dot.DotHost);
        Assert.Equal(8853, dot.DotPort);
        Assert.Equal(["9.9.9.9"], Text(dot.DnsBootstrapAddresses!));
        Assert.Null(dot.DohUrl);
        Assert.Null(dot.DnsServerName);

        TunCliOptions impliedDot = TunCommand.Parse(new[] { "--profile", "p.json", "--dot-host", "dns.google" });
        Assert.Equal(DnsTransportProtocol.DnsOverTls, impliedDot.DnsProtocol);
        Assert.Equal("dns.google", impliedDot.DotHost);
        Assert.Null(impliedDot.DotPort);
        Assert.Null(impliedDot.DnsBootstrapAddresses);
    }

    [Fact]
    public void Tun_Parse_Rejects_Invalid_Or_Mixed_Encrypted_Dns_Arguments()
    {
        static void Reject(string expected, params string[] args)
        {
            CommandLineException error = Assert.Throws<CommandLineException>(() => TunCommand.Parse(args));
            Assert.Contains(expected, error.Message);
            Assert.True(error.Message.Contains("No tunnel was started", StringComparison.Ordinal)
                || error.Message.Contains("--dns-protocol", StringComparison.Ordinal)
                || error.Message.Contains("--doh-url", StringComparison.Ordinal)
                || error.Message.Contains("--dot-", StringComparison.Ordinal)
                || error.Message.Contains("--dns-", StringComparison.Ordinal),
                "Usage error should identify the bad encrypted DNS option: " + error.Message);
        }

        Reject("--dns-protocol", "--profile", "p.json", "--dns-protocol", "quic");
        Reject("--dns-protocol doh requires --doh-url", "--profile", "p.json", "--dns-protocol", "doh");
        Reject("--dns-protocol dot requires --dot-host", "--profile", "p.json", "--dns-protocol", "dot");
        Reject("select different DNS protocols", "--profile", "p.json", "--doh-url", "https://dns.google/dns-query", "--dot-host", "dns.google");
        Reject("cannot be combined with DoH", "--profile", "p.json", "--dns-protocol", "doh", "--doh-url", "https://dns.google/dns-query", "--dot-host", "dns.google");
        Reject("cannot be combined with DoT", "--profile", "p.json", "--dns-protocol", "dot", "--dot-host", "dns.google", "--doh-url", "https://dns.google/dns-query");
        Reject("--dns is for plain UDP/TCP DNS", "--profile", "p.json", "--doh-url", "https://dns.google/dns-query", "--dns", "1.1.1.1");
        Reject("--dns is for plain UDP/TCP DNS", "--profile", "p.json", "--dot-host", "dns.google", "--dns-protocol", "dot", "--dns", "1.1.1.1");
        Reject("expected an absolute https URL", "--profile", "p.json", "--doh-url", "http://dns.google/dns-query");
        Reject("expected an absolute https URL", "--profile", "p.json", "--doh-url", "https://user:secret@dns.google/dns-query");
        Reject("expected an absolute https URL", "--profile", "p.json", "--doh-url", "https://dns.google/dns-query#fragment");
        Reject("--dot-host and --dot-port require --dns-protocol dot", "--profile", "p.json", "--doh-url", "https://dns.google/dns-query", "--dot-port", "853");
        Reject("require --dns-protocol doh or dot", "--profile", "p.json", "--dns-protocol", "udp", "--doh-url", "https://dns.google/dns-query");
        Reject("require --dns-protocol doh or dot", "--profile", "p.json", "--dns-protocol", "tcp", "--dot-host", "dns.google");
        Reject("--dns-bootstrap requires --dns-protocol doh or dot", "--profile", "p.json", "--dns-bootstrap", "1.1.1.1");
        Reject("--dns-server-name requires --dns-protocol doh or dot", "--profile", "p.json", "--dns-server-name", "dns.google");
        Reject("--dns-bootstrap", "--profile", "p.json", "--doh-url", "https://dns.google/dns-query", "--dns-bootstrap", "2001:4860:4860::8888");
        Reject("--dns-bootstrap", "--profile", "p.json", "--doh-url", "https://dns.google/dns-query", "--dns-bootstrap", "");
        Reject("--dns-server-name", "--profile", "p.json", "--doh-url", "https://dns.google/dns-query", "--dns-server-name", "  ");
        Reject("--dot-port: expected an integer in 1..65535", "--profile", "p.json", "--dot-host", "dns.google", "--dot-port", "0");
        Reject("--dot-port: expected an integer in 1..65535", "--profile", "p.json", "--dot-host", "dns.google", "--dot-port", "65536");
        Reject("--dot-port: expected an integer in 1..65535", "--profile", "p.json", "--dot-host", "dns.google", "--dot-port", "abc");
    }

    [Fact]
    public async Task Tun_Prepare_DoH_Builds_Host_Owned_Transport_Config_And_Pins_Bootstraps_On_Bypass()
    {
        using var dir = new TempDir();
        string profilePath = SaveTunSampleProfile(dir);
        var platform = new CliTunFakePlatform(supportsSocketProtection: true);
        int resolveCalls = 0;
        TunCliOptions parsed = TunCommand.Parse(new[]
        {
            "--profile", profilePath, "--relay-ip", "192.0.2.10",
            "--dns-protocol", "doh", "--doh-url", "https://cloudflare-dns.com/dns-query",
            "--dns-bootstrap", "1.1.1.1,1.0.0.1", "--dns-server-name", "cloudflare-dns.com",
            "--system-dns", "10.111.222.2",
        });
        using TunPreparedHost prepared = await TunCommand.PrepareAsync(
            parsed, CancellationToken.None,
            resolveHost: _ => { resolveCalls++; return [IPAddress.Parse("192.0.2.99")]; },
            environment: _ => "tun-sample-credential-55f1",
            platform: platform);
        TunnelHostOptions options = prepared.Options;
        Assert.Equal(0, resolveCalls);
        Assert.Equal(0, platform.CaptureCalls);
        Assert.Same(platform, options.Platform);
        Assert.Null(options.DnsResolver);
        Assert.Null(options.DnsInterceptor);
        Assert.Equal(["1.1.1.1", "1.0.0.1"], Text(options.DnsServers));
        Assert.Equal(["10.111.222.2"], Text(options.SystemDnsServers!));
        DnsTransportStackConfig config = Assert.IsType<DnsTransportStackConfig>(options.DnsTransportConfig);
        Assert.Empty(config.Proxy);
        Assert.Equal(2, config.Direct.Count);
        for (int i = 0; i < config.Direct.Count; i++)
        {
            DnsNameserverConfig server = config.Direct[i];
            Assert.Equal(DnsTransportProtocol.DnsOverHttp, server.Protocol);
            Assert.Equal(new Uri("https://cloudflare-dns.com/dns-query"), server.Endpoint);
            Assert.Equal(server.BootstrapAddress, Addresses(options.DnsServers)[i]);
            Assert.Equal("cloudflare-dns.com", server.ServerName);
            Assert.Null(server.Host);
            Assert.Null(server.Port);
            Assert.Null(server.Tls);
        }
        Assert.Equal(["1.1.1.1", "1.0.0.1"], config.Direct.Select(static s => s.BootstrapAddress!.ToString()).ToArray());
        Assert.Equal(DnsPolicyAction.Proxy, options.DnsPolicyDefaultAction);
        options.Validate();
        Assert.Equal(["192.0.2.10"], Text(options.RelayBypassAddresses));
        Assert.Equal(["10.111.222.2"], Text(options.SystemDnsServers!));
        Assert.DoesNotContain(IPAddress.Parse("10.111.222.2"), options.DnsServers);
        // The chosen hostname never had to be resolved: only the pinned IPv4 addresses are dialled.
        using DnsTransportStack built = DnsTransportFactory.CreateStack(config);
        Assert.Equal(2, built.Direct.Count);
        Assert.Empty(built.Proxy);
    }

    [Fact]
    public async Task Tun_Prepare_DoT_Uses_Implied_Protocol_Host_Port_And_Bootstrap_And_Keeps_Legacy_Tcp_Working()
    {
        using var dir = new TempDir();
        string profilePath = SaveTunSampleProfile(dir);
        var platform = new CliTunFakePlatform(supportsSocketProtection: false);

        TunCliOptions dotParsed = TunCommand.Parse(new[]
        {
            "--profile", profilePath, "--relay-ip", "192.0.2.10",
            "--dot-host", "dns.quad9.net", "--dot-port", "8853",
            "--dns-bootstrap", "9.9.9.9,149.112.112.112",
        });
        using (TunPreparedHost prepared = await TunCommand.PrepareAsync(
            dotParsed, CancellationToken.None,
            resolveHost: _ => throw new InvalidOperationException("pinned DoT bootstrap must not be resolved"),
            environment: _ => "tun-sample-credential-55f1", platform: platform))
        {
            TunnelHostOptions options = prepared.Options;
            DnsTransportStackConfig config = Assert.IsType<DnsTransportStackConfig>(options.DnsTransportConfig);
            Assert.Equal(2, config.Direct.Count);
            Assert.Empty(config.Proxy);
            Assert.All(config.Direct, server =>
            {
                Assert.Equal(DnsTransportProtocol.DnsOverTls, server.Protocol);
                Assert.Equal("dns.quad9.net", server.Host);
                Assert.Equal(8853, server.Port);
                Assert.Null(server.Endpoint);
                Assert.Null(server.Tls);
            });
            Assert.Equal(["9.9.9.9", "149.112.112.112"], config.Direct.Select(static s => s.BootstrapAddress!.ToString()).ToArray());
            Assert.Equal(["9.9.9.9", "149.112.112.112"], Text(options.DnsServers));
            options.Validate();
            Assert.Equal(["192.0.2.10"], Text(options.RelayBypassAddresses));
            using DnsTransportStack built = DnsTransportFactory.CreateStack(config);
            Assert.Equal(2, built.Direct.Count);
        }
        Assert.Equal(0, platform.CaptureCalls);

        TunCliOptions tcpParsed = TunCommand.Parse(new[]
        {
            "--profile", profilePath, "--relay-ip", "192.0.2.10",
            "--dns-protocol", "tcp", "--dns", "1.1.1.1,8.8.8.8",
        });
        using (TunPreparedHost prepared = await TunCommand.PrepareAsync(
            tcpParsed, CancellationToken.None,
            resolveHost: _ => throw new InvalidOperationException("legacy relay-ip and DNS literals must not be resolved"),
            environment: _ => "tun-sample-credential-55f1", platform: platform))
        {
            TunnelHostOptions options = prepared.Options;
            DnsTransportStackConfig config = Assert.IsType<DnsTransportStackConfig>(options.DnsTransportConfig);
            Assert.Equal(2, config.Direct.Count);
            Assert.Empty(config.Proxy);
            Assert.All(config.Direct, server => Assert.Equal(DnsTransportProtocol.Tcp, server.Protocol));
            Assert.Equal(["1.1.1.1:53", "8.8.8.8:53"], config.Direct.Select(static s => s.Server!.ToString()).ToArray());
            Assert.Equal(["1.1.1.1", "8.8.8.8"], Text(options.DnsServers));
            Assert.Null(options.DnsResolver);
            Assert.Null(options.DnsInterceptor);
            options.Validate();
            Assert.Equal(["1.1.1.1", "8.8.8.8"], Text(options.DnsServers));
            Assert.Equal(["192.0.2.10"], Text(options.RelayBypassAddresses));
        }
        Assert.Equal(0, platform.CaptureCalls);
    }

    [Fact]
    public async Task Tun_Prepare_Resolves_Hostname_Before_Routes_And_Adds_Every_Dial_Address_To_Bypass()
    {
        using var dir = new TempDir();
        string profilePath = SaveTunSampleProfile(dir);
        var platform = new CliTunFakePlatform(supportsSocketProtection: true);
        var resolveCalls = new List<string>();
        TunCliOptions parsed = TunCommand.Parse(new[]
        {
            "--profile", profilePath, "--relay-ip", "192.0.2.10",
            "--dns-protocol", "dot", "--dot-host", "dns.example.test",
        });
        using (TunPreparedHost prepared = await TunCommand.PrepareAsync(
            parsed, CancellationToken.None,
            resolveHost: host =>
            {
                resolveCalls.Add(host);
                return [IPAddress.IPv6Loopback, IPAddress.Parse("192.0.2.54"), IPAddress.Parse("192.0.2.54"), IPAddress.Parse("198.51.100.54")];
            },
            environment: _ => "tun-sample-credential-55f1", platform: platform))
        {
            TunnelHostOptions options = prepared.Options;
            Assert.Equal(["dns.example.test"], resolveCalls);
            DnsTransportStackConfig config = Assert.IsType<DnsTransportStackConfig>(options.DnsTransportConfig);
            Assert.Equal(2, config.Direct.Count);
            Assert.All(config.Direct, server => Assert.Equal(DnsTransportProtocol.DnsOverTls, server.Protocol));
            Assert.Equal(["192.0.2.54", "198.51.100.54"], config.Direct.Select(static s => s.BootstrapAddress!.ToString()).ToArray());
            Assert.Equal(["192.0.2.54", "198.51.100.54"], Text(options.DnsServers));
            options.Validate();
            Assert.Equal(["192.0.2.10"], Text(options.RelayBypassAddresses));
            Assert.DoesNotContain(IPAddress.IPv6Loopback, options.DnsServers);
        }
        Assert.Equal(0, platform.CaptureCalls);

        CommandLineException noAddresses = await Assert.ThrowsAsync<CommandLineException>(() => TunCommand.PrepareAsync(
            parsed, CancellationToken.None,
            resolveHost: _ => [IPAddress.IPv6Loopback],
            environment: _ => "tun-sample-credential-55f1", platform: platform));
        Assert.Contains("no IPv4 address", noAddresses.Message);
        Assert.Contains("--dns-bootstrap", noAddresses.Message);
        Assert.Contains("No tunnel was started", noAddresses.Message);

        int exceptionResolveCalls = 0;
        CommandLineException resolutionFailure = await Assert.ThrowsAsync<CommandLineException>(() => TunCommand.PrepareAsync(
            parsed, CancellationToken.None,
            resolveHost: _ => { exceptionResolveCalls++; throw new SocketException((int)SocketError.HostNotFound); },
            environment: _ => "tun-sample-credential-55f1", platform: platform));
        Assert.Equal(1, exceptionResolveCalls);
        Assert.Contains("could not be resolved to IPv4 before tunnel start", resolutionFailure.Message);
        Assert.Contains("--dns-bootstrap", resolutionFailure.Message);
        Assert.Contains("No tunnel was started", resolutionFailure.Message);
        Assert.Equal(0, platform.CaptureCalls);
    }

    [Fact]
    public async Task Tun_Prepare_Rejects_Bootstrap_Equal_To_Tunnel_Address_And_Usage_Errors_Exit_Two()
    {
        using var dir = new TempDir();
        string profilePath = SaveTunSampleProfile(dir);
        var platform = new CliTunFakePlatform(supportsSocketProtection: true);
        CommandLineException invalid = await Assert.ThrowsAsync<CommandLineException>(() => TunCommand.PrepareAsync(
            TunCommand.Parse(new[] { "--profile", profilePath, "--relay-ip", "192.0.2.10", "--doh-url", "https://dns.example.test/dns-query", "--dns-bootstrap", "10.111.222.1" }),
            CancellationToken.None,
            resolveHost: _ => throw new InvalidOperationException("pinned bootstrap must not be resolved"),
            environment: _ => "tun-sample-credential-55f1", platform: platform));
        Assert.Contains("invalid tun options", invalid.Message);
        Assert.Contains("DnsTransportConfig", invalid.Message);
        Assert.Contains("tunnel address", invalid.Message);
        Assert.Equal(0, platform.CaptureCalls);

        CliResult dohMissing = await RunCliAsync(new[] { "tun", "--profile", profilePath, "--dns-protocol", "doh" });
        Assert.Equal(2, dohMissing.ExitCode);
        Assert.Contains("--dns-protocol doh requires --doh-url", dohMissing.Stderr);
        CliResult dotMissing = await RunCliAsync(new[] { "tun", "--profile", profilePath, "--dns-protocol", "dot" });
        Assert.Equal(2, dotMissing.ExitCode);
        Assert.Contains("--dns-protocol dot requires --dot-host", dotMissing.Stderr);
        CliResult mixed = await RunCliAsync(new[] { "tun", "--profile", profilePath, "--doh-url", "https://dns.example.test/dns-query", "--dns", "1.1.1.1" });
        Assert.Equal(2, mixed.ExitCode);
        Assert.Contains("--dns is for plain UDP/TCP DNS", mixed.Stderr);
        CliResult badUrl = await RunCliAsync(new[] { "tun", "--profile", profilePath, "--doh-url", "http://dns.example.test/dns-query" });
        Assert.Equal(2, badUrl.ExitCode);
        Assert.Contains("expected an absolute https URL", badUrl.Stderr);
        foreach (CliResult result in new[] { dohMissing, dotMissing, mixed, badUrl })
        {
            Assert.Equal(string.Empty, result.Stdout);
            Assert.Contains("No tunnel was started", result.Stderr);
        }
    }
}
