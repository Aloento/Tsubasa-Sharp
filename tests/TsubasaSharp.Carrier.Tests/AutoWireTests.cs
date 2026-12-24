using TsubasaSharp.Carrier;
using Xunit;

namespace TsubasaSharp.Carrier.Tests;

public sealed class AutoWireTests
{
    private const long Ms = 1_000_000L;

    [Fact]
    public void Steady_QuietCarryingUdp_DoesNothing()
    {
        Driver d = new();
        for (int i = 0; i < 70; i++)
            Assert.Equal(AutoWireAction.None, d.Step(1000, rtt: 20 * Ms));

        AutoWireSnapshot snap = d.Snapshot;
        Assert.False(snap.Fake);
        Assert.Equal(AutoWirePhase.Steady, snap.Phase);
        Assert.Equal(64, snap.Past.Length);
        Assert.Equal(0, snap.Rest);
        Assert.Equal(5, snap.Wait);
        Assert.Equal(70_000UL, snap.Last);
        Assert.True(snap.Counted);
        Assert.Empty(snap.Tried);
    }

    [Fact]
    public void History_FirstTickIsFreshAndWindowKeepsLast64CountedTicks()
    {
        Driver d = new();
        Assert.Equal(AutoWireAction.None, d.Step(1));
        AutoWireSnapshot first = d.Snapshot;
        Assert.True(first.Counted);
        Assert.Equal(1UL, first.Last);
        Assert.Empty(first.Past);

        for (ulong delta = 2; delta <= 70; delta++)
            Assert.Equal(AutoWireAction.None, d.Step(delta, rtt: (long)delta * Ms));

        AutoWireSnapshot snap = d.Snapshot;
        Assert.Equal(64, snap.Past.Length);
        Assert.Equal(7UL, snap.Past[0].Bytes);
        Assert.Equal(7 * Ms, snap.Past[0].RttNanoseconds);
        Assert.Equal(70UL, snap.Past[^1].Bytes);
        Assert.Equal(70 * Ms, snap.Past[^1].RttNanoseconds);
        Assert.Equal(70UL * 71 / 2, snap.Last);
    }

    [Fact]
    public void History_CumulativeCounterWrap_UsesUncheckedUint64Delta()
    {
        AutoWire machine = new();
        AutoWireAction first = machine.Step(AutoWireInput.Tick(ulong.MaxValue - 500));
        AutoWireAction second = machine.Step(AutoWireInput.Tick(499));

        Assert.Equal(AutoWireAction.None, first);
        Assert.Equal(AutoWireAction.None, second);
        AutoWireSnapshot snap = machine.CaptureSnapshot();
        Assert.Equal(1000UL, snap.Past[^1].Bytes);
        Assert.Equal(499UL, snap.Last);
    }

    [Fact]
    public void Steady_NeedsFourCarryingTicks_ThenLossyStartsProbe()
    {
        Driver d = new();
        Assert.Equal(AutoWireAction.None, d.Step(1000));
        Assert.Equal(AutoWireAction.None, d.Step(1000, lossy: true));
        Assert.Equal(AutoWireAction.None, d.Step(1000, lossy: true));
        Assert.Equal(AutoWireAction.None, d.Step(1000, lossy: true));
        Assert.Equal(3, d.Snapshot.Past.Length);

        Assert.Equal(AutoWireAction.StartProbe, d.Step(1000, lossy: true));
        Assert.Equal(AutoWirePhase.Probing, d.Snapshot.Phase);
    }

    [Fact]
    public void Steady_ZeroInLastFourTicks_BlocksLossyProbe()
    {
        Driver d = new();
        for (int i = 0; i < 5; i++)
            Assert.Equal(AutoWireAction.None, d.Step(1000));
        Assert.Equal(AutoWireAction.None, d.Step(0));
        Assert.Equal(AutoWireAction.None, d.Step(1000, lossy: true));

        AutoWireSnapshot snap = d.Snapshot;
        Assert.Equal(AutoWirePhase.Steady, snap.Phase);
        Assert.Equal(0UL, snap.Past[^2].Bytes);
    }

    [Fact]
    public void ProbeTimeout_InitialWaitFiveThenDoublesAndCapsAt320()
    {
        Driver d = Warm();
        Assert.Equal(5, d.Snapshot.Wait);
        Assert.Equal(AutoWireAction.StartProbe, d.Step(1000, lossy: true));
        Assert.Equal(AutoWireAction.None, d.Step(1000, lossy: true));
        Assert.Equal(AutoWireAction.StopProbe, d.Step(1000, lossy: true));

        AutoWireSnapshot snap = d.Snapshot;
        Assert.Equal(AutoWirePhase.Steady, snap.Phase);
        Assert.Equal(5, snap.Rest);
        Assert.Equal(10, snap.Wait);

        int restForNextProbe = 5;
        int waitAtNextProbe = 10;
        for (int cycle = 0; cycle < 8; cycle++)
        {
            for (int blocked = 1; blocked < restForNextProbe; blocked++)
            {
                Assert.Equal(AutoWireAction.None, d.Step(1000, lossy: true));
                Assert.Equal(restForNextProbe - blocked, d.Snapshot.Rest);
            }

            Assert.Equal(AutoWireAction.StartProbe, d.Step(1000, lossy: true));
            snap = d.Snapshot;
            Assert.Equal(0, snap.Rest);
            Assert.Equal(waitAtNextProbe, snap.Wait);

            Assert.Equal(AutoWireAction.None, d.Step(1000, lossy: true));
            Assert.Equal(AutoWireAction.StopProbe, d.Step(1000, lossy: true));
            int nextWait = Math.Min(waitAtNextProbe * 2, AutoWire.MaxWaitTicks);
            snap = d.Snapshot;
            Assert.Equal(waitAtNextProbe, snap.Rest);
            Assert.Equal(nextWait, snap.Wait);
            restForNextProbe = waitAtNextProbe;
            waitAtNextProbe = nextWait;
        }

        Assert.Equal(320, d.Snapshot.Rest);
        Assert.Equal(320, d.Snapshot.Wait);
    }

    [Fact]
    public void TrialFailure_Rest320BoundaryAllowsProbeOn320thFollowingTick()
    {
        Driver d = EnterTrial();
        Assert.Equal(AutoWireAction.ToUdp, d.Step(1000));
        AutoWireSnapshot snap = d.Snapshot;
        Assert.Equal(320, snap.Rest);
        Assert.Equal(5, snap.Wait);
        Assert.False(snap.Counted);

        for (int i = 1; i < 320; i++)
            Assert.Equal(AutoWireAction.None, d.Step(1000, lossy: true));
        Assert.Equal(1, d.Snapshot.Rest);
        Assert.Equal(AutoWirePhase.Steady, d.Snapshot.Phase);

        Assert.Equal(AutoWireAction.StartProbe, d.Step(1000, lossy: true));
        snap = d.Snapshot;
        Assert.Equal(AutoWirePhase.Probing, snap.Phase);
        Assert.Equal(0, snap.Rest);
        Assert.Equal(5, snap.Wait);
    }

    [Fact]
    public void ProbeUp_OnSecondProbeTickAtTimeoutEdge_StartsTrial()
    {
        Driver d = Warm();
        Assert.Equal(AutoWireAction.StartProbe, d.Step(1000, lossy: true));
        Assert.Equal(AutoWireAction.None, d.Step(1000, lossy: true));
        Assert.Equal(AutoWirePhase.Probing, d.Snapshot.Phase);
        Assert.Equal(1, d.Snapshot.Age);

        Assert.Equal(AutoWireAction.ToFakeTcp, d.Step(1000, lossy: true, probeUp: true));
        AutoWireSnapshot snap = d.Snapshot;
        Assert.Equal(AutoWirePhase.Trial, snap.Phase);
        Assert.True(snap.Fake);
        Assert.Equal(2, snap.Age);
        Assert.Equal(0, snap.Rest);
        Assert.Equal(5, snap.Wait);
        Assert.False(snap.Dead);
        Assert.False(snap.Counted);
    }

    [Fact]
    public void Trial_FirstNotBetterTick_ReturnsToKeptWireAndSetsMaxRest()
    {
        Driver d = EnterTrial();
        Assert.Equal(AutoWireAction.ToUdp, d.Step(999));

        AutoWireSnapshot snap = d.Snapshot;
        Assert.Equal(AutoWirePhase.Steady, snap.Phase);
        Assert.False(snap.Fake);
        Assert.Empty(snap.Tried);
        Assert.Equal(320, snap.Rest);
        Assert.Equal(5, snap.Wait);
        Assert.False(snap.Counted);
        Assert.Equal(6, snap.Past.Length);
    }

    [Fact]
    public void Trial_FourBetterTicks_StartsConfirmAndMovesBackToKeptWire()
    {
        Driver d = EnterTrial();
        Assert.Equal(AutoWireAction.None, d.Step(2000));
        Assert.Equal(AutoWireAction.None, d.Step(2000));
        Assert.Equal(AutoWireAction.None, d.Step(2000));
        AutoWireSnapshot snap = d.Snapshot;
        Assert.Equal(AutoWirePhase.Trial, snap.Phase);
        Assert.Equal(3, snap.Tried.Length);
        Assert.True(snap.Fake);

        Assert.Equal(AutoWireAction.ToUdp, d.Step(2000));
        snap = d.Snapshot;
        Assert.Equal(AutoWirePhase.Confirm, snap.Phase);
        Assert.Equal(0, snap.Age);
        Assert.False(snap.Fake);
        Assert.False(snap.Counted);
        Assert.Equal(4, snap.Tried.Length);
        Assert.Equal(0, snap.Rest);
        Assert.Equal(5, snap.Wait);
    }

    [Fact]
    public void Trial_NotBetterAfterPartialRun_ReturnsImmediately()
    {
        Driver d = EnterTrial();
        Assert.Equal(AutoWireAction.None, d.Step(2000));
        Assert.Equal(AutoWireAction.None, d.Step(2000));
        Assert.Equal(AutoWireAction.ToUdp, d.Step(1000));

        AutoWireSnapshot snap = d.Snapshot;
        Assert.Equal(AutoWirePhase.Steady, snap.Phase);
        Assert.False(snap.Fake);
        Assert.Empty(snap.Tried);
        Assert.Equal(320, snap.Rest);
        Assert.Equal(5, snap.Wait);
        Assert.False(snap.Counted);
    }

    [Fact]
    public void Trial_BytesThresholdUsesHistorySpreadNotOnlyWorstValue()
    {
        Driver boundary = PrepareVariableByteHistory();
        Assert.Equal(AutoWireAction.ToUdp, boundary.Step(1400));
        Assert.Equal(AutoWirePhase.Steady, boundary.Snapshot.Phase);
        Assert.Equal(320, boundary.Snapshot.Rest);

        Driver inside = PrepareVariableByteHistory();
        Assert.Equal(AutoWireAction.None, inside.Step(1401));
        AutoWireSnapshot snap = inside.Snapshot;
        Assert.Equal(AutoWirePhase.Trial, snap.Phase);
        Assert.Single(snap.Tried);
        Assert.Equal(1401UL, snap.Tried[0].Bytes);
    }

    [Fact]
    public void Trial_RttThresholdUsesHistorySpreadAndNanoseconds()
    {
        Driver boundary = PrepareRttHistory();
        Assert.Equal(AutoWireAction.ToUdp, boundary.Step(1000, rtt: 80 * Ms));
        Assert.Equal(AutoWirePhase.Steady, boundary.Snapshot.Phase);
        Assert.Equal(320, boundary.Snapshot.Rest);

        Driver inside = PrepareRttHistory();
        Assert.Equal(AutoWireAction.None, inside.Step(1000, rtt: 80 * Ms - 1));
        AutoWireSnapshot snap = inside.Snapshot;
        Assert.Equal(AutoWirePhase.Trial, snap.Phase);
        Assert.Single(snap.Tried);
        Assert.Equal(79_999_999L, snap.Tried[0].RttNanoseconds);
    }

    [Theory]
    [InlineData(700UL, 1_000_000_000L, 1400UL)]
    [InlineData(2800UL, 4_000_000_000L, 1400UL)]
    [InlineData(2000UL, 1_500_000_000L, 2666UL)]
    [InlineData(1500UL, 0L, 1500UL)]
    public void Trial_ElapsedDurationScalesDeliveredBytesToTwoSeconds(ulong delivered, long elapsed, ulong expectedBytes)
    {
        Driver d = EnterTrial();
        Assert.Equal(AutoWireAction.None, d.StepScaled(delivered, elapsed));

        AutoWireSnapshot snap = d.Snapshot;
        Assert.Equal(AutoWirePhase.Trial, snap.Phase);
        Assert.Single(snap.Tried);
        Assert.Equal(expectedBytes, snap.Tried[0].Bytes);
    }

    [Fact]
    public void Trial_FourSecondElapsedHalvesByteCountAndCanFail()
    {
        Driver d = EnterTrial();
        Assert.Equal(AutoWireAction.ToUdp, d.StepScaled(2000, 4_000_000_000L));

        AutoWireSnapshot snap = d.Snapshot;
        Assert.Equal(AutoWirePhase.Steady, snap.Phase);
        Assert.False(snap.Fake);
        Assert.Empty(snap.Tried);
        Assert.Equal(320, snap.Rest);
        Assert.Equal(5, snap.Wait);
        Assert.False(snap.Counted);
    }

    [Fact]
    public void Confirm_KeptWireWorse_WaitsOnFirstTickAndFallsBackToTrialWireOnSecond()
    {
        Driver d = EnterConfirm();
        Assert.Equal(AutoWireAction.None, d.Step(1000));
        AutoWireSnapshot snap = d.Snapshot;
        Assert.Equal(AutoWirePhase.Confirm, snap.Phase);
        Assert.Equal(0, snap.Age);
        Assert.Equal(6, snap.Past.Length);
        Assert.Equal(4, snap.Tried.Length);
        Assert.True(snap.Counted);
        Assert.Equal(0, snap.Rest);

        Assert.Equal(AutoWireAction.None, d.Step(1000));
        snap = d.Snapshot;
        Assert.Equal(AutoWirePhase.Confirm, snap.Phase);
        Assert.Equal(1, snap.Age);
        Assert.Equal(0, snap.Rest);
        Assert.Equal(4, snap.Tried.Length);

        Assert.Equal(AutoWireAction.ToFakeTcp, d.Step(1000));
        snap = d.Snapshot;
        Assert.Equal(AutoWirePhase.Steady, snap.Phase);
        Assert.True(snap.Fake);
        Assert.Equal(2, snap.Age);
        Assert.Equal(320, snap.Rest);
        Assert.Equal(5, snap.Wait);
        Assert.Equal(4, snap.Past.Length);
        Assert.All(snap.Past, tick => Assert.Equal(2000UL, tick.Bytes));
        Assert.Empty(snap.Tried);
        Assert.False(snap.Counted);
    }

    [Fact]
    public void Confirm_FirstCountedTickNotWorse_FinalizesKeptWireImmediately()
    {
        Driver d = EnterConfirm();
        Assert.Equal(AutoWireAction.None, d.Step(2000));
        Assert.Equal(0, d.Snapshot.Age);
        Assert.Equal(AutoWirePhase.Confirm, d.Snapshot.Phase);

        Assert.Equal(AutoWireAction.None, d.Step(2000));
        AutoWireSnapshot snap = d.Snapshot;
        Assert.Equal(AutoWirePhase.Steady, snap.Phase);
        Assert.False(snap.Fake);
        Assert.Equal(1, snap.Age);
        Assert.Equal(320, snap.Rest);
        Assert.Equal(5, snap.Wait);
        Assert.Equal(7, snap.Past.Length);
        Assert.All(snap.Past[..6], tick => Assert.Equal(1000UL, tick.Bytes));
        Assert.Equal(2000UL, snap.Past[^1].Bytes);
        Assert.Empty(snap.Tried);
    }

    [Fact]
    public void Confirm_FirstCountedWorseThenRecoveredOnSecond_KeepsKeptWire()
    {
        Driver d = EnterConfirm();
        Assert.Equal(AutoWireAction.None, d.Step(2000));
        Assert.Equal(AutoWireAction.None, d.Step(1000));
        AutoWireSnapshot snap = d.Snapshot;
        Assert.Equal(AutoWirePhase.Confirm, snap.Phase);
        Assert.Equal(1, snap.Age);
        Assert.Equal(0, snap.Rest);
        Assert.Equal(4, snap.Tried.Length);

        Assert.Equal(AutoWireAction.None, d.Step(2000));
        snap = d.Snapshot;
        Assert.Equal(AutoWirePhase.Steady, snap.Phase);
        Assert.False(snap.Fake);
        Assert.Equal(2, snap.Age);
        Assert.Equal(320, snap.Rest);
        Assert.Equal(5, snap.Wait);
        Assert.Equal(8, snap.Past.Length);
        Assert.All(snap.Past[..6], tick => Assert.Equal(1000UL, tick.Bytes));
        Assert.Equal(1000UL, snap.Past[6].Bytes);
        Assert.Equal(2000UL, snap.Past[7].Bytes);
        Assert.Empty(snap.Tried);
    }

    [Fact]
    public void Silent_UdpStartsProbeAndSecondTickProbeUpSwitchesImmediately()
    {
        Driver d = new();
        Assert.Equal(AutoWireAction.StartProbe, d.Step(1000, silent: true));
        AutoWireSnapshot snap = d.Snapshot;
        Assert.Equal(AutoWirePhase.Probing, snap.Phase);
        Assert.True(snap.Dead);
        Assert.Equal(0, snap.Age);
        Assert.False(snap.Fake);
        Assert.Equal(5, snap.Wait);
        Assert.Equal(0, snap.Rest);
        Assert.Empty(snap.Past);

        Assert.Equal(AutoWireAction.ToFakeTcp, d.Step(1000, silent: true, probeUp: true));
        snap = d.Snapshot;
        Assert.Equal(AutoWirePhase.Steady, snap.Phase);
        Assert.True(snap.Fake);
        Assert.True(snap.Dead);
        Assert.Equal(1, snap.Age);
        Assert.Equal(5, snap.Rest);
        Assert.Equal(10, snap.Wait);
        Assert.Empty(snap.Past);
        Assert.False(snap.Counted);
    }

    [Fact]
    public void Silent_FakeSteady_FallsBackToUdpImmediately()
    {
        Driver d = new();
        Assert.Equal(AutoWireAction.StartProbe, d.Step(1000, silent: true));
        Assert.Equal(AutoWireAction.ToFakeTcp, d.Step(1000, silent: true, probeUp: true));
        AutoWireSnapshot before = d.Snapshot;
        Assert.True(before.Fake);
        Assert.Equal(5, before.Rest);
        Assert.Equal(10, before.Wait);

        Assert.Equal(AutoWireAction.ToUdp, d.Step(500, silent: true));
        AutoWireSnapshot snap = d.Snapshot;
        Assert.Equal(AutoWirePhase.Steady, snap.Phase);
        Assert.False(snap.Fake);
        Assert.True(snap.Dead);
        Assert.Equal(1, snap.Age);
        Assert.Equal(5, snap.Rest);
        Assert.Equal(10, snap.Wait);
        Assert.Empty(snap.Past);
        Assert.False(snap.Counted);
        Assert.Equal(2500UL, snap.Last);
    }

    [Fact]
    public void Silent_WhileDeadButNotSilent_ProbeUpLosesToStopProbe()
    {
        Driver d = new();
        Assert.Equal(AutoWireAction.StartProbe, d.Step(1000, silent: true));
        Assert.Equal(AutoWireAction.StopProbe, d.Step(1000, probeUp: true));

        AutoWireSnapshot snap = d.Snapshot;
        Assert.Equal(AutoWirePhase.Steady, snap.Phase);
        Assert.True(snap.Dead);
        Assert.False(snap.Fake);
        Assert.Equal(1, snap.Age);
        Assert.Equal(0, snap.Rest);
        Assert.Equal(5, snap.Wait);
    }

    [Fact]
    public void Silent_ProbeTimeout_RetriesWithoutBackoff()
    {
        Driver d = new();
        Assert.Equal(AutoWireAction.StartProbe, d.Step(1000, silent: true));
        Assert.Equal(AutoWireAction.None, d.Step(1000, silent: true));
        Assert.Equal(AutoWireAction.StopProbe, d.Step(1000, silent: true));
        AutoWireSnapshot snap = d.Snapshot;
        Assert.Equal(AutoWirePhase.Steady, snap.Phase);
        Assert.True(snap.Dead);
        Assert.Equal(0, snap.Rest);
        Assert.Equal(5, snap.Wait);

        Assert.Equal(AutoWireAction.StartProbe, d.Step(1000, silent: true));
        snap = d.Snapshot;
        Assert.Equal(AutoWirePhase.Probing, snap.Phase);
        Assert.Equal(0, snap.Rest);
        Assert.Equal(5, snap.Wait);
    }

    [Fact]
    public void SwitchFailed_StartingTrial_RollsBackToUdpAndDoublesWait()
    {
        Driver d = Warm();
        Assert.Equal(AutoWireAction.StartProbe, d.Step(1000, lossy: true));
        Assert.Equal(AutoWireAction.ToFakeTcp, d.Step(1000, lossy: true, probeUp: true));
        AutoWireSnapshot before = d.Snapshot;
        Assert.Equal(AutoWirePhase.Trial, before.Phase);
        Assert.True(before.Fake);
        Assert.Equal(6, before.Past.Length);

        d.SwitchFailed();
        AutoWireSnapshot snap = d.Snapshot;
        Assert.False(snap.Fake);
        Assert.Equal(AutoWirePhase.Steady, snap.Phase);
        Assert.False(snap.Dead);
        Assert.Equal(5, snap.Rest);
        Assert.Equal(10, snap.Wait);
        Assert.Empty(snap.Tried);
        Assert.Equal(6, snap.Past.Length);
        Assert.False(snap.Counted);
        Assert.Equal(1, snap.Age);
        Assert.Equal(7000UL, snap.Last);
    }

    [Fact]
    public void SwitchFailed_ConfirmReturn_StaysOnTrialWireAndClearsHistory()
    {
        Driver d = EnterConfirm();
        AutoWireSnapshot before = d.Snapshot;
        Assert.Equal(AutoWirePhase.Confirm, before.Phase);
        Assert.Equal(4, before.Tried.Length);
        Assert.Equal(6, before.Past.Length);

        d.SwitchFailed();
        AutoWireSnapshot snap = d.Snapshot;
        Assert.True(snap.Fake);
        Assert.Equal(AutoWirePhase.Steady, snap.Phase);
        Assert.Equal(0, snap.Age);
        Assert.Equal(5, snap.Wait);
        Assert.Equal(0, snap.Rest);
        Assert.Empty(snap.Past);
        Assert.Empty(snap.Tried);
        Assert.False(snap.Counted);
        Assert.Equal(16_000UL, snap.Last);
    }

    [Fact]
    public void SwitchFailed_AcceptingTrial_KeepsKeptWireAndPreservesRest()
    {
        Driver d = EnterConfirm();
        Assert.Equal(AutoWireAction.None, d.Step(1000));
        Assert.Equal(AutoWireAction.None, d.Step(1000));
        Assert.Equal(AutoWireAction.ToFakeTcp, d.Step(1000));
        AutoWireSnapshot accepted = d.Snapshot;
        Assert.Equal(AutoWirePhase.Steady, accepted.Phase);
        Assert.True(accepted.Fake);
        Assert.Equal(320, accepted.Rest);
        Assert.Equal(4, accepted.Past.Length);

        d.SwitchFailed();
        AutoWireSnapshot snap = d.Snapshot;
        Assert.False(snap.Fake);
        Assert.Equal(AutoWirePhase.Steady, snap.Phase);
        Assert.Equal(2, snap.Age);
        Assert.Equal(320, snap.Rest);
        Assert.Equal(5, snap.Wait);
        Assert.Empty(snap.Past);
        Assert.Empty(snap.Tried);
        Assert.False(snap.Counted);
        Assert.Equal(19_000UL, snap.Last);
    }

    [Fact]
    public void SwitchFailed_InSteady_ClearsHistoryWithoutChangingRestOrWait()
    {
        Driver d = Warm();
        AutoWireSnapshot before = d.Snapshot;
        Assert.Equal(4, before.Past.Length);
        Assert.Equal(0, before.Rest);
        Assert.Equal(5, before.Wait);

        d.SwitchFailed();
        AutoWireSnapshot snap = d.Snapshot;
        Assert.True(snap.Fake);
        Assert.Equal(AutoWirePhase.Steady, snap.Phase);
        Assert.Empty(snap.Past);
        Assert.Empty(snap.Tried);
        Assert.Equal(0, snap.Rest);
        Assert.Equal(5, snap.Wait);
        Assert.False(snap.Counted);
        Assert.Equal(5000UL, snap.Last);
    }

    private static Driver Warm(ulong delta = 1000)
    {
        Driver d = new();
        for (int i = 0; i < 5; i++)
            Assert.Equal(AutoWireAction.None, d.Step(delta));
        return d;
    }

    private static Driver EnterTrial()
    {
        Driver d = Warm();
        Assert.Equal(AutoWireAction.StartProbe, d.Step(1000, lossy: true));
        Assert.Equal(AutoWireAction.ToFakeTcp, d.Step(1000, lossy: true, probeUp: true));
        Assert.Equal(AutoWireAction.None, d.Step(1000));
        AutoWireSnapshot snap = d.Snapshot;
        Assert.Equal(AutoWirePhase.Trial, snap.Phase);
        Assert.Equal(6, snap.Past.Length);
        Assert.Empty(snap.Tried);
        Assert.True(snap.Counted);
        Assert.Equal(8_000UL, snap.Last);
        return d;
    }

    private static Driver EnterConfirm()
    {
        Driver d = EnterTrial();
        Assert.Equal(AutoWireAction.None, d.Step(2000));
        Assert.Equal(AutoWireAction.None, d.Step(2000));
        Assert.Equal(AutoWireAction.None, d.Step(2000));
        Assert.Equal(AutoWireAction.ToUdp, d.Step(2000));
        AutoWireSnapshot snap = d.Snapshot;
        Assert.Equal(AutoWirePhase.Confirm, snap.Phase);
        Assert.False(snap.Fake);
        Assert.False(snap.Counted);
        Assert.Equal(4, snap.Tried.Length);
        Assert.Equal(6, snap.Past.Length);
        return d;
    }

    private static Driver PrepareVariableByteHistory()
    {
        Driver d = new();
        Assert.Equal(AutoWireAction.None, d.Step(500));
        Assert.Equal(AutoWireAction.None, d.Step(1000));
        Assert.Equal(AutoWireAction.None, d.Step(1200));
        Assert.Equal(AutoWireAction.None, d.Step(1100));
        Assert.Equal(AutoWireAction.None, d.Step(1000));
        Assert.Equal(AutoWireAction.StartProbe, d.Step(1000, lossy: true));
        Assert.Equal(AutoWireAction.ToFakeTcp, d.Step(1000, lossy: true, probeUp: true));
        Assert.Equal(AutoWireAction.None, d.Step(1000));
        return d;
    }

    private static Driver PrepareRttHistory()
    {
        Driver d = new();
        Assert.Equal(AutoWireAction.None, d.Step(1000, rtt: 130 * Ms));
        Assert.Equal(AutoWireAction.None, d.Step(1000, rtt: 130 * Ms));
        Assert.Equal(AutoWireAction.None, d.Step(1000, rtt: 110 * Ms));
        Assert.Equal(AutoWireAction.None, d.Step(1000, rtt: 120 * Ms));
        Assert.Equal(AutoWireAction.None, d.Step(1000, rtt: 105 * Ms));
        Assert.Equal(AutoWireAction.StartProbe, d.Step(1000, rtt: 120 * Ms, lossy: true));
        Assert.Equal(AutoWireAction.ToFakeTcp, d.Step(1000, rtt: 120 * Ms, lossy: true, probeUp: true));
        Assert.Equal(AutoWireAction.None, d.Step(1000, rtt: 120 * Ms));
        return d;
    }

    private sealed class Driver
    {
        private readonly AutoWire _machine = new();
        private ulong _delivered;

        public AutoWireSnapshot Snapshot => _machine.CaptureSnapshot();

        public AutoWireAction Step(ulong delta, long rtt = 0, bool lossy = false, bool silent = false, bool probeUp = false)
        {
            ulong delivered = unchecked(_delivered + delta);
            AutoWireAction action = _machine.Step(AutoWireInput.Tick(delivered, rtt, lossy, silent, probeUp));
            _delivered = delivered;
            return action;
        }

        public AutoWireAction StepScaled(ulong delta, long elapsed, long rtt = 0, bool lossy = false, bool silent = false, bool probeUp = false)
        {
            ulong delivered = unchecked(_delivered + delta);
            AutoWireAction action = _machine.Step(new AutoWireInput(delivered, elapsed, rtt, lossy, silent, probeUp));
            _delivered = delivered;
            return action;
        }

        public void SwitchFailed() => _machine.SwitchFailed();
    }
}