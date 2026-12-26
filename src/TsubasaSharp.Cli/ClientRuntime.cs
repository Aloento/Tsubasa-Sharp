using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using TsubasaSharp.Crypto;
using TsubasaSharp.Obfs;
using TsubasaSharp.Protocol;

namespace TsubasaSharp.Cli;

internal static class ClientRuntime
{
    public static async Task<int> RunAsync(IPEndPoint listen, IPEndPoint server, byte[] psk, CancellationToken ct, int fecRepairs = 0, int fecGeneration = 16, bool harq = false, ObfsCodec? obfs = null, ReorderConfig? reorder = null, bool adaptive = false, PostQuantumPolicy postQuantum = PostQuantumPolicy.Opportunistic, int paths = 1, int? carry = null, Action<MultipathSession>? onMultipathCreated = null)
    {
        using var app = UdpAppSocket.Bind(listen);
        using var link = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var peers = new Dictionary<string, TunnelPeer>(StringComparer.Ordinal);
        var tasks = new List<Task>();
        var buffer = new byte[65535];
        string fec = fecRepairs > 0 ? $"gen={fecGeneration},repairs={fecRepairs}" : "off";
        if (harq) fec += " harq=on";
        if (adaptive) fec += " adaptive=on";
        string reorderText = reorder is null ? "off" : reorder.Describe();
        ulong advertisedCapabilities = PostQuantumNegotiation.AdvertisedCapabilities(ProtocolV2.CapPq, postQuantum);
        CliLog.Info("client", $"ready listen={app.LocalEndPoint} server={server} capabilities=0x{advertisedCapabilities:x} fec={fec} obfs={(obfs is null ? "off" : obfs.PrefixStyle.ToString())} reorder={reorderText}");
        try
        {
            while (!ct.IsCancellationRequested)
            {
                SocketReceiveFromResult received;
                try
                {
                    received = await app.ReceiveFromAsync(buffer, app.CreateAnyEndPoint(), ct).ConfigureAwait(false);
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
                    // WSAECONNRESET can be a stale ICMP port-unreachable indication on
                    // Windows UDP sockets; keep the listener and peers alive.
                    CliLog.Info("client", "ignored UDP connection-reset indication");
                    continue;
                }

                var remote = (IPEndPoint)received.RemoteEndPoint;
                string key = remote.ToString();
                if (!peers.TryGetValue(key, out var peer) || peer.Completion.IsCompleted)
                {
                    if (peer != null) peers.Remove(key);
                    peer = new TunnelPeer(server, remote, app, psk, fecRepairs, fecGeneration, harq, obfs, reorder, adaptive, paths, carry, postQuantum, onMultipathCreated);
                    peers[key] = peer;
                    peer.Start(link.Token);
                    tasks.Add(peer.Completion);
                }

                if (peer.TrySendFast(buffer.AsSpan(0, received.ReceivedBytes))) continue;
                byte[] datagram = buffer.AsSpan(0, received.ReceivedBytes).ToArray();
                bool accepted;
                try
                {
                    accepted = await peer.EnqueueAsync(datagram, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                if (!accepted) CliLog.Error("client", $"dropped datagram for {remote}: tunnel is closed");
            }
        }
        finally
        {
            link.Cancel();
            try { await Task.WhenAll(tasks).ConfigureAwait(false); } catch { /* peers already log their own errors */ }
            peers.Clear();
            CliLog.Info("client", "stopped");
        }
        return 0;
    }
}

/// <summary>
/// Bounded per-peer queue that applies backpressure instead of silently evicting queued
/// application datagrams. With DropOldest, a full queue returned true from TryWrite while
/// discarding the oldest datagram, hiding loss inside the client.
/// </summary>
internal sealed class TunnelOutboundQueue
{
    private readonly Channel<byte[]> _channel;
    private long _backpressureWaits;

    public TunnelOutboundQueue(int capacity)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        _channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });
    }

    public ChannelReader<byte[]> Reader => _channel.Reader;
    public long BackpressureWaits => Interlocked.Read(ref _backpressureWaits);
    public void Complete() => _channel.Writer.TryComplete();

    public async ValueTask<bool> WriteAsync(byte[] datagram, CancellationToken ct)
    {
        if (_channel.Writer.TryWrite(datagram)) return true;
        Interlocked.Increment(ref _backpressureWaits);
        try
        {
            await _channel.Writer.WriteAsync(datagram, ct).ConfigureAwait(false);
            return true;
        }
        catch (ChannelClosedException)
        {
            return false;
        }
    }
}

internal sealed class TunnelPeer
{
    private readonly IPEndPoint _serverEndpoint;
    private readonly IPEndPoint _appPeer;
    private readonly UdpAppSocket _appSocket;
    private readonly byte[] _psk;
    private readonly int _fecRepairs;
    private readonly int _fecGeneration;
    private readonly bool _harq;
    private readonly bool _adaptive;
    private readonly ObfsCodec? _obfs;
    private readonly byte[] _fields;
    private readonly int _paths;
    private readonly int? _carry;
    private readonly ReorderConfig? _reorder;
    private readonly Socket _wire;
    private readonly Socket[]? _wires;
    private readonly TunnelOutboundQueue _outbound;
    private TunnelDatagramReceiver _receiver = null!;
    private MultipathSession? _multipath;
    private readonly object _deliveryGate = new();
    private readonly TimeSpan _reorderTick;
    private readonly TunnelMessageSink _deliverToApp;
    private readonly bool _fastReceive;
    private readonly PostQuantumPolicy _postQuantum;
    private readonly Action<MultipathSession>? _onMultipathCreated;
    private TunnelDatagramSender? _directSender;

    public TunnelPeer(IPEndPoint serverEndpoint, IPEndPoint appPeer, UdpAppSocket appSocket, byte[] psk, int fecRepairs, int fecGeneration, bool harq = false, ObfsCodec? obfs = null, ReorderConfig? reorder = null, bool adaptive = false, int paths = 1, int? carry = null, PostQuantumPolicy postQuantum = PostQuantumPolicy.Opportunistic, Action<MultipathSession>? onMultipathCreated = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(paths, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(paths, ProtocolConstants.MaxPaths);
        if (carry is int carryPaths)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(carryPaths);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(carryPaths, ProtocolConstants.MaxPaths);
        }
        _serverEndpoint = serverEndpoint;
        _paths = paths;
        _carry = carry;
        _reorder = reorder;
        _appPeer = appPeer;
        _appSocket = appSocket;
        _psk = psk;
        _fecRepairs = fecRepairs;
        _fecGeneration = fecGeneration;
        _harq = harq;
        _adaptive = adaptive;
        _obfs = obfs;
        _postQuantum = postQuantum;
        _onMultipathCreated = onMultipathCreated;
        int signalingRepairs = fecRepairs > 0 ? fecRepairs : AdaptivePathMonitor.DefaultRepairs;
        _fields = harq || adaptive ? FecFieldConfig.Build(signalingRepairs, harq: true, keep: true) : Array.Empty<byte>();
        _reorderTick = reorder is null
            ? TimeSpan.FromMilliseconds(5)
            : TimeSpan.FromMilliseconds(Math.Clamp(reorder.Hold.TotalMilliseconds / 4.0, 1.0, 5.0));
        if (paths == 1 && carry is null)
        {
            _wire = UdpSupport.Connect(serverEndpoint);
        }
        else
        {
            _wires = new Socket[paths];
            for (int i = 0; i < paths; i++) _wires[i] = UdpSupport.Connect(serverEndpoint);
            _wire = _wires[0];
        }
        _outbound = new TunnelOutboundQueue(512);
        _deliverToApp = DeliverToApp;
        _fastReceive = obfs is null && !harq && reorder is null && fecRepairs == 0;
    }

    private void DeliverToApp(ReadOnlySpan<byte> payload) => _appSocket.SendTo(payload, _appPeer);

    private void SendWireFast(ReadOnlySpan<byte> wire) => _wire.Send(wire, SocketFlags.None);

    private void SendWireOnPath(byte[] wire, byte path)
    {
        Socket socket = _wires is null ? _wire : _wires[path];
        socket.Send(_obfs is null ? wire : _obfs.Wrap(wire), SocketFlags.None);
    }

    public Task Completion { get; private set; } = Task.CompletedTask;

    public void Start(CancellationToken ct) => Completion = RunAsync(ct);

    public ValueTask<bool> EnqueueAsync(byte[] datagram, CancellationToken ct) => _outbound.WriteAsync(datagram, ct);

    /// <summary>
    /// Basic mode (no FEC/HARQ/reorder/obfs) sends an application datagram straight
    /// from the receive loop after the session is established. The view points into
    /// the caller's reusable socket buffer, so neither a copy nor a channel wake-up is
    /// needed. If anything is still queued from the handshake or the peer is not ready,
    /// fall back to the bounded queue so ordering and errors retain their old path.
    /// </summary>
    public bool TrySendFast(ReadOnlySpan<byte> datagram)
    {
        TunnelDatagramSender? sender = Volatile.Read(ref _directSender);
        if (sender is null || _outbound.Reader.Count != 0) return false;
        try
        {
            sender.Send(datagram);
            return true;
        }
        catch (SocketException)
        {
            // Let the queued send path own the failure and complete this peer.
            return false;
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        Session? session = null;
        try
        {
            session = await EstablishAsync(ct).ConfigureAwait(false);
            if (session.Has(ProtocolV2.CapPq))
                await CompletePostQuantumAsync(session, ct).ConfigureAwait(false);
            CliLog.Info("client", $"established {_appPeer} -> {_serverEndpoint} sid={session.SessionId:x8} version={session.Version} caps=0x{session.NegotiatedCapabilities:x}");
            using var pair = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _multipath = _wires != null || _carry != null
                ? new MultipathSession(session, new MultipathOptions
                {
                    LocalPathCount = _paths,
                    CarryPaths = _carry is int carryPaths ? (byte)carryPaths : null,
                    DeclareReportIntervalMicros = 250_000,
                    Schedule = PathScheduleMode.RoundRobin,
                })
                : null;
            if (_multipath is not null) _onMultipathCreated?.Invoke(_multipath);
            _receiver = new TunnelDatagramReceiver(_harq || _adaptive, null, _fields, _reorder, null, _multipath);
            var datagramSender = new TunnelDatagramSender(
                session,
                wire => SendWireOnPath(wire, 0),
                _fecRepairs,
                _fecGeneration,
                _harq,
                _obfs is null && _multipath is null ? SendWireFast : null,
                _adaptive,
                _multipath,
                _multipath is null ? null : SendWireOnPath);
            if (_fastReceive) Volatile.Write(ref _directSender, datagramSender);
            AdaptivePathMonitor? adaptiveMonitor = _adaptive ? new AdaptivePathMonitor(datagramSender, _receiver, "client", log: message => CliLog.Info("client", message)) : null;
            Task probing = adaptiveMonitor is null ? Task.Delay(Timeout.InfiniteTimeSpan, pair.Token) : adaptiveMonitor.RunAsync(pair.Token);
            Task sender = SendLoopAsync(datagramSender, pair.Token);
            Task flusher = datagramSender.FlushLoopAsync(pair.Token);
            Task receiver = ReceiveLoopAsync(session, datagramSender, pair.Token);
            Task nacks = NackLoopAsync(datagramSender, pair.Token);
            Task releases = ReleaseLoopAsync(pair.Token);
            Task controls = ControlLoopAsync(pair.Token);
            try
            {
                Task first = await Task.WhenAny(sender, flusher, receiver, nacks, releases, probing, controls).ConfigureAwait(false);
                await first.ConfigureAwait(false);
            }
            finally
            {
                Volatile.Write(ref _directSender, null);
                pair.Cancel();
                try { await Task.WhenAll(sender, flusher, receiver, nacks, releases, probing, controls).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                catch { /* the first completed task carried the real error */ }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            CliLog.Error("client", $"peer {_appPeer}: {ex.Message}");
        }
        finally
        {
            _outbound.Complete();
            session?.Dispose();
            if (_wires != null)
            {
                foreach (Socket socket in _wires) socket.Dispose();
            }
            else
            {
                _wire.Dispose();
            }
        }
    }

    private async Task<Session> EstablishAsync(CancellationToken ct)
    {
        var receiveBuffer = new byte[65535];
        int intervalMs = 250;
        int attempt = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            attempt++;
            // Every retry uses a new initiator so ephC/nonce/timestamp and padding length are fresh.
            var initiator = new HandshakeInitiator(_psk, capabilities: ProtocolV2.CapPq, postQuantumPolicy: _postQuantum);
            byte[] init = initiator.CreateInit();
            try
            {
                _wire.Send(_obfs is null ? init : _obfs.Wrap(init), SocketFlags.None);
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
            {
                // Connected UDP can surface an ICMP reset on send; treat it like a lost attempt.
            }

            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attemptCts.CancelAfter(intervalMs);
            try
            {
                while (true)
                {
                    int n = await _wire.ReceiveAsync(receiveBuffer.AsMemory(), SocketFlags.None, attemptCts.Token).ConfigureAwait(false);
                    ReadOnlySpan<byte> response = receiveBuffer.AsSpan(0, n);
                    if (_obfs is not null)
                    {
                        if (!_obfs.TryUnwrap(response, out byte[] unwrapped)) continue;
                        response = unwrapped;
                    }
                    HandshakeInitiatorResult result = initiator.Finish(response);
                    if (result.Succeeded && result.Session != null) return result.Session;
                    if (result.IsRefusal)
                    {
                        throw new InvalidOperationException(
                            $"handshake refused: peer versions {result.PeerMinVersion}..{result.PeerMaxVersion}, " +
                            $"local {result.LocalMinVersion}..{result.LocalMaxVersion}");
                    }
                    if (result.Error == HandshakeError.PostQuantumRequired)
                        throw new InvalidOperationException("post-quantum key exchange is required by local policy but the peer did not negotiate CapPq");
                    // Wrong password, tamper, malformed, stale, or wrong-handshake replies are ignored until timeout.
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
            }
            catch (SocketException ex) when (!ct.IsCancellationRequested && ex.SocketErrorCode == SocketError.ConnectionReset)
            {
                try { await Task.Delay(intervalMs, attemptCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            }
            catch (SocketException) when (!ct.IsCancellationRequested && attemptCts.IsCancellationRequested)
            {
            }

            CliLog.Info("client", $"handshake attempt {attempt} to {_serverEndpoint} for {_appPeer}: no usable response within {intervalMs} ms; retrying with a fresh init");
            intervalMs = Math.Min(intervalMs * 2, 5000);
        }
    }

    private async Task SendLoopAsync(TunnelDatagramSender sender, CancellationToken ct)
    {
        await foreach (byte[] datagram in _outbound.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            sender.Send(datagram);
        }
    }

    private async Task ControlLoopAsync(CancellationToken ct)
    {
        if (_multipath == null)
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            return;
        }
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        try
        {
            SendControls();
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false)) SendControls();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private void SendControls()
    {
        if (_multipath == null) return;
        foreach (SealedPathPacket packet in _multipath.CollectOutgoing())
            SendWireOnPath(packet.Wire, packet.Path);
    }

    private void SendWireDatagrams(IReadOnlyList<byte[]> datagrams)
    {
        for (int i = 0; i < datagrams.Count; i++)
        {
            byte[] wire = _obfs is null ? datagrams[i] : _obfs.Wrap(datagrams[i]);
            _wire.Send(wire, SocketFlags.None);
        }
    }

    /// <summary>
    /// Runs the initiator's in-session ML-KEM exchange before any application datagram is
    /// sealed. Keys are exchanged under phase 0; the final confirmation is sealed under
    /// phase 1 by <see cref="PostQuantumInitiatorDriver"/>. Waits without an answer are
    /// retried with key symbols and a progress report for at most eight seconds.
    /// </summary>
    private async Task CompletePostQuantumAsync(Session session, CancellationToken ct)
    {
        var driver = new PostQuantumInitiatorDriver(session);
        var buffer = new byte[65535];
        long start = Environment.TickCount64;
        long deadline = start + (long)PostQuantumInitiatorDriver.DefaultTimeout.TotalMilliseconds;
        long nextTick = start + PostQuantumInitiatorDriver.DefaultTickMilliseconds;
        SendWireDatagrams(driver.Start());
        CliLog.Info("client", $"post-quantum exchange started for {_appPeer} with {_serverEndpoint}");
        while (!driver.IsComplete)
        {
            ct.ThrowIfCancellationRequested();
            if (driver.IsFailed) throw new InvalidOperationException("post-quantum key exchange failed: " + driver.Failure);
            long now = Environment.TickCount64;
            if (now >= deadline)
                throw new TimeoutException($"post-quantum key exchange to {_serverEndpoint} did not complete within {PostQuantumInitiatorDriver.DefaultTimeout.TotalSeconds:0} s");
            long wait = Math.Min(deadline, nextTick) - now;
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attempt.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(1, wait)));
            int n;
            try
            {
                n = await _wire.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, attempt.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                long after = Environment.TickCount64;
                if (after >= deadline)
                    throw new TimeoutException($"post-quantum key exchange to {_serverEndpoint} did not complete within {PostQuantumInitiatorDriver.DefaultTimeout.TotalSeconds:0} s");
                if (after >= nextTick)
                {
                    SendWireDatagrams(driver.Tick());
                    nextTick = after + PostQuantumInitiatorDriver.DefaultTickMilliseconds;
                }
                continue;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
            {
                CliLog.Info("client", "ignored UDP connection-reset indication during post-quantum exchange");
                continue;
            }
            ReadOnlySpan<byte> wire = buffer.AsSpan(0, n);
            if (_obfs is not null)
            {
                if (!_obfs.TryUnwrap(wire, out byte[] unwrapped)) continue;
                wire = unwrapped;
            }
            PostQuantumInboundResult result = driver.HandleWireDatagram(wire);
            if (result.IsRejected)
                throw new InvalidOperationException("post-quantum key exchange failed: " + result.Error);
            SendWireDatagrams(result.Replies);
        }
        CliLog.Info("client", $"post-quantum exchange complete for {_appPeer}: phase-1 keys installed");
    }

    private async Task ReceiveLoopAsync(Session session, TunnelDatagramSender sender, CancellationToken ct)
    {
        if (_wires is null)
        {
            await ReceiveOnSocketAsync(_wire, session, sender, ct).ConfigureAwait(false);
            return;
        }
        Task[] loops = new Task[_wires.Length];
        for (int i = 0; i < _wires.Length; i++)
            loops[i] = ReceiveOnSocketAsync(_wires[i], session, sender, ct);
        await Task.WhenAll(loops).ConfigureAwait(false);
    }

    private async Task ReceiveOnSocketAsync(Socket socket, Session session, TunnelDatagramSender sender, CancellationToken ct)
    {
        var buffer = new byte[65535];
        // Connected UDP sockets expose the server endpoint that datagrams on this path come from.
        IPEndPoint receivingRemote = (IPEndPoint)socket.RemoteEndPoint!;
        long recovered = _receiver.RecoveredSymbols;
        while (true)
        {
            int n;
            try
            {
                n = await socket.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, ct).ConfigureAwait(false);
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
            {
                CliLog.Info("client", "ignored UDP connection-reset indication on tunnel socket");
                continue;
            }
            ReadOnlySpan<byte> wirePayload = buffer.AsSpan(0, n);
            if (_obfs is not null)
            {
                if (!_obfs.TryUnwrap(wirePayload, out byte[] unwrapped)) continue;
                wirePayload = unwrapped;
            }
            if (_fastReceive)
            {
                _receiver.AcceptFast(session, wirePayload, _deliverToApp, receivingRemote);
                if (_adaptive)
                {
                    IReadOnlyList<NackEntry> fastNacks = _receiver.TakeReceivedNacks();
                    if (fastNacks.Count > 0)
                    {
                        NackEntry[] fastReceived = fastNacks as NackEntry[] ?? fastNacks.ToArray();
                        int answeredFast = sender.AnswerNack(fastReceived);
                        if (answeredFast > 0)
                            CliLog.Info("client", $"fec harq answered repairs={answeredFast} entries={fastReceived.Length}");
                    }
                    long fastRecovered = _receiver.RecoveredSymbols;
                    if (fastRecovered != recovered)
                    {
                        recovered = fastRecovered;
                        CliLog.Info("client", $"fec recovered symbols={recovered}");
                    }
                }
                continue;
            }
            IReadOnlyList<NackEntry> nacks;
            lock (_deliveryGate)
            {
                // Serialize release-on-accept with the reorder timer for this peer so
                // both paths hand application datagrams to the app socket in order.
                IReadOnlyList<byte[]> messages = _receiver.Accept(session, wirePayload, receivingRemote);
                foreach (byte[] message in messages)
                    _appSocket.SendTo(message, _appPeer);
                nacks = _receiver.TakeReceivedNacks();
            }
            if (nacks.Count > 0)
            {
                NackEntry[] received = nacks as NackEntry[] ?? nacks.ToArray();
                int answered = sender.AnswerNack(received);
                if (answered > 0)
                    CliLog.Info("client", $"fec harq answered repairs={answered} entries={received.Length}");
            }
            if (_receiver.RecoveredSymbols != recovered)
            {
                recovered = _receiver.RecoveredSymbols;
                CliLog.Info("client", $"fec recovered symbols={recovered}");
            }
        }
    }

    private async Task NackLoopAsync(TunnelDatagramSender sender, CancellationToken ct)
    {
        if (!_harq && !_adaptive)
        {
            // Like FlushLoopAsync, this task must not complete while HARQ is off:
            // RunAsync uses WhenAny over these loops as the session lifetime.
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            return;
        }
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(10));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                TimeSpan now = TimeSpan.FromMilliseconds(Environment.TickCount64);
                IReadOnlyList<NackEntry> entries = _receiver.CollectDueNacks(now);
                if (entries.Count == 0) continue;
                IReadOnlyList<byte[]> frames = _receiver.BuildNackFrames(entries);
                sender.SendPlaintextFrames(frames);
                CliLog.Info("client", $"fec harq nack entries={entries.Count} {HarqDiagnostics.Describe(entries)}");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task ReleaseLoopAsync(CancellationToken ct)
    {
        if (!_receiver.ReorderEnabled)
        {
            // Must stay pending while reorder is off: this task is part of RunAsync's WhenAny.
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            return;
        }
        using var timer = new PeriodicTimer(_reorderTick);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                lock (_deliveryGate)
                {
                    IReadOnlyList<byte[]> released = _receiver.ReleaseDue();
                    foreach (byte[] message in released)
                        _appSocket.SendTo(message, _appPeer);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }
}
