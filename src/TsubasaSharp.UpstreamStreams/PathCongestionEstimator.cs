namespace TsubasaSharp.UpstreamStreams;

/// <summary>The current control phase of one sending path.</summary>
public enum CongestionControlPhase
{
    /// <summary>Exponential delivery-rate probing with a high pacing gain.</summary>
    Startup,
    /// <summary>Bandwidth probing around a learned rate, draining and cruising in rounds.</summary>
    ProbeBandwidth,
    /// <summary>Backoff after a burst loss or retransmission timeout.</summary>
    Recovery,
}

/// <summary>How a report's losses were classified.</summary>
public enum PathLossKind
{
    None,
    Random,
    Burst,
}

/// <summary>Configuration and tuning constants for <see cref="PathCongestionEstimator"/>.</summary>
public sealed class PathEstimatorOptions
{
    public int MaxDatagramBytes { get; init; } = StreamProtocol.DefaultMaxPacketSize;
    public long InitialWindowBytes { get; init; } = 16L * StreamProtocol.DefaultMaxPacketSize;
    public int MinimumWindowPackets { get; init; } = 2;
    public long MaximumWindowBytes { get; init; } = 64L << 20;

    public double StartupPacingGain { get; init; } = 2.0;
    public double ProbePacingGain { get; init; } = 1.25;
    public double DrainPacingGain { get; init; } = 0.75;
    public double RecoveryPacingGain { get; init; } = 0.6;
    public double CongestionWindowGain { get; init; } = 2.0;
    public double RecoveryWindowGain { get; init; } = 1.0;

    public double BandwidthGrowthThreshold { get; init; } = 1.25;
    public int RoundsToExitStartup { get; init; } = 3;
    public int ProbeCycleRounds { get; init; } = 8;
    public int BandwidthFilterRounds { get; init; } = 10;

    public int BurstLossPackets { get; init; } = 3;
    public double BurstLossFraction { get; init; } = 0.25;
    public double MaxRandomLossWindowReduction { get; init; } = 0.10;
    public double RandomLossPacingFloor { get; init; } = 0.97;

    public long MinRttWindowMilliseconds { get; init; } = 10_000;
    public long RecentRttWindowMilliseconds { get; init; } = 3_000;
    public long RestartIdleMilliseconds { get; init; } = 200;
    public int RestartBurstPackets { get; init; } = 10;
    public int AppLimitedReportsBeforeReprobe { get; init; } = 3;
    public long RecoveryHoldMilliseconds { get; init; } = 50;
    public int SentRecordCapacity { get; init; } = 16384;

    internal void Validate()
    {
        if (MaxDatagramBytes < 1) throw new ArgumentOutOfRangeException(nameof(MaxDatagramBytes), "a datagram must be positive");
        if (InitialWindowBytes < 1) throw new ArgumentOutOfRangeException(nameof(InitialWindowBytes), "the initial window must be positive");
        if (MinimumWindowPackets < 1) throw new ArgumentOutOfRangeException(nameof(MinimumWindowPackets), "at least one packet must fit");
        if (MaximumWindowBytes < 1) throw new ArgumentOutOfRangeException(nameof(MaximumWindowBytes), "the maximum window must be positive");
        if (StartupPacingGain <= 0 || ProbePacingGain <= 0 || DrainPacingGain <= 0 || RecoveryPacingGain <= 0)
            throw new ArgumentOutOfRangeException(nameof(StartupPacingGain), "pacing gains must be positive");
        if (CongestionWindowGain <= 0 || RecoveryWindowGain <= 0)
            throw new ArgumentOutOfRangeException(nameof(CongestionWindowGain), "window gains must be positive");
        if (BandwidthGrowthThreshold <= 1.0) throw new ArgumentOutOfRangeException(nameof(BandwidthGrowthThreshold), "the growth threshold must exceed one");
        if (RoundsToExitStartup < 1) throw new ArgumentOutOfRangeException(nameof(RoundsToExitStartup), "at least one plateau round is needed");
        if (ProbeCycleRounds < 2) throw new ArgumentOutOfRangeException(nameof(ProbeCycleRounds), "the probe cycle needs at least two rounds");
        if (BandwidthFilterRounds < 1) throw new ArgumentOutOfRangeException(nameof(BandwidthFilterRounds), "the bandwidth filter must cover a round");
        if (BurstLossPackets < 2) throw new ArgumentOutOfRangeException(nameof(BurstLossPackets), "a burst needs at least two packets");
        if (BurstLossFraction <= 0 || BurstLossFraction > 1) throw new ArgumentOutOfRangeException(nameof(BurstLossFraction), "the burst fraction must be in (0, 1]");
        if (MaxRandomLossWindowReduction < 0 || MaxRandomLossWindowReduction >= 1) throw new ArgumentOutOfRangeException(nameof(MaxRandomLossWindowReduction));
        if (RandomLossPacingFloor <= 0 || RandomLossPacingFloor > 1) throw new ArgumentOutOfRangeException(nameof(RandomLossPacingFloor));
        if (MinRttWindowMilliseconds < 1 || RecentRttWindowMilliseconds < 1) throw new ArgumentOutOfRangeException(nameof(MinRttWindowMilliseconds));
        if (RestartIdleMilliseconds < 1) throw new ArgumentOutOfRangeException(nameof(RestartIdleMilliseconds));
        if (RestartBurstPackets < 1) throw new ArgumentOutOfRangeException(nameof(RestartBurstPackets));
        if (AppLimitedReportsBeforeReprobe < 1) throw new ArgumentOutOfRangeException(nameof(AppLimitedReportsBeforeReprobe));
        if (RecoveryHoldMilliseconds < 0) throw new ArgumentOutOfRangeException(nameof(RecoveryHoldMilliseconds));
        if (SentRecordCapacity < 1) throw new ArgumentOutOfRangeException(nameof(SentRecordCapacity));
    }
}

/// <summary>One report's newly settled outcome, expressed in packets and path bytes.</summary>
public readonly record struct PathAckObservation
{
    public ulong LargestReceivedPacketNumber { get; init; }
    public ulong NewestAckedPacketNumber { get; init; }
    public int NewlyAckedPackets { get; init; }
    public long NewlyAckedBytes { get; init; }
    public int LostPackets { get; init; }
    public long LostBytes { get; init; }
    public bool AppLimited { get; init; }
    /// <summary>Optional per-packet outcomes of this report; lengths are on-wire bytes.</summary>
    public IReadOnlyList<PathPacketOutcome>? PacketOutcomes { get; init; }
    /// <summary>Packets sent at or before this time could have belonged to the preceding report.</summary>
    public long ToldAtMilliseconds { get; init; }
}

/// <summary>What the estimator decided after taking one <see cref="PathAckObservation"/>.</summary>
public readonly record struct PathAckResult
{
    public CongestionControlPhase Phase { get; init; }
    public PathLossKind LossKind { get; init; }
    public bool EnteredRecovery { get; init; }
    public bool StartedReprobe { get; init; }
    public double RoundTripSampleMilliseconds { get; init; }
    public double DeliveryRateBytesPerSecond { get; init; }
    public long CongestionWindowBytes { get; init; }
    public double PacingGain { get; init; }
    public long RestartBurstBytes { get; init; }
    /// <summary>A newly detected vanished length in bytes, or zero.</summary>
    public int VanishedLengthBytes { get; init; }
}

/// <summary>
/// A transport-independent per-path congestion and delivery-rate estimator. Senders inject
/// packet sends and cumulative-outcome reports with their own monotonic clock; the estimator
/// keeps RTT minima and recent maxima, a round-filtered delivery-rate maximum (BtlBw), a
/// BDP-derived congestion window, and pacing/Startup/Probe/Recovery policy. Isolated random
/// loss trims the window gently, while a burst loss or timeout enters Recovery and halves the
/// window once per spell. App-limited periods pause Startup's plateau test, and a resumed or
/// restarting sender reprobes with the Startup pacing gain. The class is not thread-safe;
/// StreamConnection calls it under its gate.
/// </summary>
public sealed class PathCongestionEstimator
{
    private const long RttBucketMilliseconds = 100;

    private readonly record struct SentPacketInfo(long SentAtMilliseconds, long Bytes, long DeliveredBytesAtSend);
    private readonly record struct RttBucket(long StartMilliseconds, double Min, double Max);
    private readonly record struct BandwidthEntry(long Round, double RateBytesPerSecond);

    private readonly PathEstimatorOptions _options;
    private readonly long _minimumWindowBytes;
    private readonly Dictionary<ulong, SentPacketInfo> _sent = new();
    private readonly Queue<ulong> _sentOrder = new();
    private readonly List<RttBucket> _rttBuckets = new();
    private readonly List<BandwidthEntry> _bandwidth = new();
    private readonly PathLengthVanishDetector _lengthVanish = new();

    private long _cwnd;
    private bool _hasRtt;
    private double _srttMilliseconds;
    private double _rttvarMilliseconds;
    private double _latestRttMilliseconds;
    private long _deliveredBytes;
    private bool _hasRateAnchor;
    private long _rateAnchorMilliseconds;
    private ulong _largestHeard;
    private ulong _highestSent;
    private long _round;
    private ulong _roundMark;
    private double _fullBandwidth;
    private int _startupPlateauRounds;
    private int _cycleIndex;
    private int _elevatedRttRounds;
    private double _randomLossScale = 1.0;
    private int _randomLossEvents;
    private int _lossSpellCount;
    private bool _lossSpellActive;
    private double _smoothedLossRate;
    private long _lastLossMilliseconds = long.MinValue / 4;
    private int _cleanReportsSinceLoss = 100;
    private bool _previousReportHadLoss;
    private long _recoveryUntilMilliseconds;
    private bool _isAppLimited;
    private int _appLimitedReportsInRow;
    private long _lastActivityMilliseconds;
    private bool _hasActivity;
    private long _restartCount;
    private long _lastNowMilliseconds;
    private int _bandwidthSampleCount;
    private CongestionControlPhase _phase = CongestionControlPhase.Startup;
    private PathLossKind _lastLoss = PathLossKind.None;

    public PathCongestionEstimator(PathEstimatorOptions? options = null)
    {
        _options = options ?? new PathEstimatorOptions();
        _options.Validate();
        _minimumWindowBytes = Math.Max((long)_options.MinimumWindowPackets * _options.MaxDatagramBytes, 1L);
        _cwnd = Math.Clamp(_options.InitialWindowBytes, _minimumWindowBytes, _options.MaximumWindowBytes);
    }

    public long CongestionWindow => _cwnd;
    public long MinimumCongestionWindow => _minimumWindowBytes;
    public CongestionControlPhase Phase => _phase;
    public PathLossKind LastLossKind => _lastLoss;
    public bool HasRoundTripSample => _hasRtt;
    public double SmoothedRoundTripMilliseconds => _hasRtt ? _srttMilliseconds : 0;
    public double RoundTripVarianceMilliseconds => _hasRtt ? _rttvarMilliseconds : 0;
    public double LatestRoundTripMilliseconds => _hasRtt ? _latestRttMilliseconds : 0;
    public bool IsApplicationLimited => _isAppLimited;
    public long Round => _round;
    public int LossSpellCount => _lossSpellCount;
    public int RandomLossEventCount => _randomLossEvents;
    /// <summary>Exponentially smoothed fraction of reported packets that were lost (0..1).</summary>
    public double SmoothedLossFraction => _smoothedLossRate;
    public long RestartCount => _restartCount;
    public int BandwidthSampleCount => _bandwidthSampleCount;
    public int CycleIndex => _cycleIndex;
    /// <summary>Most recent report's vanished-length finding, or zero.</summary>
    public int LatestVanishedLengthBytes => _lengthVanish.LastVanishedLengthBytes;
    public int VanishedLengthEventCount => _lengthVanish.EventCount;

    /// <summary>Minimum RTT observed in the rolling min window.</summary>
    public double MinRoundTripMilliseconds
    {
        get
        {
            if (!_hasRtt) return 0;
            double windowStart = _lastNowMilliseconds - _options.MinRttWindowMilliseconds;
            double min = double.PositiveInfinity;
            for (int i = 0; i < _rttBuckets.Count; i++)
            {
                RttBucket bucket = _rttBuckets[i];
                if (bucket.StartMilliseconds + RttBucketMilliseconds <= windowStart) continue;
                if (bucket.Min < min) min = bucket.Min;
            }
            return double.IsPositiveInfinity(min) ? _srttMilliseconds : min;
        }
    }

    /// <summary>Largest RTT observed in the short recent window (a queue-delay signal).</summary>
    public double MaxRecentRoundTripMilliseconds
    {
        get
        {
            if (!_hasRtt) return 0;
            double windowStart = _lastNowMilliseconds - _options.RecentRttWindowMilliseconds;
            double max = 0;
            for (int i = 0; i < _rttBuckets.Count; i++)
            {
                RttBucket bucket = _rttBuckets[i];
                if (bucket.StartMilliseconds + RttBucketMilliseconds <= windowStart) continue;
                if (bucket.Max > max) max = bucket.Max;
            }
            return max;
        }
    }

    /// <summary>Maximum delivery rate over the last few RTT rounds, or zero before a sample.</summary>
    public double EstimatedBandwidthBytesPerSecond
    {
        get
        {
            double best = 0;
            for (int i = 0; i < _bandwidth.Count; i++)
                if (_bandwidth[i].RateBytesPerSecond > best) best = _bandwidth[i].RateBytesPerSecond;
            return best;
        }
    }

    public double BdpBytes
    {
        get
        {
            double bandwidth = EstimatedBandwidthBytesPerSecond;
            if (bandwidth <= 0) return 0;
            double rtt = MinRoundTripMilliseconds;
            if (rtt <= 0) rtt = _hasRtt ? _srttMilliseconds : 0;
            return bandwidth * rtt / 1000.0;
        }
    }

    public double PacingGain
    {
        get
        {
            double gain;
            switch (_phase)
            {
                case CongestionControlPhase.Recovery:
                    gain = _options.RecoveryPacingGain;
                    break;
                case CongestionControlPhase.Startup:
                    gain = _options.StartupPacingGain;
                    break;
                default:
                    gain = _cycleIndex == 0 ? _options.ProbePacingGain
                        : _cycleIndex == 1 ? _options.DrainPacingGain
                        : 1.0;
                    break;
            }
            if (_phase != CongestionControlPhase.Recovery) gain *= _randomLossScale;
            if (_isAppLimited && _phase == CongestionControlPhase.ProbeBandwidth) gain = Math.Min(gain, 1.0);
            return gain;
        }
    }

    /// <summary>Current pacing rate: BtlBw times pacing gain, or cwnd/SRTT before a rate sample exists.</summary>
    public double PacingRateBytesPerSecond
    {
        get
        {
            double gain = PacingGain;
            double bandwidth = EstimatedBandwidthBytesPerSecond;
            if (bandwidth > 0) return Math.Max(1.0, bandwidth * gain);
            if (_hasRtt && _srttMilliseconds >= 1.0)
                return Math.Max(1.0, _cwnd * 1000.0 / _srttMilliseconds * gain);
            return 0;
        }
    }

    private long RecoveryHoldWindowMilliseconds
    {
        get
        {
            double rtt = MinRoundTripMilliseconds;
            if (rtt <= 0 && _hasRtt) rtt = _srttMilliseconds;
            return Math.Max(_options.RecoveryHoldMilliseconds, (long)Math.Ceiling(Math.Max(rtt, 1.0)));
        }
    }

    /// <summary>Records one sent packet. Call once for each newly transmitted (not retransmitted) packet.</summary>
    public void OnSend(long nowMilliseconds, ulong packetNumber, long bytes)
    {
        if (bytes <= 0) return;
        _lastNowMilliseconds = Math.Max(_lastNowMilliseconds, nowMilliseconds);
        _lastActivityMilliseconds = nowMilliseconds;
        _hasActivity = true;
        if (packetNumber > _highestSent) _highestSent = packetNumber;
        if (!_sent.ContainsKey(packetNumber))
        {
            if (_sent.Count >= _options.SentRecordCapacity) EvictOldestSent();
            _sent.Add(packetNumber, new SentPacketInfo(nowMilliseconds, bytes, _deliveredBytes));
            _sentOrder.Enqueue(packetNumber);
        }
    }

    /// <summary>
    /// Refreshes the send timestamp and delivery-rate anchor of a retransmitted packet number.
    /// This keeps a later RTT sample from charging the original send time for a replacement
    /// transmission and makes the retransmission count as path activity for restart-idle timing.
    /// </summary>
    public void OnRetransmit(long nowMilliseconds, ulong packetNumber, long bytes)
    {
        if (bytes <= 0) return;
        if (!_sent.ContainsKey(packetNumber))
        {
            OnSend(nowMilliseconds, packetNumber, bytes);
            return;
        }
        _lastNowMilliseconds = Math.Max(_lastNowMilliseconds, nowMilliseconds);
        _lastActivityMilliseconds = nowMilliseconds;
        _hasActivity = true;
        _sent[packetNumber] = new SentPacketInfo(nowMilliseconds, bytes, _deliveredBytes);
    }

    private void EvictOldestSent()
    {
        while (_sentOrder.Count > 0)
        {
            ulong oldest = _sentOrder.Dequeue();
            if (_sent.Remove(oldest)) return;
        }
    }

    /// <summary>Takes one cumulative-outcome report and returns the resulting control decision.</summary>
    public PathAckResult OnAck(long nowMilliseconds, in PathAckObservation observation)
    {
        _lastNowMilliseconds = Math.Max(_lastNowMilliseconds, nowMilliseconds);
        _lastActivityMilliseconds = nowMilliseconds;
        _hasActivity = true;
        long cwndAtStart = _cwnd;

        bool newlyHeard = observation.LargestReceivedPacketNumber > _largestHeard;
        if (newlyHeard) _largestHeard = observation.LargestReceivedPacketNumber;

        double rttSample = 0;
        if (newlyHeard && _sent.TryGetValue(observation.LargestReceivedPacketNumber, out SentPacketInfo heard))
        {
            double candidate = nowMilliseconds - heard.SentAtMilliseconds;
            if (candidate >= 1.0)
            {
                AddRoundTripSample(candidate, nowMilliseconds);
                rttSample = candidate;
            }
        }

        int ackedPackets = Math.Max(0, observation.NewlyAckedPackets);
        long ackedBytes = Math.Max(0, observation.NewlyAckedBytes);
        int lostPackets = Math.Max(0, observation.LostPackets);
        long lostBytes = Math.Max(0, observation.LostBytes);
        int observedPackets = ackedPackets + lostPackets;
        if (observedPackets > 0)
        {
            double sampleLoss = lostPackets / (double)observedPackets;
            _smoothedLossRate = _smoothedLossRate * 0.875 + sampleLoss * 0.125;
        }

        int vanishedLength = observation.PacketOutcomes is null
            ? 0
            : _lengthVanish.Observe(observation.PacketOutcomes, observation.ToldAtMilliseconds);

        double deliveryRate = 0;
        if (ackedBytes > 0)
        {
            _deliveredBytes += ackedBytes;
            deliveryRate = ComputeDeliveryRate(nowMilliseconds, observation.NewestAckedPacketNumber, ackedBytes);
            AddBandwidthSample(deliveryRate);
        }

        bool measured = _hasRtt || EstimatedBandwidthBytesPerSecond > 0;
        bool hadLoss = lostPackets > 0 || lostBytes > 0;
        PathLossKind lossKind = PathLossKind.None;
        bool enteredRecovery = false;
        if (hadLoss)
        {
            lossKind = PathLossKind.Random;
            if (measured)
            {
                int total = ackedPackets + lostPackets;
                double fraction = total > 0 ? lostPackets / (double)total : 0.0;
                long hold = RecoveryHoldWindowMilliseconds;
                bool withinSpell = _lossSpellActive && nowMilliseconds - _lastLossMilliseconds <= hold;
                bool structural = lostPackets >= _options.BurstLossPackets
                    || (lostPackets >= 2 && fraction >= _options.BurstLossFraction)
                    || (_previousReportHadLoss && lostPackets >= 2 && nowMilliseconds - _lastLossMilliseconds <= hold);
                if (withinSpell)
                {
                    lossKind = PathLossKind.Burst;
                    _recoveryUntilMilliseconds = Math.Max(_recoveryUntilMilliseconds, nowMilliseconds + hold);
                }
                else if (structural)
                {
                    lossKind = PathLossKind.Burst;
                    enteredRecovery = true;
                    _lossSpellCount++;
                    _lossSpellActive = true;
                    _phase = CongestionControlPhase.Recovery;
                    _recoveryUntilMilliseconds = nowMilliseconds + hold;
                    _cwnd = Math.Max(_minimumWindowBytes, cwndAtStart / 2);
                    _startupPlateauRounds = 0;
                    _cycleIndex = 0;
                }
                else
                {
                    _randomLossEvents++;
                    double reduction = Math.Min(_options.MaxRandomLossWindowReduction, 0.25 * fraction);
                    _cwnd = Math.Max(_minimumWindowBytes, (long)Math.Round(cwndAtStart * (1.0 - reduction)));
                    _randomLossScale = Math.Max(_options.RandomLossPacingFloor,
                        _randomLossScale * (1.0 - Math.Min(0.05, 0.25 * fraction)));
                }
                _lastLossMilliseconds = nowMilliseconds;
                _cleanReportsSinceLoss = 0;
                _previousReportHadLoss = true;
            }
            else
            {
                _lastLossMilliseconds = nowMilliseconds;
                _cleanReportsSinceLoss = 0;
                _previousReportHadLoss = true;
            }
        }
        else
        {
            _cleanReportsSinceLoss++;
            _previousReportHadLoss = false;
        }
        _lastLoss = lossKind;

        if (_phase == CongestionControlPhase.Recovery
            && lossKind != PathLossKind.Burst
            && nowMilliseconds >= _recoveryUntilMilliseconds
            && _cleanReportsSinceLoss >= 1)
        {
            _lossSpellActive = false;
            _phase = CongestionControlPhase.ProbeBandwidth;
            _cycleIndex = 0;
        }

        bool startedReprobe = false;
        if (observation.AppLimited)
        {
            _isAppLimited = true;
            _appLimitedReportsInRow++;
        }
        else
        {
            if (_isAppLimited
                && _appLimitedReportsInRow >= _options.AppLimitedReportsBeforeReprobe
                && _phase != CongestionControlPhase.Recovery
                && !hadLoss)
            {
                _phase = CongestionControlPhase.Startup;
                _startupPlateauRounds = 0;
                _cycleIndex = 0;
                _fullBandwidth = EstimatedBandwidthBytesPerSecond;
                _elevatedRttRounds = 0;
                startedReprobe = true;
            }
            _isAppLimited = false;
            _appLimitedReportsInRow = 0;
        }

        if (observation.NewestAckedPacketNumber > _roundMark)
        {
            _roundMark = Math.Max(observation.NewestAckedPacketNumber, _highestSent);
            _round++;
            OnRoundBoundary(nowMilliseconds, observation.AppLimited);
        }

        if (!measured)
        {
            if (lostPackets > 0) _cwnd = Math.Max(_minimumWindowBytes, cwndAtStart / 2);
            else if (ackedPackets > 0) _cwnd = Math.Min(_options.MaximumWindowBytes, cwndAtStart + _options.MaxDatagramBytes);
            _cwnd = Math.Clamp(_cwnd, _minimumWindowBytes, _options.MaximumWindowBytes);
        }
        else if (_phase == CongestionControlPhase.Startup)
        {
            if (ackedBytes > 0) _cwnd = Math.Min(_options.MaximumWindowBytes, _cwnd + ackedBytes);
            _cwnd = Math.Clamp(_cwnd, _minimumWindowBytes, _options.MaximumWindowBytes);
        }
        else
        {
            double bdp = BdpBytes;
            if (bdp > 0)
            {
                double gain = _phase == CongestionControlPhase.Recovery
                    ? _options.RecoveryWindowGain
                    : _options.CongestionWindowGain;
                double scale = _phase == CongestionControlPhase.Recovery ? 1.0 : _randomLossScale;
                long target = (long)Math.Max(_minimumWindowBytes, Math.Min(_options.MaximumWindowBytes, bdp * gain * scale));
                if (_phase == CongestionControlPhase.Recovery)
                {
                    if (_cwnd > target) _cwnd = target;
                }
                else if (_cwnd < target)
                {
                    _cwnd = Math.Min(target, _cwnd + Math.Max(ackedBytes, (long)_options.MaxDatagramBytes));
                }
                else if (_cwnd > target)
                {
                    _cwnd = target;
                }
            }
            else if (_phase == CongestionControlPhase.ProbeBandwidth && ackedPackets > 0)
            {
                _cwnd = Math.Min(_options.MaximumWindowBytes, _cwnd + _options.MaxDatagramBytes);
            }
            _cwnd = Math.Clamp(_cwnd, _minimumWindowBytes, _options.MaximumWindowBytes);
        }

        return new PathAckResult
        {
            Phase = _phase,
            LossKind = lossKind,
            EnteredRecovery = enteredRecovery,
            StartedReprobe = startedReprobe,
            RoundTripSampleMilliseconds = rttSample,
            DeliveryRateBytesPerSecond = deliveryRate,
            CongestionWindowBytes = _cwnd,
            PacingGain = PacingGain,
            RestartBurstBytes = 0,
            VanishedLengthBytes = vanishedLength,
        };
    }

    private void OnRoundBoundary(long nowMilliseconds, bool appLimited)
    {
        PruneBandwidthSamples();
        if (_phase == CongestionControlPhase.Startup)
        {
            if (!appLimited && !_isAppLimited)
            {
                double bandwidth = EstimatedBandwidthBytesPerSecond;
                if (bandwidth > 0)
                {
                    if (_fullBandwidth <= 0 || bandwidth >= _fullBandwidth * _options.BandwidthGrowthThreshold)
                    {
                        _startupPlateauRounds = 0;
                        if (bandwidth > _fullBandwidth) _fullBandwidth = bandwidth;
                    }
                    else
                    {
                        _startupPlateauRounds++;
                    }
                }
                double minRtt = MinRoundTripMilliseconds;
                bool queueElevated = _hasRtt && minRtt > 0
                    && MaxRecentRoundTripMilliseconds > minRtt * 1.25
                    && MaxRecentRoundTripMilliseconds - minRtt > 2.0;
                _elevatedRttRounds = queueElevated ? _elevatedRttRounds + 1 : 0;
                if (_startupPlateauRounds >= _options.RoundsToExitStartup || _elevatedRttRounds >= 2)
                {
                    _phase = CongestionControlPhase.ProbeBandwidth;
                    _cycleIndex = 0;
                    _elevatedRttRounds = 0;
                }
            }
        }
        else if (_phase == CongestionControlPhase.ProbeBandwidth)
        {
            _cycleIndex = (_cycleIndex + 1) % _options.ProbeCycleRounds;
        }
        _randomLossScale = Math.Min(1.0, _randomLossScale + 0.01);
    }

    private double ComputeDeliveryRate(long nowMilliseconds, ulong newestAckedPacketNumber, long ackedBytes)
    {
        double rate = 0;
        if (newestAckedPacketNumber != 0 && _sent.TryGetValue(newestAckedPacketNumber, out SentPacketInfo info))
        {
            long elapsed = nowMilliseconds - info.SentAtMilliseconds;
            long delivered = _deliveredBytes - info.DeliveredBytesAtSend;
            if (elapsed >= 1 && delivered > 0) rate = delivered * 1000.0 / elapsed;
        }
        if (rate <= 0 && _hasRateAnchor && nowMilliseconds - _rateAnchorMilliseconds >= 1)
            rate = ackedBytes * 1000.0 / (nowMilliseconds - _rateAnchorMilliseconds);
        if (nowMilliseconds > _rateAnchorMilliseconds || !_hasRateAnchor)
        {
            _rateAnchorMilliseconds = nowMilliseconds;
            _hasRateAnchor = true;
        }
        return rate;
    }

    private void AddBandwidthSample(double rate)
    {
        if (rate <= 0 || double.IsNaN(rate) || double.IsInfinity(rate)) return;
        _bandwidthSampleCount++;
        int last = _bandwidth.Count - 1;
        if (last >= 0 && _bandwidth[last].Round == _round)
        {
            if (rate > _bandwidth[last].RateBytesPerSecond)
                _bandwidth[last] = new BandwidthEntry(_round, rate);
        }
        else
        {
            _bandwidth.Add(new BandwidthEntry(_round, rate));
        }
        PruneBandwidthSamples();
    }

    private void PruneBandwidthSamples()
    {
        int remove = 0;
        while (remove < _bandwidth.Count && _bandwidth[remove].Round + _options.BandwidthFilterRounds <= _round) remove++;
        if (remove > 0) _bandwidth.RemoveRange(0, remove);
    }

    private void AddRoundTripSample(double rttMilliseconds, long nowMilliseconds)
    {
        if (!_hasRtt)
        {
            _hasRtt = true;
            _srttMilliseconds = rttMilliseconds;
            _rttvarMilliseconds = rttMilliseconds / 2.0;
            _latestRttMilliseconds = rttMilliseconds;
        }
        else
        {
            _rttvarMilliseconds = 0.75 * _rttvarMilliseconds + 0.25 * Math.Abs(_srttMilliseconds - rttMilliseconds);
            _srttMilliseconds = 0.875 * _srttMilliseconds + 0.125 * rttMilliseconds;
            _latestRttMilliseconds = rttMilliseconds;
        }
        long start = nowMilliseconds / RttBucketMilliseconds * RttBucketMilliseconds;
        int last = _rttBuckets.Count - 1;
        if (last >= 0 && _rttBuckets[last].StartMilliseconds == start)
        {
            RttBucket bucket = _rttBuckets[last];
            _rttBuckets[last] = new RttBucket(start, Math.Min(bucket.Min, rttMilliseconds), Math.Max(bucket.Max, rttMilliseconds));
        }
        else
        {
            _rttBuckets.Add(new RttBucket(start, rttMilliseconds, rttMilliseconds));
        }
        long keep = Math.Max(_options.MinRttWindowMilliseconds, _options.RecentRttWindowMilliseconds);
        while (_rttBuckets.Count > 1 && _rttBuckets[0].StartMilliseconds + RttBucketMilliseconds <= nowMilliseconds - keep)
            _rttBuckets.RemoveAt(0);
    }

    /// <summary>
    /// Called by the sender periodically (for example on ticks) to turn a retransmission timeout
    /// into one Recovery backoff. Repeated timeouts during the same hold continue that spell.
    /// </summary>
    public void OnRetransmitTimeout(long nowMilliseconds)
    {
        _lastNowMilliseconds = Math.Max(_lastNowMilliseconds, nowMilliseconds);
        bool continuation = _lossSpellActive && nowMilliseconds - _lastLossMilliseconds <= RecoveryHoldWindowMilliseconds;
        if (!continuation)
        {
            _cwnd = Math.Max(_minimumWindowBytes, _cwnd / 2);
            _lossSpellCount++;
        }
        _lossSpellActive = true;
        _phase = CongestionControlPhase.Recovery;
        _recoveryUntilMilliseconds = Math.Max(_recoveryUntilMilliseconds, nowMilliseconds + RecoveryHoldWindowMilliseconds);
        _lastLossMilliseconds = nowMilliseconds;
        _cleanReportsSinceLoss = 0;
        _previousReportHadLoss = true;
        _lastLoss = PathLossKind.Burst;
        _cycleIndex = 0;
        _startupPlateauRounds = 0;
    }

    /// <summary>
    /// Offers the sender a restart opportunity after an idle gap. Returns the number of bytes of
    /// burst credit to grant the shaper (at most the current window and RestartBurstPackets
    /// datagrams), or zero when the path was not idle. Returning credit re-enters Startup.
    /// </summary>
    public long TryRestart(long nowMilliseconds)
    {
        // Without a round-trip sample there is no measured idle path to resume: the
        // outstanding work may simply still be in its initial flight, so do not
        // manufacture restart credit for it.
        if (!_hasActivity || !_hasRtt) return 0;
        long idle = nowMilliseconds - _lastActivityMilliseconds;
        double minRtt = MinRoundTripMilliseconds;
        long threshold = Math.Max(_options.RestartIdleMilliseconds, (long)Math.Ceiling(Math.Max(minRtt * 2.0, 0)));
        if (idle < threshold) return 0;
        if (_phase == CongestionControlPhase.Recovery) return 0;
        _lastActivityMilliseconds = nowMilliseconds;
        _lastNowMilliseconds = Math.Max(_lastNowMilliseconds, nowMilliseconds);
        _phase = CongestionControlPhase.Startup;
        _startupPlateauRounds = 0;
        _cycleIndex = 0;
        _elevatedRttRounds = 0;
        _fullBandwidth = EstimatedBandwidthBytesPerSecond;
        _restartCount++;
        long burst = Math.Min(_cwnd, (long)_options.RestartBurstPackets * _options.MaxDatagramBytes);
        return Math.Max(0, burst);
    }
}
