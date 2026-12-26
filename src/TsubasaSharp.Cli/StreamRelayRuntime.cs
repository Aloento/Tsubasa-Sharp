using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using TsubasaSharp.Carrier;
using TsubasaSharp.Client.Relay;
using TsubasaSharp.Crypto;
using TsubasaSharp.FakeTcp;
using TsubasaSharp.Look;
using TsubasaSharp.Obfs;
using TsubasaSharp.Protocol;
using TsubasaSharp.Socks5;
using TsubasaSharp.Streams;

namespace TsubasaSharp.Cli;

/// <summary>
/// Local mixed SOCKS5 + HTTP proxy over a v2 UDP session using the TSMS/1 stream
/// multiplexer carried in STREAM (0x0F) frames. This is not upstream streams wire
/// compatible. Datagrams are encrypted/authenticated by Session; the
/// STREAM payload is not, so the tunnel session is mandatory.
/// </summary>
internal static class StreamRelayRuntime
{
    private const ulong StreamCapabilities = ProtocolV2.CapStream;
    private const ulong RelayCapabilities = ProtocolV2.CapStream | RelayDatagramProtocol.Capability;
    private const int StreamHeaderSize = 7;
    private const int MaxStreamPacket = 1000;
    // Reserved .invalid name: the relay rejects this target without dialing anything. A rejection
    // (or acceptance by a nonstandard peer) still proves that the authenticated peer answered.
    private const string HealthProbeHost = "health.tsubasa.invalid";
    private const int HealthProbePort = 1;
    private static readonly TimeSpan HealthProbeInterval = TimeSpan.FromMilliseconds(800);
    private static readonly TimeSpan HealthProbeTimeout = TimeSpan.FromMilliseconds(1500);

    public static async Task<int> RunSocks5Async(IPEndPoint listen, IPEndPoint server, ReadOnlyMemory<byte> psk, CancellationToken ct, ObfsCodec? obfs = null, bool control = false, Stream? controlStream = null, CarrierSelectionMode carrier = CarrierSelectionMode.Auto, string? lookName = null)
    {
        if (lookName is not null && obfs is not null)
            throw new ArgumentException("QUIC look replaces OBFS and cannot be combined with an obfs codec.", nameof(obfs));
        using var link = CancellationTokenSource.CreateLinkedTokenSource(ct);
        RelayStreamClient? client = null;
        MixedProxyServer? listener = null;
        var counters = new Socks5Counters();
        ConnectionTelemetryBuffer? connectionTelemetry = control ? new ConnectionTelemetryBuffer() : null;
        Socks5ControlOutput? controlOutput = null;
        Task? statsLoop = null;
        Task? probeLoop = null;
        try
        {
            CliLog.Info("socks5", $"connecting relay={server} carrier={CarrierText(carrier)} capabilities=0x{StreamCapabilities:x} stream=TSMS/1 provisional obfs={(obfs is null ? "off" : obfs.PrefixStyle.ToString())}");
            try
            {
                client = await RelayStreamClient.ConnectAsync(server, psk, obfs, new RelayStreamClientOptions { Carrier = carrier, LookName = lookName }, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is PlatformNotSupportedException or NotSupportedException)
            {
                throw new CliOperationException("E_TRANSPORT_UNSUPPORTED", ex.Message);
            }
            CliLog.Info("socks5", $"session sid={client.SessionId:x8} carrier={CarrierText(client.SelectedCarrier)} version={ProtocolConstants.Version} caps=0x{client.NegotiatedCapabilities:x} stream=TSMS/1 provisional");
            RelayStreamClient activeClient = client;
            listener = new MixedProxyServer(
                listen,
                (target, token) => ConnectClientAsync(activeClient, target, token),
                message => CliLog.Info("socks5", message),
                counters,
                connectionTelemetry);
            await listener.StartAsync(link.Token).ConfigureAwait(false);
            if (control)
            {
                controlOutput = controlStream is null ? Socks5ControlOutput.OpenStandardOutput() : new Socks5ControlOutput(controlStream);
                controlOutput.WriteReady(listener.BoundEndPoint, server);
                controlOutput.WriteStats(counters.Snapshot());
                statsLoop = RunStatsLoopAsync(counters, controlOutput, connectionTelemetry!, link.Token);
                Socks5ControlOutput healthOutput = controlOutput;
                probeLoop = Task.Run(
                    () => RunHealthProbeLoopAsync((host, port, token) => activeClient.OpenTcpAsync(host, port, token), healthOutput.WriteHealth, link.Token),
                    CancellationToken.None);
            }
            CliLog.Info("socks5", $"ready listen={listener.BoundEndPoint} relay={server} carrier={CarrierText(client.SelectedCarrier)} proxy=socks5+http caps=0x{client.NegotiatedCapabilities:x} stream=TSMS/1");
            // Wait on the tunnel without cancelling the relay client before the local listener has
            // stopped accepting and closed its connections; finally disposes the listener first.
            Task cancellation = Task.Delay(Timeout.InfiniteTimeSpan, link.Token);
            Task completed = await Task.WhenAny(client.Completion, cancellation).ConfigureAwait(false);
            if (completed == client.Completion)
                await client.Completion.ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return 0;
        }
        finally
        {
            link.Cancel();
            if (statsLoop != null)
            {
                try { await statsLoop.ConfigureAwait(false); }
                catch (Exception ex) { CliLog.Error("socks5", $"stats loop cleanup: {ex.Message}"); }
            }
            if (probeLoop != null)
            {
                try { await probeLoop.ConfigureAwait(false); }
                catch (Exception ex) { CliLog.Error("socks5", $"health probe cleanup: {ex.Message}"); }
            }
            if (listener != null)
            {
                try { await listener.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) { CliLog.Error("socks5", $"listener cleanup: {ex.Message}"); }
            }
            if (client != null)
            {
                try { await client.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) { CliLog.Error("socks5", $"client cleanup: {ex.Message}"); }
            }
            if (controlOutput != null)
            {
                if (connectionTelemetry != null)
                    FlushConnections(connectionTelemetry, controlOutput);
                controlOutput.WriteStats(counters.Snapshot());
                controlOutput.WriteStopped();
                await controlOutput.DisposeAsync().ConfigureAwait(false);
            }
            CliLog.Info("socks5", "stopped");
        }
    }

    private static string CarrierText(CarrierKind carrier) => carrier == CarrierKind.FakeTcp ? "fake-tcp" : "udp";

    private static string CarrierText(CarrierSelectionMode carrier) => carrier switch
    {
        CarrierSelectionMode.Udp => "udp",
        CarrierSelectionMode.FakeTcp => "fake-tcp",
        _ => "auto",
    };

    private static async ValueTask<ISocks5Connection> ConnectClientAsync(RelayStreamClient client, Socks5Target target, CancellationToken ct)
    {
        MuxStream stream = await client.OpenTcpAsync(target.Host, target.Port, ct).ConfigureAwait(false);
        return new MuxConnection(stream);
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
    private static async Task RunHealthProbeLoopAsync(Func<string, int, CancellationToken, ValueTask<MuxStream>> open, Action<bool> report, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            bool reachable;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(HealthProbeTimeout);
                try
                {
                    await using MuxStream stream = await open(HealthProbeHost, HealthProbePort, timeout.Token).ConfigureAwait(false);
                    reachable = true;
                }
                catch (StreamOpenRejectedException)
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

    public static async Task<int> RunRelayAsync(IPEndPoint listen, ReadOnlyMemory<byte> psk, CancellationToken ct, ObfsCodec? obfs = null, CarrierSelectionMode transport = CarrierSelectionMode.Auto, IPEndPoint? lookSite = null, LookFirstFlightShape? lookShape = null)
    {
        if (lookSite is not null)
        {
            if (obfs is not null)
                throw new ArgumentException("QUIC look replaces OBFS and cannot be combined with an obfs codec.", nameof(obfs));
            if (transport == CarrierSelectionMode.FakeTcp)
                throw new NotSupportedException("QUIC look is only available on the UDP carrier; fake-TCP is not supported.");
        }
        using var link = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var responder = new HandshakeResponder(psk.Span, ProtocolConstants.Version, ProtocolConstants.Version, RelayCapabilities);
        var responderGate = new object();
        var peers = new Dictionary<uint, RelayPeer>();
        var tasks = new List<Task>();
        var loops = new List<Task>();
        var sendGate = new object();
        Socket? wire = null;
        FakeTcpListener? fake = null;
        bool useUdp = transport is CarrierSelectionMode.Udp or CarrierSelectionMode.Auto;
        bool useFake = transport is CarrierSelectionMode.FakeTcp or CarrierSelectionMode.Auto;
        // QUIC look is defined over UDP only; auto keeps its UDP listener and never probes fake-TCP in this mode.
        if (lookSite is not null) useFake = false;
        QuicLookServerFront? lookFront = null;
        QuicLookSiteRelay? siteRelay = null;
        QuicLookDataShaper? lookShaper = null;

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
                lookFront = new QuicLookServerFront(psk.Span, RelayCapabilities, flightShape: lookShape);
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
                    fake = FakeTcpListener.Bind(port, CreateInitialSequenceNumber(), localAddress: listen.Address);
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

            IPEndPoint boundEndPoint = wire is not null
                ? (IPEndPoint)wire.LocalEndPoint!
                : new IPEndPoint(listen.Address, fake!.Port);

            Action<byte[], IPEndPoint>? udpSend = wire is null ? null : (data, destination) => SendWire(wire, sendGate, data, destination, "stream data", obfs);
            Action<byte[], IPEndPoint>? fakeSend = fake is null ? null : (data, destination) => SendFakeTcp(fake, sendGate, data, destination, "stream data", obfs);

            Action<byte[], IPEndPoint>? lookSend = lookShaper is null || wire is null
                ? null
                : (data, destination) => SendWire(wire, sendGate, lookShaper.Wrap(data), destination, "look data");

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
                                lock (peers)
                                {
                                    if (peers.ContainsKey(answer.SessionId))
                                    {
                                        duplicate = true;
                                    }
                                    else
                                    {
                                        try
                                        {
                                            peer = new RelayPeer(session, remote, lookSend!);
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
                                if (duplicate)
                                {
                                    session.Dispose();
                                    CliLog.Error("relay", $"duplicate session id {answer.SessionId:x8} from {remote} ignored");
                                    return;
                                }
                                peer!.Start(link.Token);
                                lock (tasks) tasks.Add(peer.Completion);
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
                    if (peer is not null && lookShaper.TryUnwrap(datagram, out byte[] inner))
                    {
                        peer.HandleWireDatagram(inner);
                        return;
                    }
                }
                // Unknown short-header packets are only carried to the site for a prober that already has a site flow.
                if (siteRelay.HasFlow(remote)) siteRelay.Forward(remote, datagram);
            }

            void HandleDatagram(ReadOnlySpan<byte> datagram, IPEndPoint remote, Action<byte[], IPEndPoint> send)
            {
                if (obfs is not null)
                {
                    if (!obfs.TryUnwrap(datagram, out byte[] unwrapped)) return;
                    datagram = unwrapped;
                }

                if (datagram.Length >= 4 && BinaryPrimitives.ReadUInt32BigEndian(datagram) == 0)
                {
                    HandshakeAcceptResult accepted;
                    try
                    {
                        lock (responderGate)
                            accepted = responder.Accept(datagram);
                    }
                    catch (Exception ex)
                    {
                        CliLog.Error("relay", $"handshake processing failed for {remote}: {ex.Message}");
                        return;
                    }
                    if (accepted.Response is { } response)
                        send(response, remote);
                    if (accepted.Succeeded && accepted.Session is { } session)
                    {
                        uint sid = session.SessionId;
                        RelayPeer? peer = null;
                        bool duplicate = false;
                        lock (peers)
                        {
                            if (peers.ContainsKey(sid))
                            {
                                duplicate = true;
                            }
                            else
                            {
                                try
                                {
                                    peer = new RelayPeer(session, remote, send);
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
                        if (duplicate)
                        {
                            session.Dispose();
                            CliLog.Error("relay", $"duplicate session id {sid:x8} from {remote} ignored");
                            return;
                        }
                        peer!.Start(link.Token);
                        lock (tasks) tasks.Add(peer.Completion);
                        CliLog.Info("relay", $"session {sid:x8} established peer={remote} caps=0x{session.NegotiatedCapabilities:x}");
                    }
                    else if (accepted.IsRefusal)
                    {
                        CliLog.Info("relay", $"refused handshake from {remote}: peer versions {accepted.PeerMinVersion}..{accepted.PeerMaxVersion}, local {accepted.LocalMinVersion}..{accepted.LocalMaxVersion}");
                    }
                }
                else if (datagram.Length >= 4)
                {
                    uint sid = BinaryPrimitives.ReadUInt32BigEndian(datagram);
                    RelayPeer? peer;
                    lock (peers) peers.TryGetValue(sid, out peer);
                    peer?.HandleWireDatagram(datagram);
                }
            }

            string carrierText = (wire, fake) switch
            {
                (not null, not null) => "udp+fake-tcp",
                (null, not null) => "fake-tcp",
                _ => "udp",
            };
            CliLog.Info("relay", $"ready listen={boundEndPoint} carriers={carrierText} capabilities=0x{RelayCapabilities:x} stream=TSMS/1 udp=ext-0x10/v1/no-token obfs={(obfs is null ? "off" : obfs.PrefixStyle.ToString())}{(lookSite is null ? "" : $" look=quic lookSite={lookSite}")}");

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
                        else HandleDatagram(buffer.AsSpan(0, received.ReceivedBytes), remote, send);
                    }
                }, CancellationToken.None));
            }
            if (fake is not null)
            {
                FakeTcpListener listener = fake;
                Action<byte[], IPEndPoint> send = fakeSend!;
                loops.Add(Task.Run(async () =>
                {
                    while (!link.IsCancellationRequested)
                    {
                        FakeTcpDatagram received;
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
                        HandleDatagram(received.Payload, received.RemoteEndPoint.ToIPEndPoint(), send);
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
            Task[] pending;
            lock (tasks) pending = tasks.ToArray();
            try { await Task.WhenAll(activeLoops).ConfigureAwait(false); }
            catch (OperationCanceledException) when (link.IsCancellationRequested) { }
            catch (Exception) { }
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

    private static void SendFakeTcp(FakeTcpListener listener, object gate, byte[] data, IPEndPoint destination, string what, ObfsCodec? obfs = null)
    {
        try
        {
            if (destination.AddressFamily != AddressFamily.InterNetwork)
                throw new InvalidOperationException("fake-TCP can only send to IPv4 peers");
            byte[] wireData = obfs is null ? data : obfs.Wrap(data);
            var peer = new Ipv4EndPoint(Ipv4Address.FromIPAddress(destination.Address), checked((ushort)destination.Port));
            lock (gate) listener.SendTo(peer, wireData);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException or InvalidOperationException)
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

    private static byte[] BuildStreamFrame(ReadOnlySpan<byte> packet)
    {
        if (packet.Length > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(packet), "STREAM payload exceeds 65535 bytes");
        var frame = new byte[StreamHeaderSize + packet.Length];
        frame[0] = (byte)TunnelFrameType.Stream;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(1), (ushort)packet.Length);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(3), 0);
        packet.CopyTo(frame.AsSpan(StreamHeaderSize));
        return frame;
    }

    /// <summary>Extracts the real STREAM payload using the outer v2 header (type, len u16, token u32) and ignores zero padding.</summary>
    private static bool TryGetStreamPayload(byte[] frame, out ReadOnlySpan<byte> payload)
    {
        if (frame.Length >= StreamHeaderSize && frame[0] == (byte)TunnelFrameType.Stream)
        {
            int length = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(1));
            if (length <= frame.Length - StreamHeaderSize)
            {
                payload = frame.AsSpan(StreamHeaderSize, length);
                return true;
            }
        }
        payload = default;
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
        private readonly object _gate = new();
        private readonly Session _session;
        private readonly IPEndPoint _clientEndpoint;
        private readonly Action<byte[], IPEndPoint> _sendWire;
        private readonly StreamMux _mux;
        private readonly RelayDatagramServerSession? _udp;
        private readonly HashSet<Task> _serves = new();

        public RelayPeer(Session session, IPEndPoint clientEndpoint, Action<byte[], IPEndPoint> sendWire)
        {
            _session = session;
            _clientEndpoint = clientEndpoint;
            _sendWire = sendWire;
            _mux = new StreamMux(
                packet =>
                {
                    byte[] frame = BuildStreamFrame(packet.Span);
                    byte[] wire = session.Send(frame);
                    sendWire(wire, clientEndpoint);
                },
                new StreamMuxOptions { Role = StreamMuxRole.Server, MaxPacketBytes = MaxStreamPacket });
            if ((session.NegotiatedCapabilities & RelayDatagramProtocol.Capability) != 0)
            {
                uint sessionId = session.SessionId;
                _udp = new RelayDatagramServerSession(
                    session,
                    clientEndpoint,
                    sendWire,
                    log: message => CliLog.Info("relay", $"session {sessionId:x8}: {message}"));
            }
        }

        public Task Completion { get; private set; } = Task.CompletedTask;

        public void Start(CancellationToken ct) => Completion = RunAsync(ct);

        public void HandleWireDatagram(ReadOnlySpan<byte> datagram)
        {
            SessionOpenResult opened;
            try
            {
                opened = _session.Open(datagram);
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            if (opened.Status != SessionOpenStatus.Ok || opened.Plaintext is null) return;
            ParsedPlaintext parsed = TunnelFrameCodec.ParsePlaintext(opened.Plaintext);
            if (!parsed.Success || parsed.Split is null) return;
            if (RelayDatagramProtocol.IsDatagramFrame(parsed.Split.FrameBytes))
            {
                _udp?.HandleFrame(parsed.Split.FrameBytes);
            }
            else if (TryGetStreamPayload(parsed.Split.FrameBytes, out ReadOnlySpan<byte> payload))
                _mux.ReceivePacket(payload);
        }

        private async Task RunAsync(CancellationToken ct)
        {
            using var pair = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                while (true)
                {
                    MuxStream stream = await _mux.AcceptStreamAsync(pair.Token).ConfigureAwait(false);
                    Task serve = ServeAcceptedAsync(stream, pair.Token);
                    Track(serve);
                }
            }
            catch (OperationCanceledException) when (pair.IsCancellationRequested)
            {
            }
            catch (ObjectDisposedException) when (pair.IsCancellationRequested)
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
                if (_udp is not null)
                {
                    try { await _udp.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception ex) { CliLog.Error("relay", $"session {_session.SessionId:x8}: udp cleanup: {ex.Message}"); }
                }
                try { await _mux.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) { CliLog.Error("relay", $"session {_session.SessionId:x8}: mux disposal: {ex.Message}"); }
                Task[] pending;
                lock (_serves) pending = _serves.ToArray();
                try { await Task.WhenAll(pending).ConfigureAwait(false); }
                catch (Exception ex) { CliLog.Error("relay", $"session {_session.SessionId:x8}: stream cleanup: {ex.Message}"); }
                _session.Dispose();
                CliLog.Info("relay", $"session {_session.SessionId:x8} closed");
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

        private async Task ServeAcceptedAsync(MuxStream stream, CancellationToken ct)
        {
            if (string.Equals(stream.TargetHost, HealthProbeHost, StringComparison.Ordinal) && stream.TargetPort == HealthProbePort)
            {
                // Liveness probes are answered by the relay itself; they must never dial or touch DNS.
                TryReject(stream, StreamRejectReason.Refused);
                try { await stream.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or StreamResetException) { }
                return;
            }
            ISocks5Connection? exit = null;
            MuxConnection? local = null;
            bool accepted = false;
            try
            {
                var target = new Socks5Target(AddressTypeFor(stream.TargetHost), stream.TargetHost, stream.TargetPort);
                exit = await TcpSocks5Connection.ConnectAsync(target, ct).ConfigureAwait(false);
                stream.AcceptOpen();
                accepted = true;
                local = new MuxConnection(stream);
                CliLog.Info("relay", $"stream id={stream.Id} accepted target={stream.TargetHost}:{stream.TargetPort}");
                using var abort = CancellationTokenSource.CreateLinkedTokenSource(ct);
                Task up = PumpAsync(local, exit, abort, abort.Token);
                Task down = PumpAsync(exit, local, abort, abort.Token);
                await Task.WhenAll(up, down).ConfigureAwait(false);
                CliLog.Info("relay", $"stream id={stream.Id} closed target={stream.TargetHost}:{stream.TargetPort}");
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
                    CliLog.Info("relay", $"stream id={stream.Id} target={stream.TargetHost}:{stream.TargetPort} rejected ({reason}, {ex.SocketErrorCode})");
                }
                else
                {
                    CliLog.Info("relay", $"stream id={stream.Id} reset after socket error {ex.SocketErrorCode}");
                    await TryResetAsync(stream).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                if (!accepted)
                {
                    TryReject(stream, MapRejectReason(ex));
                    CliLog.Info("relay", $"stream id={stream.Id} open failed: {ex.Message}");
                }
                else
                {
                    CliLog.Info("relay", $"stream id={stream.Id} failed: {ex.Message}");
                    await TryResetAsync(stream).ConfigureAwait(false);
                }
            }
            finally
            {
                if (exit != null)
                {
                    try { await exit.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception ex) { CliLog.Error("relay", $"stream id={stream.Id}: exit cleanup: {ex.Message}"); }
                }
                try
                {
                    if (local != null) await local.DisposeAsync().ConfigureAwait(false);
                    else await stream.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    CliLog.Error("relay", $"stream id={stream.Id}: mux stream cleanup: {ex.Message}");
                }
            }
        }

        private static void TryReject(MuxStream stream, StreamRejectReason reason)
        {
            try { stream.RejectOpen(reason); }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or StreamResetException) { }
        }

        private static async ValueTask TryResetAsync(MuxStream stream)
        {
            try { await stream.ResetAsync(StreamResetReason.Other).ConfigureAwait(false); }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or StreamResetException) { }
        }
    }

    private sealed class MuxConnection : ISocks5Connection
    {
        private readonly MuxStream _stream;

        public MuxConnection(MuxStream stream) => _stream = stream;

        public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct) => _stream.ReadAsync(buffer, ct);

        public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct) => _stream.WriteAsync(buffer, ct);

        public ValueTask CompleteWritesAsync(CancellationToken ct) => _stream.CompleteWritesAsync(ct);

        public async ValueTask DisposeAsync()
        {
            // Both FIN directions normally get ACKed within a round trip. Give the
            // final ACK a brief chance to complete the stream cleanly before
            // MuxStream.DisposeAsync resets it (which would turn a clean close into a reset).
            long deadline = Environment.TickCount64 + 250;
            while (!_stream.IsCompleted && Environment.TickCount64 < deadline)
                await Task.Delay(5).ConfigureAwait(false);
            await _stream.DisposeAsync().ConfigureAwait(false);
        }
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
