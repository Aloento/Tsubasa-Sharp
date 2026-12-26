using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using TsubasaSharp.Carrier;
using TsubasaSharp.Client.Relay;
using TsubasaSharp.Crypto;
using TsubasaSharp.FakeTcp;
using TsubasaSharp.Look;
using TsubasaSharp.L3Vpn;
using TsubasaSharp.Obfs;
using TsubasaSharp.Protocol;
using TsubasaSharp.Socks5;
using TsubasaSharp.Streams;
using TsubasaSharp.SystemProxy;
using TsubasaSharp.UpstreamStreams;
using UpstreamStreamResetException = TsubasaSharp.UpstreamStreams.StreamResetException;

namespace TsubasaSharp.Cli;

/// <summary>
/// Local mixed SOCKS5 + HTTP proxy over a v2 UDP session carrying reliable streams in
/// STREAM (0x0F) frames. The relay server accepts both the upstream Tsubasa stream
/// protocol (<see cref="ProtocolV2.CapStream"/>) and TsubasaSharp TSMS/1
/// (<see cref="ProtocolV2.CapTsm"/>); the client selects the upstream protocol with
/// <see cref="RelayStreamClientOptions.UseUpstreamStreams"/> and defaults to TSMS/1.
/// Datagrams are encrypted/authenticated by the tunnel Session, which is mandatory.
/// </summary>
internal static class StreamRelayRuntime
{
    private const ulong StreamCapabilities = ProtocolV2.CapTsm;
    private const ulong RelayCapabilities = ProtocolV2.CapTsm | ProtocolV2.CapStream | RelayDatagramProtocol.Capability;
    private const int StreamHeaderSize = 7;
    private const int MaxStreamPacket = 1000;
    internal const int DefaultMaxPeers = 64;
    // Reserved .invalid name: the relay rejects this target without dialing anything. A rejection
    // (or acceptance by a nonstandard peer) still proves that the authenticated peer answered.
    private const string HealthProbeHost = "health.tsubasa.invalid";
    private const int HealthProbePort = 1;
    private static readonly TimeSpan HealthProbeInterval = TimeSpan.FromMilliseconds(800);
    private static readonly TimeSpan HealthProbeTimeout = TimeSpan.FromMilliseconds(1500);

    public static async Task<int> RunSocks5Async(IPEndPoint listen, IPEndPoint server, ReadOnlyMemory<byte> psk, CancellationToken ct, ObfsCodec? obfs = null, bool control = false, Stream? controlStream = null, CarrierSelectionMode carrier = CarrierSelectionMode.Auto, bool systemProxy = false, string? systemProxyDataDirectory = null, Func<SystemProxyManager>? systemProxyFactory = null, bool useUpstreamStreams = false, PostQuantumPolicy postQuantum = PostQuantumPolicy.Opportunistic, string? lookName = null, ProxyProtocolMode protocol = ProxyProtocolMode.Mixed, string commandName = "socks5", string? proxyUsername = null, string? proxyPassphrase = null, bool cap312 = false)
    {
        string scope = string.IsNullOrEmpty(commandName) ? "socks5" : commandName;
        if (protocol == ProxyProtocolMode.Socks5Only && systemProxy)
            throw new CliOperationException("E_SYSTEM_PROXY_UNSUPPORTED", "system proxy automation requires an HTTP-capable proxy mode; use --protocol mixed or http, or configure a SOCKS5 proxy explicitly.");
        if ((proxyUsername is null) != (proxyPassphrase is null))
            throw new ArgumentException("proxyUsername and proxyPassphrase must be provided together.");
        if (proxyUsername is not null && protocol == ProxyProtocolMode.HttpOnly)
            throw new ArgumentException("proxyUsername and proxyPassphrase require a SOCKS5-capable protocol.", nameof(proxyUsername));
        if (lookName is not null && obfs is not null)
            throw new ArgumentException("QUIC look replaces OBFS and cannot be combined with an obfs codec.", nameof(obfs));
        if (lookName is not null && postQuantum == PostQuantumPolicy.Disabled)
            throw new ArgumentException("QUIC look is inherently hybrid post-quantum and cannot be combined with --pq off; use --pq auto or require.", nameof(postQuantum));
        using var link = CancellationTokenSource.CreateLinkedTokenSource(ct);
        RelayStreamClient? client = null;
        MixedProxyServer? listener = null;
        var counters = new Socks5Counters();
        ConnectionTelemetryBuffer? connectionTelemetry = control ? new ConnectionTelemetryBuffer() : null;
        Socks5ControlOutput? controlOutput = null;
        Task? statsLoop = null;
        Task? probeLoop = null;
        SystemProxyManager? systemProxyManager = null;
        bool systemProxyApplied = false;
        bool systemProxyCleanupFailed = false;
        try
        {
            string streamMode = useUpstreamStreams ? "upstream" : "TSMS/1";
            ulong offeredStream = useUpstreamStreams ? ProtocolV2.CapStream : StreamCapabilities;
            ulong advertisedCapabilities = PostQuantumNegotiation.AdvertisedCapabilities(offeredStream | ProtocolV2.CapPq | (cap312 ? ProtocolV2.Cap312 : 0), postQuantum);
            CliLog.Info(scope, $"connecting relay={server} carrier={CarrierText(carrier)} capabilities=0x{advertisedCapabilities:x} stream={streamMode} provisional obfs={(obfs is null ? "off" : obfs.PrefixStyle.ToString())}");
            try
            {
                client = await RelayStreamClient.ConnectAsync(server, psk, obfs, new RelayStreamClientOptions { Carrier = carrier, UseUpstreamStreams = useUpstreamStreams, PostQuantum = postQuantum, LookName = lookName, UseCap312 = cap312 }, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is PlatformNotSupportedException or NotSupportedException)
            {
                throw new CliOperationException("E_TRANSPORT_UNSUPPORTED", ex.Message);
            }
            CliLog.Info(scope, $"session sid={client.SessionId:x8} carrier={CarrierText(client.SelectedCarrier)} version={ProtocolConstants.Version} caps=0x{client.NegotiatedCapabilities:x} stream={StreamModeText(client)}");
            RelayStreamClient activeClient = client;
            listener = new MixedProxyServer(
                listen,
                (target, token) => ConnectClientAsync(activeClient, target, token),
                message => CliLog.Info(scope, message),
                counters,
                connectionTelemetry)
            {
                ProtocolMode = protocol,
                ProxyUsername = proxyUsername,
                ProxyPassphrase = proxyPassphrase,
                UdpConnector = activeClient.SupportsRelayDatagram
                    ? (target, token) => OpenSocks5UdpFlowAsync(activeClient, target, token)
                    : null,
            };
            await listener.StartAsync(link.Token).ConfigureAwait(false);
            if (!IsLoopbackAddress(listener.BoundEndPoint.Address) && !(protocol == ProxyProtocolMode.Socks5Only && proxyUsername is not null))
            {
                string exposed = protocol == ProxyProtocolMode.Mixed && proxyUsername is not null
                    ? "HTTP proxy side"
                    : ProtocolText(protocol) + " proxy";
                CliLog.Info(scope, $"warning: unauthenticated {exposed} is listening on non-loopback address {listener.BoundEndPoint}; any host that can reach this port may use it. Bind 127.0.0.1 or [::1], or firewall the port on untrusted networks.");
            }
            if (systemProxy)
            {
                try
                {
                    systemProxyManager = systemProxyFactory is null
                        ? new SystemProxyManager(systemProxyDataDirectory)
                        : systemProxyFactory();
                    if (protocol == ProxyProtocolMode.HttpOnly && systemProxyManager.SupportedRoles.HasFlag(SystemProxyRole.Socks))
                    {
                        throw new CliOperationException(
                            "E_SYSTEM_PROXY_UNSUPPORTED",
                            "this system proxy backend configures HTTP and SOCKS roles from one endpoint; use --protocol mixed or socks5 with --system-proxy, or configure an HTTP proxy explicitly.");
                    }
                    SystemProxyRecoveryResult recovery = await systemProxyManager.RecoverIfNeededAsync(ct).ConfigureAwait(false);
                    if (recovery.Outcome != SystemProxyRecoveryOutcome.NothingToRecover)
                        CliLog.Info(scope, $"system proxy recovery={SystemProxyCommand.RecoveryOutcomeText(recovery.Outcome)}");
                    SystemProxyEndpoint systemProxyEndpoint = SystemProxyEndpointFor(listener.BoundEndPoint);
                    await systemProxyManager.EnableAsync(systemProxyEndpoint, ct).ConfigureAwait(false);
                    systemProxyApplied = true;
                    CliLog.Info(scope, $"system proxy enabled endpoint={systemProxyEndpoint} backend={systemProxyManager.BackendName} roles={string.Join(",", SystemProxyCommand.RoleNames(systemProxyManager.SupportedRoles))}");
                }
                catch (SystemProxyException ex)
                {
                    throw new CliOperationException(
                        "E_SYSTEM_PROXY_FAILED",
                        $"system proxy setup failed ({SystemProxyCommand.ErrorCode(ex.Code)}): {ex.Message}");
                }
            }
            if (control)
            {
                controlOutput = controlStream is null ? Socks5ControlOutput.OpenStandardOutput() : new Socks5ControlOutput(controlStream);
                controlOutput.WriteReady(listener.BoundEndPoint, server, scope);
                controlOutput.WriteStats(counters.Snapshot());
                statsLoop = RunStatsLoopAsync(counters, controlOutput, connectionTelemetry!, link.Token);
                Socks5ControlOutput healthOutput = controlOutput;
                probeLoop = Task.Run(
                    () => RunHealthProbeLoopAsync((host, port, token) => activeClient.OpenStreamAsync(host, port, token), healthOutput.WriteHealth, link.Token),
                    CancellationToken.None);
            }
            CliLog.Info(scope, $"ready listen={listener.BoundEndPoint} relay={server} carrier={CarrierText(client.SelectedCarrier)} proxy={ProtocolText(protocol)} caps=0x{client.NegotiatedCapabilities:x} stream={StreamModeText(client)}");
            // Wait on the tunnel without cancelling the relay client before the local listener has
            // stopped accepting and closed its connections; finally disposes the listener first.
            Task cancellation = Task.Delay(Timeout.InfiniteTimeSpan, link.Token);
            Task completed = await Task.WhenAny(client.Completion, cancellation).ConfigureAwait(false);
            if (completed == client.Completion)
                await client.Completion.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            link.Cancel();
            if (systemProxyManager != null)
            {
                string? restoreError = null;
                if (systemProxyApplied)
                {
                    try
                    {
                        await systemProxyManager.DisableAsync(CancellationToken.None).ConfigureAwait(false);
                        CliLog.Info(scope, "system proxy restored");
                    }
                    catch (SystemProxyException ex) when (ex.Code == SystemProxyErrorCode.NotApplied)
                    {
                        // The original settings were already restored.
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        restoreError = ex is SystemProxyException spe
                            ? SystemProxyCommand.ErrorCode(spe.Code) + ": " + ex.Message
                            : ex.Message;
                    }
                }

                // Dispose retries a restore that failed above and resolves any ledger left by a failed
                // enable or by cancellation; it records its own failure in Current.LastError instead of throwing.
                try
                {
                    systemProxyManager.Dispose();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    restoreError ??= ex.Message;
                }

                if (systemProxyManager.LedgerStore.Exists)
                {
                    systemProxyCleanupFailed = true;
                    CliLog.Error(scope, "system proxy restore failed" + (restoreError is null ? "" : " (" + restoreError + ")") + "; the restore ledger was kept. Run 'tsubasa-sharp system-proxy recover' to restore the original settings.");
                }
                else if (restoreError is not null)
                {
                    CliLog.Info(scope, "system proxy restore recovered during cleanup after an initial failure: " + restoreError);
                }
            }
            if (statsLoop != null)
            {
                try { await statsLoop.ConfigureAwait(false); }
                catch (Exception ex) { CliLog.Error(scope, $"stats loop cleanup: {ex.Message}"); }
            }
            if (probeLoop != null)
            {
                try { await probeLoop.ConfigureAwait(false); }
                catch (Exception ex) { CliLog.Error(scope, $"health probe cleanup: {ex.Message}"); }
            }
            if (listener != null)
            {
                try { await listener.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) { CliLog.Error(scope, $"listener cleanup: {ex.Message}"); }
            }
            if (client != null)
            {
                try { await client.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) { CliLog.Error(scope, $"client cleanup: {ex.Message}"); }
            }
            if (controlOutput != null)
            {
                if (connectionTelemetry != null)
                    FlushConnections(connectionTelemetry, controlOutput);
                controlOutput.WriteStats(counters.Snapshot());
                controlOutput.WriteStopped();
                await controlOutput.DisposeAsync().ConfigureAwait(false);
            }
            CliLog.Info(scope, "stopped");
        }

        return systemProxyCleanupFailed ? 1 : 0;
    }

    private static async ValueTask<ISocks5UdpFlow> OpenSocks5UdpFlowAsync(
        RelayStreamClient client,
        Socks5Target target,
        CancellationToken ct)
    {
        RelayUdpFlow flow = await client.OpenUdpAsync(target.Host, target.Port, ct).ConfigureAwait(false);
        return new RelayUdpFlowAdapter(flow);
    }

    private static string ProtocolText(ProxyProtocolMode protocol) => protocol switch
    {
        ProxyProtocolMode.HttpOnly => "http",
        ProxyProtocolMode.Socks5Only => "socks5",
        _ => "socks5+http",
    };

    private static bool IsLoopbackAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return IPAddress.IsLoopback(address);
    }

    internal static SystemProxyEndpoint SystemProxyEndpointFor(IPEndPoint bound)
    {
        IPAddress address = bound.Address;
        if (address.Equals(IPAddress.Any))
            address = IPAddress.Loopback;
        else if (address.Equals(IPAddress.IPv6Any))
            address = IPAddress.IPv6Loopback;
        return new SystemProxyEndpoint(address.ToString(), bound.Port);
    }

    private static string CarrierText(CarrierKind carrier) => carrier == CarrierKind.FakeTcp ? "fake-tcp" : "udp";

    private static string CarrierText(CarrierSelectionMode carrier) => carrier switch
    {
        CarrierSelectionMode.Udp => "udp",
        CarrierSelectionMode.FakeTcp => "fake-tcp",
        _ => "auto",
    };

    private static string StreamModeText(RelayStreamClient client) => client.UsesUpstreamStreams ? "upstream" : "TSMS/1";

    private static async ValueTask<ISocks5Connection> ConnectClientAsync(RelayStreamClient client, Socks5Target target, CancellationToken ct)
    {
        try
        {
            Stream stream = await client.OpenStreamAsync(target.Host, target.Port, ct).ConfigureAwait(false);
            return new MuxConnection(stream);
        }
        catch (StreamOpenRejectedException ex) when (ex.Reason == StreamRejectReason.Refused)
        {
            throw new SocketException((int)SocketError.ConnectionRefused);
        }
        catch (StreamOpenRejectedException ex) when (ex.Reason == StreamRejectReason.HostUnreachable)
        {
            throw new SocketException((int)SocketError.HostUnreachable);
        }
    }

    private static async Task RunStatsLoopAsync(
        Socks5Counters counters,
        Socks5ControlOutput output,
        ConnectionTelemetryBuffer connections,
        CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                output.WriteStats(counters.Snapshot());
                // One coalesced latest row per changed flow: bounded by the buffer capacity, and all
                // writes happen here or on the final cleanup path, never on a proxy connection thread.
                FlushConnections(connections, output);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private static void FlushConnections(ConnectionTelemetryBuffer connections, Socks5ControlOutput output)
    {
        foreach (ProxyConnectionInfo connection in connections.Drain())
            output.WriteConnection(connection);
    }

    /// <summary>
    /// Periodically opens a stream to a reserved sentinel target. The relay rejects it locally, so a
    /// rejection is a successful liveness check; a timeout or transport failure means the peer is not
    /// answering even if the local listener can still emit activity counters.
    /// </summary>
    private static async Task RunHealthProbeLoopAsync(Func<string, int, CancellationToken, ValueTask<Stream>> open, Action<bool> report, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            bool reachable;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(HealthProbeTimeout);
                try
                {
                    await using Stream stream = await open(HealthProbeHost, HealthProbePort, timeout.Token).ConfigureAwait(false);
                    if (stream is StreamChannelStream upstream)
                    {
                        // Upstream OPEN is optimistic: the relay's rejection arrives asynchronously as RESET.
                        byte[] probe = new byte[1];
                        _ = await upstream.ReadAsync(probe, timeout.Token).ConfigureAwait(false);
                    }
                    reachable = true;
                }
                catch (StreamOpenRejectedException)
                {
                    reachable = true;
                }
                catch (UpstreamStreamResetException)
                {
                    reachable = true;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (StreamLimitException)
                {
                    // Stream pressure is not evidence of a dead peer; leave health unresolved.
                    try { await Task.Delay(HealthProbeInterval, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                    continue;
                }
                catch (Exception)
                {
                    reachable = false;
                }
            }
            if (ct.IsCancellationRequested) break;
            report(reachable);
            try { await Task.Delay(HealthProbeInterval, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    public static async Task<int> RunRelayAsync(IPEndPoint listen, ReadOnlyMemory<byte> psk, CancellationToken ct, ObfsCodec? obfs = null, CarrierSelectionMode transport = CarrierSelectionMode.Auto, PostQuantumPolicy postQuantum = PostQuantumPolicy.Opportunistic, IPEndPoint? lookSite = null, LookFirstFlightShape? lookShape = null, L3VpnGateway? vpnGateway = null, TimeSpan? postQuantumExchangeTimeout = null, Action<uint>? onSessionClosed = null, int maxPeers = DefaultMaxPeers, PeerTaskTracker? taskTracker = null, RelayDatagramServerOptions? relayDatagramOptions = null, RelayL3DatagramSessionHandler? l3DatagramHandler = null, TunnelDatagramRailOptions? l3DatagramRailOptions = null, bool cap312 = false)
    {
        if (maxPeers < 1)
            throw new ArgumentOutOfRangeException(nameof(maxPeers));
        l3DatagramRailOptions?.Validate();
        if (lookSite is not null)
        {
            if (obfs is not null)
                throw new ArgumentException("QUIC look replaces OBFS and cannot be combined with an obfs codec.", nameof(obfs));
            if (postQuantum == PostQuantumPolicy.Disabled)
                throw new ArgumentException("QUIC look is inherently hybrid post-quantum and cannot be combined with --pq off; use --pq auto or require.", nameof(postQuantum));
            if (transport == CarrierSelectionMode.FakeTcp)
                throw new NotSupportedException("QUIC look is only available on the UDP carrier; fake-TCP is not supported.");
        }
        using var link = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bool l3DatagramEnabled = vpnGateway is not null && l3DatagramHandler is not null;
        ulong relayCapabilities = RelayCapabilities | (vpnGateway is null ? 0 : L3VpnProtocol.Capability) |
            (l3DatagramEnabled ? TunnelDatagramProtocol.Capability : 0) |
            (cap312 ? ProtocolV2.Cap312 : 0);
        HandshakeResponder? responder = null;
        var responderGate = new object();
        var peers = new Dictionary<uint, RelayPeer>();
        void RemovePeer(RelayPeer peer)
        {
            lock (peers)
            {
                if (peers.TryGetValue(peer.SessionId, out RelayPeer? current) && ReferenceEquals(current, peer))
                    peers.Remove(peer.SessionId);
            }
        }
        var peerTasks = taskTracker ?? new PeerTaskTracker();
        var loops = new List<Task>();
        var sendGate = new object();
        Socket? wire = null;
        DatagramTcpListener? fake = null;
        bool useUdp = transport is CarrierSelectionMode.Udp or CarrierSelectionMode.Auto;
        bool useFake = transport is CarrierSelectionMode.FakeTcp or CarrierSelectionMode.Auto;
        // QUIC look is defined over UDP only; auto keeps its UDP listener and never probes fake-TCP in this mode.
        if (lookSite is not null) useFake = false;
        QuicLookServerFront? lookFront = null;
        QuicLookSiteRelay? siteRelay = null;
        QuicLookDataShaper? lookShaper = null;
        QuicLookDataShaper? lookShortShaper = null;

        if (useFake)
        {
            bool ipv4Listen = listen.AddressFamily == AddressFamily.InterNetwork;
            FakeTcpCapability capability = FakeTcpCapabilities.Probe();
            if (!capability.Supported || !ipv4Listen)
            {
                string reason = !ipv4Listen && capability.Supported
                    ? "fake-TCP transport requires an IPv4 listen address"
                    : "fake-TCP transport is unavailable: " + capability.Detail;
                if (transport == CarrierSelectionMode.FakeTcp)
                    throw new CliOperationException("E_TRANSPORT_UNSUPPORTED", reason);
                CliLog.Info("relay", $"{reason}; auto transport uses UDP only");
                useFake = false;
            }
        }

        try
        {
            if (useUdp)
                wire = UdpSupport.Bind(listen);

            if (lookSite is not null)
            {
                if (wire is null) throw new InvalidOperationException("QUIC look requires a UDP listener.");
                lookShaper = new QuicLookDataShaper(psk.Span, client: false);
                lookShortShaper = new QuicLookDataShaper(psk.Span, client: false, shortHeaders: true);
                lookFront = new QuicLookServerFront(psk.Span, relayCapabilities, flightShape: lookShape);
                Socket lookSocket = wire;
                siteRelay = new QuicLookSiteRelay(lookSite, (prober, data) =>
                {
                    SendWire(lookSocket, sendGate, data.ToArray(), prober, "look site reply");
                    return ValueTask.CompletedTask;
                });
            }

            if (useFake)
            {
                ushort port = wire is not null
                    ? checked((ushort)((IPEndPoint)wire.LocalEndPoint!).Port)
                    : listen.Port != 0 ? checked((ushort)listen.Port) : ResolveFreeTcpPort();
                try
                {
                    fake = DatagramTcpListener.Bind(port, CreateInitialSequenceNumber(), new DatagramTcpListenerOptions { MaxPeers = maxPeers }, localAddress: listen.Address);
                }
                catch (Exception ex)
                {
                    if (transport == CarrierSelectionMode.FakeTcp)
                        throw new CliOperationException("E_TRANSPORT_BIND_FAILED", $"could not bind fake-TCP listener on port {port}: {ex.Message}");
                    CliLog.Error("relay", $"fake-TCP listener on port {port} could not be bound ({ex.Message}); auto transport uses UDP only");
                    fake?.Dispose();
                    fake = null;
                    useFake = false;
                }
            }

            // Live carrier migration is offered only when both datagram listeners exist. It is
            // a private opt-in capability; fixed UDP, fixed fake-TCP, IPv6 and look sessions do
            // not advertise it and keep their original single-carrier behavior.
            ulong liveCapabilities = relayCapabilities |
                (wire is not null && fake is not null ? RelayLiveCarrierProtocol.Capability : 0);
            responder = new HandshakeResponder(psk.Span, ProtocolConstants.Version, ProtocolConstants.Version, liveCapabilities | ProtocolV2.CapPq, postQuantumPolicy: postQuantum);
            IPEndPoint boundEndPoint = wire is not null
                ? (IPEndPoint)wire.LocalEndPoint!
                : new IPEndPoint(listen.Address, fake!.Port);

            Action<byte[], IPEndPoint>? udpSend = wire is null ? null : (data, destination) => SendWire(wire, sendGate, data, destination, "stream data");
            Action<byte[], IPEndPoint>? fakeSend = fake is null ? null : (data, destination) => SendFakeTcp(fake, sendGate, data, destination, "stream data");

            Action<byte[], IPEndPoint>? lookSend = lookShaper is null || wire is null
                ? null
                : (data, destination) => SendWire(wire, sendGate, data, destination, "look data");

            void HandleLookDatagram(ReadOnlySpan<byte> datagram, IPEndPoint remote, Action<byte[], IPEndPoint> sendRaw)
            {
                if (datagram.Length == 0 || lookFront is null || siteRelay is null || lookShaper is null) return;
                if ((datagram[0] & 0x80) != 0)
                {
                    QuicLookServerAnswer answer = lookFront.Offer(remote, datagram);
                    switch (answer.Verdict)
                    {
                        case QuicLookServerVerdict.Replied:
                            if (answer.Session is { } session)
                            {
                                RelayPeer? peer = null;
                                bool duplicate = false;
                                bool atCapacity = false;
                                lock (peers)
                                {
                                    if (peers.ContainsKey(answer.SessionId))
                                    {
                                        duplicate = true;
                                    }
                                    else if (peers.Count >= maxPeers)
                                    {
                                        atCapacity = true;
                                    }
                                    else
                                    {
                                        try
                                        {
                                            Func<byte[], byte[]> lookOuterWrap = session.Has(ProtocolV2.Cap312)
                                                ? data => lookShortShaper!.Wrap(data)
                                                : data => lookShaper.Wrap(data);
                                            peer = new RelayPeer(session, remote, lookSend!, vpnGateway, RemovePeer, onSessionClosed, postQuantumExchangeTimeout, relayDatagramOptions, l3DatagramHandler, l3DatagramRailOptions, lookOuterWrap);
                                            peers.Add(answer.SessionId, peer);
                                        }
                                        catch (Exception ex)
                                        {
                                            session.Dispose();
                                            CliLog.Error("relay", $"could not open look session for {remote}: {ex.Message}");
                                            return;
                                        }
                                    }
                                }
                                if (duplicate || atCapacity)
                                {
                                    session.Dispose();
                                    if (duplicate)
                                        CliLog.Error("relay", $"duplicate session id {answer.SessionId:x8} from {remote} ignored");
                                    else
                                        CliLog.Info("relay", $"peer limit {maxPeers} reached; refused look session {answer.SessionId:x8} from {remote}");
                                    return;
                                }
                                peer!.Start(link.Token);
                                peerTasks.Add(peer.Completion);
                                CliLog.Info("relay", $"look session {answer.SessionId:x8} established peer={remote} caps=0x{session.NegotiatedCapabilities:x}");
                            }
                            foreach (byte[] reply in answer.Datagrams) sendRaw(reply, remote);
                            break;
                        case QuicLookServerVerdict.Repeat:
                            foreach (byte[] reply in answer.Datagrams) sendRaw(reply, remote);
                            break;
                        case QuicLookServerVerdict.Refused:
                            CliLog.Info("relay", $"refused look handshake from {remote}: {answer.ErrorMessage}");
                            break;
                        case QuicLookServerVerdict.NotOurs:
                            foreach (byte[] siteDatagram in answer.SiteDatagrams) siteRelay.Forward(remote, siteDatagram);
                            break;
                    }
                    return;
                }

                if (lookShaper.TryPeekSessionId(datagram, out uint sid))
                {
                    RelayPeer? peer;
                    lock (peers) peers.TryGetValue(sid, out peer);
                    if (peer is not null && !peer.UsesShortHeaders && lookShaper.TryUnwrap(datagram, out byte[] inner))
                    {
                        peer.HandleWireDatagram(inner, lookSend, remote);
                        return;
                    }
                }
                if (lookShortShaper is not null && lookShortShaper.TryPeekSessionId(datagram, out uint shortSid))
                {
                    RelayPeer? shortPeer;
                    lock (peers) peers.TryGetValue(shortSid, out shortPeer);
                    if (shortPeer is not null && shortPeer.UsesShortHeaders && lookShortShaper.TryUnwrap(datagram, out byte[] shortInner))
                    {
                        shortPeer.HandleWireDatagram(shortInner, lookSend, remote);
                        return;
                    }
                }
                // Unknown short-header packets are only carried to the site for a prober that already has a site flow.
                if (siteRelay.HasFlow(remote)) siteRelay.Forward(remote, datagram);
            }

            void HandleDatagram(ReadOnlySpan<byte> datagram, IPEndPoint remote, Action<byte[], IPEndPoint> send, bool fakeTcp)
            {
                if (obfs is not null)
                {
                    byte[]? unwrapped = null;
                    if (obfs.TryPeekSessionId(datagram, out uint oldSid))
                    {
                        bool allowOld = oldSid == 0;
                        if (!allowOld)
                        {
                            RelayPeer? oldPeer;
                            lock (peers) peers.TryGetValue(oldSid, out oldPeer);
                            allowOld = oldPeer is not null && !oldPeer.UsesShortHeaders;
                        }
                        if (allowOld && obfs.TryUnwrap(datagram, out byte[] oldPacket)) unwrapped = oldPacket;
                    }
                    if (unwrapped is null && obfs.TryPeekSessionIdShort(datagram, out uint shortSid))
                    {
                        RelayPeer? shortPeer;
                        lock (peers) peers.TryGetValue(shortSid, out shortPeer);
                        if (shortPeer is not null && shortPeer.UsesShortHeaders && obfs.TryUnwrapShort(datagram, out byte[] shortPacket))
                            unwrapped = shortPacket;
                    }
                    if (unwrapped is null) return;
                    datagram = unwrapped;
                }

                if (datagram.Length >= 4 && BinaryPrimitives.ReadUInt32BigEndian(datagram) == 0)
                {
                    if (fakeTcp &&
                        HandshakeCodec.TryParseInit(datagram, psk.Span, out HandshakeInitMessage? init) == HandshakeError.None &&
                        init is not null &&
                        !IsFakeTcpHandshakeAllowed(init.Capabilities, l3DatagramEnabled))
                    {
                        // Unreliable fake-TCP must not carry TSMS/1 proxy streams. The only accepted
                        // fake-TCP TSMS/1 use is the explicit private L3 datagram opt-in, which also
                        // needs a configured gateway and handler so the peer has a datagram rail.
                        CliLog.Info("relay", $"rejected fake-TCP handshake from {remote}: TSMS/1 requires explicit L3 datagram opt-in");
                        return;
                    }
                    HandshakeAcceptResult accepted;
                    try
                    {
                        lock (responderGate)
                            accepted = responder!.Accept(datagram);
                    }
                    catch (Exception ex)
                    {
                        CliLog.Error("relay", $"handshake processing failed for {remote}: {ex.Message}");
                        return;
                    }
                    if (accepted.Succeeded && accepted.Session is { } session)
                    {
                        uint sid = session.SessionId;
                        RelayPeer? peer = null;
                        bool duplicate = false;
                        bool atCapacity = false;
                        lock (peers)
                        {
                            if (peers.ContainsKey(sid))
                            {
                                duplicate = true;
                            }
                            else if (peers.Count >= maxPeers)
                            {
                                atCapacity = true;
                            }
                            else
                            {
                                try
                                {
                                    Func<byte[], byte[]>? outerWrap = obfs is null
                                        ? null
                                        : data => (session.Has(ProtocolV2.Cap312) ? obfs.WrapShort(data) : obfs.Wrap(data));
                                    peer = new RelayPeer(session, remote, send, vpnGateway, RemovePeer, onSessionClosed, postQuantumExchangeTimeout, relayDatagramOptions, l3DatagramHandler, l3DatagramRailOptions, outerWrap);
                                    peers.Add(sid, peer);
                                }
                                catch (Exception ex)
                                {
                                    session.Dispose();
                                    CliLog.Error("relay", $"could not open stream session for {remote}: {ex.Message}");
                                    return;
                                }
                            }
                        }
                        if (duplicate || atCapacity)
                        {
                            session.Dispose();
                            if (duplicate)
                                CliLog.Error("relay", $"duplicate session id {sid:x8} from {remote} ignored");
                            else
                                CliLog.Info("relay", $"peer limit {maxPeers} reached; refused session {sid:x8} from {remote}");
                            return;
                        }
                        peer!.Start(link.Token);
                        peerTasks.Add(peer.Completion);
                        // Do not confirm a session that did not obtain a peer slot. The dialer would
                        // otherwise wait on a socket that is never admitted by the relay.
                        if (accepted.Response is { } response)
                            send(obfs is null ? response : obfs.Wrap(response), remote);
                        CliLog.Info("relay", $"session {sid:x8} established peer={remote} caps=0x{session.NegotiatedCapabilities:x}");
                    }
                    else
                    {
                        if (accepted.Response is { } response)
                            send(obfs is null ? response : obfs.Wrap(response), remote);
                        if (accepted.IsRefusal)
                        {
                            CliLog.Info("relay", $"refused handshake from {remote}: peer versions {accepted.PeerMinVersion}..{accepted.PeerMaxVersion}, local {accepted.LocalMinVersion}..{accepted.LocalMaxVersion}");
                        }
                        else if (accepted.Error == HandshakeError.PostQuantumRequired)
                        {
                            CliLog.Info("relay", $"rejected handshake from {remote}: post-quantum capability required by local policy");
                        }
                    }
                }
                else if (datagram.Length >= 4)
                {
                    uint sid = BinaryPrimitives.ReadUInt32BigEndian(datagram);
                    RelayPeer? peer;
                    lock (peers) peers.TryGetValue(sid, out peer);
                    peer?.HandleWireDatagram(datagram, send, remote);
                }
            }

            string carrierText = (wire, fake) switch
            {
                (not null, not null) => "udp+fake-tcp",
                (null, not null) => "fake-tcp",
                _ => "udp",
            };
            CliLog.Info("relay", $"ready listen={boundEndPoint} carriers={carrierText} capabilities=0x{responder.Capabilities:x} streams=TSMS/1+upstream udp=ext-0x10/v1/no-token l3vpn={(vpnGateway is null ? "off" : "on")} obfs={(obfs is null ? "off" : obfs.PrefixStyle.ToString())}{(lookSite is null ? "" : $" look=quic lookSite={lookSite}")}");

            if (wire is not null)
            {
                Socket udpWire = wire;
                Action<byte[], IPEndPoint> send = udpSend!;
                loops.Add(Task.Run(async () =>
                {
                    var buffer = new byte[65535];
                    while (!link.IsCancellationRequested)
                    {
                        SocketReceiveFromResult received;
                        try
                        {
                            received = await udpWire.ReceiveFromAsync(buffer, UdpSupport.AnyEndPoint(listen), link.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (link.IsCancellationRequested) { break; }
                        catch (SocketException) when (link.IsCancellationRequested) { break; }
                        catch (ObjectDisposedException) when (link.IsCancellationRequested) { break; }
                        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
                        {
                            CliLog.Info("relay", "ignored UDP connection-reset indication");
                            continue;
                        }
                        var remote = (IPEndPoint)received.RemoteEndPoint;
                        if (lookFront is not null) HandleLookDatagram(buffer.AsSpan(0, received.ReceivedBytes), remote, send);
                        else HandleDatagram(buffer.AsSpan(0, received.ReceivedBytes), remote, send, fakeTcp: false);
                    }
                }, CancellationToken.None));
            }
            if (fake is not null)
            {
                DatagramTcpListener listener = fake;
                Action<byte[], IPEndPoint> send = fakeSend!;
                loops.Add(Task.Run(async () =>
                {
                    while (!link.IsCancellationRequested)
                    {
                        DatagramTcpDatagram received;
                        try
                        {
                            received = await listener.ReceiveAsync(link.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (link.IsCancellationRequested) { break; }
                        catch (ObjectDisposedException) when (link.IsCancellationRequested) { break; }
                        catch (Exception ex) when (!link.IsCancellationRequested)
                        {
                            CliLog.Error("relay", $"fake-TCP receive failed: {ex.Message}");
                            break;
                        }
                        if (received.Payload.Length == 0) continue;
                        HandleDatagram(received.Payload, received.RemoteEndPoint.ToIPEndPoint(), send, fakeTcp: true);
                    }
                }, CancellationToken.None));
            }

            await Task.WhenAll(loops).ConfigureAwait(false);
            return 0;
        }
        finally
        {
            link.Cancel();
            Task[] activeLoops;
            lock (loops) activeLoops = loops.ToArray();
            try { await Task.WhenAll(activeLoops).ConfigureAwait(false); }
            catch (OperationCanceledException) when (link.IsCancellationRequested) { }
            catch (Exception) { }
            // Only after every receive loop has exited can no late admission add another peer.
            // Snapshot completion tasks afterwards so shutdown waits for newly admitted peers too.
            Task[] pending = peerTasks.Snapshot();
            try { await Task.WhenAll(pending).ConfigureAwait(false); }
            catch (OperationCanceledException) when (link.IsCancellationRequested) { }
            catch (Exception ex) { CliLog.Error("relay", $"peer tasks ended with an error: {ex.Message}"); }
            lock (peers) peers.Clear();
            try { siteRelay?.Dispose(); } catch (Exception ex) { CliLog.Error("relay", $"look site relay cleanup: {ex.Message}"); }
            try { lookFront?.Dispose(); } catch (Exception ex) { CliLog.Error("relay", $"look handshake cleanup: {ex.Message}"); }
            try { fake?.Dispose(); } catch (Exception ex) { CliLog.Error("relay", $"fake-TCP listener cleanup: {ex.Message}"); }
            wire?.Dispose();
            CliLog.Info("relay", "stopped");
        }
    }

    /// <summary>
    /// Fake-TCP is an unreliable datagram carrier. Ordinary proxy streams must use the upstream
    /// reliable stream protocol, never TSMS/1, so a fake-TCP handshake offering TSMS/1 is accepted
    /// only for the explicit private L3 datagram opt-in (both the L3 stream capability and the
    /// datagram capability offered, with a gateway and L3 handler configured on this relay).
    /// </summary>
    internal static bool IsFakeTcpHandshakeAllowed(ulong offeredCapabilities, bool l3DatagramEnabled)
    {
        if ((offeredCapabilities & ProtocolV2.CapTsm) == 0) return true;
        // Auto mode dual-offers CapStream and CapTsm on its UDP probe so the relay can pick the
        // upstream stream protocol (it prefers CapStream whenever negotiated). That is still a
        // CapStream handshake, never TSMS/1, and is allowed on fake-TCP.
        if ((offeredCapabilities & ProtocolV2.CapStream) != 0) return true;
        return l3DatagramEnabled &&
            (offeredCapabilities & TunnelDatagramProtocol.Capability) == TunnelDatagramProtocol.Capability &&
            (offeredCapabilities & L3VpnProtocol.Capability) == L3VpnProtocol.Capability;
    }

    private static void SendFakeTcp(DatagramTcpListener listener, object gate, byte[] data, IPEndPoint destination, string what, ObfsCodec? obfs = null)
    {
        try
        {
            if (destination.AddressFamily != AddressFamily.InterNetwork)
                throw new InvalidOperationException("fake-TCP can only send to IPv4 peers");
            byte[] wireData = obfs is null ? data : obfs.Wrap(data);
            var peer = new Ipv4EndPoint(Ipv4Address.FromIPAddress(destination.Address), checked((ushort)destination.Port));
            lock (gate) listener.SendTo(peer, wireData);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException or InvalidOperationException or ArgumentException)
        {
            CliLog.Error("relay", $"send {what} to {destination} failed: {ex.Message}");
        }
    }

    private static ushort ResolveFreeTcpPort()
    {
        using var reservation = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        reservation.Bind(new IPEndPoint(IPAddress.Any, 0));
        return checked((ushort)((IPEndPoint)reservation.LocalEndPoint!).Port);
    }

    private static uint CreateInitialSequenceNumber()
    {
        Span<byte> bytes = stackalloc byte[4];
        RandomNumberGenerator.Fill(bytes);
        return BinaryPrimitives.ReadUInt32BigEndian(bytes);
    }

    // During the pre-session handshake only the connected-UDP ICMP port-unreachable pair means the
    // relay is not listening yet. Permanent routing failures (host/network down or unreachable) must
    // fail instead of retrying forever with an ever-growing backoff.
    internal static bool IsTransientHandshakeError(SocketError error) =>
        error is SocketError.ConnectionReset or SocketError.ConnectionRefused;

    // A connected UDP socket reports an ICMP port-unreachable (for example after a relay restart) on a
    // later receive: ECONNREFUSED on Unix and WSAECONNRESET on Windows. Those indications describe the
    // last datagram, not the socket, so the tunnel must keep receiving and let the health probe report
    // the lost peer instead of tearing down the local proxy.
    internal static bool IsTransientTunnelReceiveError(SocketError error) =>
        error is SocketError.ConnectionReset
            or SocketError.ConnectionRefused
            or SocketError.HostDown
            or SocketError.HostUnreachable
            or SocketError.NetworkDown
            or SocketError.NetworkReset
            or SocketError.NetworkUnreachable;

    private static byte[] BuildStreamFrame(ReadOnlySpan<byte> packet, uint token = 0)
    {
        if (packet.Length > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(packet), "STREAM payload exceeds 65535 bytes");
        var frame = new byte[StreamHeaderSize + packet.Length];
        frame[0] = (byte)TunnelFrameType.Stream;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(1), (ushort)packet.Length);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(3), token);
        packet.CopyTo(frame.AsSpan(StreamHeaderSize));
        return frame;
    }

    /// <summary>Extracts the real STREAM payload using the outer v2 header (type, len u16, token u32) and ignores zero padding.</summary>
    private static bool TryGetStreamPayload(byte[] frame, out ReadOnlySpan<byte> payload, out uint token)
    {
        if (frame.Length >= StreamHeaderSize && frame[0] == (byte)TunnelFrameType.Stream)
        {
            int length = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(1));
            if (length <= frame.Length - StreamHeaderSize)
            {
                payload = frame.AsSpan(StreamHeaderSize, length);
                token = BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(3));
                return true;
            }
        }
        payload = default;
        token = 0;
        return false;
    }

    private static void SendWire(Socket wire, object gate, byte[] data, IPEndPoint destination, string what, ObfsCodec? obfs = null)
    {
        try
        {
            byte[] wireData = obfs is null ? data : obfs.Wrap(data);
            lock (gate) wire.SendTo(wireData, SocketFlags.None, destination);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            CliLog.Error("relay", $"send {what} to {destination} failed: {ex.Message}");
        }
    }

    private static byte AddressTypeFor(string host)
    {
        if (!IPAddress.TryParse(host, out IPAddress? address)) return 3; // domain; resolved only by the exit relay
        return address.AddressFamily == AddressFamily.InterNetwork ? (byte)1 : (byte)4;
    }

    private static StreamRejectReason MapRejectReason(Exception exception) => exception switch
    {
        SocketException { SocketErrorCode: SocketError.ConnectionRefused } => StreamRejectReason.Refused,
        SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.HostUnreachable or SocketError.NetworkUnreachable } => StreamRejectReason.HostUnreachable,
        TimeoutException => StreamRejectReason.Refused,
        _ => StreamRejectReason.Refused,
    };

    private sealed class RelayPeer
    {
        private readonly Session _session;
        private readonly object _routeGate = new();
        private IPEndPoint _clientEndpoint;
        private Action<byte[], IPEndPoint> _sendWire;
        private readonly StreamMux? _mux;
        private readonly StreamConnection? _upstream;
        private readonly ShortStreamEnvelope _shortEnvelope;
        private readonly Func<byte[], byte[]> _outerWrap;
        private readonly LinkReportTracker? _linkReports;
        private uint _upstreamStreamToken;
        private byte _lastLinkPath;
        private readonly RelayDatagramServerSession? _udp;
        private readonly L3VpnGateway? _vpnGateway;
        private readonly RelayL3DatagramSessionHandler? _l3Handler;
        private readonly TunnelDatagramChannel? _l3Rail;
        private readonly RelayL3DatagramChannel? _l3Packets;
        private readonly HashSet<Task> _serves = new();
        private readonly PostQuantumResponderDriver? _postQuantum;
        private readonly Action<RelayPeer> _onClosed;
        private readonly Action<uint>? _onSessionClosed;
        private readonly CancellationTokenSource _abort = new();
        private readonly TimeSpan _postQuantumExchangeTimeout;
        private int _exchangeFailed;
        private int _l3SessionClaimed;
        private Task _tickTask = Task.CompletedTask;

        public RelayPeer(Session session, IPEndPoint clientEndpoint, Action<byte[], IPEndPoint> sendWire, L3VpnGateway? vpnGateway, Action<RelayPeer> onClosed, Action<uint>? onSessionClosed = null, TimeSpan? postQuantumExchangeTimeout = null, RelayDatagramServerOptions? relayDatagramOptions = null, RelayL3DatagramSessionHandler? l3DatagramHandler = null, TunnelDatagramRailOptions? l3DatagramRailOptions = null, Func<byte[], byte[]>? outerWrap = null)
        {
            _session = session;
            _clientEndpoint = clientEndpoint;
            _sendWire = sendWire;
            _shortEnvelope = new ShortStreamEnvelope(session);
            _outerWrap = outerWrap ?? (static wire => wire);
            _vpnGateway = vpnGateway;
            _onClosed = onClosed;
            _onSessionClosed = onSessionClosed;
            _l3Handler = l3DatagramHandler;
            _postQuantumExchangeTimeout = postQuantumExchangeTimeout ?? PostQuantumInitiatorDriver.DefaultTimeout;
            if (_postQuantumExchangeTimeout <= TimeSpan.Zero && _postQuantumExchangeTimeout != Timeout.InfiniteTimeSpan)
                throw new ArgumentOutOfRangeException(nameof(postQuantumExchangeTimeout), "post-quantum exchange timeout must be positive or infinite");
            bool useUpstream = (session.NegotiatedCapabilities & ProtocolV2.CapStream) != 0;
            bool useTsm = (session.NegotiatedCapabilities & ProtocolV2.CapTsm) != 0;
            // The upstream link asks for delivery reports on its own stream sessions and treats a
            // path without them as silent. Attach them to stream datagrams, and answer FlagWant
            // with a report-only datagram from HandleWireDatagram.
            if (useUpstream) _linkReports = new LinkReportTracker();
            Action<ReadOnlyMemory<byte>> sendPacket = packet =>
            {
                uint outgoingToken = Volatile.Read(ref _upstreamStreamToken);
                byte[] frame = BuildStreamFrame(packet.Span, outgoingToken);
                if (_linkReports is not null)
                {
                    byte[] fields = _linkReports.TakeFields();
                    if (fields.Length != 0) frame = TunnelFrameCodec.JoinFields(frame, fields);
                }
                byte[] wire = session.Send(frame);
                SendActiveWire(wire);
            };
            if (useUpstream)
            {
                _upstream = new StreamConnection(new StreamConnectionOptions { IsClient = false }, sendPacket);
            }
            else if (useTsm)
            {
                _mux = new StreamMux(sendPacket, new StreamMuxOptions { Role = StreamMuxRole.Server, MaxPacketBytes = MaxStreamPacket });
            }
            else
            {
                throw new InvalidOperationException("the peer negotiated neither the upstream stream capability nor TSMS/1");
            }
            if (session.Has(ProtocolV2.CapPq) && session.CanUpgradePostQuantum && session.SendPhase == 0)
                _postQuantum = new PostQuantumResponderDriver(session);
            if ((session.NegotiatedCapabilities & RelayDatagramProtocol.Capability) != 0)
            {
                uint sessionId = session.SessionId;
                _udp = new RelayDatagramServerSession(
                    session,
                    clientEndpoint,
                    (wire, _) => SendActiveWire(wire),
                    options: relayDatagramOptions,
                    log: message => CliLog.Info("relay", $"session {sessionId:x8}: {message}"));
            }
            if (l3DatagramHandler is not null && vpnGateway is not null &&
                (session.NegotiatedCapabilities & TunnelDatagramProtocol.Capability) == TunnelDatagramProtocol.Capability)
            {
                uint l3SessionId = session.SessionId;
                _l3Rail = TunnelDatagramChannel.Create(
                    session,
                    SendL3Wire,
                    l3DatagramRailOptions ?? new TunnelDatagramRailOptions(),
                    "relay",
                    message => CliLog.Info("relay", $"session {l3SessionId:x8}: {message}"));
                _l3Packets = new RelayL3DatagramChannel(_l3Rail);
            }
        }

        private void SendActiveWire(byte[] wire)
        {
            Action<byte[], IPEndPoint> send;
            IPEndPoint endpoint;
            lock (_routeGate)
            {
                send = _sendWire;
                endpoint = _clientEndpoint;
            }
            send(_outerWrap(wire), endpoint);
        }

        private static void SendOnIncoming(byte[] wire, Action<byte[], IPEndPoint>? send, IPEndPoint? endpoint)
        {
            if (send is null || endpoint is null) return;
            send(wire, endpoint);
        }

        private void SendL3Wire(byte[] sealedWire)
        {
            // The shared datagram sender sealed this wire datagram with the peer Session.
            SendActiveWire(sealedWire);
        }

        public Task Completion { get; private set; } = Task.CompletedTask;
        public uint SessionId => _session.SessionId;
        public bool UsesShortHeaders => _session.Has(ProtocolV2.Cap312);

        public void Start(CancellationToken ct)
        {
            _l3Rail?.Start(ct);
            Completion = RunAsync(ct);
        }
        public void Abort()
        {
            try { _abort.Cancel(); } catch (ObjectDisposedException) { }
        }

        public void HandleWireDatagram(ReadOnlySpan<byte> datagram, Action<byte[], IPEndPoint>? replySend = null, IPEndPoint? replyEndpoint = null)
        {
            if (_postQuantum is not null && !_postQuantum.IsComplete)
            {
                if (Volatile.Read(ref _exchangeFailed) != 0 || _postQuantum.IsFailed)
                {
                    Abort();
                    return;
                }
                PostQuantumInboundResult exchange;
                try
                {
                    exchange = _postQuantum.HandleWireDatagram(datagram);
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                if (exchange.IsRejected || _postQuantum.IsFailed)
                {
                    FailExchange(exchange.Error ?? _postQuantum.Failure ?? "post-quantum exchange rejected");
                    return;
                }
                if (Volatile.Read(ref _exchangeFailed) != 0) return;
                foreach (byte[] reply in exchange.Replies) SendActiveWire(reply);
                if (_postQuantum.IsComplete)
                    CliLog.Info("relay", $"session {_session.SessionId:x8}: post-quantum exchange complete; phase-1 keys installed");
                return;
            }
            try
            {
                SessionOpenResult opened = _session.Open(datagram);
                if (opened.Status != SessionOpenStatus.Ok || opened.Plaintext is null) return;
                byte[] openedPlaintext = opened.Plaintext;
                bool wantsReport = _linkReports is not null && _linkReports.ObserveInbound(openedPlaintext, opened.Header, datagram.Length);
                if (_linkReports is not null) _lastLinkPath = opened.Header.Path;
                if (wantsReport)
                {
                    // FlagWant is the upstream link's keepalive question: answer it at once with what
                    // has arrived on that path, even when no stream data is going the other way.
                    byte[] reportFields = _linkReports!.TakeFieldsForPath(opened.Header.Path);
                    if (reportFields.Length != 0)
                    {
                        byte[] answer = _session.Send(TunnelFrameCodec.BuildNone(fields: reportFields), opened.Header.Path);
                        SendActiveWire(answer);
                    }
                }
                ParsedPlaintext parsed = _shortEnvelope.Parse(openedPlaintext);
                if (!parsed.Success || parsed.Split is null) return;
                if (parsed.Split.Type == RelayLiveCarrierProtocol.FrameType &&
                    RelayLiveCarrierProtocol.TryParse(parsed.Split.FrameBytes, out byte liveKind, out uint liveSequence))
                {
                    if ((_session.NegotiatedCapabilities & RelayLiveCarrierProtocol.Capability) == RelayLiveCarrierProtocol.Capability)
                        HandleLiveCarrierControl(liveKind, liveSequence, replySend, replyEndpoint);
                    return;
                }
                // A cancelled peer task disposes its session while the listener loop may already be
                // delivering this datagram. Receiving and its autoreplies then race disposal; drop the
                // in-flight datagram instead of faulting the listener during shutdown.
                if (RelayDatagramProtocol.IsDatagramFrame(parsed.Split.FrameBytes))
                {
                    _udp?.HandleFrame(parsed.Split.FrameBytes);
                }
                else if (_l3Rail is not null && TunnelDatagramProtocol.IsRailFrame(parsed.Split.FrameBytes))
                {
                    _l3Rail.RouteOpenedPlaintext(openedPlaintext);
                }
                else if (ShortStreamEnvelope.TryGetShortStreamPayload(parsed, out ReadOnlySpan<byte> shortPayload))
                {
                    _upstream?.ReceivePacket(shortPayload);
                }
                else if (TryGetStreamPayload(parsed.Split.FrameBytes, out ReadOnlySpan<byte> payload, out uint streamToken))
                {
                    if (_upstream is not null)
                    {
                        // Upstream's client discards server STREAM frames whose token differs from
                        // the one it chose; our own clients send zero and accept any token.
                        Volatile.Write(ref _upstreamStreamToken, streamToken);
                        _shortEnvelope.RecordSentToken(streamToken);
                        _upstream.ReceivePacket(payload);
                    }
                    else
                    {
                        _mux!.ReceivePacket(payload);
                    }
                }
            }
            catch (ObjectDisposedException)
            {
                return;
            }
        }

        private void HandleLiveCarrierControl(byte kind, uint sequence, Action<byte[], IPEndPoint>? replySend, IPEndPoint? replyEndpoint)
        {
            if (kind == RelayLiveCarrierProtocol.SwitchRequest)
            {
                if (replySend is null || replyEndpoint is null) return;
                lock (_routeGate)
                {
                    _sendWire = replySend;
                    _clientEndpoint = new IPEndPoint(replyEndpoint.Address, replyEndpoint.Port);
                }
                byte[] ack = _session.Send(RelayLiveCarrierProtocol.Build(RelayLiveCarrierProtocol.SwitchAck, sequence));
                SendOnIncoming(_outerWrap(ack), replySend, replyEndpoint);
                CliLog.Info("relay", $"session {_session.SessionId:x8}: live carrier route switched to {replyEndpoint}");
            }
            else if (kind == RelayLiveCarrierProtocol.PingRequest)
            {
                byte[] reply = _session.Send(RelayLiveCarrierProtocol.Build(RelayLiveCarrierProtocol.PingReply, sequence));
                SendOnIncoming(_outerWrap(reply), replySend, replyEndpoint);
            }
        }

        private async Task RunAsync(CancellationToken ct)
        {
            using var pair = CancellationTokenSource.CreateLinkedTokenSource(ct, _abort.Token);
            using CancellationTokenSource? exchangeCts = _postQuantum is not null && !_postQuantum.IsComplete
                ? CancellationTokenSource.CreateLinkedTokenSource(pair.Token)
                : null;
            Task exchangeWatchdog = exchangeCts is null || _postQuantumExchangeTimeout == Timeout.InfiniteTimeSpan
                ? Task.CompletedTask
                : WatchPostQuantumExchangeAsync(exchangeCts.Token);
            try
            {
                if (_upstream is not null)
                {
                    _tickTask = Task.Run(() => TickLoopAsync(pair.Token));
                    while (true)
                    {
                        StreamChannel channel = await _upstream.AcceptAsync(pair.Token).ConfigureAwait(false);
                        Stream stream = new StreamChannelStream(channel);
                        if (!TryParseUpstreamAddress(channel.Address, out string targetHost, out int targetPort))
                        {
                            try { channel.Reset(StreamResetCodes.DialFailed); } catch (Exception) { }
                            try { await stream.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
                            CliLog.Info("relay", $"stream id={channel.Id} rejected malformed target address");
                            continue;
                        }
                        Track(ServeAcceptedAsync(stream, targetHost, targetPort, channel.Id, pair.Token));
                    }
                }
                else
                {
                    while (true)
                    {
                        MuxStream stream = await _mux!.AcceptStreamAsync(pair.Token).ConfigureAwait(false);
                        Track(ServeAcceptedAsync(stream, stream.TargetHost, stream.TargetPort, stream.Id, pair.Token));
                    }
                }
            }
            catch (OperationCanceledException) when (pair.IsCancellationRequested)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                if (!pair.IsCancellationRequested)
                    CliLog.Error("relay", $"session {_session.SessionId:x8}: stream accept loop: {ex.Message}");
            }
            finally
            {
                pair.Cancel();
                exchangeCts?.Cancel();
                try { _upstream?.Close(); } catch (Exception) { }
                try { await _tickTask.ConfigureAwait(false); } catch (Exception) { }
                if (_udp is not null)
                {
                    try { await _udp.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception ex) { CliLog.Error("relay", $"session {_session.SessionId:x8}: udp cleanup: {ex.Message}"); }
                }
                if (_mux is not null)
                {
                    try { await _mux.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception ex) { CliLog.Error("relay", $"session {_session.SessionId:x8}: mux disposal: {ex.Message}"); }
                }
                if (_l3Packets is not null)
                {
                    try { await _l3Packets.CloseAsync().ConfigureAwait(false); }
                    catch (Exception ex) { CliLog.Error("relay", $"session {_session.SessionId:x8}: l3 datagram cleanup: {ex.Message}"); }
                }
                Task[] pending;
                lock (_serves) pending = _serves.ToArray();
                try { await Task.WhenAll(pending).ConfigureAwait(false); }
                catch (Exception ex) { CliLog.Error("relay", $"session {_session.SessionId:x8}: stream cleanup: {ex.Message}"); }
                try { await exchangeWatchdog.ConfigureAwait(false); } catch (Exception) { }
                _session.Dispose();
                _onClosed(this);
                _onSessionClosed?.Invoke(_session.SessionId);
                try { _abort.Dispose(); } catch (Exception) { }
                CliLog.Info("relay", $"session {_session.SessionId:x8} closed");
            }
        }

        private async Task WatchPostQuantumExchangeAsync(CancellationToken ct)
        {
            try { await Task.Delay(_postQuantumExchangeTimeout, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            if (_postQuantum is { IsComplete: false })
                FailExchange($"timed out after {_postQuantumExchangeTimeout.TotalSeconds:0.###} s waiting for the peer");
        }

        private void FailExchange(string reason)
        {
            if (Interlocked.Exchange(ref _exchangeFailed, 1) != 0) return;
            CliLog.Error("relay", $"session {_session.SessionId:x8}: post-quantum exchange failed: {reason}; closing session");
            _onClosed(this);
            Abort();
        }

        private async Task TickLoopAsync(CancellationToken ct)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(10));
            try
            {
                while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                {
                    byte[] dueFields = _linkReports?.TakeDueFields() ?? Array.Empty<byte>();
                    if (dueFields.Length != 0)
                    {
                        byte[] due = _session.Send(TunnelFrameCodec.BuildNone(fields: dueFields), _lastLinkPath);
                        SendActiveWire(due);
                    }
                    try { _upstream!.Tick(); }
                    catch (ObjectDisposedException) { break; }
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        private void Track(Task task)
        {
            lock (_serves) _serves.Add(task);
            _ = task.ContinueWith(
                completed =>
                {
                    lock (_serves) _serves.Remove(completed);
                    _ = completed.Exception;
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        private async Task ServeAcceptedAsync(Stream stream, string targetHost, int targetPort, ulong streamId, CancellationToken ct)
        {
            if (string.Equals(targetHost, L3VpnProtocol.StreamHost, StringComparison.Ordinal) && targetPort == L3VpnProtocol.StreamPort)
            {
                if (_vpnGateway is null || (_session.NegotiatedCapabilities & L3VpnProtocol.Capability) != L3VpnProtocol.Capability)
                {
                    TryReject(stream, StreamRejectReason.Refused);
                    try { await stream.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or UpstreamStreamResetException) { }
                    return;
                }
                if ((_session.NegotiatedCapabilities & TunnelDatagramProtocol.Capability) == TunnelDatagramProtocol.Capability)
                {
                    if (_l3Handler is null || _l3Packets is null || Interlocked.Exchange(ref _l3SessionClaimed, 1) != 0)
                    {
                        TryReject(stream, StreamRejectReason.Refused);
                        try { await stream.DisposeAsync().ConfigureAwait(false); }
                        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or UpstreamStreamResetException) { }
                        return;
                    }
                    bool acceptedDatagram = false;
                    try
                    {
                        if (stream is MuxStream datagramMux) datagramMux.AcceptOpen();
                        acceptedDatagram = true;
                        await _l3Handler(stream, _l3Packets, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                    }
                    catch (Exception ex)
                    {
                        if (!acceptedDatagram) TryReject(stream, StreamRejectReason.Refused);
                        else await TryResetAsync(stream).ConfigureAwait(false);
                        CliLog.Info("relay", $"stream id={streamId} l3vpn datagram session failed: {ex.Message}");
                    }
                    finally
                    {
                        try { await _l3Packets.CloseAsync().ConfigureAwait(false); }
                        catch (Exception ex) { CliLog.Error("relay", $"stream id={streamId}: l3vpn datagram channel cleanup: {ex.Message}"); }
                        try { await stream.DisposeAsync().ConfigureAwait(false); }
                        catch (Exception ex) { CliLog.Error("relay", $"stream id={streamId}: l3vpn stream cleanup: {ex.Message}"); }
                    }
                    CliLog.Info("relay", $"stream id={streamId} l3vpn datagram session closed");
                    return;
                }
                bool vpnAccepted = false;
                try
                {
                    if (stream is MuxStream muxStream) muxStream.AcceptOpen();
                    vpnAccepted = true;
                    await _vpnGateway.RunSessionAsync(stream, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    if (!vpnAccepted) TryReject(stream, StreamRejectReason.Refused);
                    else await TryResetAsync(stream).ConfigureAwait(false);
                    CliLog.Info("relay", $"stream id={streamId} l3vpn closed: {ex.Message}");
                }
                finally
                {
                    try { await stream.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception ex) { CliLog.Error("relay", $"stream id={streamId}: l3vpn stream cleanup: {ex.Message}"); }
                }
                return;
            }
            if (string.Equals(targetHost, HealthProbeHost, StringComparison.Ordinal) && targetPort == HealthProbePort)
            {
                // Liveness probes are answered by the relay itself; they must never dial or touch DNS.
                TryReject(stream, StreamRejectReason.Refused);
                try { await stream.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or UpstreamStreamResetException) { }
                return;
            }
            ISocks5Connection? exit = null;
            MuxConnection? local = null;
            bool accepted = false;
            try
            {
                var target = new Socks5Target(AddressTypeFor(targetHost), targetHost, targetPort);
                exit = await TcpSocks5Connection.ConnectAsync(target, ct).ConfigureAwait(false);
                if (stream is MuxStream muxStream) muxStream.AcceptOpen();
                accepted = true;
                local = new MuxConnection(stream);
                CliLog.Info("relay", $"stream id={streamId} accepted target={targetHost}:{targetPort}");
                using var abort = CancellationTokenSource.CreateLinkedTokenSource(ct);
                Task up = PumpAsync(local, exit, abort, abort.Token);
                Task down = PumpAsync(exit, local, abort, abort.Token);
                await Task.WhenAll(up, down).ConfigureAwait(false);
                CliLog.Info("relay", $"stream id={streamId} closed target={targetHost}:{targetPort}");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            catch (SocketException ex)
            {
                if (!accepted)
                {
                    StreamRejectReason reason = MapRejectReason(ex);
                    TryReject(stream, reason);
                    CliLog.Info("relay", $"stream id={streamId} target={targetHost}:{targetPort} rejected ({reason}, {ex.SocketErrorCode})");
                }
                else
                {
                    CliLog.Info("relay", $"stream id={streamId} reset after socket error {ex.SocketErrorCode}");
                    await TryResetAsync(stream).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                if (!accepted)
                {
                    TryReject(stream, MapRejectReason(ex));
                    CliLog.Info("relay", $"stream id={streamId} open failed: {ex.Message}");
                }
                else
                {
                    CliLog.Info("relay", $"stream id={streamId} failed: {ex.Message}");
                    await TryResetAsync(stream).ConfigureAwait(false);
                }
            }
            finally
            {
                if (exit != null)
                {
                    try { await exit.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception ex) { CliLog.Error("relay", $"stream id={streamId}: exit cleanup: {ex.Message}"); }
                }
                try
                {
                    if (local != null) await local.DisposeAsync().ConfigureAwait(false);
                    else await stream.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    CliLog.Error("relay", $"stream id={streamId}: stream cleanup: {ex.Message}");
                }
            }
        }

        private static void TryReject(Stream stream, StreamRejectReason reason)
        {
            try
            {
                if (stream is MuxStream mux) mux.RejectOpen(reason);
                else if (stream is StreamChannelStream upstream) upstream.Channel.Reset(StreamResetCodes.DialFailed);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or UpstreamStreamResetException) { }
        }

        private static async ValueTask TryResetAsync(Stream stream)
        {
            try
            {
                if (stream is MuxStream mux) await mux.ResetAsync(StreamResetReason.Other).ConfigureAwait(false);
                else if (stream is StreamChannelStream upstream) upstream.Channel.Reset(StreamResetCodes.Stopped);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or UpstreamStreamResetException) { }
        }
    }

    private sealed class MuxConnection : ISocks5Connection
    {
        private readonly Stream _stream;

        public MuxConnection(Stream stream) => _stream = stream;

        public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct) => _stream.ReadAsync(buffer, ct);

        public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct) => _stream.WriteAsync(buffer, ct);

        public ValueTask CompleteWritesAsync(CancellationToken ct)
        {
            if (_stream is StreamChannelStream upstream) return upstream.CompleteWritesAsync(ct);
            if (_stream is MuxStream mux) return mux.CompleteWritesAsync(ct);
            throw new NotSupportedException("the stream does not support half-close");
        }

        public async ValueTask DisposeAsync()
        {
            // TSMS both FIN directions normally get ACKed within a round trip. Give the
            // final ACK a brief chance to complete the stream cleanly before
            // MuxStream.DisposeAsync resets it (which would turn a clean close into a reset).
            if (_stream is MuxStream mux)
            {
                long deadline = Environment.TickCount64 + 250;
                while (!mux.IsCompleted && Environment.TickCount64 < deadline)
                    await Task.Delay(5).ConfigureAwait(false);
            }
            await _stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static bool TryParseUpstreamAddress(string address, out string host, out int port)
    {
        host = string.Empty;
        port = 0;
        if (string.IsNullOrEmpty(address)) return false;
        string hostPart;
        string portPart;
        if (address[0] == '[')
        {
            int close = address.IndexOf(']');
            if (close < 2 || close + 1 >= address.Length || address[close + 1] != ':') return false;
            hostPart = address.Substring(1, close - 1);
            portPart = address.Substring(close + 2);
        }
        else
        {
            int colon = address.LastIndexOf(':');
            if (colon <= 0 || colon == address.Length - 1) return false;
            hostPart = address.Substring(0, colon);
            portPart = address.Substring(colon + 1);
            if (hostPart.Contains(':')) return false;
        }
        if (!int.TryParse(portPart, NumberStyles.None, CultureInfo.InvariantCulture, out int parsedPort) || parsedPort is < 1 or > 65535) return false;
        host = hostPart;
        port = parsedPort;
        return true;
    }

    private static async Task PumpAsync(ISocks5Connection source, ISocks5Connection destination, CancellationTokenSource abortCts, CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            while (true)
            {
                int read = await source.ReadAsync(buffer.AsMemory(0, 16 * 1024), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    await destination.CompleteWritesAsync(ct).ConfigureAwait(false);
                    return;
                }
                if (read < 0 || read > 16 * 1024) throw new IOException("stream connection returned an invalid byte count");
                await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }
        }
        catch
        {
            try { abortCts.Cancel(); }
            catch (AggregateException) { }
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }
}

/// <summary>Adapts a fixed-target authenticated relay UDP flow to the SOCKS5 server's destination flow contract.</summary>
internal sealed class RelayUdpFlowAdapter : ISocks5UdpFlow
{
    private readonly RelayUdpFlow _flow;

    internal RelayUdpFlowAdapter(RelayUdpFlow flow) => _flow = flow;

    public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken ct = default) => _flow.SendAsync(payload, ct);

    public async ValueTask<ReadOnlyMemory<byte>?> ReceiveAsync(CancellationToken ct = default)
    {
        RelayUdpDatagram? datagram = await _flow.ReceiveAsync(ct).ConfigureAwait(false);
        return datagram is null ? null : datagram.Value.Payload;
    }

    public ValueTask DisposeAsync() => _flow.DisposeAsync();
}
