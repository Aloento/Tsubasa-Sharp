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
    private readonly Socket _upstream;
    private readonly TunnelDatagramSender _sender;
    private readonly TunnelDatagramReceiver _receiver;
    private readonly bool _harq;
    private readonly bool _adaptive;
    private readonly object _deliveryGate = new();
    private readonly TimeSpan _reorderTick;
    private readonly TunnelMessageSink _forwardToUpstream;
    private readonly bool _fastReceive;
    private readonly PostQuantumResponderDriver? _postQuantum;
    private readonly TaskCompletionSource? _exchangeReady;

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
        bool adaptive = false)
    {
        _session = session;
        _sendWire = sendWire;
        _clientEndpoint = clientEndpoint;
        _upstream = UdpSupport.Connect(upstreamEndpoint);
        _harq = harq;
        _adaptive = adaptive;
        int signalingRepairs = fecRepairs > 0 ? fecRepairs : AdaptivePathMonitor.DefaultRepairs;
        byte[] fields = harq || adaptive ? FecFieldConfig.Build(signalingRepairs, harq: true, keep: true) : Array.Empty<byte>();
        _receiver = new TunnelDatagramReceiver(harq || adaptive, null, fields, reorder);
        _forwardToUpstream = ForwardOneToUpstream;
        _fastReceive = !harq && reorder is null;
        _reorderTick = reorder is null
            ? TimeSpan.FromMilliseconds(5)
            : TimeSpan.FromMilliseconds(Math.Clamp(reorder.Hold.TotalMilliseconds / 4.0, 1.0, 5.0));
        _sender = new TunnelDatagramSender(
            session,
            wire => sendWire(wire, _clientEndpoint),
            fecRepairs,
            fecGeneration,
            harq,
            sendWireFast is null ? null : wire => sendWireFast(wire, _clientEndpoint),
            adaptive);
        if (session.Has(ProtocolV2.CapPq) && session.CanUpgradePostQuantum && session.SendPhase == 0)
        {
            _postQuantum = new PostQuantumResponderDriver(session);
            _exchangeReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public Task Completion { get; private set; } = Task.CompletedTask;

    public void Start(CancellationToken ct) => Completion = RunAsync(ct);

    public void HandleWireDatagram(ReadOnlySpan<byte> datagram)
    {
        if (_postQuantum is not null && !_postQuantum.IsComplete)
        {
            PostQuantumInboundResult exchange;
            try
            {
                exchange = _postQuantum.HandleWireDatagram(datagram);
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            if (exchange.IsRejected)
            {
                CliLog.Error("server", $"session {_session.SessionId:x8}: post-quantum exchange failed: {exchange.Error}");
                _exchangeReady?.TrySetException(new InvalidOperationException("post-quantum exchange failed: " + exchange.Error));
                return;
            }
            foreach (byte[] reply in exchange.Replies) _sendWire(reply, _clientEndpoint);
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
                _receiver.AcceptFast(_session, datagram, _forwardToUpstream);
                if (_adaptive)
                {
                    IReadOnlyList<NackEntry> fastNacks = _receiver.TakeReceivedNacks();
                    if (fastNacks.Count > 0)
                    {
                        NackEntry[] fastReceived = fastNacks as NackEntry[] ?? fastNacks.ToArray();
                        int answeredFast = _sender.AnswerNack(fastReceived);
                        if (answeredFast > 0)
                            CliLog.Info("server", $"session {_session.SessionId:x8}: fec harq answered repairs={answeredFast} entries={fastReceived.Length}");
                    }
                    long fastRecovered = _receiver.RecoveredSymbols;
                    if (fastRecovered != recovered)
                        CliLog.Info("server", $"session {_session.SessionId:x8}: fec recovered symbols={fastRecovered}");
                }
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
                messages = _receiver.Accept(_session, datagram);
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            ForwardToUpstream(messages);
            nacks = _receiver.TakeReceivedNacks();
        }
        if (_receiver.RecoveredSymbols != recovered)
        {
            CliLog.Info("server", $"session {_session.SessionId:x8}: fec recovered symbols={_receiver.RecoveredSymbols}");
        }
        if (nacks.Count > 0)
        {
            NackEntry[] received = nacks as NackEntry[] ?? nacks.ToArray();
            int answered = _sender.AnswerNack(received);
            if (answered > 0)
                CliLog.Info("server", $"session {_session.SessionId:x8}: fec harq answered repairs={answered} entries={received.Length}");
        }
    }

    private void ForwardOneToUpstream(ReadOnlySpan<byte> message)
    {
        try
        {
            _upstream.Send(message, SocketFlags.None);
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
        using var pair = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (_exchangeReady is not null)
        {
            // No application data, probe or FEC repair may be sealed under the handshake
            // keys of a post-quantum session; the upstream loop waits for phase-1 keys.
            try
            {
                await _exchangeReady.Task.WaitAsync(pair.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (pair.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                CliLog.Error("server", $"session {_session.SessionId:x8}: {ex.Message}");
                return;
            }
        }
        Task flusher = _sender.FlushLoopAsync(pair.Token);
        Task nacks = NackLoopAsync(pair.Token);
        Task releases = ReorderLoopAsync(pair.Token);
        AdaptivePathMonitor? adaptiveMonitor = _adaptive ? new AdaptivePathMonitor(_sender, _receiver, "server") : null;
        Task probing = adaptiveMonitor is null ? Task.Delay(Timeout.InfiniteTimeSpan, pair.Token) : adaptiveMonitor.RunAsync(pair.Token);
        try
        {
            var buffer = new byte[65535];
            while (true)
            {
                int n;
                try
                {
                    n = await _upstream.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, pair.Token).ConfigureAwait(false);
                }
                catch (SocketException ex) when (!pair.IsCancellationRequested && ex.SocketErrorCode == SocketError.ConnectionReset)
                {
                    CliLog.Info("server", $"session {_session.SessionId:x8}: ignored UDP connection-reset indication on upstream socket");
                    continue;
                }
                if (pair.IsCancellationRequested) break;
                _sender.Send(buffer.AsSpan(0, n));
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
            CliLog.Error("server", $"session {_session.SessionId:x8}: upstream receive loop: {ex.Message}");
        }
        finally
        {
            pair.Cancel();
            try { await Task.WhenAll(flusher, nacks, releases, probing).ConfigureAwait(false); }
            catch (OperationCanceledException) when (pair.IsCancellationRequested) { }
            catch (Exception ex) { CliLog.Error("server", $"session {_session.SessionId:x8}: fec loop: {ex.Message}"); }
        }
    }

    private async Task NackLoopAsync(CancellationToken ct)
    {
        if (!_harq && !_adaptive)
        {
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
                _sender.SendPlaintextFrames(frames);
                CliLog.Info("server", $"session {_session.SessionId:x8}: fec harq nack entries={entries.Count} {HarqDiagnostics.Describe(entries)}");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            CliLog.Error("server", $"session {_session.SessionId:x8}: harq scan loop: {ex.Message}");
        }
    }

    private async Task ReorderLoopAsync(CancellationToken ct)
    {
        if (!_receiver.ReorderEnabled)
        {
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
                    ForwardToUpstream(_receiver.ReleaseDue());
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            CliLog.Error("server", $"session {_session.SessionId:x8}: reorder release loop: {ex.Message}");
        }
    }

    public void Dispose()
    {
        _session.Dispose();
        _upstream.Dispose();
    }
}
