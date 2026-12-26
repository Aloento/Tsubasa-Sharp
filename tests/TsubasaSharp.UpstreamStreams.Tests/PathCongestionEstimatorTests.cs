using Xunit;

namespace TsubasaSharp.UpstreamStreams.Tests;

public sealed class PathCongestionEstimatorTests
{
    private const int Mss = 1200;
    private const int WirePacketBytes = Mss + 28;

    private static PathCongestionEstimator NewEstimator(long initialWindow = 16L * Mss, long maximumWindow = 64L << 20) =>
        new(new PathEstimatorOptions
        {
            MaxDatagramBytes = Mss,
            InitialWindowBytes = initialWindow,
            MinimumWindowPackets = 2,
            MaximumWindowBytes = maximumWindow,
            MinRttWindowMilliseconds = 60_000,
        });

    private readonly record struct SimPacket(ulong PacketNumber, long SentAtMilliseconds, int Bytes);

    private sealed class SimFlow
    {
        public SimFlow(PathCongestionEstimator estimator, string name, int startTick = 0)
        {
            Estimator = estimator;
            Name = name;
            StartTick = startTick;
        }

        public PathCongestionEstimator Estimator { get; }
        public string Name { get; }
        public int StartTick { get; }
        public Queue<SimPacket> InFlight { get; } = new();
        public long InFlightBytes { get; set; }
        public ulong NextPacketNumber { get; set; } = 1;
        public ulong LastLargestReceived { get; set; }
        public ulong NewestAckedThisTick { get; set; }
        public int AckedThisTick { get; set; }
        public long AckedBytesThisTick { get; set; }
        public int LostThisTick { get; set; }
        public long LostBytesThisTick { get; set; }
        public double PacingCredit { get; set; }
        public long SentBytes { get; set; }
        public long DeliveredBytes { get; set; }
        public long DroppedBytes { get; set; }
        public int Reports { get; set; }
        public bool Bulk { get; set; } = true;

        public bool HasEligible(long nowMilliseconds, long rttMilliseconds)
        {
            if (InFlight.Count == 0) return false;
            return InFlight.Peek().SentAtMilliseconds + rttMilliseconds <= nowMilliseconds;
        }
    }

    /// <summary>
    /// A deterministic shared-link simulator: packets become eligible after a fixed propagation
    /// delay, the link serves up to a byte budget per tick round-robin across flows, optional
    /// drops consume capacity, and each flow reports its per-tick settlements back to its estimator.
    /// </summary>
    private sealed class SimulatedLink
    {
        private readonly double _capacityBytesPerSecond;
        private readonly long _rttMilliseconds;
        private readonly long _tickMilliseconds;
        private readonly List<SimFlow> _flows;
        private readonly Func<SimFlow, ulong, int, bool>? _drop;
        private int _roundRobin;
        private long _nowMilliseconds;
        private int _tick;

        public SimulatedLink(double capacityBytesPerSecond, long rttMilliseconds, long tickMilliseconds,
            IEnumerable<SimFlow> flows, Func<SimFlow, ulong, int, bool>? drop = null)
        {
            _capacityBytesPerSecond = capacityBytesPerSecond;
            _rttMilliseconds = rttMilliseconds;
            _tickMilliseconds = tickMilliseconds;
            _flows = new List<SimFlow>(flows);
            _drop = drop;
        }

        public long NowMilliseconds => _nowMilliseconds;
        public int Tick => _tick;

        public void Run(int ticks)
        {
            for (int i = 0; i < ticks; i++) Step();
        }

        private void Step()
        {
            long now = _nowMilliseconds;
            foreach (SimFlow flow in _flows)
            {
                flow.AckedThisTick = 0;
                flow.AckedBytesThisTick = 0;
                flow.LostThisTick = 0;
                flow.LostBytesThisTick = 0;
                flow.NewestAckedThisTick = 0;
            }

            double budget = _capacityBytesPerSecond * _tickMilliseconds / 1000.0;
            bool progress = true;
            while (progress && budget >= WirePacketBytes)
            {
                progress = false;
                int count = _flows.Count;
                for (int step = 0; step < count && budget >= WirePacketBytes; step++)
                {
                    int index = _roundRobin;
                    _roundRobin = (_roundRobin + 1) % count;
                    SimFlow flow = _flows[index];
                    if (!flow.HasEligible(now, _rttMilliseconds)) continue;
                    SimPacket packet = flow.InFlight.Dequeue();
                    flow.InFlightBytes -= packet.Bytes;
                    budget -= packet.Bytes;
                    progress = true;
                    bool dropped = _drop is not null && _drop(flow, packet.PacketNumber, _tick);
                    if (dropped)
                    {
                        flow.LostThisTick++;
                        flow.LostBytesThisTick += packet.Bytes;
                        flow.DroppedBytes += packet.Bytes;
                    }
                    else
                    {
                        flow.AckedThisTick++;
                        flow.AckedBytesThisTick += packet.Bytes;
                        flow.NewestAckedThisTick = packet.PacketNumber;
                        flow.LastLargestReceived = packet.PacketNumber;
                        flow.DeliveredBytes += packet.Bytes;
                    }
                }
            }

            foreach (SimFlow flow in _flows)
            {
                if (flow.AckedThisTick == 0 && flow.LostThisTick == 0) continue;
                flow.Reports++;
                flow.Estimator.OnAck(now, new PathAckObservation
                {
                    LargestReceivedPacketNumber = flow.LastLargestReceived,
                    NewestAckedPacketNumber = flow.NewestAckedThisTick,
                    NewlyAckedPackets = flow.AckedThisTick,
                    NewlyAckedBytes = flow.AckedBytesThisTick,
                    LostPackets = flow.LostThisTick,
                    LostBytes = flow.LostBytesThisTick,
                    AppLimited = false,
                });
            }

            foreach (SimFlow flow in _flows)
            {
                if (_tick < flow.StartTick) continue;
                long cwnd = flow.Estimator.CongestionWindow;
                double rate = flow.Estimator.PacingRateBytesPerSecond;
                if (rate <= 0)
                {
                    flow.PacingCredit = Math.Max(flow.PacingCredit, cwnd);
                }
                else
                {
                    double tickBudget = rate * _tickMilliseconds / 1000.0;
                    double cap = tickBudget + Math.Max(4.0 * WirePacketBytes, rate * 0.002);
                    flow.PacingCredit = Math.Min(cap, flow.PacingCredit + tickBudget);
                }

                while (flow.Bulk
                       && flow.InFlightBytes + WirePacketBytes <= cwnd
                       && flow.PacingCredit >= WirePacketBytes)
                {
                    ulong pn = flow.NextPacketNumber++;
                    flow.Estimator.OnSend(now, pn, WirePacketBytes);
                    flow.InFlight.Enqueue(new SimPacket(pn, now, WirePacketBytes));
                    flow.InFlightBytes += WirePacketBytes;
                    flow.PacingCredit -= WirePacketBytes;
                    flow.SentBytes += WirePacketBytes;
                }
            }

            _nowMilliseconds += _tickMilliseconds;
            _tick++;
        }
    }

    [Fact]
    public void HighRttNoLoss_GrowsToBdp_ThenProbesWithPacingGains()
    {
        const double capacity = 2_000_000.0;
        const long rtt = 200;
        PathCongestionEstimator estimator = NewEstimator();
        SimFlow flow = new(estimator, "bulk");
        SimulatedLink link = new(capacity, rtt, 20, new[] { flow });
        link.Run(600);

        Assert.Equal(0, estimator.LossSpellCount);
        Assert.Equal(0, estimator.RandomLossEventCount);
        Assert.True(estimator.EstimatedBandwidthBytesPerSecond > capacity * 0.85,
            $"bandwidth {estimator.EstimatedBandwidthBytesPerSecond} did not approach {capacity}");
        Assert.True(estimator.CongestionWindow > 16L * Mss * 5,
            $"cwnd {estimator.CongestionWindow} did not grow past the initial window");
        Assert.True(estimator.CongestionWindow <= estimator.BdpBytes * 2.5 + WirePacketBytes,
            $"cwnd {estimator.CongestionWindow} is not bounded by BDP {estimator.BdpBytes}");
        Assert.Equal(CongestionControlPhase.ProbeBandwidth, estimator.Phase);
        Assert.InRange(estimator.MinRoundTripMilliseconds, 199, 220);
        Assert.True(estimator.MaxRecentRoundTripMilliseconds >= estimator.MinRoundTripMilliseconds);
        Assert.True(estimator.SmoothedRoundTripMilliseconds >= rtt);

        bool sawProbeUp = false;
        bool sawDrain = false;
        for (int i = 0; i < 300; i++)
        {
            link.Run(1);
            if (estimator.PacingGain > 1.2) sawProbeUp = true;
            if (estimator.PacingGain < 0.8) sawDrain = true;
        }
        Assert.True(sawProbeUp, "the probe-up pacing gain was never observed");
        Assert.True(sawDrain, "the drain pacing gain was never observed");
    }

    [Fact]
    public void RandomLoss_RetainsWindow_WhileBurstLoss_BacksOffAndRecovers()
    {
        static (PathCongestionEstimator Estimator, SimFlow Flow, SimulatedLink Link) Build(Func<SimFlow, ulong, int, bool> drop)
        {
            PathCongestionEstimator estimator = NewEstimator();
            SimFlow flow = new(estimator, "lossy");
            SimulatedLink link = new(2_000_000, 100, 10, new[] { flow }, drop);
            return (estimator, flow, link);
        }

        // Both patterns drop 1% of packets, so the difference in outcome is the shape of loss.
        bool injectBursts = true;
        var random = Build((flow, pn, tick) => pn % 100 == 0);
        var burst = Build((flow, pn, tick) =>
        {
            if (!injectBursts) return false;
            ulong phase = pn % 800;
            return phase >= 400 && phase < 408;
        });

        random.Link.Run(700);
        burst.Link.Run(700);
        long randomDeliveredMark = random.Flow.DeliveredBytes;
        long burstDeliveredMark = burst.Flow.DeliveredBytes;
        long randomCwndBefore = random.Estimator.CongestionWindow;
        long burstCwndBefore = burst.Estimator.CongestionWindow;
        long randomMinimumCwnd = long.MaxValue;
        long burstMinimumCwnd = long.MaxValue;
        for (int tick = 0; tick < 900; tick++)
        {
            random.Link.Run(1);
            burst.Link.Run(1);
            randomMinimumCwnd = Math.Min(randomMinimumCwnd, random.Estimator.CongestionWindow);
            burstMinimumCwnd = Math.Min(burstMinimumCwnd, burst.Estimator.CongestionWindow);
        }

        long randomRecent = random.Flow.DeliveredBytes - randomDeliveredMark;
        long burstRecent = burst.Flow.DeliveredBytes - burstDeliveredMark;

        Assert.True(random.Estimator.RandomLossEventCount >= 5,
            $"random loss events {random.Estimator.RandomLossEventCount}");
        Assert.Equal(0, random.Estimator.LossSpellCount);
        Assert.True(burst.Estimator.LossSpellCount >= 3,
            $"burst loss spells {burst.Estimator.LossSpellCount}");
        Assert.True(burst.Estimator.RandomLossEventCount < burst.Estimator.LossSpellCount,
            "bursts were not classified as loss spells");
        Assert.True(randomRecent > burstRecent * 1.03,
            $"random throughput {randomRecent} should exceed burst throughput {burstRecent}");
        Assert.True(randomMinimumCwnd > randomCwndBefore * 0.85,
            $"isolated loss collapsed cwnd from {randomCwndBefore} to {randomMinimumCwnd}");
        Assert.True(burstMinimumCwnd < burstCwndBefore * 0.75,
            $"burst loss did not back off cwnd: before {burstCwndBefore}, minimum {burstMinimumCwnd}");
        Assert.True(randomMinimumCwnd > burstMinimumCwnd,
            $"random minimum cwnd {randomMinimumCwnd} vs burst minimum cwnd {burstMinimumCwnd}");

        // Let the last burst recover without new drops; Recovery must not become sticky.
        injectBursts = false;
        burst.Link.Run(200);
        Assert.NotEqual(CongestionControlPhase.Recovery, burst.Estimator.Phase);
        Assert.True(burst.Estimator.CongestionWindow > burstMinimumCwnd);
    }

    [Fact]
    public void CompetingFlows_ShareCapacityFairly_AfterStaggeredStart()
    {
        PathCongestionEstimator first = NewEstimator();
        PathCongestionEstimator second = NewEstimator();
        PathCongestionEstimator late = NewEstimator();
        SimFlow a = new(first, "a");
        SimFlow b = new(second, "b");
        SimFlow c = new(late, "c", startTick: 200);
        SimulatedLink link = new(6_000_000, 100, 10, new[] { a, b, c });
        link.Run(600);

        long aMark = a.DeliveredBytes;
        long bMark = b.DeliveredBytes;
        long cMark = c.DeliveredBytes;
        link.Run(1400);
        long aShare = a.DeliveredBytes - aMark;
        long bShare = b.DeliveredBytes - bMark;
        long cShare = c.DeliveredBytes - cMark;

        Assert.True(aShare > 0 && bShare > 0 && cShare > 0, $"shares {aShare}, {bShare}, {cShare}");
        double most = Math.Max(aShare, Math.Max(bShare, cShare));
        double least = Math.Min(aShare, Math.Min(bShare, cShare));
        Assert.True(most / least < 1.3, $"throughput shares are unfair: {aShare}, {bShare}, {cShare}");

        double cwndMost = Math.Max(first.CongestionWindow, Math.Max(second.CongestionWindow, late.CongestionWindow));
        double cwndLeast = Math.Min(first.CongestionWindow, Math.Min(second.CongestionWindow, late.CongestionWindow));
        Assert.True(cwndMost / cwndLeast < 1.5,
            $"cwnds diverged: {first.CongestionWindow}, {second.CongestionWindow}, {late.CongestionWindow}");
    }

    [Fact]
    public void AppLimitedPeriod_PreservesEstimate_ThenResumesStartup_AndRestartGrantsBurst()
    {
        PathCongestionEstimator estimator = NewEstimator();
        SimFlow flow = new(estimator, "warm");
        SimulatedLink link = new(2_000_000, 100, 10, new[] { flow });
        link.Run(800);

        double bandwidth = estimator.EstimatedBandwidthBytesPerSecond;
        long cwnd = estimator.CongestionWindow;
        Assert.True(bandwidth > 1_500_000);
        Assert.True(cwnd > 200_000);

        long now = link.NowMilliseconds;
        ulong pn = 100_000;
        for (int i = 0; i < 5; i++)
        {
            estimator.OnSend(now, pn, WirePacketBytes);
            now += 100;
            PathAckResult result = estimator.OnAck(now, new PathAckObservation
            {
                LargestReceivedPacketNumber = pn,
                NewestAckedPacketNumber = pn,
                NewlyAckedPackets = 1,
                NewlyAckedBytes = WirePacketBytes,
                AppLimited = true,
            });
            Assert.Equal(PathLossKind.None, result.LossKind);
            pn++;
        }
        Assert.True(estimator.IsApplicationLimited);
        Assert.True(estimator.EstimatedBandwidthBytesPerSecond >= bandwidth * 0.8,
            $"bandwidth collapsed while app-limited: {estimator.EstimatedBandwidthBytesPerSecond} from {bandwidth}");
        Assert.True(estimator.CongestionWindow >= cwnd * 0.7,
            $"cwnd collapsed while app-limited: {estimator.CongestionWindow} from {cwnd}");

        estimator.OnSend(now, pn, WirePacketBytes);
        PathAckResult resumed = estimator.OnAck(now + 100, new PathAckObservation
        {
            LargestReceivedPacketNumber = pn,
            NewestAckedPacketNumber = pn,
            NewlyAckedPackets = 1,
            NewlyAckedBytes = WirePacketBytes,
            AppLimited = false,
        });
        Assert.True(resumed.StartedReprobe);
        Assert.Equal(CongestionControlPhase.Startup, estimator.Phase);
        Assert.Equal(2.0, estimator.PacingGain, 3);

        long idleAt = now + 100 + 1_000;
        long restartBurst = estimator.TryRestart(idleAt);
        Assert.True(restartBurst > 0);
        Assert.Equal(Math.Min(estimator.CongestionWindow, 10L * Mss), restartBurst);
        Assert.Equal(1, estimator.RestartCount);
        Assert.Equal(CongestionControlPhase.Startup, estimator.Phase);
        Assert.Equal(0, estimator.TryRestart(idleAt + 1));
    }

    [Fact]
    public void RetransmitTimeout_HalvesOncePerSpell_AndRecoversAfterHold()
    {
        PathCongestionEstimator estimator = NewEstimator();
        SimFlow flow = new(estimator, "warm");
        SimulatedLink link = new(2_000_000, 100, 10, new[] { flow });
        link.Run(600);
        long before = estimator.CongestionWindow;
        long now = link.NowMilliseconds;

        estimator.OnRetransmitTimeout(now);
        long afterTimeout = estimator.CongestionWindow;
        Assert.Equal(CongestionControlPhase.Recovery, estimator.Phase);
        Assert.InRange(afterTimeout, estimator.MinimumCongestionWindow, before / 2);
        estimator.OnRetransmitTimeout(now + 10);
        Assert.Equal(afterTimeout, estimator.CongestionWindow);
        Assert.Equal(1, estimator.LossSpellCount);
        Assert.Equal(PathLossKind.Burst, estimator.LastLossKind);

        // A clean report after the hold leaves recovery.
        long later = now + 5_000;
        estimator.OnSend(later, 500_000, WirePacketBytes);
        estimator.OnAck(later + 100, new PathAckObservation
        {
            LargestReceivedPacketNumber = 500_000,
            NewestAckedPacketNumber = 500_000,
            NewlyAckedPackets = 1,
            NewlyAckedBytes = WirePacketBytes,
        });
        Assert.NotEqual(CongestionControlPhase.Recovery, estimator.Phase);
        Assert.True(estimator.CongestionWindow >= estimator.MinimumCongestionWindow);
    }

    [Fact]
    public void PacingShaper_BoundsOrdinaryBurst_AllowsExpiringRestartCredit_AndPauses()
    {
        PacingShaper shaper = new(Mss);
        shaper.Prime(1_000);
        const double rate = 1_000_000.0; // bytes per second
        double capacity = shaper.Refill(1_000, rate);
        Assert.Equal(2_400, capacity, 3); // two-datagram normal burst

        Assert.True(shaper.TryReserve(1_000, rate, Mss));
        Assert.True(shaper.TryReserve(1_000, rate, Mss));
        Assert.False(shaper.TryReserve(1_000, rate, Mss));

        Assert.Equal(2_400, shaper.Refill(1_010, rate), 3);
        Assert.True(shaper.TryReserve(1_010, rate, Mss));
        Assert.True(shaper.TryReserve(1_010, rate, Mss));
        Assert.False(shaper.TryReserve(1_010, rate, Mss));

        shaper.GrantBurst(1_010, 3_600, 50);
        Assert.Equal(3_600, shaper.Refill(1_010, rate) - 2_400, 3);
        int granted = 0;
        while (shaper.TryReserve(1_010, rate, Mss)) granted++;
        Assert.Equal(3, granted);
        Assert.Equal(3_600, shaper.RestartCreditsGranted);

        // After expiry the capacity returns to the ordinary two-datagram burst.
        Assert.Equal(2_400, shaper.Refill(1_061, rate), 3);
        Assert.Equal(0, shaper.ActiveBurstCredit);
        Assert.True(shaper.TryReserve(1_061, rate, Mss));
        Assert.True(shaper.TryReserve(1_061, rate, Mss));
        Assert.False(shaper.TryReserve(1_061, rate, Mss));

        shaper.Pause(1_061);
        Assert.Equal(0, shaper.Tokens);
        Assert.Equal(1, shaper.PauseCount);
        Assert.False(shaper.TryReserve(1_061, rate, Mss));
        Assert.True(shaper.TryReserve(1_071, rate, Mss));
        Assert.True(shaper.PeakTokens >= 2_400);

        // Refund restores the unused part of a reservation.
        PacingShaper fresh = new(Mss);
        fresh.Prime(0);
        fresh.Refill(0, 500_000);
        Assert.True(fresh.TryReserve(0, 500_000, 2_000));
        fresh.Refund(1_200);
        Assert.Equal(1_600, fresh.Tokens, 3); // 2400 cap - 2000 + 1200 = 1600
    }
    [Fact]
    public void RetransmitRefreshUsesLatestSendTimeForRttSample()
    {
        PathCongestionEstimator estimator = NewEstimator();
        estimator.OnSend(0, 7, 1_200);
        estimator.OnRetransmit(100, 7, 1_200);
        PathAckResult result = estimator.OnAck(150, new PathAckObservation
        {
            LargestReceivedPacketNumber = 7,
            NewestAckedPacketNumber = 7,
            NewlyAckedPackets = 1,
            NewlyAckedBytes = 1_200,
        });
        Assert.Equal(50d, result.RoundTripSampleMilliseconds, 3);
        Assert.InRange(estimator.MinRoundTripMilliseconds, 50d, 51d);
        Assert.True(result.DeliveryRateBytesPerSecond > 0);
    }

    [Fact]
    public void RestartCreditRequiresAMeasuredRoundTrip()
    {
        PathCongestionEstimator estimator = NewEstimator();
        estimator.OnSend(0, 1, 1_200);

        Assert.Equal(0, estimator.TryRestart(10_000));
        Assert.Equal(0, estimator.RestartCount);
        Assert.Equal(CongestionControlPhase.Startup, estimator.Phase);
    }

}
