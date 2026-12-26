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
        // The hot receive loop blocks on the socket instead of awaiting an async receive per
        // datagram: a packet needs one socket read, and an async round trip through the thread
        // pool costs far more CPU than the receive itself. The timeout bounds cancellation latency.
        app.ReceiveTimeoutMilliseconds = 250;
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
        // The app receive loop blocks in a socket read; run it on a dedicated thread so this
        // method still returns a task to in-process callers before the first datagram arrives.
        Task appLoop = Task.Factory.StartNew(() =>
        {
            while (!ct.IsCancellationRequested)
            {
                EndPoint receivedFrom = app.CreateAnyEndPoint();
                int receivedBytes;
                try
                {
                    receivedBytes = app.ReceiveFrom(buffer, ref receivedFrom);
                }
                catch (SocketException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut)
                {
                    if (ct.IsCancellationRequested) break;
                    continue;
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
                {
                    // WSAECONNRESET can be a stale ICMP port-unreachable indication on
                    // Windows UDP sockets; keep the listener and peers alive.
                    CliLog.Info("client", "ignored UDP connection-reset indication");
                    continue;
                }

                var remote = (IPEndPoint)receivedFrom;
                string key = remote.ToString();
                if (!peers.TryGetValue(key, out var peer) || peer.Completion.IsCompleted)
                {
                    if (peer != null) peers.Remove(key);
                    peer = new TunnelPeer(server, remote, app, psk, fecRepairs, fecGeneration, harq, obfs, reorder, adaptive, paths, carry, postQuantum, onMultipathCreated);
                    peers[key] = peer;
                    peer.Start(link.Token);
                    tasks.Add(peer.Completion);
                }

                if (peer.TrySendFast(buffer.AsSpan(0, receivedBytes))) continue;
                if (!peer.IsReady)
                {
                    // A datagram that arrives while the handshake is still in flight is
                    // dropped rather than queued: replaying a whole connection burst the
                    // moment the session opens overflows the relay's receive buffer and
                    // reads as a burst of loss to the peer's FEC controller.
                    continue;
                }
                byte[] datagram = buffer.AsSpan(0, receivedBytes).ToArray();
                bool accepted;
                try
                {
                    accepted = peer.EnqueueAsync(datagram, ct).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                if (!accepted) CliLog.Error("client", $"dropped datagram for {remote}: tunnel is closed");
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            await appLoop.ConfigureAwait(false);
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
    // The await interval for the in-session key exchange: one RTT with headroom, so a
    // lost key symbol is repeated before the user-visible handshake stalls.
    private const int PostQuantumRetryMilliseconds = 100;
    private const long LogThrottleMilliseconds = 500;
    private long _lastRecoveredLogMs;
    private long _lastAnsweredLogMs;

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
    private volatile bool _ready;

    public TunnelPeer(IPEndPoint serverEndpoint, IPEndPoint appPeer, UdpAppSocket appSocket, byte[] psk, int fecRepairs, int fecGeneration, bool harq = false, ObfsCodec? obfs = null, ReorderConfig? reorder = null, bool adaptive = false, int paths = 1, int? carry = null, PostQuantumPolicy postQuantum = PostQuantumPolicy.Opportunistic, Action<MultipathSession>? onMultipathCreated = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(paths, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(paths, ProtocolConstants.MaxPaths);
        if (adaptive && fecRepairs > 0)
            throw new ArgumentException("Adaptive FEC selects its own redundancy and cannot be combined with fixed repairs.", nameof(fecRepairs));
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
        // Continuous adaptation publishes FieldFEC declarations and enables HARQ itself.
        // Fixed HARQ retains its explicit signaling fields.
        _fields = !adaptive && harq
            ? FecFieldConfig.Build(fecRepairs, harq: true, keep: true)
            : Array.Empty<byte>();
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
        _fastReceive = obfs is null && !harq && !adaptive && reorder is null && fecRepairs == 0;
    }

    private void DeliverToApp(ReadOnlySpan<byte> payload) => _appSocket.SendTo(payload, _appPeer);

    private void SendWireFast(ReadOnlySpan<byte> wire) => _wire.Send(wire, SocketFlags.None);

    private void SendWireOnPath(byte[] wire, byte path)
    {
        Socket socket = _wires is null ? _wire : _wires[path];
        socket.Send(_obfs is null ? wire : _obfs.Wrap(wire), SocketFlags.None);
    }

    public Task Completion { get; private set; } = Task.CompletedTask;

    /// <summary>The session is established and application datagrams can be sent.</summary>
    public bool IsReady => _ready;

    public void Start(CancellationToken ct) => Completion = RunAsync(ct);

    public ValueTask<bool> EnqueueAsync(byte[] datagram, CancellationToken ct) => _outbound.WriteAsync(datagram, ct);

    /// <summary>
    /// Basic mode (no FEC/HARQ/reorder/obfs) sends an application datagram straight
    /// from the receive loop after the session is established. The view points into
    /// the caller's reusable socket buffer, so neither a copy nor a channel wake-up is
    /// needed. If anything is still queued, fall back to the bounded queue so ordering
    /// and errors retain their old path (and every datagram in obfuscated sessions).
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
        using TimerResolutionScope timerResolution = TimerResolutionScope.TryEnable();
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
                _adaptive ? 0 : _fecRepairs,
                _fecGeneration,
                _adaptive ? false : _harq,
                !_adaptive && _obfs is null && _multipath is null ? SendWireFast : null,
                _multipath,
                _multipath is null ? null : SendWireOnPath)
            {
                FlushInterval = _adaptive ? TimeSpan.FromMilliseconds(25) : TimeSpan.FromMilliseconds(20),
            };
            if (_adaptive)
            {
                if (!datagramSender.EnableContinuousAdaptiveFec(new FecAdaptiveOptions
                    {
                        MaxGeneration = _fecGeneration,
                        FlushInterval = TimeSpan.FromMilliseconds(25),
                        Harq = true,
                    }))
                    throw new InvalidOperationException("continuous adaptive FEC could not be enabled on a fresh tunnel sender");
                datagramSender.AttachAdaptivePeer(_receiver);
            }
            // Direct send is safe in every obfs-free mode: the FEC sender serializes its own state
            // under its gate, and a queued backlog still takes priority in TrySendFast.
            if (_obfs is null) Volatile.Write(ref _directSender, datagramSender);
            _ready = true;
            Task probing = Task.Delay(Timeout.InfiniteTimeSpan, pair.Token);
            Task sender = SendLoopAsync(datagramSender, pair.Token);
            // The tunnel receive loop uses blocking socket reads on its own thread; one wake per
            // datagram through the thread pool cost more CPU than the whole FEC encode.
            Task receiver = Task.Factory.StartNew(
                () => ReceiveLoop(session, datagramSender, pair.Token),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            // Flush/adaptive, HARQ scan, reorder release and control ticks share one local
            // sleeper instead of three PeriodicTimer continuations through the thread pool.
            Task periodic = Task.Factory.StartNew(
                () => PeriodicLoop(datagramSender, pair.Token),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            try
            {
                Task first = await Task.WhenAny(sender, receiver, periodic, probing).ConfigureAwait(false);
                await first.ConfigureAwait(false);
            }
            finally
            {
                _ready = false;
                Volatile.Write(ref _directSender, null);
                pair.Cancel();
                try { await Task.WhenAll(sender, receiver, periodic, probing).ConfigureAwait(false); }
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
        // A response that arrives after its own attempt window is still usable: the
        // relay already derived that session for the earlier initiator. Recent
        // initiators stay alive so one lost response costs a retry interval instead
        // of the whole backoff step the fresh initiator would wait for.
        var previous = new Queue<HandshakeInitiator>();
        int intervalMs = 150;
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
                    HandshakeInitiatorResult? terminal = result.IsRefusal || result.Error == HandshakeError.PostQuantumRequired ? result : null;
                    foreach (HandshakeInitiator earlier in previous)
                    {
                        HandshakeInitiatorResult late = earlier.Finish(response);
                        if (late.Succeeded && late.Session != null) return late.Session;
                        if (terminal == null && (late.IsRefusal || late.Error == HandshakeError.PostQuantumRequired)) terminal = late;
                    }
                    if (terminal != null && terminal.IsRefusal)
                    {
                        throw new InvalidOperationException(
                            $"handshake refused: peer versions {terminal.PeerMinVersion}..{terminal.PeerMaxVersion}, " +
                            $"local {terminal.LocalMinVersion}..{terminal.LocalMaxVersion}");
                    }
                    if (terminal != null)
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
            previous.Enqueue(initiator);
            while (previous.Count > 3) previous.Dequeue();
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
        long nextTick = start + PostQuantumRetryMilliseconds;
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
                    nextTick = after + PostQuantumRetryMilliseconds;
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

    private void ReceiveLoop(Session session, TunnelDatagramSender sender, CancellationToken ct)
    {
        if (_wires is null)
        {
            ReceiveOnSocket(_wire, session, sender, ct);
            return;
        }
        if (_wires.Length == 1)
        {
            ReceiveOnSocket(_wires[0], session, sender, ct);
            return;
        }
        Task[] extra = new Task[_wires.Length - 1];
        for (int i = 1; i < _wires.Length; i++)
        {
            Socket pathSocket = _wires[i];
            extra[i - 1] = Task.Factory.StartNew(
                () => ReceiveOnSocket(pathSocket, session, sender, ct),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        ReceiveOnSocket(_wires[0], session, sender, ct);
        Task.WaitAll(extra);
    }

    private void ReceiveOnSocket(Socket socket, Session session, TunnelDatagramSender sender, CancellationToken ct)
    {
        var buffer = new byte[65535];
        // Connected UDP sockets expose the server endpoint that datagrams on this path come from.
        IPEndPoint receivingRemote = (IPEndPoint)socket.RemoteEndPoint!;
        // A short receive timeout lets the blocking read observe cancellation without touching
        // the socket from another thread.
        socket.ReceiveTimeout = 250;
        long recovered = _receiver.RecoveredSymbols;
        while (!ct.IsCancellationRequested)
        {
            int n;
            try
            {
                n = socket.Receive(buffer, SocketFlags.None);
            }
            catch (SocketException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut)
            {
                continue;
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
                {
                    // Recovery logging stays useful in a lossy run without paying a
                    // formatted line and a flushed console write per answered repair.
                    long nowMs = Environment.TickCount64;
                    if (nowMs - _lastAnsweredLogMs >= LogThrottleMilliseconds)
                    {
                        _lastAnsweredLogMs = nowMs;
                        CliLog.Info("client", $"fec harq answered repairs={answered} entries={received.Length}");
                    }
                }
            }
            if (_receiver.RecoveredSymbols != recovered)
            {
                recovered = _receiver.RecoveredSymbols;
                long nowMs = Environment.TickCount64;
                if (nowMs - _lastRecoveredLogMs >= LogThrottleMilliseconds)
                {
                    _lastRecoveredLogMs = nowMs;
                    CliLog.Info("client", $"fec recovered symbols={recovered}");
                }
            }
        }
    }

    /// <summary>
    /// One dedicated ticker for all periodic tunnel work: FEC flush plus continuous
    /// adaptation, the HARQ NACK scan, reorder release and multipath control.
    /// PeriodicTimer resumptions wake a thread-pool worker on every tick; at these
    /// intervals that wake cost more CPU than the work itself, so the loop sleeps
    /// locally on its own thread instead.
    /// </summary>
    private void PeriodicLoop(TunnelDatagramSender sender, CancellationToken ct)
    {
        bool hasFec = _adaptive || _fecRepairs > 0;
        bool hasNack = _harq || _adaptive;
        bool hasReorder = _receiver.ReorderEnabled;
        bool hasControl = _multipath != null;
        if (!hasFec && !hasNack && !hasReorder && !hasControl)
        {
            using var idle = new ManualResetEventSlim(false);
            idle.Wait(ct);
            return;
        }
        long flushMs = Math.Max(1, (long)Math.Ceiling(sender.FlushInterval.TotalMilliseconds));
        const long nackMs = 10;
        long releaseMs = Math.Max(1, (long)Math.Ceiling(_reorderTick.TotalMilliseconds));
        const long controlMs = 20;
        long now = Environment.TickCount64;
        long nextFlush = now + flushMs;
        long nextNack = now + nackMs;
        long nextRelease = now + releaseMs;
        long nextControl = now;
        while (!ct.IsCancellationRequested)
        {
            now = Environment.TickCount64;
            if (hasFec && now >= nextFlush)
            {
                sender.Flush();
                sender.StepAdaptiveFec();
                nextFlush = now + flushMs;
            }
            if (hasNack && now >= nextNack)
            {
                IReadOnlyList<NackEntry> entries = _receiver.CollectDueNacks(TimeSpan.FromMilliseconds(now));
                if (entries.Count > 0)
                {
                    IReadOnlyList<byte[]> frames = _receiver.BuildNackFrames(entries);
                    sender.SendPlaintextFrames(frames);
                    CliLog.Info("client", $"fec harq nack entries={entries.Count} {HarqDiagnostics.Describe(entries)}");
                }
                nextNack = now + nackMs;
            }
            if (hasReorder && now >= nextRelease)
            {
                lock (_deliveryGate)
                {
                    IReadOnlyList<byte[]> released = _receiver.ReleaseDue(TimeSpan.FromMilliseconds(now));
                    foreach (byte[] message in released)
                        _appSocket.SendTo(message, _appPeer);
                }
                nextRelease = now + releaseMs;
            }
            if (hasControl && now >= nextControl)
            {
                SendControls();
                nextControl = now + controlMs;
            }
            long due = long.MaxValue;
            if (hasFec) due = Math.Min(due, nextFlush);
            if (hasNack) due = Math.Min(due, nextNack);
            if (hasReorder) due = Math.Min(due, nextRelease);
            if (hasControl) due = Math.Min(due, nextControl);
            now = Environment.TickCount64;
            long wait = due - now;
            if (wait > 0) Thread.Sleep((int)Math.Min(wait, 50));
        }
    }
}
