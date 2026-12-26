using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Client.Relay;
using TsubasaSharp.Crypto;
using TsubasaSharp.Dns;
using TsubasaSharp.Obfs;
using TsubasaSharp.Protocol;
using TsubasaSharp.Routing;
using TsubasaSharp.Rules;
using TsubasaSharp.Tun;
using TsubasaSharp.Tun.Runtime;
using TsubasaSharp.TunnelHost;
using TunnelHostClass = TsubasaSharp.TunnelHost.TunnelHost;

namespace TsubasaSharp.Cli;

internal sealed record TunCliOptions(
    string ProfilePath,
    string? PasswordOverride,
    string? RulesPath,
    IReadOnlyList<IPAddress> DnsServers,
    IPAddress? RelayAddress,
    string InterfaceName,
    int Mtu,
    string? JournalPath,
    bool CreateAdapter,
    string? WintunDllPath,
    LinuxDnsBackend LinuxDnsBackend = LinuxDnsBackend.Resolvectl,
    IReadOnlyList<IPAddress>? SystemDnsServers = null,
    int? RunSeconds = null,
    DnsTransportProtocol DnsProtocol = DnsTransportProtocol.Udp,
    Uri? DohUrl = null,
    string? DotHost = null,
    int? DotPort = null,
    IReadOnlyList<IPAddress>? DnsBootstrapAddresses = null,
    string? DnsServerName = null,
    bool DnsSpecified = false,
    string? RuleManifestPath = null,
    TunNetstack Netstack = TunNetstack.Gvisor,
    string? GvisorHelperPath = null,
    bool EnableIpv6 = false,
    bool Control = false,
    bool L3Vpn = false,
    IPAddress? L3Address = null,
    IPAddress? L3Ipv6Address = null,
    PostQuantumPolicy PostQuantum = PostQuantumPolicy.Opportunistic,
    bool StopOnStdinEof = false);

internal sealed class TunPreparedHost(TunnelHostOptions options, byte[] psk, ObfsCodec? obfs, int serverPort = 0) : IDisposable
{
    public TunnelHostOptions Options { get; } = options;
    public byte[] Psk { get; } = psk;
    public ObfsCodec? Obfs { get; } = obfs;
    public int ServerPort { get; } = serverPort;

    public void Dispose()
    {
        Obfs?.Dispose();
        CryptographicOperations.ZeroMemory(Psk);
    }
}

/// <summary>
/// Foreground desktop TUN command. It composes a real TUN device, OS routes/DNS ownership, the
/// rule/DNS router and the authenticated relay; it refuses rule sets that the DNS bridge cannot
/// represent safely. Requires OS privileges and the platform TUN adapter (bundled Wintun DLL on
/// Windows or utun on macOS). Windows creates and removes its own adapter only with <c>--create-adapter</c>.
/// </summary>
internal static class TunCommand
{
    public const string DefaultRulesText = "GROUP g type=manual nodes=relay selected=relay\nRULE MATCH,PROXY(g)";
    public const string DefaultDnsText = "1.1.1.1,9.9.9.9";
    public const int DefaultMtu = TunnelHostOptions.DefaultMtu;
    private const long MaxRulesBytes = 1_048_576;

    public static void WriteHelp(TextWriter writer)
    {
        writer.WriteLine("Usage:");
        writer.WriteLine("  tsubasa-sharp tun --profile PATH [--password PW] [--rules PATH] [--rule-manifest PATH] [--dns IP[,IP]]");
        writer.WriteLine("      [--relay-ip IP] [--interface NAME] [--mtu N] [--journal PATH] [--wintun-dll PATH] [--create-adapter]");
        writer.WriteLine("      [--linux-dns-backend resolvectl|resolvconf] [--system-dns IP[,IP]] [--run-seconds N]");
        writer.WriteLine("      [--dns-protocol udp|tcp|doh|dot] [--doh-url https://HOST/PATH] [--dot-host HOST] [--dot-port PORT]");
        writer.WriteLine("      [--dns-bootstrap IP[,IP]] [--dns-server-name HOST]");
        writer.WriteLine("      [--netstack gvisor|managed] [--gvisor-helper PATH] [--ipv6]");
        writer.WriteLine("      [--l3-vpn] [--l3-address IP] [--l3-ipv6-address IP] [--control]");
        writer.WriteLine("      [--pq off|auto|require]");
        writer.WriteLine("      [--stop-on-stdin-eof]");
        writer.WriteLine("--control writes newline-delimited JSON events on stdout instead of human status lines:");
        writer.WriteLine("ready (command=tun, interface, netstack, ipv6, server), periodic stats (timestampMs,");
        writer.WriteLine("activeConnections, totalConnections, bytesUp, bytesDown) and stopped. Logs and errors stay on stderr.");
        writer.WriteLine("");
        writer.WriteLine("Starts an elevated, foreground TUN session from a version-1 client profile.");
        writer.WriteLine("TCP is terminated by the gVisor netstack helper by default (--netstack gvisor); the helper");
        writer.WriteLine("is located next to the executable, via --gvisor-helper PATH, or via TSUBASA_GVISOR_HELPER.");
        writer.WriteLine("--netstack managed uses the in-process managed TCP terminator instead; it is never selected");
        writer.WriteLine("implicitly when the gVisor helper is missing. --ipv6 enables IPv6 packet handling (TCP through");
        writer.WriteLine("gVisor, UDP NAT and DNS) and IPv6 DNS answers; it requires OS IPv6 routes supplied by the platform.");
        writer.WriteLine("--ipv6 disables fake-IP and resolves real A/AAAA through the configured resolver in both PROXY and");
        writer.WriteLine("DIRECT policy tiers, so the default MATCH,PROXY works. Flow routing cannot recover a domain from a");
        writer.WriteLine("real IP, so non-MATCH PROXY rules are refused with --ipv6; non-MATCH REJECT rules remain accepted.");
        writer.WriteLine("The default rules are GROUP g type=manual nodes=relay selected=relay + RULE MATCH,PROXY(g).");
        writer.WriteLine("--rules reads a rule file (max 1 MiB). The command accepts GROUP lines; DOMAIN, DOMAIN-SUFFIX and");
        writer.WriteLine("DOMAIN-KEYWORD rules; GEOSITE sites whose entries are DOMAIN, DOMAIN-SUFFIX or DOMAIN-KEYWORD (no");
        writer.WriteLine("DOMAIN-REGEX entry); and domain-only RULE-SET datasets (only those three domain entry kinds). Those");
        writer.WriteLine("rules accept PROXY or REJECT. Add a final MATCH,PROXY(group), MATCH,REJECT or MATCH,DIRECT.");
        writer.WriteLine("Non-MATCH DIRECT is refused: domain-dependent DIRECT is not supported end to end");
        writer.WriteLine("by the DNS bridge and flow router. MATCH,DIRECT is accepted only when the selected OS platform can");
        writer.WriteLine("construct captured-upstream socket protection for direct TCP and UDP sockets (SO_BINDTODEVICE on");
        writer.WriteLine("Linux; IP_UNICAST_IF or IPV6_UNICAST_IF plus an upstream bind on Windows); otherwise it is refused");
        writer.WriteLine("before tunnel start. With MATCH,DIRECT the resolver default is direct real-IP DNS, so unmatched");
        writer.WriteLine("names resolve without fake-IP and connections use protected direct sockets.");
        writer.WriteLine("Mixed or IP-only RULE-SETs, GEOSITE sites containing DOMAIN-REGEX entries, and IP/process rules");
        writer.WriteLine("(IP-CIDR, IP-CIDR6, DST-PORT, GEOIP, PROCESS-NAME) are refused because the DNS bridge and flow");
        writer.WriteLine("router cannot apply them consistently to fake-IP connections. Other rule types remain rejected.");
        writer.WriteLine("--rule-manifest PATH loads and hash-verifies a local rule-data bundle manifest (no downloads) and adds");
        writer.WriteLine("its GEOSITE and RULE-SET datasets to the built-in example datasets for --rules. A missing or unreadable");
        writer.WriteLine("manifest is E_TUN_RULES_UNREADABLE; invalid,");
        writer.WriteLine("tampered or unsupported bundle data is E_TUN_RULE_DATA_INVALID. Rule data is validated before any");
        writer.WriteLine("device or OS state mutation.");
        writer.WriteLine("--l3-vpn switches from the proxy pipeline to the raw IP Layer 3 tunnel. It exchanges complete");
        writer.WriteLine("IPv4/IPv6 packets (TCP, UDP and ICMP echo to gateway-owned addresses) over the authenticated");
        writer.WriteLine("relay stream; the server gateway's network allowlists govern forwarding. --l3-address selects");
        writer.WriteLine("the client IPv4 identity (default 10.111.222.1); --ipv6 plus --l3-ipv6-address selects the optional");
        writer.WriteLine("IPv6 identity. Layer 3 mode uses the managed netstack and disables fake-IP, rules and the in-process");
        writer.WriteLine("DNS interceptor; OS DNS remains on the configured bypass unless --system-dns selects another sink.");
        writer.WriteLine("TCP and UDP are forwarded. PROXY UDP uses the authenticated, capability-negotiated relay");
        writer.WriteLine("datagram extension and fails that flow closed if the relay does not negotiate or rejects it;");
        writer.WriteLine("proxy flows never fall back to direct. DIRECT TCP and UDP both require an active socket protector.");
        writer.WriteLine("--l3-vpn requires the TSMS/1 stream layer: a profile with upstreamStreams=true is refused before");
        writer.WriteLine("any TUN device or relay connection is created. --pq off|auto|require selects the post-quantum");
        writer.WriteLine("policy (default auto). A profile with lookName uses the inherently hybrid post-quantum QUIC");
        writer.WriteLine("look handshake, so --pq off is refused while auto and require are satisfied by look.");
        writer.WriteLine("--dns defaults to 1.1.1.1,9.9.9.9 for the upstream resolver and stays in the OS bypass. It is plain UDP");
        writer.WriteLine("by default; --dns-protocol tcp uses TCP port 53. Encrypted DNS: --dns-protocol doh --doh-url URL or");
        writer.WriteLine("--dns-protocol dot --dot-host HOST [--dot-port PORT] (default 853); --doh-url or --dot-host also implies");
        writer.WriteLine("the protocol when --dns-protocol is omitted. TLS certificate and host-name validation are always enabled");
        writer.WriteLine("and there is no plaintext fallback. --dns-bootstrap IP[,IP] pins IPv4 dial addresses and");
        writer.WriteLine("--dns-server-name HOST sets the TLS/HTTP server name. Without --dns-bootstrap a hostname is resolved once");
        writer.WriteLine("before routes change; all dial addresses join the OS bypass and are never resolved through the TUN.");
        writer.WriteLine("--dns cannot be combined with DoH or DoT; use --dns-bootstrap instead. --dns-protocol udp keeps the");
        writer.WriteLine("legacy resolver path. Examples: --doh-url https://cloudflare-dns.com/dns-query; --dot-host dns.google;");
        writer.WriteLine("or --dot-host dns.quad9.net.");
        writer.WriteLine("proxy DNS uses fake-IP and is resolved at the relay. By default the OS DNS sink is the tunnel peer");
        writer.WriteLine("address (TunnelAddress + 1), so normal application queries enter the TUN, earn fake-IP answers and");
        writer.WriteLine("follow domain rules. --system-dns overrides that sink; it must be a usable host in the tunnel subnet");
        writer.WriteLine("and must not equal the tunnel address, an upstream resolver or a relay bypass address.");
        writer.WriteLine("--linux-dns-backend resolvectl (default) uses per-link resolvectl DNS. resolvconf is Linux-only,");
        writer.WriteLine("atomically writes the tunnel sink to /etc/resolv.conf, journals the prior symlink target or file");
        writer.WriteLine("contents, and restores it exactly; it is intended for isolated namespaces without netns-aware resolved.");
        writer.WriteLine("--relay-ip must be an IPv4 address used both for the relay connection and");
        writer.WriteLine("its bypass route; when omitted it is resolved once from the profile server before routes change.");
        writer.WriteLine("--interface defaults to tsubasa0 on Linux/Windows and to utun on macOS (the kernel chooses utunN);");
        writer.WriteLine("--mtu defaults to 1400. --journal overrides the recovery journal path.");
        writer.WriteLine("`--password` overrides the profile's password environment variable. Its value is visible in the");
        writer.WriteLine("process command line; prefer the environment variable. This command never prints the value.");
        writer.WriteLine("Windows uses the wintun.dll bundled next to tsubasa-sharp.exe (or --wintun-dll PATH) and attaches to");
        writer.WriteLine("an existing adapter unless --create-adapter is passed, in which case it creates and later removes its own.");
        writer.WriteLine("Linux needs CAP_NET_ADMIN/root and");
        writer.WriteLine("iproute2 plus resolvectl (or the resolvconf backend); SO_BINDTODEVICE needs CAP_NET_RAW. macOS needs");
        writer.WriteLine("root or the system networking entitlement and uses a utun control-socket interface with ifconfig, route");
        writer.WriteLine("and networksetup for interface, route and DNS ownership. Cancel with");
        writer.WriteLine("--run-seconds N (1..86400) links a timeout into the session cancellation and stops cleanly, restoring");
        writer.WriteLine("routes, DNS and the journal; it is meant for automated validation. Without it tun runs until");
        writer.WriteLine("Ctrl+C; Stop restores routes, DNS and the proxy journal state. --stop-on-stdin-eof opts into");
        writer.WriteLine("treating standard-input end-of-file as the same graceful stop request; without the flag, scripts");
        writer.WriteLine("running with redirected or closed stdin continue normally until cancellation or --run-seconds.");
        writer.WriteLine("Errors: E_TUN_RULES_UNREADABLE, E_TUN_RULE_DATA_INVALID, E_TUN_RULES_INVALID, E_TUN_RULES_UNSUPPORTED, E_TUN_RELAY_ADDRESS,");
        writer.WriteLine("E_TUN_OPTIONS_INVALID, E_TUN_RUN_FAILED, E_TUN_STOP_FAILED, E_TUN_RESTORE_PENDING.");
        writer.WriteLine("Exit codes: 0 stopped cleanly, 1 operation failed, 2 usage error.");
    }

    internal static async Task<int> RunAsync(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken,
        Func<string, string?>? environment = null,
        Func<string, IPAddress[]>? resolveHost = null,
        TextReader? standardInput = null)
    {
        environment ??= static name => Environment.GetEnvironmentVariable(name);
        TunCliOptions parsed = Parse(args);
        // The watcher owns its read cancellation. Awaiting its disposal on every exit (including
        // preparation failures) prevents in-process callers from leaking a pending stdin read.
        await using StdinStopWatcher? stdinWatcher = parsed.StopOnStdinEof
            ? new StdinStopWatcher(standardInput ?? Console.In, cancellationToken, useBlockingConsoleReader: standardInput is null)
            : null;
        CancellationToken operationToken = stdinWatcher?.Token ?? cancellationToken;
        using TunPreparedHost prepared = await PrepareAsync(parsed, operationToken, resolveHost, environment).ConfigureAwait(false);
        using CancellationTokenSource? runCancellation = CreateRunCancellation(operationToken, parsed.RunSeconds);
        CancellationToken runToken = runCancellation?.Token ?? operationToken;
        await using var host = new TunnelHostClass(prepared.Options);
        int exitCode = 0;
        string activeInterface = prepared.Options.InterfaceName;
        using TunControlStream? control = parsed.Control ? new TunControlStream(stdout) : null;
        try
        {
            await host.StartAsync(runToken).ConfigureAwait(false);
            activeInterface = host.GetSnapshot().InterfaceName;
            if (control is not null)
            {
                string server = prepared.Options.RelayBypassAddresses.Count > 0
                    ? prepared.Options.RelayBypassAddresses[0] + ":" + prepared.ServerPort.ToString(CultureInfo.InvariantCulture)
                    : string.Empty;
                control.WriteReady(
                    activeInterface,
                    prepared.Options.Netstack == TunNetstack.Gvisor ? "gvisor" : "managed",
                    prepared.Options.EnableIpv6,
                    server);
            }
            else
            {
                stdout.WriteLine($"tun: running interface={activeInterface} state={host.State}");
            }
            using CancellationTokenSource? statsCancellation = control is null
                ? null
                : CancellationTokenSource.CreateLinkedTokenSource(runToken);
            Task stats = control is null
                ? Task.CompletedTask
                : PumpControlStatsAsync(host, control, statsCancellation!.Token);
            try
            {
                await host.RunAsync(runToken).ConfigureAwait(false);
            }
            finally
            {
                if (statsCancellation is not null) await statsCancellation.CancelAsync().ConfigureAwait(false);
                try
                {
                    await stats.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }
            control?.WriteStopped();
        }
        catch (OperationCanceledException) when (runToken.IsCancellationRequested)
        {
            // RunAsync normally stops on cancellation; StopAsync is idempotent and also covers
            // cancellation arriving between StartAsync and RunAsync.
            try
            {
                await host.StopAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (TunnelHostException ex)
            {
                stderr.WriteLine($"tsubasa-sharp: E_TUN_STOP_FAILED: {ex.Code}: {ex.Message}");
                exitCode = 1;
            }
        }
        catch (TunnelHostException ex)
        {
            if (ex.Code == TunnelHostErrorCode.GvisorHelperUnavailable)
                stderr.WriteLine($"tsubasa-sharp: E_TUN_GVISOR_HELPER: {ex.InnerException?.Message ?? ex.Message}");
            else
                stderr.WriteLine(FormatRunFailure(ex));
            exitCode = 1;
        }
        catch (ArgumentException ex)
        {
            stderr.WriteLine($"tsubasa-sharp: E_TUN_OPTIONS_INVALID: {ex.Message}");
            exitCode = 1;
        }
        TunnelHostSnapshot snapshot = host.GetSnapshot();
        if (exitCode == 0 && snapshot.PendingRestore)
        {
            stderr.WriteLine($"tsubasa-sharp: E_TUN_RESTORE_PENDING: {snapshot.LastError ?? snapshot.LastErrorCode?.ToString() ?? "OS state restoration is pending."}");
            exitCode = 1;
        }
        if (exitCode == 0 && control is null)
        {
            stdout.WriteLine($"tun: stopped interface={activeInterface}");
        }
        return exitCode;
    }

    /// <summary>
    /// Opt-in child-process stop signal for hosts that close standard input. EOF requests the same
    /// graceful cancellation as Ctrl+C so the tunnel host can restore OS state and exit cleanly.
    /// </summary>
    internal static async Task WatchStandardInputEofAsync(
        TextReader input, CancellationTokenSource sessionCancellation, CancellationToken readCancellation)
    {
        try
        {
            char[] buffer = new char[256];
            while (await input.ReadAsync(buffer.AsMemory(), readCancellation).ConfigureAwait(false) > 0)
            {
            }
        }
        catch (OperationCanceledException) when (readCancellation.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
        try { await sessionCancellation.CancelAsync().ConfigureAwait(false); }
        catch (ObjectDisposedException) { }
    }

    private sealed class StdinStopWatcher : IAsyncDisposable
    {
        private readonly CancellationTokenSource _readCancellation = new();
        private readonly CancellationTokenSource _sessionCancellation;
        private readonly Task _watch;
        private readonly bool _useBlockingConsoleReader;
        private int _cancelRequested;

        public StdinStopWatcher(TextReader input, CancellationToken outer, bool useBlockingConsoleReader)
        {
            _sessionCancellation = CancellationTokenSource.CreateLinkedTokenSource(outer);
            _useBlockingConsoleReader = useBlockingConsoleReader;
            _watch = useBlockingConsoleReader
                // Console.In.ReadAsync is the base synchronous TextReader read on redirected pipes: it
                // blocks its caller and ignores the token before returning a Task. Start the blocking
                // read on the thread pool so preparation and teardown are never held behind stdin.
                ? Task.Run(() => WatchBlockingConsoleInput(input))
                : WatchStandardInputEofAsync(input, _sessionCancellation, _readCancellation.Token);
        }

        public CancellationToken Token => _sessionCancellation.Token;

        private void WatchBlockingConsoleInput(TextReader input)
        {
            try
            {
                char[] buffer = new char[256];
                while (Volatile.Read(ref _cancelRequested) == 0)
                {
                    if (input.Read(buffer, 0, buffer.Length) <= 0) break;
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
            }
            if (Volatile.Read(ref _cancelRequested) != 0) return;
            try { _sessionCancellation.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        public async ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _cancelRequested, 1);
            await _readCancellation.CancelAsync().ConfigureAwait(false);
            if (!_useBlockingConsoleReader)
            {
                try { await _watch.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
            // A blocking console read can only finish when the OS delivers EOF or data. It runs on a
            // pool background task and is abandoned on other exit paths; the CLI process can exit, and
            // it never cancels the session after this watcher is disposed.
            _sessionCancellation.Dispose();
            _readCancellation.Dispose();
        }
    }

    private static async Task PumpControlStatsAsync(TunnelHostClass host, TunControlStream control, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            TunDataPlaneSnapshot plane = host.GetSnapshot().DataPlane;
            control.WriteStats(
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                plane.TcpFlow.Active,
                plane.TcpFlow.Handled,
                plane.Pipeline.BytesIn,
                plane.Pipeline.BytesOut);
        }
    }

    internal static CancellationTokenSource? CreateRunCancellation(CancellationToken cancellationToken, int? runSeconds)
    {
        if (runSeconds is null)
            return null;
        if (runSeconds is < 1 or > 86400)
            throw new ArgumentOutOfRangeException(nameof(runSeconds), runSeconds, "run seconds must be in 1..86400.");
        CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            linked.CancelAfter(TimeSpan.FromSeconds(runSeconds.Value));
        }
        catch
        {
            linked.Dispose();
            throw;
        }
        return linked;
    }

    internal static async Task<TunPreparedHost> PrepareAsync(
        TunCliOptions parsed,
        CancellationToken cancellationToken,
        Func<string, IPAddress[]>? resolveHost = null,
        Func<string, string?>? environment = null,
        ITunnelPlatform? platform = null)
    {
        environment ??= static name => Environment.GetEnvironmentVariable(name);
        if (!Enum.IsDefined(parsed.LinuxDnsBackend))
            throw new CommandLineException("--linux-dns-backend: unknown value. Expected resolvectl or resolvconf.");
        if (!Enum.IsDefined(parsed.Netstack))
            throw new CommandLineException("--netstack: unknown value. Expected gvisor or managed.");
        if (!Enum.IsDefined(parsed.PostQuantum))
            throw new CommandLineException("--pq: unknown value. Expected off, auto or require.");
        if (parsed.Netstack == TunNetstack.Managed && !string.IsNullOrEmpty(parsed.GvisorHelperPath))
            throw new CommandLineException("--gvisor-helper is only valid with --netstack gvisor");
        if (parsed.LinuxDnsBackend == LinuxDnsBackend.ResolvConf && !OperatingSystem.IsLinux())
            throw new CommandLineException("--linux-dns-backend resolvconf is only supported on Linux. No tunnel was started.");
        platform ??= OperatingSystem.IsLinux()
            ? new LinuxTunnelPlatform(new TunnelProcessRunner(), dnsBackend: parsed.LinuxDnsBackend)
            : OperatingSystem.IsWindows()
                ? new WindowsTunnelPlatform(new TunnelProcessRunner())
                : OperatingSystem.IsMacOS()
                    ? new MacOsTunnelPlatform(new TunnelProcessRunner())
                    : null;
        ClientProfile profile;
        try
        {
            profile = new ProfileStore(parsed.ProfilePath).Load();
        }
        catch (ProfileStoreException ex)
        {
            throw new CommandLineException($"--profile '{parsed.ProfilePath}': {ex.Message}");
        }
        catch (ArgumentException ex)
        {
            throw new CommandLineException($"--profile: {ex.Message}");
        }
        if (parsed.L3Vpn && profile.UpstreamStreams)
            throw new CommandLineException($"--l3-vpn requires the TSMS/1 stream layer, but profile '{profile.Name}' sets upstreamStreams=true. No tunnel was started.");
        if (parsed.PostQuantum == PostQuantumPolicy.Disabled && profile.LookName is not null)
            throw new CommandLineException($"--pq off cannot be used with profile '{profile.Name}' because its lookName uses the inherently hybrid post-quantum QUIC look handshake; use --pq auto or require. No tunnel was started.");

        string? resolvedCredential = parsed.PasswordOverride;
        if (resolvedCredential is null)
        {
            resolvedCredential = environment(profile.PasswordEnvironmentVariable);
        }
        if (string.IsNullOrEmpty(resolvedCredential))
        {
            throw new CommandLineException($"missing password: environment variable {profile.PasswordEnvironmentVariable} named by profile '{profile.Name}' is not set or empty (or pass --password PW)");
        }

        string rulesText = DefaultRulesText;
        if (parsed.RulesPath is not null)
        {
            FileInfo info;
            try
            {
                info = new FileInfo(parsed.RulesPath);
                if (!info.Exists) throw new CliOperationException("E_TUN_RULES_UNREADABLE", $"--rules file does not exist or is not a file: {parsed.RulesPath}");
                if (info.Length > MaxRulesBytes) throw new CliOperationException("E_TUN_RULES_UNREADABLE", $"--rules file is larger than {MaxRulesBytes} bytes.");
                rulesText = await File.ReadAllTextAsync(parsed.RulesPath, cancellationToken).ConfigureAwait(false);
            }
            catch (CliOperationException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                throw new CliOperationException("E_TUN_RULES_UNREADABLE", $"--rules file could not be read: {parsed.RulesPath}: {ex.Message}");
            }
        }

        RuleEngineOptions? ruleOptions = null;
        if (parsed.RuleManifestPath is not null)
        {
            string manifestPath = parsed.RuleManifestPath;
            try
            {
                if (!File.Exists(manifestPath))
                    throw new CliOperationException("E_TUN_RULES_UNREADABLE", $"--rule-manifest file does not exist or is not a file: {manifestPath}. No tunnel was started.");
                RuleDataBundle bundle = RuleDataLoader.LoadBundle(manifestPath);
                ruleOptions = bundle.ToRuleEngineOptions(RuleEngineOptions.Default);
            }
            catch (CliOperationException)
            {
                throw;
            }
            catch (RuleDatasetException ex) when (ex.InnerException is IOException or UnauthorizedAccessException)
            {
                throw new CliOperationException("E_TUN_RULES_UNREADABLE", $"--rule-manifest file could not be read: {manifestPath}: {ex.Message}");
            }
            catch (Exception ex) when (ex is RuleDatasetException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                throw new CliOperationException("E_TUN_RULE_DATA_INVALID", $"--rule-manifest: rule data is invalid: {ex.Message} No tunnel was started.");
            }
        }

        RuleCompileResult compiled;
        if (ruleOptions is null)
        {
            compiled = RuleEngine.Compile(rulesText);
        }
        else
        {
            try
            {
                compiled = RuleEngine.Compile(rulesText, ruleOptions);
            }
            catch (Exception ex) when (ex is ArgumentException or RuleDatasetException)
            {
                throw new CliOperationException("E_TUN_RULE_DATA_INVALID", "--rule-manifest: rule data is invalid: " + ex.Message + " No tunnel was started.");
            }
        }
        if (!compiled.Success || compiled.Engine is null)
        {
            string detail = string.Join("; ", compiled.Diagnostics.Take(5).Select(static d => d.ToString()));
            throw new CliOperationException("E_TUN_RULES_INVALID", "rules did not compile: " + detail);
        }
        RuleEngine engine = compiled.Engine;
        foreach (CompiledRule rule in engine.Rules)
        {
            if (rule.Action.Kind == RuleActionKind.Direct && rule.Type != RuleType.Match)
            {
                throw new CliOperationException(
                    "E_TUN_RULES_UNSUPPORTED",
                    $"rule {rule.Index} ({rule.Type},DIRECT) is refused: domain-dependent DIRECT is not supported end to end by the current DNS bridge and flow router (direct DNS returns a real address, so a domain rule cannot be matched at flow time and traffic could fall through to PROXY). Use PROXY or REJECT for domain rules. Only the final MATCH,DIRECT form is accepted, and only with an active socket protector. No tunnel was started.");
            }
            if (rule.Type == RuleType.Match)
            {
                if (rule.Action.Kind == RuleActionKind.Direct && platform?.SupportsSocketProtection != true)
                {
                    throw new CliOperationException(
                        "E_TUN_RULES_UNSUPPORTED",
                        $"rule {rule.Index} (MATCH,DIRECT) is refused: the selected OS platform cannot construct captured-upstream socket protection for direct TCP and UDP sockets, so DIRECT traffic could loop back into the TUN. Use MATCH,PROXY or MATCH,REJECT, or run on Linux/Windows where a protector is available. No tunnel was started.");
                }
                if (rule.Action.Kind is RuleActionKind.Proxy or RuleActionKind.Reject or RuleActionKind.Direct)
                    continue;
                throw UnsupportedRule(rule);
            }
            bool domainScoped = false;
            if (rule.Action.Kind is RuleActionKind.Proxy or RuleActionKind.Reject)
            {
                switch (rule.Type)
                {
                    case RuleType.Domain:
                    case RuleType.DomainSuffix:
                    case RuleType.DomainKeyword:
                        domainScoped = true;
                        break;
                    case RuleType.GeoSite:
                        ValidateGeoSiteRule(engine, rule);
                        domainScoped = true;
                        break;
                    case RuleType.RuleSet:
                        ValidateRuleSetRule(engine, rule);
                        domainScoped = true;
                        break;
                }
            }
            if (!domainScoped)
                throw UnsupportedRule(rule);
            if (parsed.EnableIpv6 && rule.Action.Kind == RuleActionKind.Proxy)
            {
                throw new CliOperationException(
                    "E_TUN_RULES_UNSUPPORTED",
                    $"rule {rule.Index} ({rule.Type},PROXY) is refused with --ipv6: IPv6 mode disables fake-IP and resolves real addresses, so a non-MATCH domain-scoped PROXY rule cannot select flows by domain at TCP/UDP time and could fall through to the final MATCH action. Use REJECT for domain rules under --ipv6 and a final MATCH, or omit --ipv6 to keep fake-IP domain routing. No tunnel was started.");
            }
        }
        DnsPolicyBridgeResult bridge = DnsPolicyRoutingBridge.Build(engine);
        // MATCH becomes the bridge's default action; pass it to the resolver so MATCH,DIRECT resolves
        // real addresses (and MATCH,REJECT blocks) instead of remaining at the Proxy fake-IP default.
        // Domain-scoped DIRECT is refused above until the flow router can recover a domain for it.
        // GEOSITE/RULE-SET shapes are prevalidated below so the bridge and flow router agree;
        // the StopGap check remains as a fail-closed backstop.
        if (bridge.StopGap is { } gap &&
            !(gap.RuleType == RuleType.Match && engine.Rules[gap.RuleIndex].Action.Kind is RuleActionKind.Proxy or RuleActionKind.Reject or RuleActionKind.Direct))
        {
            throw new CliOperationException("E_TUN_RULES_UNSUPPORTED", $"DNS policy translation stopped at rule {gap.RuleIndex} ({gap.RuleType}); no tunnel was started.");
        }

        IPAddress relayAddress = parsed.RelayAddress ?? await ResolveRelayAddressAsync(profile, cancellationToken, resolveHost).ConfigureAwait(false);
        DnsCliPlan dnsPlan = await PrepareDnsAsync(parsed, cancellationToken, resolveHost).ConfigureAwait(false);
        ObfsPrefixStyle? obfsStyle = profile.ObfsPrefix switch
        {
            ObfsPrefix.Tls => ObfsPrefixStyle.TlsRecord,
            ObfsPrefix.Random => ObfsPrefixStyle.Random,
            _ => null,
        };
        byte[] psk = PasswordKeyDerivation.DerivePsk(resolvedCredential);
        ObfsCodec? obfs = null;
        try
        {
            obfs = obfsStyle is { } style ? new ObfsCodec(psk, style) : null;
            var relayEndPoint = new IPEndPoint(relayAddress, profile.ServerPort);
            ObfsCodec? capturedObfs = obfs;
            var relayOptions = new RelayStreamClientOptions { Carrier = profile.Carrier, UseUpstreamStreams = profile.UpstreamStreams, LookName = profile.LookName, PostQuantum = parsed.PostQuantum };
            IReadOnlyList<IPAddress>? systemDnsServers = parsed.SystemDnsServers;
            if (!parsed.L3Vpn && systemDnsServers is null)
            {
                // Fake-IP answers only work when ordinary OS queries enter the TUN instead of a bypassed
                // upstream resolver. Use the tunnel peer address when it is safe; otherwise leave the sink
                // off (legacy OS DNS) rather than silently colliding with the relay or upstream resolver.
                var defaults = new TunnelHostOptions();
                IPAddress? peer = TunnelHostOptions.GetTunnelPeerAddress(defaults.TunnelAddress, defaults.PrefixLength);
                if (peer is not null && !peer.Equals(relayAddress) && !dnsPlan.Servers.Contains(peer))
                    systemDnsServers = [peer];
            }
            ValueTask<RelayStreamClient> RelayClientFactory(CancellationToken ct) =>
                RelayStreamClient.ConnectAsync(relayEndPoint, psk, capturedObfs, options: relayOptions, ct: ct);
            TunnelHostOptions hostDefaults = new();
            var hostOptions = new TunnelHostOptions
            {
                InterfaceName = parsed.InterfaceName,
                Mtu = parsed.Mtu,
                TunnelAddress = parsed.L3Vpn ? parsed.L3Address ?? hostDefaults.TunnelAddress : hostDefaults.TunnelAddress,
                Ipv6TunnelAddress = parsed.L3Vpn ? parsed.L3Ipv6Address ?? hostDefaults.Ipv6TunnelAddress : hostDefaults.Ipv6TunnelAddress,
                DnsServers = dnsPlan.Servers,
                DnsTransportConfig = parsed.L3Vpn ? null : dnsPlan.TransportConfig,
                SystemDnsServers = systemDnsServers,
                RelayBypassAddresses = [relayAddress],
                RuleEngine = parsed.L3Vpn ? null : engine,
                DnsPolicyRules = parsed.L3Vpn ? null : bridge.Rules,
                DnsPolicyDefaultAction = parsed.L3Vpn ? DnsPolicyAction.Direct : bridge.DefaultAction,
                // The core contract rejects EnableFakeIp together with EnableIpv6; IPv6 sessions resolve real addresses.
                EnableFakeIp = !parsed.EnableIpv6 && !parsed.L3Vpn,
                EnableIpv6 = parsed.EnableIpv6,
                EnableL3Vpn = parsed.L3Vpn,
                Netstack = parsed.L3Vpn ? TunNetstack.Managed : parsed.Netstack,
                GvisorHelperPath = parsed.L3Vpn ? null : parsed.GvisorHelperPath,
                RelayClientFactory = RelayClientFactory,
                ProxyUdpTransport = parsed.L3Vpn ? null : RelayProxyUdpTransport.FromRelayClient(cancellationToken2 =>
                    RelayStreamClient.ConnectAsync(relayEndPoint, psk, capturedObfs, options: relayOptions, ct: cancellationToken2)),
                DeviceOptions = new TunDeviceOptions
                {
                    WintunMode = parsed.CreateAdapter ? WintunAdapterMode.Create : WintunAdapterMode.OpenExisting,
                    WintunDllPath = parsed.WintunDllPath,
                },
                JournalPath = parsed.JournalPath,
                LinuxDnsBackend = parsed.LinuxDnsBackend,
                Platform = platform,
            };
            try
            {
                hostOptions.Validate();
            }
            catch (ArgumentException ex)
            {
                throw new CommandLineException("invalid tun options: " + ex.Message);
            }
            return new TunPreparedHost(hostOptions, psk, obfs, profile.ServerPort);
        }
        catch
        {
            obfs?.Dispose();
            CryptographicOperations.ZeroMemory(psk);
            throw;
        }
    }

    /// <summary>
    /// Formats the single stderr line for a TUN run failure. Device-open failures keep the stable
    /// code and generic message but append the underlying Wintun/OS diagnostic (missing DLL, wrong
    /// architecture, access denied, adapter name conflict), so GUI and interactive users can act on it.
    /// </summary>
    internal static string FormatRunFailure(TunnelHostException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        string detail = exception.Code == TunnelHostErrorCode.DeviceOpenFailed &&
            exception.InnerException is { } inner && !string.IsNullOrWhiteSpace(inner.Message)
                ? " " + inner.Message
                : string.Empty;
        return $"tsubasa-sharp: E_TUN_RUN_FAILED: {exception.Code}: {exception.Message}{detail}";
    }

    private static CliOperationException UnsupportedRule(CompiledRule rule) => new(
        "E_TUN_RULES_UNSUPPORTED",
        $"rule {rule.Index} ({rule.Type},{rule.Action.Kind}) is not representable by the current DNS-policy bridge for fake-IP connections; tun accepts DOMAIN, DOMAIN-SUFFIX and DOMAIN-KEYWORD rules, GEOSITE sites with only DOMAIN, DOMAIN-SUFFIX or DOMAIN-KEYWORD entries, and domain-only RULE-SETs (all with PROXY or REJECT), plus a final MATCH,PROXY, MATCH,REJECT or protected MATCH,DIRECT. GEOIP, IP-CIDR, IP-CIDR6, DST-PORT, PROCESS-NAME, regex-bearing GEOSITE sites and mixed or IP RULE-SETs are refused. Non-MATCH DIRECT is refused. No tunnel was started.");

    private static void ValidateGeoSiteRule(RuleEngine engine, CompiledRule rule)
    {
        bool found = false;
        foreach (GeoSiteDataset dataset in engine.GeoSiteDatasets)
        {
            foreach (GeoSiteEntry entry in dataset.Entries)
            {
                if (!string.Equals(entry.Site, rule.Value, StringComparison.Ordinal))
                    continue;
                found = true;
                if (entry.MatchKind == GeoSiteMatchKind.DomainRegex)
                {
                    throw new CliOperationException(
                        "E_TUN_RULES_UNSUPPORTED",
                        $"rule {rule.Index} (GEOSITE,{rule.Action.Kind}) is refused: GEOSITE site '{rule.Value}' contains a DOMAIN-REGEX entry. Regex entries are intentionally refused because they are not supported consistently by the DNS-policy bridge and flow router. Use a regex-free GEOSITE site or explicit domain rules. No tunnel was started.");
                }
                if (entry.MatchKind is not (GeoSiteMatchKind.Domain or GeoSiteMatchKind.DomainSuffix or GeoSiteMatchKind.DomainKeyword))
                {
                    throw new CliOperationException(
                        "E_TUN_RULES_UNSUPPORTED",
                        $"rule {rule.Index} (GEOSITE,{rule.Action.Kind}) is refused: GEOSITE site '{rule.Value}' contains an unsupported match kind. No tunnel was started.");
                }
            }
        }
        if (!found)
        {
            throw new CliOperationException(
                "E_TUN_RULES_UNSUPPORTED",
                $"rule {rule.Index} (GEOSITE,{rule.Action.Kind}) is refused: GEOSITE site '{rule.Value}' is not present in the configured datasets. No tunnel was started.");
        }
    }

    private static void ValidateRuleSetRule(RuleEngine engine, CompiledRule rule)
    {
        if (!engine.TryGetRuleSet(rule.Value, out RuleSetDataset? dataset) || dataset is null)
        {
            throw new CliOperationException(
                "E_TUN_RULES_UNSUPPORTED",
                $"rule {rule.Index} (RULE-SET,{rule.Action.Kind}) is refused: RULE-SET dataset '{rule.Value}' is not present in the configured datasets. No tunnel was started.");
        }
        foreach (RuleSetEntry entry in dataset.Entries)
        {
            if (entry.Type is not (RuleType.Domain or RuleType.DomainSuffix or RuleType.DomainKeyword))
            {
                throw new CliOperationException(
                    "E_TUN_RULES_UNSUPPORTED",
                    $"rule {rule.Index} (RULE-SET,{rule.Action.Kind}) is refused: RULE-SET '{rule.Value}' contains a non-domain {entry.Type} entry. Only domain-only RULE-SETs (DOMAIN, DOMAIN-SUFFIX, DOMAIN-KEYWORD) are supported end to end; mixed and IP RULE-SETs are refused because the DNS-policy bridge would skip that entry while the flow router evaluates it. No tunnel was started.");
            }
        }
    }

    private sealed record DnsCliPlan(IReadOnlyList<IPAddress> Servers, DnsTransportStackConfig? TransportConfig);

    private static DnsTransportStackConfig BuildDnsTransportConfig(TunCliOptions parsed, DnsNameserverConfig[] direct)
    {
        if (!parsed.EnableIpv6)
            return new DnsTransportStackConfig { Direct = direct };
        // --ipv6 disables fake-IP, so policy-Proxy queries must also reach the configured resolver
        // instead of selecting an empty Proxy tier (which would turn every A/AAAA lookup into SERVFAIL).
        DnsNameserverConfig[] proxy = direct.Select(static (entry, index) => entry with
        {
            Name = "proxy-" + DnsProtocolTierName(entry.Protocol) + "-" + (index + 1).ToString(CultureInfo.InvariantCulture),
        }).ToArray();
        return new DnsTransportStackConfig { Direct = direct, Proxy = proxy };
    }

    private static string DnsProtocolTierName(DnsTransportProtocol protocol) => protocol switch
    {
        DnsTransportProtocol.Udp => "udp",
        DnsTransportProtocol.Tcp => "tcp",
        DnsTransportProtocol.DnsOverHttp => "doh",
        DnsTransportProtocol.DnsOverTls => "dot",
        _ => "dns",
    };

    private static async Task<DnsCliPlan> PrepareDnsAsync(
        TunCliOptions parsed,
        CancellationToken cancellationToken,
        Func<string, IPAddress[]>? resolveHost)
    {
        if (!Enum.IsDefined(parsed.DnsProtocol))
            throw new CommandLineException("--dns-protocol: unknown value. Expected udp, tcp, doh or dot.");
        if (parsed.DnsProtocol is DnsTransportProtocol.Udp or DnsTransportProtocol.Tcp)
        {
            if (parsed.DohUrl is not null || parsed.DotHost is not null || parsed.DotPort is not null
                || parsed.DnsBootstrapAddresses is not null || parsed.DnsServerName is not null)
            {
                throw new CommandLineException("--doh-url, --dot-host, --dot-port, --dns-bootstrap and --dns-server-name require --dns-protocol doh or dot. No tunnel was started.");
            }
            if (parsed.DnsProtocol == DnsTransportProtocol.Udp)
            {
                if (!parsed.EnableIpv6)
                    return new DnsCliPlan(parsed.DnsServers, null);
                DnsNameserverConfig[] udpDirect = parsed.DnsServers.Select(static server => new DnsNameserverConfig
                {
                    Protocol = DnsTransportProtocol.Udp,
                    Server = new IPEndPoint(server, 53),
                    Name = "udp:" + server,
                }).ToArray();
                return new DnsCliPlan(parsed.DnsServers, BuildDnsTransportConfig(parsed, udpDirect));
            }
            DnsNameserverConfig[] tcpDirect = parsed.DnsServers.Select(static server => new DnsNameserverConfig
            {
                Protocol = DnsTransportProtocol.Tcp,
                Server = new IPEndPoint(server, 53),
                Name = "tcp:" + server,
            }).ToArray();
            return new DnsCliPlan(parsed.DnsServers, BuildDnsTransportConfig(parsed, tcpDirect));
        }

        if (parsed.DnsSpecified)
        {
            throw new CommandLineException("--dns is for plain UDP/TCP DNS and cannot be combined with --dns-protocol doh/dot; use --dns-bootstrap IP[,IP] to pin the encrypted resolver dial address or omit --dns-bootstrap to resolve its hostname before routes change. No tunnel was started.");
        }

        string targetHost;
        if (parsed.DnsProtocol == DnsTransportProtocol.DnsOverHttp)
        {
            if (parsed.DotHost is not null || parsed.DotPort is not null)
                throw new CommandLineException("--dot-host and --dot-port require --dns-protocol dot and cannot be combined with DoH. No tunnel was started.");
            if (parsed.DohUrl is not { } url || !url.IsAbsoluteUri
                || !string.Equals(url.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrEmpty(url.Host) || !string.IsNullOrEmpty(url.UserInfo) || !string.IsNullOrEmpty(url.Fragment))
            {
                throw new CommandLineException("--dns-protocol doh requires --doh-url with an absolute https URL without user info or a fragment. No tunnel was started.");
            }
            targetHost = url.DnsSafeHost;
        }
        else
        {
            if (parsed.DohUrl is not null)
                throw new CommandLineException("--doh-url requires --dns-protocol doh and cannot be combined with DoT. No tunnel was started.");
            if (string.IsNullOrWhiteSpace(parsed.DotHost))
                throw new CommandLineException("--dns-protocol dot requires --dot-host HOST (for example one.one.one.one). No tunnel was started.");
            if (parsed.DotPort is < 1 or > 65535)
                throw new CommandLineException("--dot-port: expected an integer in 1..65535. No tunnel was started.");
            targetHost = parsed.DotHost;
        }
        if (parsed.DnsServerName is not null && string.IsNullOrWhiteSpace(parsed.DnsServerName))
            throw new CommandLineException("--dns-server-name: expected a DNS host name without a port. No tunnel was started.");

        IPAddress? literal = null;
        if (IPAddress.TryParse(targetHost, out IPAddress? parsedLiteral))
        {
            if (parsedLiteral.AddressFamily != AddressFamily.InterNetwork)
                throw new CommandLineException($"DNS server '{targetHost}' is not IPv4; the desktop TUN manages IPv4 dial addresses only. Pass --dns-bootstrap IP[,IP] or use an IPv4 host. No tunnel was started.");
            literal = parsedLiteral;
        }

        IReadOnlyList<IPAddress> bootstraps;
        if (parsed.DnsBootstrapAddresses is { } pinned)
        {
            if (pinned.Count is 0 or > 8)
                throw new CommandLineException("--dns-bootstrap: expected 1..8 comma-separated IPv4 addresses. No tunnel was started.");
            foreach (IPAddress? address in pinned)
            {
                if (address is null || address.AddressFamily != AddressFamily.InterNetwork)
                    throw new CommandLineException("--dns-bootstrap: expected IPv4 addresses only. No tunnel was started.");
            }
            bootstraps = pinned.Distinct().ToArray();
        }
        else if (literal is not null)
        {
            bootstraps = [literal];
        }
        else
        {
            IPAddress[] resolved;
            try
            {
                resolved = resolveHost is not null
                    ? resolveHost(targetHost)
                    : await System.Net.Dns.GetHostAddressesAsync(targetHost, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is SocketException or ArgumentException)
            {
                throw new CommandLineException($"DNS server host '{targetHost}' could not be resolved to IPv4 before tunnel start: {ex.Message} Pass --dns-bootstrap IP[,IP] to skip this lookup. No tunnel was started.");
            }
            bootstraps = resolved
                .Where(static address => address is not null && address.AddressFamily == AddressFamily.InterNetwork)
                .Distinct()
                .Take(8)
                .ToArray();
            if (bootstraps.Count == 0)
                throw new CommandLineException($"DNS server host '{targetHost}' has no IPv4 address; pass --dns-bootstrap IP[,IP] or use an IPv4 endpoint. No tunnel was started.");
        }

        string protocolName = parsed.DnsProtocol == DnsTransportProtocol.DnsOverHttp ? "doh" : "dot";
        DnsNameserverConfig[] direct = bootstraps.Select(bootstrap => new DnsNameserverConfig
        {
            Protocol = parsed.DnsProtocol,
            Endpoint = parsed.DnsProtocol == DnsTransportProtocol.DnsOverHttp ? parsed.DohUrl : null,
            Host = parsed.DnsProtocol == DnsTransportProtocol.DnsOverTls ? parsed.DotHost : null,
            Port = parsed.DnsProtocol == DnsTransportProtocol.DnsOverTls ? parsed.DotPort : null,
            BootstrapAddress = bootstrap,
            ServerName = parsed.DnsServerName,
            Name = protocolName + ":" + targetHost + "@" + bootstrap,
        }).ToArray();
        return new DnsCliPlan(bootstraps, BuildDnsTransportConfig(parsed, direct));
    }

    private static async Task<IPAddress> ResolveRelayAddressAsync(
        ClientProfile profile,
        CancellationToken cancellationToken,
        Func<string, IPAddress[]>? resolveHost)
    {
        string host = profile.ServerHost.Trim('[', ']');
        if (IPAddress.TryParse(host, out IPAddress? literal))
        {
            if (literal.AddressFamily != AddressFamily.InterNetwork)
                throw new CliOperationException("E_TUN_RELAY_ADDRESS", "tun requires an IPv4 relay address; pass --relay-ip IP or use an IPv4 profile server.");
            return literal;
        }
        IPAddress[] addresses;
        try
        {
            addresses = resolveHost is not null
                ? resolveHost(host)
                : await System.Net.Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            throw new CliOperationException("E_TUN_RELAY_ADDRESS", $"profile server host could not be resolved to IPv4: {ex.Message}");
        }
        IPAddress? ipv4 = addresses.FirstOrDefault(static a => a.AddressFamily == AddressFamily.InterNetwork);
        if (ipv4 is null)
            throw new CliOperationException("E_TUN_RELAY_ADDRESS", "profile server host has no IPv4 address; pass --relay-ip IP.");
        return ipv4;
    }

    internal static TunCliOptions Parse(string[] args)
    {
        string? profilePath = null;
        string? password = null;
        string? rulesPath = null;
        string? ruleManifestPath = null;
        string dnsText = DefaultDnsText;
        bool dnsSpecified = false;
        string? dnsProtocolText = null;
        string? dohUrlText = null;
        string? dotHostText = null;
        int? dotPortValue = null;
        string? dnsBootstrapText = null;
        string? dnsServerName = null;
        string? relayIpText = null;
        string interfaceName = OperatingSystem.IsMacOS() ? "utun" : "tsubasa0";
        int mtu = DefaultMtu;
        string? journalPath = null;
        bool createAdapter = false;
        string? wintunDll = null;
        string linuxDnsBackendText = "resolvectl";
        string? systemDnsText = null;
        int? runSeconds = null;
        string? netstackText = null;
        string? gvisorHelperPath = null;
        bool enableIpv6 = false;
        bool control = false;
        bool stopOnStdinEof = false;
        bool l3Vpn = false;
        IPAddress? l3Address = null;
        IPAddress? l3Ipv6Address = null;
        PostQuantumPolicy postQuantum = PostQuantumPolicy.Opportunistic;
        for (int i = 0; i < args.Length; i++)
        {
            string raw = args[i];
            int equals = raw.IndexOf('=');
            string name = equals >= 0 ? raw[..equals] : raw;
            string? inline = equals >= 0 ? raw[(equals + 1)..] : null;
            string TakeValue()
            {
                if (inline is not null) return inline;
                if (i + 1 >= args.Length) throw new CommandLineException($"option {name} requires a value");
                return args[++i];
            }
            switch (name)
            {
                case "--profile":
                    profilePath = TakeValue();
                    break;
                case "--password":
                    password = TakeValue();
                    break;
                case "--rules":
                    rulesPath = TakeValue();
                    break;
                case "--rule-manifest":
                    ruleManifestPath = TakeValue();
                    break;
                case "--dns":
                    dnsText = TakeValue();
                    dnsSpecified = true;
                    break;
                case "--dns-protocol":
                    dnsProtocolText = TakeValue();
                    break;
                case "--doh-url":
                    dohUrlText = TakeValue();
                    break;
                case "--dot-host":
                    dotHostText = TakeValue();
                    break;
                case "--dot-port":
                    string dotPortText = TakeValue();
                    if (!int.TryParse(dotPortText, NumberStyles.None, CultureInfo.InvariantCulture, out int parsedDotPort) || parsedDotPort is < 1 or > 65535)
                        throw new CommandLineException($"--dot-port: expected an integer in 1..65535, got '{dotPortText}'");
                    dotPortValue = parsedDotPort;
                    break;
                case "--dns-bootstrap":
                    dnsBootstrapText = TakeValue();
                    break;
                case "--dns-server-name":
                    dnsServerName = TakeValue();
                    break;
                case "--relay-ip":
                    relayIpText = TakeValue();
                    break;
                case "--interface":
                    interfaceName = TakeValue();
                    break;
                case "--mtu":
                    string mtuText = TakeValue();
                    if (!int.TryParse(mtuText, NumberStyles.None, CultureInfo.InvariantCulture, out mtu) || mtu < TunnelHostOptions.MinimumMtu || mtu > TunnelHostOptions.MaximumMtu)
                        throw new CommandLineException($"--mtu: expected an integer in {TunnelHostOptions.MinimumMtu}..{TunnelHostOptions.MaximumMtu}, got '{mtuText}'");
                    break;
                case "--journal":
                    journalPath = TakeValue();
                    break;
                case "--create-adapter":
                    if (inline is not null) throw new CommandLineException("--create-adapter takes no value");
                    createAdapter = true;
                    break;
                case "--wintun-dll":
                    wintunDll = TakeValue();
                    break;
                case "--linux-dns-backend":
                    linuxDnsBackendText = TakeValue();
                    break;
                case "--system-dns":
                    systemDnsText = TakeValue();
                    break;
                case "--run-seconds":
                    string runSecondsText = TakeValue();
                    if (!int.TryParse(runSecondsText, NumberStyles.None, CultureInfo.InvariantCulture, out int parsedRunSeconds) || parsedRunSeconds is < 1 or > 86400)
                        throw new CommandLineException($"--run-seconds: expected an integer in 1..86400, got '{runSecondsText}'");
                    runSeconds = parsedRunSeconds;
                    break;
                case "--netstack":
                    netstackText = TakeValue();
                    break;
                case "--gvisor-helper":
                    gvisorHelperPath = TakeValue();
                    break;
                case "--ipv6":
                    if (inline is not null) throw new CommandLineException("--ipv6 takes no value");
                    enableIpv6 = true;
                    break;
                case "--control":
                    if (inline is not null) throw new CommandLineException("--control takes no value");
                    control = true;
                    break;
                case "--stop-on-stdin-eof":
                    if (inline is not null) throw new CommandLineException("--stop-on-stdin-eof takes no value");
                    stopOnStdinEof = true;
                    break;
                case "--l3-vpn":
                    if (inline is not null) throw new CommandLineException("--l3-vpn takes no value");
                    l3Vpn = true;
                    break;
                case "--l3-address":
                    l3Address = ParseL3Address(TakeValue(), "--l3-address", AddressFamily.InterNetwork);
                    break;
                case "--l3-ipv6-address":
                    l3Ipv6Address = ParseL3Address(TakeValue(), "--l3-ipv6-address", AddressFamily.InterNetworkV6);
                    break;
                case "--pq":
                    string postQuantumText = TakeValue();
                    postQuantum = postQuantumText.ToLowerInvariant() switch
                    {
                        "off" => PostQuantumPolicy.Disabled,
                        "auto" => PostQuantumPolicy.Opportunistic,
                        "require" => PostQuantumPolicy.Required,
                        _ => throw new CommandLineException($"--pq: expected off, auto or require, got '{postQuantumText}'"),
                    };
                    break;
                default:
                    throw new CommandLineException($"unknown option '{name}'");
            }
        }
        if (string.IsNullOrEmpty(profilePath)) throw new CommandLineException("missing required option --profile PATH");
        if (rulesPath is not null && rulesPath.Length == 0) throw new CommandLineException("--rules requires a non-empty path");
        if (ruleManifestPath is not null && string.IsNullOrWhiteSpace(ruleManifestPath)) throw new CommandLineException("--rule-manifest requires a non-empty path. No tunnel was started.");
        if (journalPath is not null && journalPath.Length == 0) throw new CommandLineException("--journal requires a non-empty path");
        if (wintunDll is not null && wintunDll.Length == 0) throw new CommandLineException("--wintun-dll requires a non-empty path");
        if (password is not null && password.Length == 0) throw new CommandLineException("--password: value must not be empty");
        TunNetstack netstack = TunNetstack.Gvisor;
        if (netstackText is not null)
        {
            netstack = netstackText.ToLowerInvariant() switch
            {
                "gvisor" => TunNetstack.Gvisor,
                "managed" => TunNetstack.Managed,
                _ => throw new CommandLineException($"--netstack: expected gvisor or managed, got '{netstackText}'"),
            };
        }
        if (gvisorHelperPath is not null && gvisorHelperPath.Length == 0)
            throw new CommandLineException("--gvisor-helper requires a non-empty path");
        if (netstack == TunNetstack.Managed && gvisorHelperPath is not null)
            throw new CommandLineException("--gvisor-helper is only valid with --netstack gvisor");
        if (!l3Vpn && (l3Address is not null || l3Ipv6Address is not null))
            throw new CommandLineException("--l3-address and --l3-ipv6-address require --l3-vpn");
        if (l3Vpn)
        {
            if (rulesPath is not null || ruleManifestPath is not null)
                throw new CommandLineException("--l3-vpn uses gateway network allowlists and cannot be combined with --rules or --rule-manifest");
            if (netstackText is not null && netstack != TunNetstack.Managed)
                throw new CommandLineException("--l3-vpn uses the managed data plane; omit --netstack or pass --netstack managed");
            if (l3Ipv6Address is not null && !enableIpv6)
                throw new CommandLineException("--l3-ipv6-address requires --ipv6");
            netstack = TunNetstack.Managed;
        }

        DnsTransportProtocol dnsProtocol;
        if (dnsProtocolText is not null)
        {
            dnsProtocol = dnsProtocolText.ToLowerInvariant() switch
            {
                "udp" => DnsTransportProtocol.Udp,
                "tcp" => DnsTransportProtocol.Tcp,
                "doh" => DnsTransportProtocol.DnsOverHttp,
                "dot" => DnsTransportProtocol.DnsOverTls,
                _ => throw new CommandLineException($"--dns-protocol: expected udp, tcp, doh or dot, got '{dnsProtocolText}'"),
            };
        }
        else if (dohUrlText is not null && dotHostText is not null)
        {
            throw new CommandLineException("--doh-url and --dot-host select different DNS protocols; pass --doh-url for DoH or --dot-host for DoT, not both. No tunnel was started.");
        }
        else if (dohUrlText is not null)
        {
            dnsProtocol = DnsTransportProtocol.DnsOverHttp;
        }
        else if (dotHostText is not null)
        {
            dnsProtocol = DnsTransportProtocol.DnsOverTls;
        }
        else
        {
            dnsProtocol = DnsTransportProtocol.Udp;
        }

        Uri? dohUrl = null;
        string? dotHost = null;
        int? dotPort = null;
        if (dnsProtocol == DnsTransportProtocol.DnsOverHttp)
        {
            if (dohUrlText is null)
                throw new CommandLineException("--dns-protocol doh requires --doh-url https://HOST/PATH (for example https://cloudflare-dns.com/dns-query). No tunnel was started.");
            if (!Uri.TryCreate(dohUrlText, UriKind.Absolute, out Uri? parsedDohUrl)
                || !string.Equals(parsedDohUrl.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrEmpty(parsedDohUrl.Host) || !string.IsNullOrEmpty(parsedDohUrl.UserInfo) || !string.IsNullOrEmpty(parsedDohUrl.Fragment))
            {
                throw new CommandLineException($"--doh-url: expected an absolute https URL without user info or a fragment, got '{dohUrlText}'. No tunnel was started.");
            }
            if (dotHostText is not null || dotPortValue is not null)
                throw new CommandLineException("--dot-host and --dot-port require --dns-protocol dot and cannot be combined with DoH. No tunnel was started.");
            dohUrl = parsedDohUrl;
        }
        else if (dnsProtocol == DnsTransportProtocol.DnsOverTls)
        {
            if (dohUrlText is not null)
                throw new CommandLineException("--doh-url requires --dns-protocol doh and cannot be combined with DoT. No tunnel was started.");
            if (string.IsNullOrWhiteSpace(dotHostText))
                throw new CommandLineException("--dns-protocol dot requires --dot-host HOST (for example one.one.one.one). No tunnel was started.");
            dotHost = dotHostText;
            dotPort = dotPortValue;
        }
        else if (dohUrlText is not null || dotHostText is not null || dotPortValue is not null)
        {
            throw new CommandLineException("--doh-url, --dot-host and --dot-port require --dns-protocol doh or dot. No tunnel was started.");
        }
        if (l3Vpn && dnsProtocol != DnsTransportProtocol.Udp)
            throw new CommandLineException("--l3-vpn accepts only --dns-protocol udp; the in-process encrypted DNS transport is not used by the raw Layer 3 path");
        if ((dnsProtocol is DnsTransportProtocol.DnsOverHttp or DnsTransportProtocol.DnsOverTls) && dnsSpecified)
            throw new CommandLineException("--dns is for plain UDP/TCP DNS and cannot be combined with --dns-protocol doh/dot; use --dns-bootstrap IP[,IP] instead. No tunnel was started.");
        if (dnsProtocol is DnsTransportProtocol.Udp or DnsTransportProtocol.Tcp)
        {
            if (dnsBootstrapText is not null)
                throw new CommandLineException("--dns-bootstrap requires --dns-protocol doh or dot. No tunnel was started.");
            if (dnsServerName is not null)
                throw new CommandLineException("--dns-server-name requires --dns-protocol doh or dot. No tunnel was started.");
        }
        if (dnsServerName is not null && string.IsNullOrWhiteSpace(dnsServerName))
            throw new CommandLineException("--dns-server-name: expected a DNS host name without a port. No tunnel was started.");

        IReadOnlyList<IPAddress> dnsServers = ParseIPv4List(dnsText, "--dns");
        IReadOnlyList<IPAddress>? dnsBootstrapAddresses = dnsBootstrapText is null ? null : ParseIPv4List(dnsBootstrapText, "--dns-bootstrap", maxCount: 8);
        if (linuxDnsBackendText.Length == 0 || linuxDnsBackendText.All(char.IsDigit) ||
            !Enum.TryParse<LinuxDnsBackend>(linuxDnsBackendText, ignoreCase: true, out LinuxDnsBackend linuxDnsBackend) ||
            !Enum.IsDefined(linuxDnsBackend))
        {
            throw new CommandLineException($"--linux-dns-backend: expected resolvectl or resolvconf, got '{linuxDnsBackendText}'");
        }
        IReadOnlyList<IPAddress>? systemDnsServers = systemDnsText is null ? null : ParseIPv4List(systemDnsText, "--system-dns");
        IPAddress? relayAddress = null;
        if (relayIpText is not null)
        {
            if (!IPAddress.TryParse(relayIpText, out IPAddress? parsedRelay) || parsedRelay.AddressFamily != AddressFamily.InterNetwork)
                throw new CommandLineException($"--relay-ip: expected an IPv4 address, got '{relayIpText}'");
            relayAddress = parsedRelay;
        }
        return new TunCliOptions(
            profilePath, password, rulesPath, dnsServers, relayAddress, interfaceName, mtu, journalPath, createAdapter, wintunDll,
            linuxDnsBackend, systemDnsServers, runSeconds,
            DnsProtocol: dnsProtocol, DohUrl: dohUrl, DotHost: dotHost, DotPort: dotPort,
            DnsBootstrapAddresses: dnsBootstrapAddresses, DnsServerName: dnsServerName, DnsSpecified: dnsSpecified,
            RuleManifestPath: ruleManifestPath, Netstack: netstack, GvisorHelperPath: gvisorHelperPath, EnableIpv6: enableIpv6, Control: control,
            L3Vpn: l3Vpn, L3Address: l3Address, L3Ipv6Address: l3Ipv6Address, PostQuantum: postQuantum, StopOnStdinEof: stopOnStdinEof);
    }

    private static IPAddress ParseL3Address(string text, string optionName, AddressFamily family)
    {
        if (!IPAddress.TryParse(text, out IPAddress? address) || address.AddressFamily != family || !TsubasaSharp.L3Vpn.L3VpnPacketCodec.IsUnicast(address))
            throw new CommandLineException($"{optionName}: expected a unicast {(family == AddressFamily.InterNetwork ? "IPv4" : "IPv6")} address, got '{text}'");
        return address;
    }

    private static IReadOnlyList<IPAddress> ParseIPv4List(string text, string optionName, int maxCount = 4)
    {
        string[] parts = text.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0 || parts.Length > maxCount) throw new CommandLineException($"{optionName}: expected 1..{maxCount} comma-separated IPv4 addresses");
        var result = new List<IPAddress>(parts.Length);
        foreach (string part in parts)
        {
            if (!IPAddress.TryParse(part, out IPAddress? address) || address.AddressFamily != AddressFamily.InterNetwork)
                throw new CommandLineException($"{optionName}: expected an IPv4 address, got '{part}'");
            if (!result.Contains(address)) result.Add(address);
        }
        return result;
    }
}
