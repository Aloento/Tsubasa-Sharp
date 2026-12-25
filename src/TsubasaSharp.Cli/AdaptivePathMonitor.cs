using System.Net.Sockets;
using TsubasaSharp.Protocol;

namespace TsubasaSharp.Cli;

/// <summary>
/// Default loss-adaptive controller for a plain v2 UDP tunnel. Probes are sized
/// like ordinary full application frames because loss on these paths depends on
/// packet size. While at least half of a round's encrypted probes return, the
/// sender stays in the zero-allocation basic format. Two consecutive conclusive
/// rounds with at most 50% replies are required before this sender enables outer
/// FEC with HARQ for the rest of the session. Both peers run the same controller
/// when adaptive mode is on, so each egress direction independently protects the
/// loss it observes. Probe requests and replies are ordinary authenticated tunnel
/// control frames (PROBEREQ/PROBE), compatible with upstream peers that answer
/// calibration probes. When the peer already protects its direction, this side
/// also switches its sender so replies receive the same protection. Probe replies
/// are paced one at a time to avoid a microburst overflowing a bottleneck queue.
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
    public const int MaxResponseProbes = 64;
    public const int ResponseBurstSize = 1;
    public const int DefaultResponseSpacingMs = 40;
    private static readonly TimeSpan DefaultProbeInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan DefaultResponseTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan DefaultResponseSpacing = TimeSpan.FromMilliseconds(DefaultResponseSpacingMs);
    private static readonly TimeSpan SevereRetryDelay = TimeSpan.FromMilliseconds(200);

    private sealed class PendingResponse
    {
        public required byte[] Probe { get; init; }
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
    private uint _generation;
    private bool _haveRound;
    private int _expected;
    private int _replies;
    private TimeSpan _deadline;
    private TimeSpan _nextRoundAt;
    private bool _enabled;
    private bool _loggedClean;
    private int _severeStreak;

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
    public bool FecTriggered => _enabled;
    public uint CurrentGeneration => _generation;

    /// <summary>Drains probe traffic and advances one deterministic state-machine step.</summary>
    public void Tick(TimeSpan now)
    {
        IReadOnlyList<SizeProbeRequest> requests = _receiver.TakeProbeRequests();
        if (requests.Count > 0) Respond(requests, now);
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
            }
        }

        if (_enabled) return;
        if (_receiver.ReceivedFec)
        {
            _enabled = _sender.EnableAdaptiveFec();
            if (_enabled)
            {
                Triggers++;
                CliLog.Info(_role, $"adaptive fec enabled gen={DefaultGeneration},repairs={DefaultRepairs} harq=on peer=on");
            }
            return;
        }
        if (_haveRound && now >= _deadline)
        {
            _haveRound = false;
            CompletedRounds++;
            if (_replies == 0)
            {
                // A lost PROBEREQ also yields zero replies. Treat it as inconclusive
                // instead of declaring a lossy path from one dropped control packet.
                _severeStreak = 0;
                _nextRoundAt = now + SevereRetryDelay;
                return;
            }
            // Only protect on sustained severe loss. Moderate 20–40% loss still
            // moves useful data in basic mode; FEC/HARQ there raised wire load.
            bool severe = _replies * 100 <= _expected * TriggerDeliveryPercent;
            if (!severe)
            {
                _severeStreak = 0;
                if (!_loggedClean)
                {
                    _loggedClean = true;
                    CliLog.Info(_role, $"adaptive probe clean probes={_replies}/{_expected} keeping basic");
                }
                _nextRoundAt = now + _probeInterval;
            }
            else
            {
                _severeStreak++;
                if (_severeStreak < TriggerConsecutiveRounds)
                {
                    CliLog.Info(_role, $"adaptive probe severe probes={_replies}/{_expected} confirming ({_severeStreak}/{TriggerConsecutiveRounds})");
                    _nextRoundAt = now + SevereRetryDelay;
                }
                else
                {
                    _enabled = _sender.EnableAdaptiveFec();
                    if (_enabled)
                    {
                        Triggers++;
                        CliLog.Info(_role, $"adaptive fec enabled gen={DefaultGeneration},repairs={DefaultRepairs} harq=on probes={_replies}/{_expected} consecutive={_severeStreak}");
                    }
                    return;
                }
            }
        }
        if (!_haveRound && now >= _nextRoundAt && !_sender.FecEnabled)
        {
            _generation++;
            _expected = ProbeCount;
            _replies = 0;
            _deadline = now + _responseTimeout;
            _haveRound = true;
            byte[] request = SizeProbeCodec.BuildProbeRequest(_generation, new[] { new SizeProbeSpec(ProbeWireSize, ProbeCount) });
            _sender.SendPlaintextFrames(new[] { request });
        }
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
                byte[] probe = SizeProbeCodec.BuildProbe(request.Generation, (ushort)targetWire, padTo);
                _pendingResponses.Add(new PendingResponse { Probe = probe, Remaining = count, NextAt = now });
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
            for (int n = 0; n < burst; n++) frames.Add(pending.Probe);
            pending.Remaining -= burst;
            if (pending.Remaining == 0)
            {
                _pendingResponses.RemoveAt(i);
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
