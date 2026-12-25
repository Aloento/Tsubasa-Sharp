using System.Net.Sockets;
using TsubasaSharp.Protocol;

namespace TsubasaSharp.Cli;

/// <summary>
/// Directional loss-adaptive controller for a plain v2 UDP tunnel. A side sends
/// full-size PROBEREQ frames and receives PROBE replies. Each reply reports how
/// many requests the responder actually received, so missing replies measure loss
/// on the reply direction rather than a mixture of both directions. The receiver
/// that observes severe loss sends an authenticated private adaptive signal to the
/// sender of that direction; only that sender enables outer FEC with HARQ. This is
/// a one-way latch: local detection stops, signals retry until peer FEC is seen,
/// and there is no timing-based switching back. Two consecutive conclusive rounds
/// with at most TriggerDeliveryPercent replies are required; zero replies and
/// legacy peers (no arrival feedback) are inconclusive. Probe replies are paced.
/// Two consecutive clean rounds pause probing so a lossless bulk flow does not
/// pay a permanent probe burst; peer requests are still answered and a peer
/// signal can still enable our sender while quiet.
/// </summary>
internal sealed class AdaptivePathMonitor
{
    public const int DefaultRepairs = 8;
    public const int DefaultGeneration = 16;
    /// <summary>Wire size of an unfragmented 1100-byte application frame: 28 overhead + 7 DATA header + 1100.</summary>
    public const int ProbeWireSize = 1135;
    public const int ProbeCount = 16;
    public const int TriggerDeliveryPercent = 50;
    public const int TriggerConsecutiveRounds = 2;
    /// <summary>Consecutive clean rounds proving a healthy path; probing then pauses so bulk traffic pays no steady probe overhead.</summary>
    public const int HealthyConsecutiveRounds = 2;
    public const int MaxResponseProbes = 64;
    public const int ResponseBurstSize = 1;
    public const int DefaultResponseSpacingMs = 40;
    private const int SignalRetryMs = 250;
    private static readonly TimeSpan DefaultProbeInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan DefaultResponseTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan DefaultResponseSpacing = TimeSpan.FromMilliseconds(DefaultResponseSpacingMs);
    private static readonly TimeSpan SevereRetryDelay = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan SignalRetry = TimeSpan.FromMilliseconds(SignalRetryMs);

    private sealed class PendingResponse
    {
        public required uint Generation { get; init; }
        public required ushort SizeWire { get; init; }
        public required int PadTo { get; init; }
        public int Remaining { get; set; }
        public TimeSpan NextAt { get; set; }
    }

    private readonly TunnelDatagramSender _sender;
    private readonly TunnelDatagramReceiver _receiver;
    private readonly string _role;
    private readonly TimeSpan _probeInterval;
    private readonly TimeSpan _responseTimeout;
    private readonly TimeSpan _responseSpacing;
    private readonly List<PendingResponse> _pendingResponses = new();
    private readonly Dictionary<uint, ushort> _peerRequestCounts = new();
    private uint _generation;
    private bool _haveRound;
    private int _replies;
    private ushort _peerRequestsReceived;
    private TimeSpan _deadline;
    private TimeSpan _nextRoundAt;
    private bool _probeStopped;
    private bool _senderEnabled;
    private bool _signalPending;
    private TimeSpan _nextSignalAt;
    private bool _loggedClean;
    private int _severeStreak;
    private int _healthyStreak;
    private bool _healthyQuiet;

    public AdaptivePathMonitor(
        TunnelDatagramSender sender,
        TunnelDatagramReceiver receiver,
        string role,
        TimeSpan? probeInterval = null,
        TimeSpan? responseTimeout = null,
        TimeSpan? responseSpacing = null)
    {
        ArgumentNullException.ThrowIfNull(sender);
        ArgumentNullException.ThrowIfNull(receiver);
        _sender = sender;
        _receiver = receiver;
        _role = role;
        _probeInterval = probeInterval ?? DefaultProbeInterval;
        _responseTimeout = responseTimeout ?? DefaultResponseTimeout;
        _responseSpacing = responseSpacing ?? DefaultResponseSpacing;
        if (_probeInterval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(probeInterval));
        if (_responseTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(responseTimeout));
        if (_responseSpacing < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(responseSpacing));
    }

    public int CompletedRounds { get; private set; }
    public int Triggers { get; private set; }
    public int ProbeReplies { get; private set; }
    public long ResponseFramesSent { get; private set; }
    /// <summary>True after local loss detection requested peer FEC or after this side enabled sender FEC for a peer request.</summary>
    public bool FecTriggered => _probeStopped;
    public uint CurrentGeneration => _generation;
    public bool SignalPending => _signalPending;
    /// <summary>True after two consecutive clean rounds paused further own probes. This is not a loss latch; a peer signal can still enable our sender.</summary>
    public bool HealthProbesPaused => _healthyQuiet;

    /// <summary>Drains probe traffic and advances one deterministic state-machine step.</summary>
    public void Tick(TimeSpan now)
    {
        IReadOnlyList<SizeProbeRequest> requests = _receiver.TakeProbeRequests();
        if (requests.Count > 0)
        {
            foreach (SizeProbeRequest request in requests)
            {
                if (_peerRequestCounts.TryGetValue(request.Generation, out ushort n))
                    _peerRequestCounts[request.Generation] = n == ushort.MaxValue ? n : (ushort)(n + 1);
                else
                    _peerRequestCounts[request.Generation] = 1;
            }
            Respond(requests, now);
        }
        PumpResponses(now);

        IReadOnlyList<SizeProbeFrame> replies = _receiver.TakeProbeReplies();
        if (_haveRound)
        {
            for (int i = 0; i < replies.Count; i++)
            {
                SizeProbeFrame reply = replies[i];
                if (reply.Generation != _generation) continue;
                _replies++;
                ProbeReplies++;
                if (reply.ReceivedRequests > _peerRequestsReceived) _peerRequestsReceived = reply.ReceivedRequests;
            }
        }

        // A peer that measured incoming loss from us asks us to protect our egress.
        // Enable only this sender; do not infer reverse loss from receiving FEC.
        if (!_senderEnabled && _receiver.PeerRequestedFec)
        {
            _senderEnabled = _sender.EnableAdaptiveFec();
            _probeStopped = true;
            _healthyQuiet = false;
            _haveRound = false;
            if (_senderEnabled)
            {
                Triggers++;
                CliLog.Info(_role, $"adaptive fec enabled gen={DefaultGeneration},repairs={DefaultRepairs} harq=on peer=on");
            }
        }

        // The signal is tiny and can be lost. Repeat it until authenticated FEC
        // frames arrive from the peer, proving that its sender is now protected.
        if (_signalPending)
        {
            if (_receiver.ReceivedFec)
            {
                _signalPending = false;
                CliLog.Info(_role, "adaptive fec signal confirmed peer=on");
            }
            else if (now >= _nextSignalAt)
            {
                SendAdaptiveSignal(now);
            }
        }

        if (_probeStopped || _healthyQuiet) return;
        if (_haveRound && now >= _deadline)
        {
            _haveRound = false;
            CompletedRounds++;
            if (_replies == 0 || _peerRequestsReceived == 0)
            {
                // Lost requests and legacy replies (no arrival count) cannot be
                // attributed to the peer-to-us direction. Treat as inconclusive.
                _severeStreak = 0;
                _healthyStreak = 0;
                _nextRoundAt = now + SevereRetryDelay;
                return;
            }
            int expected = checked(_peerRequestsReceived * ProbeCount);
            bool severe = _replies * 100 <= expected * TriggerDeliveryPercent;
            if (!severe)
            {
                _severeStreak = 0;
                _healthyStreak++;
                if (!_loggedClean)
                {
                    _loggedClean = true;
                    CliLog.Info(_role, $"adaptive probe clean replies={_replies}/{expected} peerReceived={_peerRequestsReceived} keeping basic");
                }
                if (_healthyStreak >= HealthyConsecutiveRounds)
                {
                    _healthyQuiet = true;
                    CliLog.Info(_role, $"adaptive probe quiet after {_healthyStreak} consecutive clean rounds; keeping basic");
                    return;
                }
                _nextRoundAt = now + _probeInterval;
            }
            else
            {
                _healthyStreak = 0;
                _severeStreak++;
                if (_severeStreak < TriggerConsecutiveRounds)
                {
                    CliLog.Info(_role, $"adaptive probe severe replies={_replies}/{expected} peerReceived={_peerRequestsReceived} confirming ({_severeStreak}/{TriggerConsecutiveRounds})");
                    _nextRoundAt = now + SevereRetryDelay;
                }
                else
                {
                    // Do NOT enable our sender here. We measured loss on replies
                    // arriving from the peer, so ask the peer to protect its egress.
                    _probeStopped = true;
                    _signalPending = true;
                    SendAdaptiveSignal(now);
                    Triggers++;
                    CliLog.Info(_role, $"adaptive fec requested peer=on replies={_replies}/{expected} peerReceived={_peerRequestsReceived} consecutive={_severeStreak}");
                    return;
                }
            }
        }
        if (!_haveRound && now >= _nextRoundAt && !_sender.FecEnabled && !_healthyQuiet)
        {
            _generation++;
            _replies = 0;
            _peerRequestsReceived = 0;
            _deadline = now + _responseTimeout;
            _haveRound = true;
            byte[] request = SizeProbeCodec.BuildProbeRequest(_generation, new[] { new SizeProbeSpec(ProbeWireSize, ProbeCount) });
            _sender.SendPlaintextFrames(new[] { request });
        }
    }

    private void SendAdaptiveSignal(TimeSpan now)
    {
        _nextSignalAt = now + SignalRetry;
        _sender.SendPlaintextFrames(new[] { new[] { (byte)TunnelFrameType.AdaptiveFecSignal } });
    }

    private void Respond(IReadOnlyList<SizeProbeRequest> requests, TimeSpan now)
    {
        int budget = MaxResponseProbes;
        foreach (SizeProbeRequest request in requests)
        {
            foreach (SizeProbeSpec spec in request.Specs)
            {
                int count = Math.Min((int)spec.Count, budget);
                if (count <= 0) continue;
                int targetWire = Math.Clamp((int)spec.Size, ProtocolConstants.DataOverhead + SizeProbeCodec.ProbeHeaderSize, TunnelDatagramSender.MaxWireDatagram);
                int padTo = targetWire - ProtocolConstants.DataOverhead;
                _pendingResponses.Add(new PendingResponse
                {
                    Generation = request.Generation,
                    SizeWire = (ushort)targetWire,
                    PadTo = padTo,
                    Remaining = count,
                    NextAt = now,
                });
                budget -= count;
                if (budget == 0) break;
            }
            if (budget == 0) break;
        }
    }

    private void PumpResponses(TimeSpan now)
    {
        if (_pendingResponses.Count == 0) return;
        var frames = new List<byte[]>();
        for (int i = _pendingResponses.Count - 1; i >= 0; i--)
        {
            PendingResponse pending = _pendingResponses[i];
            if (now < pending.NextAt) continue;
            int burst = _responseSpacing == TimeSpan.Zero ? pending.Remaining : Math.Min(ResponseBurstSize, pending.Remaining);
            if (burst > 0)
            {
                ushort received = _peerRequestCounts.TryGetValue(pending.Generation, out ushort count) ? count : (ushort)0;
                byte[] probe = SizeProbeCodec.BuildProbe(pending.Generation, pending.SizeWire, pending.PadTo, received);
                for (int n = 0; n < burst; n++) frames.Add(probe);
            }
            pending.Remaining -= burst;
            if (pending.Remaining == 0)
            {
                _pendingResponses.RemoveAt(i);
                bool sameGenerationPending = false;
                for (int j = 0; j < _pendingResponses.Count; j++)
                {
                    if (_pendingResponses[j].Generation == pending.Generation)
                    {
                        sameGenerationPending = true;
                        break;
                    }
                }
                // Keep long clean sessions bounded: arrival counts are needed only
                // while replies of that generation are still being paced out.
                if (!sameGenerationPending) _peerRequestCounts.Remove(pending.Generation);
            }
            else
            {
                pending.NextAt = now + _responseSpacing;
            }
        }
        if (frames.Count > 0) ResponseFramesSent += _sender.SendPlaintextFrames(frames);
    }

    /// <summary>Runs the adaptive controller; it completes only when the session is cancelled.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                TimeSpan now = TimeSpan.FromMilliseconds(Environment.TickCount64);
                try { Tick(now); }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                {
                    if (ct.IsCancellationRequested) break;
                    CliLog.Info(_role, $"adaptive probe skipped: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }
}
