using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Client.Relay;
using TsubasaSharp.Crypto;
using TsubasaSharp.Dns;
using TsubasaSharp.Obfs;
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
    int? RunSeconds = null);

internal sealed class TunPreparedHost(TunnelHostOptions options, byte[] psk, ObfsCodec? obfs) : IDisposable
{
    public TunnelHostOptions Options { get; } = options;
    public byte[] Psk { get; } = psk;
    public ObfsCodec? Obfs { get; } = obfs;

    public void Dispose()
    {
        Obfs?.Dispose();
        CryptographicOperations.ZeroMemory(Psk);
    }
}

/// <summary>
/// Foreground desktop TUN command. It composes a real TUN device, OS routes/DNS ownership, the
/// rule/DNS router and the authenticated relay; it refuses rule sets that the DNS bridge cannot
/// represent safely. Requires OS privileges and an installed TUN driver (Wintun on Windows).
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
        writer.WriteLine("  tsubasa-sharp tun --profile PATH [--password PW] [--rules PATH] [--dns IP[,IP]]");
        writer.WriteLine("      [--relay-ip IP] [--interface NAME] [--mtu N] [--journal PATH] [--wintun-dll PATH] [--create-adapter]");
        writer.WriteLine("      [--linux-dns-backend resolvectl|resolvconf] [--system-dns IP[,IP]] [--run-seconds N]");
        writer.WriteLine("");
        writer.WriteLine("Starts an elevated, foreground IPv4 TUN session from a version-1 client profile.");
        writer.WriteLine("The default rules are GROUP g type=manual nodes=relay selected=relay + RULE MATCH,PROXY(g).");
        writer.WriteLine("--rules reads a rule file (max 1 MiB); the current command accepts GROUP lines, DOMAIN and");
        writer.WriteLine("DOMAIN-SUFFIX rules with PROXY or REJECT actions plus a final MATCH,PROXY(group), MATCH,REJECT or");
        writer.WriteLine("MATCH,DIRECT. Non-MATCH DIRECT is refused: domain-dependent DIRECT is not yet represented end to end");
        writer.WriteLine("by the DNS bridge and flow router. MATCH,DIRECT is accepted only when the selected OS platform can");
        writer.WriteLine("construct captured-upstream socket protection for direct TCP and UDP sockets (SO_BINDTODEVICE on");
        writer.WriteLine("Linux; IP_UNICAST_IF or IPV6_UNICAST_IF plus an upstream bind on Windows); otherwise it is refused");
        writer.WriteLine("before tunnel start. With MATCH,DIRECT the resolver default is direct real-IP DNS, so unmatched");
        writer.WriteLine("names resolve without fake-IP and connections use protected direct sockets.");
        writer.WriteLine("Other rule types remain rejected.");
        writer.WriteLine("TCP and UDP are forwarded. PROXY UDP uses the authenticated, capability-negotiated relay");
        writer.WriteLine("datagram extension and fails that flow closed if the relay does not negotiate or rejects it;");
        writer.WriteLine("proxy flows never fall back to direct. DIRECT TCP and UDP both require an active socket protector.");
        writer.WriteLine("--dns defaults to 1.1.1.1,9.9.9.9 for the protected upstream resolver and stays in the OS bypass;");
        writer.WriteLine("proxy DNS uses fake-IP and is resolved at the relay. By default the OS DNS sink is the tunnel peer");
        writer.WriteLine("address (TunnelAddress + 1), so normal application queries enter the TUN, earn fake-IP answers and");
        writer.WriteLine("follow domain rules. --system-dns overrides that sink; it must be a usable host in the tunnel subnet");
        writer.WriteLine("and must not equal the tunnel address, an upstream resolver or a relay bypass address.");
        writer.WriteLine("--linux-dns-backend resolvectl (default) uses per-link resolvectl DNS. resolvconf is Linux-only,");
        writer.WriteLine("atomically writes the tunnel sink to /etc/resolv.conf, journals the prior symlink target or file");
        writer.WriteLine("contents, and restores it exactly; it is intended for isolated namespaces without netns-aware resolved.");
        writer.WriteLine("--relay-ip must be an IPv4 address used both for the relay connection and");
        writer.WriteLine("its bypass route; when omitted it is resolved once from the profile server before routes change.");
        writer.WriteLine("--interface defaults to tsubasa0 and --mtu to 1400. --journal overrides the recovery journal path.");
        writer.WriteLine("`--password` overrides the profile's password environment variable. Its value is visible in the");
        writer.WriteLine("process command line; prefer the environment variable. This command never prints the value.");
        writer.WriteLine("Windows requires an existing Wintun adapter unless --create-adapter is passed, and wintun.dll must be");
        writer.WriteLine("available in the application directory or via --wintun-dll PATH. Linux needs CAP_NET_ADMIN/root and");
        writer.WriteLine("iproute2 plus resolvectl (or the resolvconf backend); SO_BINDTODEVICE needs CAP_NET_RAW. Cancel with");
        writer.WriteLine("--run-seconds N (1..86400) links a timeout into the session cancellation and stops cleanly, restoring");
        writer.WriteLine("routes, DNS and the journal; it is meant for automated validation. Without it tun runs until");
        writer.WriteLine("Ctrl+C; Stop restores routes, DNS and the proxy journal state.");
        writer.WriteLine("Errors: E_TUN_RULES_UNREADABLE, E_TUN_RULES_INVALID, E_TUN_RULES_UNSUPPORTED, E_TUN_RELAY_ADDRESS,");
        writer.WriteLine("E_TUN_OPTIONS_INVALID, E_TUN_RUN_FAILED, E_TUN_STOP_FAILED, E_TUN_RESTORE_PENDING.");
        writer.WriteLine("Exit codes: 0 stopped cleanly, 1 operation failed, 2 usage error. TUN is not wired into the desktop UI yet.");
    }

    internal static async Task<int> RunAsync(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken,
        Func<string, string?>? environment = null,
        Func<string, IPAddress[]>? resolveHost = null)
    {
        environment ??= static name => Environment.GetEnvironmentVariable(name);
        TunCliOptions parsed = Parse(args);
        using TunPreparedHost prepared = await PrepareAsync(parsed, cancellationToken, resolveHost, environment).ConfigureAwait(false);
        using CancellationTokenSource? runCancellation = CreateRunCancellation(cancellationToken, parsed.RunSeconds);
        CancellationToken runToken = runCancellation?.Token ?? cancellationToken;
        await using var host = new TunnelHostClass(prepared.Options);
        int exitCode = 0;
        try
        {
            await host.StartAsync(runToken).ConfigureAwait(false);
            stdout.WriteLine($"tun: running interface={prepared.Options.InterfaceName} state={host.State}");
            await host.RunAsync(runToken).ConfigureAwait(false);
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
            stderr.WriteLine($"tsubasa-sharp: E_TUN_RUN_FAILED: {ex.Code}: {ex.Message}");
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
        if (exitCode == 0)
        {
            stdout.WriteLine($"tun: stopped interface={parsed.InterfaceName}");
        }
        return exitCode;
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
        if (parsed.LinuxDnsBackend == LinuxDnsBackend.ResolvConf && !OperatingSystem.IsLinux())
            throw new CommandLineException("--linux-dns-backend resolvconf is only supported on Linux. No tunnel was started.");
        platform ??= OperatingSystem.IsLinux()
            ? new LinuxTunnelPlatform(new TunnelProcessRunner(), dnsBackend: parsed.LinuxDnsBackend)
            : OperatingSystem.IsWindows()
                ? new WindowsTunnelPlatform(new TunnelProcessRunner())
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

        RuleCompileResult compiled = RuleEngine.Compile(rulesText);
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
            if (rule.Action.Kind == RuleActionKind.Direct && platform?.SupportsSocketProtection != true)
            {
                throw new CliOperationException(
                    "E_TUN_RULES_UNSUPPORTED",
                    $"rule {rule.Index} (MATCH,DIRECT) is refused: the selected OS platform cannot construct captured-upstream socket protection for direct TCP and UDP sockets, so DIRECT traffic could loop back into the TUN. Use MATCH,PROXY or MATCH,REJECT, or run on Linux/Windows where a protector is available. No tunnel was started.");
            }
            bool supported = rule.Type is RuleType.Domain or RuleType.DomainSuffix ||
                (rule.Type == RuleType.Match && rule.Action.Kind is RuleActionKind.Proxy or RuleActionKind.Reject or RuleActionKind.Direct);
            if (!supported)
            {
                throw new CliOperationException(
                    "E_TUN_RULES_UNSUPPORTED",
                    $"rule {rule.Index} ({rule.Type},{rule.Action.Kind}) is not representable by the current DNS-policy bridge; tun accepts DOMAIN and DOMAIN-SUFFIX rules with PROXY or REJECT plus a final MATCH,PROXY, MATCH,REJECT or MATCH,DIRECT (MATCH,DIRECT needs active socket protection; non-MATCH DIRECT is refused). No tunnel was started.");
            }
        }
        DnsPolicyBridgeResult bridge = DnsPolicyRoutingBridge.Build(engine);
        // MATCH becomes the bridge's default action; pass it to the resolver so MATCH,DIRECT resolves
        // real addresses (and MATCH,REJECT blocks) instead of remaining at the Proxy fake-IP default.
        // Domain-scoped DIRECT is refused above until the flow router can recover a domain for it.
        if (bridge.StopGap is { } gap &&
            !(gap.RuleType == RuleType.Match && engine.Rules[gap.RuleIndex].Action.Kind is RuleActionKind.Proxy or RuleActionKind.Reject or RuleActionKind.Direct))
        {
            throw new CliOperationException("E_TUN_RULES_UNSUPPORTED", $"DNS policy translation stopped at rule {gap.RuleIndex} ({gap.RuleType}); no tunnel was started.");
        }

        IPAddress relayAddress = parsed.RelayAddress ?? await ResolveRelayAddressAsync(profile, cancellationToken, resolveHost).ConfigureAwait(false);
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
            IReadOnlyList<IPAddress>? systemDnsServers = parsed.SystemDnsServers;
            if (systemDnsServers is null)
            {
                // Fake-IP answers only work when ordinary OS queries enter the TUN instead of a bypassed
                // upstream resolver. Use the tunnel peer address when it is safe; otherwise leave the sink
                // off (legacy OS DNS) rather than silently colliding with the relay or upstream resolver.
                var defaults = new TunnelHostOptions();
                IPAddress? peer = TunnelHostOptions.GetTunnelPeerAddress(defaults.TunnelAddress, defaults.PrefixLength);
                if (peer is not null && !peer.Equals(relayAddress) && !parsed.DnsServers.Contains(peer))
                    systemDnsServers = [peer];
            }
            ValueTask<RelayStreamClient> RelayClientFactory(CancellationToken ct) =>
                RelayStreamClient.ConnectAsync(relayEndPoint, psk, capturedObfs, options: null, ct: ct);
            var hostOptions = new TunnelHostOptions
            {
                InterfaceName = parsed.InterfaceName,
                Mtu = parsed.Mtu,
                DnsServers = parsed.DnsServers,
                SystemDnsServers = systemDnsServers,
                RelayBypassAddresses = [relayAddress],
                RuleEngine = engine,
                DnsPolicyRules = bridge.Rules,
                DnsPolicyDefaultAction = bridge.DefaultAction,
                EnableFakeIp = true,
                RelayClientFactory = RelayClientFactory,
                ProxyUdpTransport = RelayProxyUdpTransport.FromRelayClient(cancellationToken2 =>
                    RelayStreamClient.ConnectAsync(relayEndPoint, psk, capturedObfs, options: null, ct: cancellationToken2)),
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
            return new TunPreparedHost(hostOptions, psk, obfs);
        }
        catch
        {
            obfs?.Dispose();
            CryptographicOperations.ZeroMemory(psk);
            throw;
        }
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
        string dnsText = DefaultDnsText;
        string? relayIpText = null;
        string interfaceName = "tsubasa0";
        int mtu = DefaultMtu;
        string? journalPath = null;
        bool createAdapter = false;
        string? wintunDll = null;
        string linuxDnsBackendText = "resolvectl";
        string? systemDnsText = null;
        int? runSeconds = null;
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
                case "--dns":
                    dnsText = TakeValue();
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
                default:
                    throw new CommandLineException($"unknown option '{name}'");
            }
        }
        if (string.IsNullOrEmpty(profilePath)) throw new CommandLineException("missing required option --profile PATH");
        if (rulesPath is not null && rulesPath.Length == 0) throw new CommandLineException("--rules requires a non-empty path");
        if (journalPath is not null && journalPath.Length == 0) throw new CommandLineException("--journal requires a non-empty path");
        if (wintunDll is not null && wintunDll.Length == 0) throw new CommandLineException("--wintun-dll requires a non-empty path");
        if (password is not null && password.Length == 0) throw new CommandLineException("--password: value must not be empty");
        IReadOnlyList<IPAddress> dnsServers = ParseIPv4List(dnsText, "--dns");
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
        return new TunCliOptions(profilePath, password, rulesPath, dnsServers, relayAddress, interfaceName, mtu, journalPath, createAdapter, wintunDll, linuxDnsBackend, systemDnsServers, runSeconds);
    }

    private static IReadOnlyList<IPAddress> ParseIPv4List(string text, string optionName)
    {
        string[] parts = text.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length is 0 or > 4) throw new CommandLineException($"{optionName}: expected 1..4 comma-separated IPv4 addresses");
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
