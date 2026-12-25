using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using TsubasaSharp.Crypto;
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

    public static async Task<int> RunSocks5Async(IPEndPoint listen, IPEndPoint server, ReadOnlyMemory<byte> psk, CancellationToken ct, ObfsCodec? obfs = null, bool control = false, Stream? controlStream = null)
    {
        using var link = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var wire = UdpSupport.Connect(server);
        Session? session = null;
        StreamMux? mux = null;
        MixedProxyServer? listener = null;
        Task? receive = null;
        var counters = new Socks5Counters();
        ConnectionTelemetryBuffer? connectionTelemetry = control ? new ConnectionTelemetryBuffer() : null;
        Socks5ControlOutput? controlOutput = null;
        Task? statsLoop = null;
        Task? probeLoop = null;
        try
        {
            CliLog.Info("socks5", $"connecting relay={server} capabilities=0x{StreamCapabilities:x} stream=TSMS/1 provisional obfs={(obfs is null ? "off" : obfs.PrefixStyle.ToString())}");
            session = await EstablishClientAsync(wire, server, psk, ct, obfs).ConfigureAwait(false);
            if (!session.Has(StreamCapabilities))
                throw new InvalidOperationException($"relay did not negotiate the stream capability (negotiated=0x{session.NegotiatedCapabilities:x})");
            CliLog.Info("socks5", $"session sid={session.SessionId:x8} version={session.Version} caps=0x{session.NegotiatedCapabilities:x}");
            Session activeSession = session;
            mux = new StreamMux(
                packet => SealAndSendStream(activeSession, packet.Span, data => SendConnected(wire, obfs is null ? data : obfs.Wrap(data), "socks5")),
                new StreamMuxOptions { Role = StreamMuxRole.Client, MaxPacketBytes = MaxStreamPacket });
            StreamMux activeMux = mux;
            receive = Task.Run(() => ReceiveLoopAsync(wire, activeSession, activeMux, "socks5", link.Token, obfs), CancellationToken.None);
            listener = new MixedProxyServer(
                listen,
                (target, token) => ConnectMuxAsync(activeMux, target, token),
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
                    () => RunHealthProbeLoopAsync(activeMux, healthOutput.WriteHealth, link.Token),
                    CancellationToken.None);
            }
            CliLog.Info("socks5", $"ready listen={listener.BoundEndPoint} relay={server} proxy=socks5+http caps=0x{session.NegotiatedCapabilities:x} stream=TSMS/1");
            // MixedProxyServer.StartAsync returns once its accept loop is started; the
            // mixed listener serves SOCKS5 and HTTP proxy clients on the same port, while the
            // tunnel receive loop is the long-lived task that governs this command.
            await receive.ConfigureAwait(false);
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
            if (mux != null)
            {
                try { await mux.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) { CliLog.Error("socks5", $"mux cleanup: {ex.Message}"); }
            }
            if (receive != null)
            {
                try { await receive.ConfigureAwait(false); }
                catch (OperationCanceledException) when (link.IsCancellationRequested) { }
                catch (Exception ex) { CliLog.Error("socks5", $"receive cleanup: {ex.Message}"); }
            }
            session?.Dispose();
            if (controlOutput != null)
            {
                // Best-effort final snapshot: the listener has been disposed and tracked clients completed,
                // so activeConnections is zero and the totals are final.
                if (connectionTelemetry != null)
                    FlushConnections(connectionTelemetry, controlOutput);
                controlOutput.WriteStats(counters.Snapshot());
                controlOutput.WriteStopped();
                await controlOutput.DisposeAsync().ConfigureAwait(false);
            }
            CliLog.Info("socks5", "stopped");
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
    private static async Task RunHealthProbeLoopAsync(StreamMux mux, Action<bool> report, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            bool reachable;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(HealthProbeTimeout);
                try
                {
                    await using MuxStream stream = await mux.OpenAsync(HealthProbeHost, HealthProbePort, timeout.Token).ConfigureAwait(false);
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

    public static async Task<int> RunRelayAsync(IPEndPoint listen, ReadOnlyMemory<byte> psk, CancellationToken ct, ObfsCodec? obfs = null)
    {
        using var link = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var wire = UdpSupport.Bind(listen);
        var responder = new HandshakeResponder(psk.Span, ProtocolConstants.Version, ProtocolConstants.Version, RelayCapabilities);
        var peers = new Dictionary<uint, RelayPeer>();
        var tasks = new List<Task>();
        var sendGate = new object();
        var buffer = new byte[65535];
        CliLog.Info("relay", $"ready listen={wire.LocalEndPoint} capabilities=0x{RelayCapabilities:x} stream=TSMS/1 udp=ext-0x10/v1/no-token obfs={(obfs is null ? "off" : obfs.PrefixStyle.ToString())}");
        try
        {
            while (!ct.IsCancellationRequested)
            {
                SocketReceiveFromResult received;
                try
                {
                    received = await wire.ReceiveFromAsync(buffer, UdpSupport.AnyEndPoint(listen), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (SocketException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
                {
                    CliLog.Info("relay", "ignored UDP connection-reset indication");
                    continue;
                }

                var remote = (IPEndPoint)received.RemoteEndPoint;
                ReadOnlySpan<byte> datagram = buffer.AsSpan(0, received.ReceivedBytes);
                if (obfs is not null)
                {
                    if (!obfs.TryUnwrap(datagram, out byte[] unwrapped)) continue;
                    datagram = unwrapped;
                }
                if (datagram.Length >= 4 && BinaryPrimitives.ReadUInt32BigEndian(datagram) == 0)
                {
                    HandshakeAcceptResult accepted;
                    try
                    {
                        accepted = responder.Accept(datagram);
                    }
                    catch (Exception ex)
                    {
                        CliLog.Error("relay", $"handshake processing failed for {remote}: {ex.Message}");
                        continue;
                    }
                    if (accepted.Response is { } response)
                        SendWire(wire, sendGate, response, remote, "handshake response", obfs);
                    if (accepted.Succeeded && accepted.Session is { } session)
                    {
                        uint sid = session.SessionId;
                        if (peers.ContainsKey(sid))
                        {
                            session.Dispose();
                            CliLog.Error("relay", $"duplicate session id {sid:x8} from {remote} ignored");
                            continue;
                        }
                        RelayPeer peer;
                        try
                        {
                            peer = new RelayPeer(session, remote, (data, destination) => SendWire(wire, sendGate, data, destination, "stream data", obfs));
                        }
                        catch (Exception ex)
                        {
                            session.Dispose();
                            CliLog.Error("relay", $"could not open stream session for {remote}: {ex.Message}");
                            continue;
                        }
                        peers.Add(sid, peer);
                        peer.Start(link.Token);
                        tasks.Add(peer.Completion);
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
                    if (peers.TryGetValue(sid, out RelayPeer? peer))
                        peer.HandleWireDatagram(datagram);
                }
            }
            return 0;
        }
        finally
        {
            link.Cancel();
            try { await Task.WhenAll(tasks).ConfigureAwait(false); }
            catch (OperationCanceledException) when (link.IsCancellationRequested) { }
            catch (Exception ex) { CliLog.Error("relay", $"peer tasks ended with an error: {ex.Message}"); }
            peers.Clear();
            CliLog.Info("relay", "stopped");
        }
    }

    private static async ValueTask<Session> EstablishClientAsync(Socket wire, IPEndPoint server, ReadOnlyMemory<byte> psk, CancellationToken ct, ObfsCodec? obfs)
    {
        var receiveBuffer = new byte[65535];
        int intervalMs = 250;
        int attempt = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            attempt++;
            var initiator = new HandshakeInitiator(psk.Span, ProtocolConstants.Version, ProtocolConstants.Version, StreamCapabilities);
            byte[] init = initiator.CreateInit();
            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attemptCts.CancelAfter(intervalMs);
            bool transientSocketFailure = false;
            try
            {
                try
                {
                    wire.Send(obfs is null ? init : obfs.Wrap(init), SocketFlags.None);
                }
                catch (SocketException ex) when (IsTransientHandshakeError(ex.SocketErrorCode))
                {
                    // A connected UDP send can surface the previous datagram's ICMP error. It only means
                    // this relay endpoint is not bound yet (or just restarted); keep the fresh-init retry.
                    transientSocketFailure = true;
                }
                if (!transientSocketFailure)
                {
                    while (true)
                    {
                        int n = await wire.ReceiveAsync(receiveBuffer.AsMemory(), SocketFlags.None, attemptCts.Token).ConfigureAwait(false);
                        ReadOnlySpan<byte> response = receiveBuffer.AsSpan(0, n);
                        if (obfs is not null)
                        {
                            if (!obfs.TryUnwrap(response, out byte[] unwrapped)) continue;
                            response = unwrapped;
                        }
                        HandshakeInitiatorResult result = initiator.Finish(response);
                        if (result.Succeeded && result.Session != null) return result.Session;
                        if (result.IsRefusal)
                        {
                            throw new InvalidOperationException(
                                $"handshake refused: peer versions {result.PeerMinVersion}..{result.PeerMaxVersion}, local {result.LocalMinVersion}..{result.LocalMaxVersion}");
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
            }
            catch (SocketException ex) when (!ct.IsCancellationRequested && IsTransientHandshakeError(ex.SocketErrorCode))
            {
                // Linux reports ECONNREFUSED on the next connected UDP receive after an ICMP
                // port-unreachable; Windows reports WSAECONNRESET. A relay that is still starting (or
                // temporarily down) must not escape as a fatal exception before the listener is ready.
                transientSocketFailure = true;
            }
            if (transientSocketFailure)
            {
                try { await Task.Delay(intervalMs, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            }
            CliLog.Info("socks5", $"handshake attempt {attempt} to {server}: no usable response within {intervalMs} ms; retrying with a fresh init");
            intervalMs = Math.Min(intervalMs * 2, 5000);
        }
    }

    private static async ValueTask<ISocks5Connection> ConnectMuxAsync(StreamMux mux, Socks5Target target, CancellationToken ct)
    {
        MuxStream stream = await mux.OpenAsync(target.Host, target.Port, ct).ConfigureAwait(false);
        return new MuxConnection(stream);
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

    private static async Task ReceiveLoopAsync(Socket wire, Session session, StreamMux mux, string scope, CancellationToken ct, ObfsCodec? obfs = null)
    {
        var buffer = new byte[65535];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int n;
                try
                {
                    n = await wire.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (SocketException ex) when (IsTransientTunnelReceiveError(ex.SocketErrorCode))
                {
                    CliLog.Info(scope, $"ignored transient UDP error on tunnel socket: {ex.SocketErrorCode}");
                    continue;
                }
                catch (SocketException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                if (n <= 0) continue;
                ReadOnlySpan<byte> wirePayload = buffer.AsSpan(0, n);
                if (obfs is not null)
                {
                    if (!obfs.TryUnwrap(wirePayload, out byte[] unwrapped)) continue;
                    wirePayload = unwrapped;
                }
                SessionOpenResult opened;
                try
                {
                    opened = session.Open(wirePayload);
                }
                catch (ObjectDisposedException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                if (opened.Status != SessionOpenStatus.Ok || opened.Plaintext is null) continue;
                ParsedPlaintext parsed = TunnelFrameCodec.ParsePlaintext(opened.Plaintext);
                if (!parsed.Success || parsed.Split is null) continue;
                if (TryGetStreamPayload(parsed.Split.FrameBytes, out ReadOnlySpan<byte> payload))
                    mux.ReceivePacket(payload);
            }
        }
        catch (Exception ex)
        {
            CliLog.Error(scope, $"stream receive loop failed: {ex.Message}");
            throw;
        }
    }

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

    private static void SealAndSendStream(Session session, ReadOnlySpan<byte> packet, Action<byte[]> sendWire)
    {
        byte[] frame = BuildStreamFrame(packet);
        byte[] wire = session.Send(frame);
        sendWire(wire);
    }

    private static void SendConnected(Socket wire, byte[] data, string scope)
    {
        try
        {
            wire.Send(data, SocketFlags.None);
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
        {
            // A stale ICMP port-unreachable is not a stream failure; TSMS retransmits.
            CliLog.Info(scope, "ignored UDP connection-reset indication on stream send");
        }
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
