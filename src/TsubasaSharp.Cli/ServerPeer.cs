using System.Net;
using System.Net.Sockets;
using TsubasaSharp.Crypto;
using TsubasaSharp.Protocol;

namespace TsubasaSharp.Cli;

internal delegate void TunnelEndpointWireSender(ReadOnlySpan<byte> wire, IPEndPoint destination);

internal sealed class ServerPeer
{
    private readonly Session _session;
    private readonly Action<byte[], IPEndPoint> _sendWire;
    private readonly IPEndPoint _clientEndpoint;
    private Socket? _upstream;
    private readonly object _upstreamGate = new();
    private CancellationTokenSource? _upstreamReadCts;
    private CancellationTokenSource? _runCts;
    private readonly CancellationTokenSource _stopCts = new();
    private readonly TunnelDatagramSender _sender;
    private readonly TunnelDatagramReceiver _receiver;
    private readonly bool _harq;
    private readonly bool _adaptive;
    private readonly object _deliveryGate = new();
    private readonly TimeSpan _reorderTick;
    private const long LogThrottleMilliseconds = 500;
    private long _lastRecoveredLogMs;
    private long _lastAnsweredLogMs;
    private readonly TunnelMessageSink _deferToUpstream;
    private readonly List<byte[]> _deferredUpstream = new();
    private readonly bool _fastReceive;
    private readonly MultipathSession _multipath;
    private readonly PostQuantumResponderDriver? _postQuantum;
    private readonly TaskCompletionSource? _exchangeReady;
    private readonly Action<ServerPeer>? _onExchangeFailed;
    private readonly TimeSpan _postQuantumExchangeTimeout;
    private int _exchangeFailed;
    private int _disposed;

    public ServerPeer(
        Session session,
        IPEndPoint clientEndpoint,
        IPEndPoint upstreamEndpoint,
        Action<byte[], IPEndPoint> sendWire,
        int fecRepairs = 0,
        int fecGeneration = 16,
        bool harq = false,
        ReorderConfig? reorder = null,
        TunnelEndpointWireSender? sendWireFast = null,
        bool adaptive = false,
        ushort? listenPort = null,
        Action<ServerPeer>? onExchangeFailed = null,
        TimeSpan? postQuantumExchangeTimeout = null)
    {
        if (adaptive && fecRepairs > 0)
            throw new ArgumentException("Adaptive FEC selects its own redundancy and cannot be combined with fixed repairs.", nameof(fecRepairs));
        _session = session;
        _clientEndpoint = clientEndpoint;
        _sendWire = sendWire;
        _multipath = new MultipathSession(session, new MultipathOptions
        {
            LocalPathCount = 0,
            ListenPorts = listenPort is ushort port ? new[] { port } : null,
            DeclareReportIntervalMicros = 250_000,
            Schedule = PathScheduleMode.RoundRobin,
        });
        _upstream = UdpSupport.Connect(upstreamEndpoint);
        _harq = harq;
        _adaptive = adaptive;
        // Continuous adaptation publishes FieldFEC declarations and enables HARQ itself.
        // Fixed HARQ retains its explicit signaling fields.
        byte[] fields = !adaptive && harq
            ? FecFieldConfig.Build(fecRepairs, harq: true, keep: true)
            : Array.Empty<byte>();
        _receiver = new TunnelDatagramReceiver(harq || adaptive, null, fields, reorder, null, _multipath);
        _deferToUpstream = DeferToUpstream;
        _fastReceive = !harq && !adaptive && reorder is null;
        _reorderTick = reorder is null
            ? TimeSpan.FromMilliseconds(5)
            : TimeSpan.FromMilliseconds(Math.Clamp(reorder.Hold.TotalMilliseconds / 4.0, 1.0, 5.0));
        _sender = new TunnelDatagramSender(
            session,
            wire => SendPathWire(wire, 0),
            adaptive ? 0 : fecRepairs,
            fecGeneration,
            adaptive ? false : harq,
            adaptive || sendWireFast is null ? null : wire => sendWireFast(wire, _multipath.RemoteEndpoint(0) ?? _clientEndpoint),
            _multipath,
            SendPathWire)
        {
            FlushInterval = adaptive ? TimeSpan.FromMilliseconds(25) : TimeSpan.FromMilliseconds(20),
        };
        if (_adaptive)
        {
            if (!_sender.EnableContinuousAdaptiveFec(new FecAdaptiveOptions
                {
                    MaxGeneration = fecGeneration,
                    FlushInterval = TimeSpan.FromMilliseconds(25),
                    Harq = true,
                }))
                throw new InvalidOperationException("continuous adaptive FEC could not be enabled on a fresh server sender");
            _sender.AttachAdaptivePeer(_receiver);
        }
        if (session.Has(ProtocolV2.CapPq) && session.CanUpgradePostQuantum && session.SendPhase == 0)
        {
            _postQuantum = new PostQuantumResponderDriver(session);
            _exchangeReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        _onExchangeFailed = onExchangeFailed;
        _postQuantumExchangeTimeout = postQuantumExchangeTimeout ?? PostQuantumInitiatorDriver.DefaultTimeout;
        if (_postQuantumExchangeTimeout <= TimeSpan.Zero && _postQuantumExchangeTimeout != Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(postQuantumExchangeTimeout), "post-quantum exchange timeout must be positive or infinite");
    }

    public Task Completion { get; private set; } = Task.CompletedTask;

    public void Start(CancellationToken ct) => Completion = RunAsync(ct);

    public Session Session => _session;
    public MultipathSession Multipath => _multipath;
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>Stops the upstream loop and FEC/control timers without closing the upstream socket, so a replacement session can adopt it.</summary>
    public async Task StopAsync()
    {
        try { _stopCts.Cancel(); } catch (ObjectDisposedException) { }
        try
        {
            await Completion.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Returns the upstream socket and clears ownership; only call after <see cref="StopAsync"/> has completed.</summary>
    public Socket? DetachUpstream()
    {
        lock (_upstreamGate)
        {
            Socket? socket = _upstream;
            _upstream = null;
            return socket;
        }
    }

    /// <summary>Replaces this peer's upstream socket and wakes the upstream read loop on the new socket.</summary>
    public void AdoptUpstream(Socket adopted)
    {
        ArgumentNullException.ThrowIfNull(adopted);
        lock (_upstreamGate)
        {
            Socket? previous = _upstream;
            CancellationTokenSource? previousRead = _upstreamReadCts;
            _upstream = adopted;
            _upstreamReadCts = _runCts is { IsCancellationRequested: false } running
                ? CancellationTokenSource.CreateLinkedTokenSource(running.Token)
                : null;
            previousRead?.Cancel();
            previousRead?.Dispose();
            previous?.Dispose();
        }
    }

    /// <summary>Hands buffered application messages to the current upstream socket after placement checks.</summary>
    public void FlushDeferredUpstream()
    {
        if (_deferredUpstream.Count == 0) return;
        byte[][] messages = _deferredUpstream.ToArray();
        _deferredUpstream.Clear();
        ForwardToUpstream(messages);
    }

    private void DeferToUpstream(ReadOnlySpan<byte> message) => _deferredUpstream.Add(message.ToArray());

    private void SendPathWire(byte[] wire, byte path)
    {
        _sendWire(wire, _multipath.RemoteEndpoint(path) ?? _clientEndpoint);
    }

    public void HandleWireDatagram(ReadOnlySpan<byte> datagram, IPEndPoint remote)
    {
        if (IsDisposed) return;
        if (_postQuantum is not null && !_postQuantum.IsComplete)
        {
            if (Volatile.Read(ref _exchangeFailed) != 0 || _postQuantum.IsFailed) return;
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
            foreach (byte[] reply in exchange.Replies) _sendWire(reply, remote);
            if (_postQuantum.IsComplete)
            {
                _exchangeReady?.TrySetResult();
                CliLog.Info("server", $"session {_session.SessionId:x8}: post-quantum exchange complete; phase-1 keys installed");
            }
            return;
        }
        long recovered = _receiver.RecoveredSymbols;
        if (_fastReceive)
        {
            try
            {
                _receiver.AcceptFast(_session, datagram, _deferToUpstream, remote);
            }
            catch (ObjectDisposedException)
            {
            }
            return;
        }
        IReadOnlyList<NackEntry> nacks;
        lock (_deliveryGate)
        {
            IReadOnlyList<byte[]> messages;
            try
            {
                messages = _receiver.Accept(_session, datagram, remote);
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            foreach (byte[] message in messages) _deferredUpstream.Add(message);
            nacks = _receiver.TakeReceivedNacks();
        }
        if (_receiver.RecoveredSymbols != recovered)
        {
            long nowMs = Environment.TickCount64;
            if (nowMs - _lastRecoveredLogMs >= LogThrottleMilliseconds)
            {
                _lastRecoveredLogMs = nowMs;
                CliLog.Info("server", $"session {_session.SessionId:x8}: fec recovered symbols={_receiver.RecoveredSymbols}");
            }
        }
        if (nacks.Count > 0)
        {
            NackEntry[] received = nacks as NackEntry[] ?? nacks.ToArray();
            int answered = _sender.AnswerNack(received);
            if (answered > 0)
            {
                long nowMs = Environment.TickCount64;
                if (nowMs - _lastAnsweredLogMs >= LogThrottleMilliseconds)
                {
                    _lastAnsweredLogMs = nowMs;
                    CliLog.Info("server", $"session {_session.SessionId:x8}: fec harq answered repairs={answered} entries={received.Length}");
                }
            }
        }
    }

    private void ForwardOneToUpstream(ReadOnlySpan<byte> message)
    {
        Socket? upstream;
        lock (_upstreamGate) upstream = _upstream;
        if (upstream is null) return;
        try
        {
            upstream.Send(message, SocketFlags.None);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            CliLog.Error("server", $"session {_session.SessionId:x8}: upstream forward failed: {ex.Message}");
        }
    }

    private void ForwardToUpstream(IReadOnlyList<byte[]> messages)
    {
        foreach (byte[] message in messages)
            ForwardOneToUpstream(message);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        using var pair = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopCts.Token);
        lock (_upstreamGate)
        {
            _runCts = pair;
            _upstreamReadCts?.Dispose();
            _upstreamReadCts = CancellationTokenSource.CreateLinkedTokenSource(pair.Token);
        }
        if (_exchangeReady is not null)
        {
            // No application data, probe or FEC repair may be sealed under the handshake
            // keys of a post-quantum session; the upstream loop waits for phase-1 keys.
            using var exchangeCts = CancellationTokenSource.CreateLinkedTokenSource(pair.Token);
            Task exchangeWatchdog = _postQuantumExchangeTimeout == Timeout.InfiniteTimeSpan
                ? Task.CompletedTask
                : WatchExchangeAsync(exchangeCts.Token);
            try
            {
                await _exchangeReady.Task.WaitAsync(pair.Token).ConfigureAwait(false);
                exchangeCts.Cancel();
            }
            catch (OperationCanceledException) when (pair.IsCancellationRequested)
            {
                exchangeCts.Cancel();
                return;
            }
            catch (Exception ex)
            {
                exchangeCts.Cancel();
                if (Volatile.Read(ref _exchangeFailed) == 0)
                    CliLog.Error("server", $"session {_session.SessionId:x8}: {ex.Message}");
                return;
            }
            finally
            {
                exchangeCts.Cancel();
                try { await exchangeWatchdog.ConfigureAwait(false); } catch (Exception) { }
            }
        }
        Task probing = Task.Delay(Timeout.InfiniteTimeSpan, pair.Token);
        // Flush/adaptive, HARQ scan, reorder release and path control share one local
        // sleeper; per-tick PeriodicTimer resumptions cost more than the work at stake.
        Task periodic = Task.Factory.StartNew(
            () => PeriodicLoop(pair),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            // Blocking receive on a dedicated thread: an async receive per upstream datagram costs a
            // thread-pool wake that dwarfs the FEC encode it feeds. Cancellation is observed via a
            // short socket receive timeout and the peer's own cancellation tokens.
            await Task.Factory.StartNew(
                () => UpstreamLoop(pair.Token),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (pair.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (pair.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            CliLog.Error("server", $"session {_session.SessionId:x8}: upstream receive loop: {ex.Message}");
        }
        finally
        {
            pair.Cancel();
            lock (_upstreamGate)
            {
                _runCts = null;
                _upstreamReadCts?.Dispose();
                _upstreamReadCts = null;
            }
            try { await Task.WhenAll(periodic, probing).ConfigureAwait(false); }
            catch (OperationCanceledException) when (pair.IsCancellationRequested) { }
            catch (Exception ex) { CliLog.Error("server", $"session {_session.SessionId:x8}: fec loop: {ex.Message}"); }
        }
    }

    private void UpstreamLoop(CancellationToken pairToken)
    {
        var buffer = new byte[65535];
        while (true)
        {
            Socket? upstream;
            CancellationToken readToken;
            lock (_upstreamGate)
            {
                upstream = _upstream;
                readToken = _upstreamReadCts?.Token ?? pairToken;
            }
            if (upstream is null || readToken.IsCancellationRequested) break;
            int n;
            try
            {
                upstream.ReceiveTimeout = 250;
                n = upstream.Receive(buffer, SocketFlags.None);
            }
            catch (SocketException) when (pairToken.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException) when (pairToken.IsCancellationRequested)
            {
                break;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut)
            {
                continue;
            }
            catch (ObjectDisposedException) when (!pairToken.IsCancellationRequested)
            {
                continue;
            }
            catch (SocketException ex) when (!pairToken.IsCancellationRequested && ex.SocketErrorCode is SocketError.OperationAborted or SocketError.Interrupted)
            {
                continue;
            }
            catch (SocketException ex) when (!pairToken.IsCancellationRequested && ex.SocketErrorCode == SocketError.ConnectionReset)
            {
                CliLog.Info("server", $"session {_session.SessionId:x8}: ignored UDP connection-reset indication on upstream socket");
                continue;
            }
            if (pairToken.IsCancellationRequested) break;
            _sender.Send(buffer.AsSpan(0, n));
        }
    }

    private void SendControls()
    {
        foreach (SealedPathPacket packet in _multipath.CollectOutgoing())
            SendPathWire(packet.Wire, packet.Path);
    }

    /// <summary>
    /// One dedicated ticker for all periodic tunnel work: FEC flush plus continuous
    /// adaptation, the HARQ NACK scan, reorder release and path control. Keeping it on a
    /// local sleeper avoids a thread-pool wake per tick from PeriodicTimer.
    /// </summary>
    private void PeriodicLoop(CancellationTokenSource pair)
    {
        CancellationToken ct = pair.Token;
        bool hasFec = _sender.FecEnabled;
        bool hasNack = _harq || _adaptive;
        bool hasReorder = _receiver.ReorderEnabled;
        long flushMs = Math.Max(1, (long)Math.Ceiling(_sender.FlushInterval.TotalMilliseconds));
        const long nackMs = 10;
        long releaseMs = Math.Max(1, (long)Math.Ceiling(_reorderTick.TotalMilliseconds));
        const long controlMs = 20;
        long now = Environment.TickCount64;
        long nextFlush = now + flushMs;
        long nextNack = now + nackMs;
        long nextRelease = now + releaseMs;
        long nextControl = now;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                now = Environment.TickCount64;
                if (hasFec && now >= nextFlush)
                {
                    _sender.Flush();
                    _sender.StepAdaptiveFec();
                    nextFlush = now + flushMs;
                }
                if (hasNack && now >= nextNack)
                {
                    IReadOnlyList<NackEntry> entries = _receiver.CollectDueNacks(TimeSpan.FromMilliseconds(now));
                    if (entries.Count > 0)
                    {
                        IReadOnlyList<byte[]> frames = _receiver.BuildNackFrames(entries);
                        _sender.SendPlaintextFrames(frames);
                        CliLog.Info("server", $"session {_session.SessionId:x8}: fec harq nack entries={entries.Count} {HarqDiagnostics.Describe(entries)}");
                    }
                    nextNack = now + nackMs;
                }
                if (hasReorder && now >= nextRelease)
                {
                    lock (_deliveryGate)
                    {
                        ForwardToUpstream(_receiver.ReleaseDue(TimeSpan.FromMilliseconds(now)));
                    }
                    nextRelease = now + releaseMs;
                }
                if (now >= nextControl)
                {
                    SendControls();
                    nextControl = now + controlMs;
                }
                long due = nextControl;
                if (hasFec) due = Math.Min(due, nextFlush);
                if (hasNack) due = Math.Min(due, nextNack);
                if (hasReorder) due = Math.Min(due, nextRelease);
                now = Environment.TickCount64;
                long wait = due - now;
                if (wait > 0) Thread.Sleep((int)Math.Min(wait, 50));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            CliLog.Error("server", $"session {_session.SessionId:x8}: fec loop: {ex.Message}");
            try { pair.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _session.Dispose();
        try { _stopCts.Cancel(); } catch (ObjectDisposedException) { }
        Socket? upstream;
        lock (_upstreamGate)
        {
            upstream = _upstream;
            _upstream = null;
        }
        upstream?.Dispose();
        _stopCts.Dispose();
    }

    private void FailExchange(string reason)
    {
        if (Interlocked.Exchange(ref _exchangeFailed, 1) != 0) return;
        CliLog.Error("server", $"session {_session.SessionId:x8}: post-quantum exchange failed: {reason}; closing session");
        _exchangeReady?.TrySetException(new InvalidOperationException("post-quantum exchange failed: " + reason));
        try { _stopCts.Cancel(); } catch (ObjectDisposedException) { }
        _onExchangeFailed?.Invoke(this);
    }

    private async Task WatchExchangeAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(_postQuantumExchangeTimeout, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (_postQuantum is { IsComplete: false })
            FailExchange($"timed out after {_postQuantumExchangeTimeout.TotalSeconds:0.###} s waiting for the peer");
    }
}
