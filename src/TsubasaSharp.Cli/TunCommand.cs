using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Client.Relay;
using TsubasaSharp.Crypto;
using TsubasaSharp.Dns;
using TsubasaSharp.L3Vpn;
using TsubasaSharp.Obfs;
using TsubasaSharp.Protocol;
using TsubasaSharp.Routing;
using TsubasaSharp.Rules;
using TsubasaSharp.Tun;
using TsubasaSharp.Tun.Runtime;
using TsubasaSharp.TunnelHost;
using TunnelHostClass = TsubasaSharp.TunnelHost.TunnelHost;

namespace TsubasaSharp.Cli;

/// <summary>Parsed options of the Layer 3-only <c>tun</c> command.</summary>
internal sealed record TunCliOptions(
    string ProfilePath,
    string? PasswordOverride,
    IPAddress? RelayAddress,
    string InterfaceName,
    int Mtu,
    string? JournalPath,
    bool CreateAdapter,
    string? WintunDllPath,
    LinuxDnsBackend LinuxDnsBackend = LinuxDnsBackend.Resolvectl,
    int? RunSeconds = null,
    bool Control = false,
    PostQuantumPolicy PostQuantum = PostQuantumPolicy.Opportunistic,
    bool StopOnStdinEof = false,
    bool RequireL3Vpn = false,
    L3VpnIpv6Mode Ipv6Mode = L3VpnIpv6Mode.Auto,
    IPAddress? L3Address = null,
    IPAddress? L3Ipv6Address = null);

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
/// Opens the negotiated Layer 3 transport on an already authenticated relay client. Returns null only
/// when the server does not offer the Layer 3 gateway (the caller may then fall back to client-local
/// termination in auto mode). A non-null transport must carry raw IP packets exclusively on the
/// negotiated datagram channel; when it is returned, Owner must dispose the relay last.
/// </summary>
internal delegate ValueTask<L3VpnDatagramSessionTransport?> L3VpnRelayTransportConnector(RelayStreamClient relay, CancellationToken cancellationToken);

/// <summary>
/// Foreground desktop TUN command. TUN is always Layer 3: it composes a real TUN device, OS routes/DNS
/// ownership and a TSLV/1 session with the authenticated relay gateway. The legacy local rule/fake-IP/
/// DNS-interception pipeline is no longer selectable; it survives only as the internal managed
/// client-local termination fallback for auto mode when the server has no Layer 3 gateway. Requires OS
/// privileges and the platform TUN adapter (bundled Wintun DLL on Windows or utun on macOS). Windows
/// creates and removes its own adapter only with <c>--create-adapter</c>.
/// </summary>
internal static class TunCommand
{
    public const int DefaultMtu = TunnelHostOptions.DefaultMtu;
    public const string DefaultDnsText = "1.1.1.1,9.9.9.9";
    public const string DefaultRulesText = "GROUP g type=manual nodes=relay selected=relay\nRULE MATCH,PROXY(g)";

    public static void WriteHelp(TextWriter writer)
    {
        writer.WriteLine("Usage:");
        writer.WriteLine("  tsubasa-sharp tun --profile PATH [--password PW] [--interface NAME] [--mtu N] [--journal PATH]");
        writer.WriteLine("      [--relay-ip IP] [--linux-dns-backend resolvectl|resolvconf] [--run-seconds N]");
        writer.WriteLine("      [--create-adapter] [--wintun-dll PATH] [--l3 auto|require] [--ipv6 [auto|off|require]]");
        writer.WriteLine("      [--l3-address IP] [--l3-ipv6-address IP] [--pq off|auto|require] [--control]");
        writer.WriteLine("      [--stop-on-stdin-eof]");
        writer.WriteLine("--control writes newline-delimited JSON events on stdout instead of human status lines:");
        writer.WriteLine("ready (command=tun, interface, ipv6, ipv6Mode, mtu, l3, backend, server), periodic stats");
        writer.WriteLine("(timestampMs, activeConnections, totalConnections, bytesUp, bytesDown) and stopped. Logs and errors stay on stderr.");
        writer.WriteLine("");
        writer.WriteLine("Starts an elevated, foreground Layer 3 TUN VPN session from a version-1 client profile.");
        writer.WriteLine("TUN is always Layer 3: after authenticating the relay the client opens the TSLV/1 control handshake");
        writer.WriteLine("and exchanges complete raw IPv4/IPv6 packets (TCP, UDP and ICMP as produced by the OS) with the");
        writer.WriteLine("server gateway. The gateway owns forwarding: its network allowlists decide what may be reached and");
        writer.WriteLine("the server sends ICMP errors on behalf of the tunnel. The client never loads routing rules, fake-IP");
        writer.WriteLine("or an in-process DNS interceptor for the Layer 3 path. The in-tunnel DNS sink provided by the gateway");
        writer.WriteLine("is installed as the OS resolver (10.111.222.2, and the gateway IPv6 DNS sink when IPv6 is granted).");
        writer.WriteLine("--l3 auto (default) negotiates Layer 3 first. When the authenticated server does not offer the Layer 3");
        writer.WriteLine("gateway, the session falls back to client-local managed termination over the same relay (reported as");
        writer.WriteLine("backend=local-termination with IPv6 blocked) so the TUN still carries traffic; raw IP is never sent");
        writer.WriteLine("over the legacy reliable stream. --l3 require fails closed before any TUN device or OS state is");
        writer.WriteLine("created when the server does not offer Layer 3.");
        writer.WriteLine("Raw IP packets are carried only by the negotiated Layer 3 datagram channel. If the server offers");
        writer.WriteLine("Layer 3 but the datagram channel is unavailable, the session fails visibly.");
        writer.WriteLine("--ipv6 auto (default) offers the optional IPv6 identity. The server grants IPv6 only when its gateway");
        writer.WriteLine("supports it; if it denies IPv6 the client installs an IPv6 leak block (routes into the TUN without a");
        writer.WriteLine("usable IPv6 address, DNS or relay bypass) and restores the captured OS state on stop. --ipv6 off");
        writer.WriteLine("never offers IPv6. --ipv6 require fails the negotiation unless IPv6 is granted. A bare legacy --ipv6");
        writer.WriteLine("means auto. --l3-address selects the IPv4 identity (default 10.111.222.1); --l3-ipv6-address selects");
        writer.WriteLine("the optional IPv6 identity (default fd74:7375:6261::1).");
        writer.WriteLine("--l3-vpn is accepted as a no-op for compatibility; Layer 3 is always selected.");
        writer.WriteLine("Legacy local-pipeline options (--rules, --rule-manifest, --netstack, --gvisor-helper, --dns,");
        writer.WriteLine("--dns-protocol, --doh-url, --dot-host, --dot-port, --dns-bootstrap, --dns-server-name, --system-dns)");
        writer.WriteLine("are rejected: use the HTTP/SOCKS5 proxy for rule-based routing and custom DNS.");
        writer.WriteLine("--pq off|auto|require selects the post-quantum policy (default auto). A profile with lookName uses");
        writer.WriteLine("the inherently hybrid post-quantum QUIC look handshake, so --pq off is refused while auto and require");
        writer.WriteLine("are satisfied by look.");
        writer.WriteLine("--relay-ip must be an IPv4 address used both for the relay connection and its bypass route; when");
        writer.WriteLine("omitted it is resolved once from the profile server before routes change. The relay bypass exception");
        writer.WriteLine("never covers ordinary IPv6 traffic: IPv6 bypass entries are installed only when IPv6 was granted.");
        writer.WriteLine("--linux-dns-backend resolvectl (default) uses per-link resolvectl DNS; resolvconf is Linux-only and");
        writer.WriteLine("atomically writes and restores /etc/resolv.conf for isolated namespaces.");
        writer.WriteLine("--interface defaults to tsubasa0 on Linux/Windows and to utun on macOS; --mtu defaults to 1400 and is");
        writer.WriteLine("requested in the TSLV/1 hello (the negotiated value is applied). --journal overrides the recovery");
        writer.WriteLine("journal path. OS state captured before changes is restored on stop or failure.");
        writer.WriteLine("The password option overrides the profile's password environment variable.");
        writer.WriteLine("Windows uses wintun.dll next to tsubasa-sharp.exe (or --wintun-dll PATH) and attaches to an existing");
        writer.WriteLine("adapter unless --create-adapter is passed. Linux needs CAP_NET_ADMIN/root and iproute2 plus resolvectl");
        writer.WriteLine("(or resolvconf). macOS needs root or the networking entitlement and uses utun with ifconfig, route and");
        writer.WriteLine("networksetup. --run-seconds N (1..86400) stops cleanly after N seconds and restores OS state.");
        writer.WriteLine("Without it tun runs until Ctrl+C; --stop-on-stdin-eof also treats stdin EOF as a graceful stop request.");
        writer.WriteLine("Errors: E_TUN_OPTIONS_INVALID, E_TUN_RELAY_ADDRESS, E_TUN_RUN_FAILED, E_TUN_STOP_FAILED,");
        writer.WriteLine("E_TUN_RESTORE_PENDING. Exit codes: 0 stopped cleanly, 1 operation failed, 2 usage error.");
    }

    internal static async Task<int> RunAsync(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken,
        Func<string, string?>? environment = null,
        Func<string, IPAddress[]>? resolveHost = null,
        TextReader? standardInput = null,
        L3VpnRelayTransportConnector? l3TransportConnector = null)
    {
        environment ??= static name => Environment.GetEnvironmentVariable(name);
        TunCliOptions parsed = Parse(args);
        // The watcher owns its read cancellation. Awaiting its disposal on every exit (including
        // preparation failures) prevents in-process callers from leaking a pending stdin read.
        await using StdinStopWatcher? stdinWatcher = parsed.StopOnStdinEof
            ? new StdinStopWatcher(standardInput ?? Console.In, cancellationToken, useBlockingConsoleReader: standardInput is null)
            : null;
        CancellationToken operationToken = stdinWatcher?.Token ?? cancellationToken;
        using TunPreparedHost prepared = await PrepareAsync(parsed, operationToken, resolveHost, environment, l3TransportConnector: l3TransportConnector).ConfigureAwait(false);
        using CancellationTokenSource? runCancellation = CreateRunCancellation(operationToken, parsed.RunSeconds);
        CancellationToken runToken = runCancellation?.Token ?? operationToken;
        await using var host = new TunnelHostClass(prepared.Options);
        int exitCode = 0;
        string activeInterface = prepared.Options.InterfaceName;
        using TunControlStream? control = parsed.Control ? new TunControlStream(stdout) : null;
        try
        {
            await host.StartAsync(runToken).ConfigureAwait(false);
            TunnelHostSnapshot started = host.GetSnapshot();
            activeInterface = started.InterfaceName;
            bool ipv6Granted = started.Ipv6Negotiated == true;
            string ipv6ModeText = FormatIpv6Mode(started.Ipv6Mode);
            int negotiatedMtu = started.NegotiatedMtu ?? prepared.Options.Mtu;
            if (control is not null)
            {
                string server = prepared.Options.RelayBypassAddresses.Count > 0
                    ? prepared.Options.RelayBypassAddresses[0] + ":" + prepared.ServerPort.ToString(CultureInfo.InvariantCulture)
                    : string.Empty;
                control.WriteReady(
                    activeInterface,
                    ipv6Granted,
                    server,
                    started.IsLayer3,
                    started.L3Backend,
                    ipv6ModeText,
                    negotiatedMtu);
            }
            else
            {
                stdout.WriteLine($"tun: running interface={activeInterface} state={host.State} l3={started.IsLayer3.ToString().ToLowerInvariant()} backend={started.L3Backend ?? "none"} ipv6={ipv6Granted.ToString().ToLowerInvariant()} mtu={negotiatedMtu.ToString(CultureInfo.InvariantCulture)}");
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

    /// <summary>Formats the negotiated IPv6 mode for the control ready event and diagnostics.</summary>
    internal static string FormatIpv6Mode(L3VpnIpv6Mode? mode) => mode switch
    {
        L3VpnIpv6Mode.Disabled => "off",
        L3VpnIpv6Mode.Require => "require",
        _ => "auto",
    };

    /// <summary>Reads the aggregate counters exposed by the control stats event for the active backend.</summary>
    internal static (long ActiveConnections, long TotalConnections, long BytesUp, long BytesDown) ReadControlStats(TunnelHostSnapshot snapshot)
    {
        TunDataPlaneSnapshot plane = snapshot.DataPlane;
        return snapshot.IsLayer3
            ? (0, 0, plane.L3Vpn.BytesToRelay, plane.L3Vpn.BytesFromRelay)
            : (plane.TcpFlow.Active, plane.TcpFlow.Handled, plane.Pipeline.BytesIn, plane.Pipeline.BytesOut);
    }

    private static async Task PumpControlStatsAsync(TunnelHostClass host, TunControlStream control, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            (long active, long total, long bytesUp, long bytesDown) = ReadControlStats(host.GetSnapshot());
            control.WriteStats(
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                active,
                total,
                bytesUp,
                bytesDown);
        }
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

    /// <summary>Composes validated Layer 3 tunnel host options without opening a device or touching OS state.</summary>
    internal static async Task<TunPreparedHost> PrepareAsync(
        TunCliOptions parsed,
        CancellationToken cancellationToken,
        Func<string, IPAddress[]>? resolveHost = null,
        Func<string, string?>? environment = null,
        ITunnelPlatform? platform = null,
        L3VpnRelayTransportConnector? l3TransportConnector = null)
    {
        environment ??= static name => Environment.GetEnvironmentVariable(name);
        if (!Enum.IsDefined(parsed.LinuxDnsBackend))
            throw new CommandLineException("--linux-dns-backend: unknown value. Expected resolvectl or resolvconf.");
        if (!Enum.IsDefined(parsed.PostQuantum))
            throw new CommandLineException("--pq: unknown value. Expected off, auto or require.");
        if (!Enum.IsDefined(parsed.Ipv6Mode))
            throw new CommandLineException("--ipv6: unknown value. Expected auto, off or require.");
        if (parsed.Ipv6Mode == L3VpnIpv6Mode.Disabled && parsed.L3Ipv6Address is not null)
            throw new CommandLineException("--l3-ipv6-address cannot be combined with --ipv6 off because IPv6 is never offered in that mode.");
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
            // TUN always offers the negotiated Layer 3 datagram rail. The profile's protection
            // settings apply to every whole raw-IP packet on both UDP and fake-TCP carriers.
            // A zero fixed repair count selects continuous FieldFEC adaptation; explicit fixed
            // repairs select fixed FEC/HARQ so the configured redundancy is honored literally.
            var l3RailOptions = new TunnelDatagramRailOptions
            {
                FecGeneration = profile.FecGeneration,
                FecRepairs = profile.FecRepairs,
                Harq = profile.Harq,
                Reorder = profile.Reorder ? ReorderConfig.Default : null,
                ContinuousAdaptive = profile.FecRepairs == 0 && !profile.Harq,
            };
            l3RailOptions.Validate();
            var relayOptions = new RelayStreamClientOptions
            {
                Carrier = profile.Carrier,
                UseUpstreamStreams = profile.UpstreamStreams,
                LookName = profile.LookName,
                PostQuantum = parsed.PostQuantum,
                // Upstream-stream profiles use CapStream instead of TSMS/1, so they cannot open
                // the Layer 3 control mux. Auto mode then uses client-local termination; require fails closed.
                L3Datagrams = profile.UpstreamStreams ? null : l3RailOptions,
            };
            ValueTask<RelayStreamClient> RelayClientFactory(CancellationToken ct) =>
                RelayStreamClient.ConnectAsync(relayEndPoint, psk, capturedObfs, options: relayOptions, ct: ct);
            ValueTask<L3VpnDatagramSessionTransport?> L3VpnTransportFactory(CancellationToken ct) =>
                OpenL3VpnTransportAsync(relayEndPoint, psk, capturedObfs, relayOptions, l3TransportConnector, ct);

            // The defaults below configure only the internal client-local termination fallback used by
            // --l3 auto when the baseline relay has no Layer 3 gateway. They are never selectable by the
            // user and never carry raw IP packets for a server that offers Layer 3.
            bool requireL3 = parsed.RequireL3Vpn;
            RuleEngine engine = CompileFallbackRules();
            DnsPolicyBridgeResult bridge = DnsPolicyRoutingBridge.Build(engine);
            if (bridge.StopGap is { } gap)
                throw new InvalidOperationException($"The built-in fallback rule set is not representable by the DNS policy bridge (rule {gap.RuleIndex}).");
            IReadOnlyList<IPAddress> dnsServers = ParseIPv4List(DefaultDnsText, "internal fallback DNS");
            TunnelHostOptions hostDefaults = new();
            IPAddress l3Ipv4 = parsed.L3Address ?? hostDefaults.TunnelAddress;
            IPAddress l3Ipv6 = parsed.L3Ipv6Address ?? hostDefaults.L3VpnIpv6Address;
            IReadOnlyList<IPAddress>? systemDnsServers = null;
            if (!requireL3)
            {
                // Fake-IP answers only work when ordinary OS queries enter the TUN instead of a bypassed
                // upstream resolver. Use the tunnel peer address when it is safe; otherwise leave the
                // sink off (legacy OS DNS) rather than colliding with the relay or upstream resolver.
                IPAddress? peer = TunnelHostOptions.GetTunnelPeerAddress(hostDefaults.TunnelAddress, hostDefaults.PrefixLength);
                if (peer is not null && !peer.Equals(relayAddress) && !dnsServers.Contains(peer))
                    systemDnsServers = [peer];
            }
            var hostOptions = new TunnelHostOptions
            {
                InterfaceName = parsed.InterfaceName,
                Mtu = parsed.Mtu,
                TunnelAddress = l3Ipv4,
                Ipv6TunnelAddress = hostDefaults.Ipv6TunnelAddress,
                DnsServers = dnsServers,
                DnsTransportConfig = null,
                SystemDnsServers = systemDnsServers,
                RelayBypassAddresses = [relayAddress],
                RuleEngine = requireL3 ? null : engine,
                DnsPolicyRules = requireL3 ? null : bridge.Rules,
                DnsPolicyDefaultAction = requireL3 ? DnsPolicyAction.Direct : bridge.DefaultAction,
                EnableFakeIp = !requireL3,
                EnableIpv6 = false,
                EnableL3Vpn = true,
                RequireL3Vpn = requireL3,
                L3VpnTransportFactory = L3VpnTransportFactory,
                L3VpnIpv6Mode = parsed.Ipv6Mode,
                L3VpnIpv6Address = l3Ipv6,
                L3VpnIpv6PrefixLength = 64,
                RelayClientFactory = requireL3 ? null : RelayClientFactory,
                ProxyUdpTransport = requireL3 ? null : RelayProxyUdpTransport.FromRelayClient(cancellationToken2 =>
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

    private static RuleEngine CompileFallbackRules()
    {
        RuleCompileResult compiled = RuleEngine.Compile(DefaultRulesText);
        if (!compiled.Success || compiled.Engine is null)
            throw new InvalidOperationException("The built-in client-local termination fallback rules could not be compiled.");
        return compiled.Engine;
    }

    /// <summary>
    /// Opens one fresh authenticated relay for the Layer 3 datagram transport. The connector returns null
    /// only when the server does not offer the Layer 3 gateway; the relay is then disposed and auto mode
    /// uses client-local termination. Any failure disposes the relay and surfaces without fallback.
    /// </summary>
    private static async ValueTask<L3VpnDatagramSessionTransport?> OpenL3VpnTransportAsync(
        IPEndPoint relayEndPoint,
        byte[] psk,
        ObfsCodec? obfs,
        RelayStreamClientOptions relayOptions,
        L3VpnRelayTransportConnector? connector,
        CancellationToken cancellationToken)
    {
        RelayStreamClient relay = await RelayStreamClient.ConnectAsync(relayEndPoint, psk, obfs, options: relayOptions, ct: cancellationToken).ConfigureAwait(false);
        try
        {
            L3VpnDatagramSessionTransport? transport = await (connector ?? DefaultL3VpnRelayTransportConnectorAsync)(relay, cancellationToken).ConfigureAwait(false);
            if (transport is null)
            {
                await relay.DisposeAsync().ConfigureAwait(false);
                return null;
            }
            return transport;
        }
        catch
        {
            await relay.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Default relay-to-transport connector. When the authenticated relay does not negotiate the Layer 3
    /// VPN capability, the server has no gateway: returning null lets --l3 auto select client-local
    /// termination. When the server does offer Layer 3, raw IP travels only on the negotiated datagram
    /// rail: the reserved TSMS/1 stream carries the TSLV/1 hello/ack/bye control exchange while every raw
    /// IP packet uses the shared FEC/HARQ/reorder-capable channel on the selected carrier. The relay client
    /// owns the control stream and channel and is disposed last by the returned transport.
    /// </summary>
    internal static async ValueTask<L3VpnDatagramSessionTransport?> DefaultL3VpnRelayTransportConnectorAsync(RelayStreamClient relay, CancellationToken cancellationToken)
    {
        if (!relay.SupportsL3Vpn)
            return null;
        if (!relay.SupportsL3Datagrams || relay.L3DatagramChannel is not { } packets)
            throw new InvalidOperationException("The server offers the Layer 3 VPN gateway but did not negotiate the Layer 3 datagram channel. Raw IP packets are never sent over the legacy reliable stream.");
        var control = await relay.OpenL3VpnAsync(cancellationToken).ConfigureAwait(false);
        return new L3VpnDatagramSessionTransport
        {
            ControlStream = control,
            Packets = packets,
            Owner = relay,
        };
    }

    /// <summary>
    /// Formats the single stderr line for a TUN run failure. Device-open failures keep the stable
    /// code and generic message but append the underlying Wintun/OS diagnostic (missing DLL, wrong
    /// architecture, access denied, adapter name conflict); negotiation failures append the transport
    /// diagnostic, so GUI and interactive users can act on them.
    /// </summary>
    internal static string FormatRunFailure(TunnelHostException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        string detail = exception.Code is TunnelHostErrorCode.DeviceOpenFailed or TunnelHostErrorCode.L3VpnNegotiationFailed &&
            exception.InnerException is { } inner && !string.IsNullOrWhiteSpace(inner.Message)
                ? " " + inner.Message
                : string.Empty;
        return $"tsubasa-sharp: E_TUN_RUN_FAILED: {exception.Code}: {exception.Message}{detail}";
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
        string? relayIpText = null;
        string interfaceName = OperatingSystem.IsMacOS() ? "utun" : "tsubasa0";
        int mtu = DefaultMtu;
        string? journalPath = null;
        bool createAdapter = false;
        string? wintunDll = null;
        string linuxDnsBackendText = "resolvectl";
        int? runSeconds = null;
        bool control = false;
        bool stopOnStdinEof = false;
        bool requireL3 = false;
        L3VpnIpv6Mode ipv6Mode = L3VpnIpv6Mode.Auto;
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
                case "--run-seconds":
                    string runSecondsText = TakeValue();
                    if (!int.TryParse(runSecondsText, NumberStyles.None, CultureInfo.InvariantCulture, out int parsedRunSeconds) || parsedRunSeconds is < 1 or > 86400)
                        throw new CommandLineException($"--run-seconds: expected an integer in 1..86400, got '{runSecondsText}'");
                    runSeconds = parsedRunSeconds;
                    break;
                case "--control":
                    if (inline is not null) throw new CommandLineException("--control takes no value");
                    control = true;
                    break;
                case "--stop-on-stdin-eof":
                    if (inline is not null) throw new CommandLineException("--stop-on-stdin-eof takes no value");
                    stopOnStdinEof = true;
                    break;
                case "--l3":
                    requireL3 = TakeValue().ToLowerInvariant() switch
                    {
                        "auto" => false,
                        "require" => true,
                        var other => throw new CommandLineException($"--l3: expected auto or require, got '{other}'"),
                    };
                    break;
                case "--l3-vpn":
                    if (inline is not null) throw new CommandLineException("--l3-vpn takes no value");
                    // Compatibility no-op: TUN is always Layer 3.
                    break;
                case "--ipv6":
                    string ipv6Text;
                    if (inline is not null)
                    {
                        ipv6Text = inline;
                    }
                    else if (i + 1 < args.Length && args[i + 1] is "auto" or "off" or "require")
                    {
                        ipv6Text = args[++i];
                    }
                    else
                    {
                        // A bare legacy --ipv6 flag now means automatic negotiation.
                        ipv6Text = "auto";
                    }
                    ipv6Mode = ipv6Text.ToLowerInvariant() switch
                    {
                        "auto" => L3VpnIpv6Mode.Auto,
                        "off" => L3VpnIpv6Mode.Disabled,
                        "require" => L3VpnIpv6Mode.Require,
                        var other => throw new CommandLineException($"--ipv6: expected auto, off or require, got '{other}'"),
                    };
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
                case "--rules":
                case "--rule-manifest":
                case "--dns":
                case "--dns-protocol":
                case "--doh-url":
                case "--dot-host":
                case "--dot-port":
                case "--dns-bootstrap":
                case "--dns-server-name":
                case "--system-dns":
                case "--netstack":
                case "--gvisor-helper":
                    throw new CommandLineException($"{name} is not supported: tun is always the Layer 3 VPN and no longer runs the legacy local rule, fake-IP or DNS-interception pipeline. Layer 3 DNS servers are supplied by the gateway; use the HTTP/SOCKS5 proxy for rule-based routing and custom DNS. No tunnel was started.");
                default:
                    throw new CommandLineException($"unknown option '{name}'");
            }
        }
        if (string.IsNullOrEmpty(profilePath)) throw new CommandLineException("missing required option --profile PATH");
        if (journalPath is not null && journalPath.Length == 0) throw new CommandLineException("--journal requires a non-empty path");
        if (wintunDll is not null && wintunDll.Length == 0) throw new CommandLineException("--wintun-dll requires a non-empty path");
        if (password is not null && password.Length == 0) throw new CommandLineException("--password: value must not be empty");
        if (ipv6Mode == L3VpnIpv6Mode.Disabled && l3Ipv6Address is not null)
            throw new CommandLineException("--l3-ipv6-address cannot be combined with --ipv6 off because IPv6 is never offered in that mode.");
        if (linuxDnsBackendText.Length == 0 || linuxDnsBackendText.All(char.IsDigit) ||
            !Enum.TryParse<LinuxDnsBackend>(linuxDnsBackendText, ignoreCase: true, out LinuxDnsBackend linuxDnsBackend) ||
            !Enum.IsDefined(linuxDnsBackend))
        {
            throw new CommandLineException($"--linux-dns-backend: expected resolvectl or resolvconf, got '{linuxDnsBackendText}'");
        }
        IPAddress? relayAddress = null;
        if (relayIpText is not null)
        {
            if (!IPAddress.TryParse(relayIpText, out IPAddress? parsedRelay) || parsedRelay.AddressFamily != AddressFamily.InterNetwork)
                throw new CommandLineException($"--relay-ip: expected an IPv4 address, got '{relayIpText}'");
            relayAddress = parsedRelay;
        }
        return new TunCliOptions(
            profilePath, password, relayAddress, interfaceName, mtu, journalPath, createAdapter, wintunDll,
            linuxDnsBackend, runSeconds, Control: control, PostQuantum: postQuantum, StopOnStdinEof: stopOnStdinEof,
            RequireL3Vpn: requireL3, Ipv6Mode: ipv6Mode, L3Address: l3Address, L3Ipv6Address: l3Ipv6Address);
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

