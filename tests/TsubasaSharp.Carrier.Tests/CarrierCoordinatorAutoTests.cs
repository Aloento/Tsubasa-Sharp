using TsubasaSharp.Carrier;
using Xunit;

namespace TsubasaSharp.Carrier.Tests;

/// <summary>
/// Deterministic AutoWire runtime scenarios driven by the manual virtual tick API:
/// switching, confirm/keep, backoff, trial fallback, blocking, recovery and rollback.
/// No test here sleeps or touches the real network.
/// </summary>
public sealed class CarrierCoordinatorAutoTests
{
    private const long Ms = 1_000_000;

    private static void MakeUdpLossy(CarrierHarness h)
    {
        h.Udp.Lossy = true;
        h.Udp.DeliveredBytesDelta = 1000;
        h.Udp.RttNanoseconds = 20 * Ms;
    }

    private static async Task WarmLossyUdpAsync(CarrierHarness h, int ticks)
    {
        MakeUdpLossy(h);
        await h.TickAsync(ticks);
    }

    private static void MakeFakeTcpGood(CarrierHarness h)
    {
        h.FakeTcp.Lossy = false;
        h.FakeTcp.Silent = false;
        h.FakeTcp.DeliveredBytesDelta = 2000;
        h.FakeTcp.RttNanoseconds = 5 * Ms;
    }

    private static void AssertCalls(CarrierHarness h, params CarrierKind[] expected) =>
        Assert.Equal(expected, h.Executor.SwitchCalls.ToArray());

    private static void AssertDecisions(CarrierHarness h, params CarrierDecisionKind[] expected) =>
        Assert.Equal(expected, h.Publisher.Snapshots.Select(s => s.LastDecision?.Kind ?? CarrierDecisionKind.None).Distinct().ToArray());

    [Fact]
    public async Task LossyUdp_ProbeSucceeds_TrialConfirm_AcceptsFakeTcp()
    {
        await using var h = new CarrierHarness();
        var changed = new List<CarrierSnapshot>();
        var decisions = new List<CarrierDecision>();
        h.Coordinator.Changed += changed.Add;
        h.Coordinator.DecisionMade += decisions.Add;

        Assert.Equal(CarrierStage.Stopped, h.Snapshot.Stage);
        Assert.Equal(CarrierSelectionMode.Auto, h.Snapshot.Mode);
        await h.StartAsync();
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.ActiveCarrier);
        Assert.Null(h.Snapshot.TargetCarrier);
        Assert.Equal(CarrierBlockReason.None, h.Snapshot.BlockReason);
        Assert.Equal(CarrierDecisionKind.Start, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.LastDecision.To);
        Assert.Equal(0, h.Snapshot.TickCount);
        AssertCalls(h, CarrierKind.Udp);

        await WarmLossyUdpAsync(h, 4);
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Null(h.Snapshot.TargetCarrier);
        Assert.Empty(h.Signals.StartedProbes);
        AssertCalls(h, CarrierKind.Udp);

        await WarmLossyUdpAsync(h, 1);
        Assert.Equal(CarrierStage.Probing, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.ActiveCarrier);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.TargetCarrier);
        Assert.Equal(CarrierDecisionKind.Probe, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.LastDecision.To);
        Assert.Equal(new[] { CarrierKind.FakeTcp }, h.Signals.StartedProbes.ToArray());
        Assert.Equal(CarrierKind.FakeTcp, h.Signals.ActiveProbe);
        Assert.Equal(5, h.Snapshot.TickCount);
        AssertCalls(h, CarrierKind.Udp);

        // Probe result arrives: switch to fake-tcp, entering Trial.
        h.Signals.ProbeUp = true;
        MakeFakeTcpGood(h);
        await h.TickAsync();
        Assert.Equal(CarrierStage.Trial, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.ActiveCarrier);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.TargetCarrier);
        Assert.Equal(CarrierDecisionKind.Switch, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.LastDecision.From);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.LastDecision.To);
        Assert.Contains("probe", h.Snapshot.LastDecision.Reason);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.FakeTcp);
        Assert.Equal(new[] { CarrierKind.FakeTcp }, h.Signals.StoppedProbes.ToArray());
        Assert.Null(h.Signals.ActiveProbe);
        Assert.Equal(6, h.Snapshot.TickCount);
        Assert.Contains(h.Publisher.Snapshots, s =>
            s.Stage == CarrierStage.Switching && s.ActiveCarrier == CarrierKind.Udp && s.TargetCarrier == CarrierKind.FakeTcp);

        // First tick on the new wire is fresh; four better ticks are needed for a trial.
        await h.TickAsync();
        Assert.Equal(CarrierStage.Trial, h.Snapshot.Stage);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.FakeTcp);
        Assert.Equal(7, h.Snapshot.TickCount);
        await h.TickAsync(3);
        Assert.Equal(CarrierStage.Trial, h.Snapshot.Stage);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.FakeTcp);
        Assert.Equal(10, h.Snapshot.TickCount);

        // Fourth better tick returns to the kept UDP wire for two confirmation ticks.
        await h.TickAsync();
        Assert.Equal(CarrierStage.Confirm, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.ActiveCarrier);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.TargetCarrier);
        Assert.Equal(CarrierDecisionKind.Switch, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.LastDecision.From);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.LastDecision.To);
        Assert.Contains("confirmation", h.Snapshot.LastDecision.Reason);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.FakeTcp, CarrierKind.Udp);
        Assert.Equal(11, h.Snapshot.TickCount);
        Assert.Contains(h.Publisher.Snapshots, s =>
            s.Stage == CarrierStage.Switching && s.ActiveCarrier == CarrierKind.FakeTcp && s.TargetCarrier == CarrierKind.Udp);

        // Confirm: fresh tick, then one worse tick waits, the second worse tick accepts fake-tcp.
        await h.TickAsync();
        Assert.Equal(CarrierStage.Confirm, h.Snapshot.Stage);
        await h.TickAsync();
        Assert.Equal(CarrierStage.Confirm, h.Snapshot.Stage);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.FakeTcp, CarrierKind.Udp);
        await h.TickAsync();
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.ActiveCarrier);
        Assert.Null(h.Snapshot.TargetCarrier);
        Assert.Equal(CarrierDecisionKind.Switch, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.LastDecision.From);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.LastDecision.To);
        Assert.Contains("confirmation failed", h.Snapshot.LastDecision.Reason);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.FakeTcp, CarrierKind.Udp, CarrierKind.FakeTcp);
        Assert.Equal(14, h.Snapshot.TickCount);

        // A newly accepted carrier enters the long cooldown: no further probe or switch here.
        await h.TickAsync(5);
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.ActiveCarrier);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.FakeTcp, CarrierKind.Udp, CarrierKind.FakeTcp);
        Assert.Equal(19, h.Snapshot.TickCount);

        // Observation: Changed fires for every publish, in publication order, and decisions are monotonic.
        Assert.Equal(h.Publisher.PublishCount, changed.Count);
        Assert.Equal(h.Publisher.Snapshots.Select(s => s.Revision).ToArray(), changed.Select(s => s.Revision).ToArray());
        for (int i = 0; i < changed.Count; i++)
            Assert.Same(h.Publisher.Snapshots[i], changed[i]);
        Assert.Equal(
            new[] { CarrierDecisionKind.Start, CarrierDecisionKind.Probe, CarrierDecisionKind.Switch },
            decisions.Select(d => d.Kind).Distinct().ToArray());
        for (int i = 1; i < decisions.Count; i++)
            Assert.True(decisions[i].Sequence > decisions[i - 1].Sequence);
        Assert.All(decisions, d => Assert.Contains(changed, s => Equals(s.LastDecision, d)));
        Assert.All(changed, s => Assert.True(s.Revision > 0));
        Assert.All(changed.Zip(changed.Skip(1)), pair => Assert.True(pair.Second.Revision > pair.First.Revision));
        Assert.Equal(h.Time.GetUtcNow(), h.Snapshot.UpdatedAt);
        Assert.True(h.Snapshot.LastDecision!.Timestamp < h.Snapshot.UpdatedAt);
        Assert.Equal(CarrierDecisionKind.Probe, h.Publisher.Snapshots.First(s => s.TickCount == 5).LastDecision!.Kind);
        Assert.Equal(h.Publisher.Snapshots.First(s => s.TickCount == 5).UpdatedAt, h.Publisher.Snapshots.First(s => s.TickCount == 5).LastDecision!.Timestamp);
    }

    [Fact]
    public async Task ProbeNeverComesUp_BacksOffExponentially_WithoutSwitching()
    {
        await using var h = new CarrierHarness();
        await h.StartAsync();
        MakeUdpLossy(h);
        await h.TickAsync(5);
        Assert.Equal(CarrierStage.Probing, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.FakeTcp, h.Signals.ActiveProbe);
        Assert.Single(h.Signals.StartedProbes);

        await h.TickAsync(); // first probe window tick, still up
        Assert.Equal(CarrierStage.Probing, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.TargetCarrier);

        await h.TickAsync(); // window exhausted: stop probe, keep UDP, wait 5
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.ActiveCarrier);
        Assert.Null(h.Snapshot.TargetCarrier);
        Assert.Equal(CarrierDecisionKind.Keep, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.LastDecision.From);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.LastDecision.To);
        Assert.Contains("backing off", h.Snapshot.LastDecision.Reason);
        Assert.Equal(new[] { CarrierKind.FakeTcp }, h.Signals.StoppedProbes.ToArray());
        Assert.Null(h.Signals.ActiveProbe);
        Assert.Equal(7, h.Snapshot.TickCount);
        AssertCalls(h, CarrierKind.Udp);

        // Rest = 5: no new probe until the fifth following tick (tick 12).
        await h.TickAsync(4);
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Single(h.Signals.StartedProbes);
        await h.TickAsync();
        Assert.Equal(CarrierStage.Probing, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.FakeTcp, h.Signals.ActiveProbe);
        Assert.Equal(2, h.Signals.StartedProbes.Count);
        Assert.Equal(12, h.Snapshot.TickCount);

        await h.TickAsync(2); // probe window expires again, wait doubles to 10
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierDecisionKind.Keep, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(2, h.Signals.StoppedProbes.Count);
        Assert.Equal(14, h.Snapshot.TickCount);

        await h.TickAsync(9); // ticks 15..23: rest 10 -> 1, still waiting
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(2, h.Signals.StartedProbes.Count);
        await h.TickAsync(); // tick 24: rest reaches 0 and the probe restarts
        Assert.Equal(CarrierStage.Probing, h.Snapshot.Stage);
        Assert.Equal(3, h.Signals.StartedProbes.Count);
        Assert.Equal(24, h.Snapshot.TickCount);
        AssertCalls(h, CarrierKind.Udp);
        Assert.Equal(new[] { CarrierKind.FakeTcp, CarrierKind.FakeTcp, CarrierKind.FakeTcp }, h.Signals.StartedProbes.ToArray());
    }

    [Fact]
    public async Task TrialDoesNotImprove_ReturnsToUdp_ThenCoolsDown()
    {
        await using var h = new CarrierHarness();
        await h.StartAsync();
        await WarmLossyUdpAsync(h, 5);
        h.Signals.ProbeUp = true;
        h.FakeTcp.Lossy = false;
        h.FakeTcp.DeliveredBytesDelta = 500;
        h.FakeTcp.RttNanoseconds = 10 * Ms;
        await h.TickAsync(); // probe up -> Trial on fake-tcp
        Assert.Equal(CarrierStage.Trial, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.ActiveCarrier);
        Assert.Equal(CarrierDecisionKind.Switch, h.Snapshot.LastDecision!.Kind);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.FakeTcp);

        await h.TickAsync(); // fresh tick on fake-tcp
        Assert.Equal(CarrierStage.Trial, h.Snapshot.Stage);
        await h.TickAsync(); // 500 bytes / 10 ms is not better than 1000 bytes / 20 ms
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.ActiveCarrier);
        Assert.Null(h.Snapshot.TargetCarrier);
        Assert.Equal(CarrierDecisionKind.Switch, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.LastDecision.From);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.LastDecision.To);
        Assert.Contains("did not improve", h.Snapshot.LastDecision.Reason);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.FakeTcp, CarrierKind.Udp);
        Assert.Equal(8, h.Snapshot.TickCount);

        // Trial failure sets a 320-tick cooldown: 50 more lossy UDP ticks must not probe or switch.
        await h.TickAsync(50);
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.ActiveCarrier);
        Assert.Single(h.Signals.StartedProbes);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.FakeTcp, CarrierKind.Udp);
        Assert.Equal(CarrierDecisionKind.Switch, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(58, h.Snapshot.TickCount);
    }

    [Fact]
    public async Task ConfirmPasses_KeepsRecoveredUdp()
    {
        await using var h = new CarrierHarness();
        await h.StartAsync();
        await WarmLossyUdpAsync(h, 5);
        h.Signals.ProbeUp = true;
        MakeFakeTcpGood(h);
        await h.TickAsync(); // trial on fake-tcp
        Assert.Equal(CarrierStage.Trial, h.Snapshot.Stage);
        await h.TickAsync(5); // fresh + four better ticks -> confirm on UDP
        Assert.Equal(CarrierStage.Confirm, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.ActiveCarrier);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.TargetCarrier);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.FakeTcp, CarrierKind.Udp);
        Assert.Equal(11, h.Snapshot.TickCount);

        // UDP has recovered to the same quality the trial offered: confirmation passes and keeps UDP.
        h.Udp.Lossy = false;
        h.Udp.DeliveredBytesDelta = 2000;
        h.Udp.RttNanoseconds = 5 * Ms;
        await h.TickAsync(); // fresh tick
        Assert.Equal(CarrierStage.Confirm, h.Snapshot.Stage);
        await h.TickAsync(); // first counted confirmation tick is not worse
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.ActiveCarrier);
        Assert.Null(h.Snapshot.TargetCarrier);
        Assert.Equal(CarrierDecisionKind.Keep, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.LastDecision.From);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.LastDecision.To);
        Assert.Contains("confirmation passed", h.Snapshot.LastDecision.Reason);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.FakeTcp, CarrierKind.Udp);
        Assert.Equal(13, h.Snapshot.TickCount);

        await h.TickAsync(10);
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.ActiveCarrier);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.FakeTcp, CarrierKind.Udp);
    }

    [Fact]
    public async Task SilentUdp_SwitchesImmediatelyWhenProbeUp()
    {
        await using var h = new CarrierHarness();
        h.Udp.Silent = true;
        h.Udp.DeliveredBytesDelta = 0;
        h.Udp.RttNanoseconds = 0;
        await h.StartAsync();
        await h.TickAsync(); // silent current carrier starts the probe at once
        Assert.Equal(CarrierStage.Probing, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.ActiveCarrier);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.TargetCarrier);
        Assert.Equal(CarrierDecisionKind.Probe, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(new[] { CarrierKind.FakeTcp }, h.Signals.StartedProbes.ToArray());

        h.Signals.ProbeUp = true;
        await h.TickAsync();
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.ActiveCarrier);
        Assert.Null(h.Snapshot.TargetCarrier);
        Assert.Equal(CarrierDecisionKind.Switch, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.LastDecision.From);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.LastDecision.To);
        Assert.Contains("silent", h.Snapshot.LastDecision.Reason);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.FakeTcp);
        Assert.Equal(new[] { CarrierKind.FakeTcp }, h.Signals.StoppedProbes.ToArray());
        Assert.Null(h.Signals.ActiveProbe);
        Assert.Equal(2, h.Snapshot.TickCount);
        Assert.Equal(CarrierBlockReason.None, h.Snapshot.BlockReason);
    }

    [Fact]
    public async Task HealthyFakeTcp_PeriodicallyTrialsUdp_AndReturnsWhenUdpStillSilent()
    {
        await using var h = new CarrierHarness();
        h.Udp.Silent = true;
        h.Udp.DeliveredBytesDelta = 0;
        h.Udp.RttNanoseconds = 0;
        await h.StartAsync();
        h.Signals.ProbeUp = true;
        await h.TickAsync(2); // probe + immediate silent switch to fake-tcp
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.ActiveCarrier);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.FakeTcp);

        // Five ticks on fake-tcp: fresh tick, then four carrying ticks. The fifth passes the guard.
        await h.TickAsync(4);
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.ActiveCarrier);
        await h.TickAsync();
        Assert.Equal(CarrierStage.Trial, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.ActiveCarrier);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.TargetCarrier);
        Assert.Equal(CarrierDecisionKind.Switch, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.LastDecision.From);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.LastDecision.To);
        Assert.Contains("trial", h.Snapshot.LastDecision.Reason);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.FakeTcp, CarrierKind.Udp);
        Assert.Equal(7, h.Snapshot.TickCount);

        // UDP is still silent: the trial fails and fake-tcp resumes with the 320-tick cooldown.
        await h.TickAsync(); // fresh on UDP
        Assert.Equal(CarrierStage.Trial, h.Snapshot.Stage);
        await h.TickAsync();
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.ActiveCarrier);
        Assert.Null(h.Snapshot.TargetCarrier);
        Assert.Equal(CarrierDecisionKind.Switch, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.LastDecision.From);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.LastDecision.To);
        Assert.Contains("did not improve", h.Snapshot.LastDecision.Reason);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.FakeTcp, CarrierKind.Udp, CarrierKind.FakeTcp);
        Assert.Equal(9, h.Snapshot.TickCount);

        await h.TickAsync(100);
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.ActiveCarrier);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.FakeTcp, CarrierKind.Udp, CarrierKind.FakeTcp);
        Assert.Equal(109, h.Snapshot.TickCount);
    }

    [Fact]
    public async Task BothSilent_EntersBlocked_ThenRecoversUdpViaRecoverySampling()
    {
        await using var h = new CarrierHarness();
        h.Udp.Silent = true;
        h.Udp.DeliveredBytesDelta = 0;
        h.Udp.RttNanoseconds = 0;
        h.Udp.Lossy = true;
        h.FakeTcp.Silent = true;
        h.FakeTcp.DeliveredBytesDelta = 0;
        h.FakeTcp.RttNanoseconds = 0;
        await h.StartAsync();

        await h.TickAsync(); // silent UDP -> probe
        Assert.Equal(CarrierStage.Probing, h.Snapshot.Stage);
        Assert.Equal(new CarrierSampleRequest(CarrierKind.Udp, null, false), h.Signals.SampleRequests[^1]);
        await h.TickAsync(); // probe age 1, no ProbeUp
        Assert.Equal(CarrierStage.Probing, h.Snapshot.Stage);
        await h.TickAsync(); // probe window exhausted, current silent -> Blocked
        Assert.Equal(CarrierStage.Blocked, h.Snapshot.Stage);
        Assert.True(h.Snapshot.IsBlocked);
        Assert.Null(h.Snapshot.ActiveCarrier);
        Assert.Null(h.Snapshot.TargetCarrier);
        Assert.Equal(CarrierBlockReason.AllCarriersUnavailable, h.Snapshot.BlockReason);
        Assert.Contains("probe did not come up", h.Snapshot.BlockDetail);
        Assert.Equal(CarrierDecisionKind.Block, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.LastDecision.From);
        Assert.Null(h.Snapshot.LastDecision.To);
        Assert.Equal(3, h.Snapshot.TickCount);
        AssertCalls(h, CarrierKind.Udp);
        Assert.Equal(new[] { CarrierKind.FakeTcp }, h.Signals.StartedProbes.ToArray());
        Assert.Equal(new[] { CarrierKind.FakeTcp }, h.Signals.StoppedProbes.ToArray());
        Assert.Null(h.Signals.ActiveProbe);
        Assert.Contains(h.Publisher.Snapshots, s =>
            s.Stage == CarrierStage.Blocked && s.ActiveCarrier is null && s.BlockReason == CarrierBlockReason.AllCarriersUnavailable && s.BlockDetail is not null);

        // While Blocked the loop keeps ticking: Auto alternates UDP then fake-tcp recovery samples.
        await h.TickAsync(); // tick 4: UDP recovery sample, still silent
        Assert.Equal(CarrierStage.Blocked, h.Snapshot.Stage);
        Assert.Equal(4, h.Snapshot.TickCount);
        Assert.Equal(new CarrierSampleRequest(CarrierKind.Udp, null, true), h.Signals.SampleRequests[^1]);
        Assert.Equal(CarrierBlockReason.AllCarriersUnavailable, h.Snapshot.BlockReason);
        await h.TickAsync(); // tick 5: fake-tcp recovery sample, still silent
        Assert.Equal(CarrierStage.Blocked, h.Snapshot.Stage);
        Assert.Equal(5, h.Snapshot.TickCount);
        Assert.Equal(new CarrierSampleRequest(CarrierKind.FakeTcp, null, true), h.Signals.SampleRequests[^1]);
        AssertCalls(h, CarrierKind.Udp);
        Assert.Equal(new[] { CarrierKind.Udp, CarrierKind.Udp, CarrierKind.Udp, CarrierKind.Udp, CarrierKind.FakeTcp }, h.Signals.SampleRequests.Take(5).Select(r => r.Carrier).ToArray());
        Assert.All(h.Signals.SampleRequests.Take(3), r => Assert.False(r.Recovery));
        Assert.All(h.Signals.SampleRequests.Skip(3), r => Assert.True(r.Recovery));

        // UDP comes back: the next recovery sample switches back and clears every block field.
        h.Udp.Silent = false;
        h.Udp.DeliveredBytesDelta = 1000;
        h.Udp.RttNanoseconds = 20 * Ms;
        h.Udp.Lossy = false;
        await h.TickAsync(); // tick 6: recovery candidate is UDP again (cursor wrapped)
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.ActiveCarrier);
        Assert.Null(h.Snapshot.TargetCarrier);
        Assert.Equal(CarrierBlockReason.None, h.Snapshot.BlockReason);
        Assert.Null(h.Snapshot.BlockDetail);
        Assert.Null(h.Snapshot.LastError);
        Assert.Equal(CarrierDecisionKind.Recover, h.Snapshot.LastDecision!.Kind);
        Assert.Null(h.Snapshot.LastDecision.From);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.LastDecision.To);
        Assert.Equal(6, h.Snapshot.TickCount);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.Udp);
        Assert.Equal(new CarrierSampleRequest(CarrierKind.Udp, null, true), h.Signals.SampleRequests[^1]);
        Assert.Contains(h.Publisher.Snapshots, s =>
            s.Stage == CarrierStage.Switching && s.ActiveCarrier is null && s.TargetCarrier == CarrierKind.Udp && s.BlockReason == CarrierBlockReason.None);

        // Recovery starts a fresh measurement window: tick 7 is a normal steady tick on UDP.
        h.Udp.Lossy = true;
        await h.TickAsync(); // tick 7
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.ActiveCarrier);
        Assert.Equal(7, h.Snapshot.TickCount);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.Udp);
        Assert.Equal(new CarrierSampleRequest(CarrierKind.Udp, null, false), h.Signals.SampleRequests[^1]);
        Assert.Single(h.Signals.StartedProbes);
        Assert.Equal(h.Time.GetUtcNow(), h.Snapshot.UpdatedAt);
    }

    [Fact]
    public async Task BothSilent_RecoversToFakeTcp_WhenUdpStaysSilent()
    {
        await using var h = new CarrierHarness();
        h.Udp.Silent = true;
        h.Udp.DeliveredBytesDelta = 0;
        h.Udp.RttNanoseconds = 0;
        h.FakeTcp.Silent = true;
        h.FakeTcp.DeliveredBytesDelta = 0;
        h.FakeTcp.RttNanoseconds = 0;
        await h.StartAsync();
        await h.TickAsync(3);
        Assert.Equal(CarrierStage.Blocked, h.Snapshot.Stage);
        Assert.Equal(CarrierBlockReason.AllCarriersUnavailable, h.Snapshot.BlockReason);

        h.FakeTcp.Silent = false;
        h.FakeTcp.DeliveredBytesDelta = 1500;
        h.FakeTcp.RttNanoseconds = 10 * Ms;
        await h.TickAsync(); // tick 4: UDP probe still silent
        Assert.Equal(CarrierStage.Blocked, h.Snapshot.Stage);
        Assert.Null(h.Snapshot.ActiveCarrier);
        await h.TickAsync(); // tick 5: fake-tcp recovery sample is reachable -> recover
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.ActiveCarrier);
        Assert.Null(h.Snapshot.TargetCarrier);
        Assert.Equal(CarrierBlockReason.None, h.Snapshot.BlockReason);
        Assert.Null(h.Snapshot.BlockDetail);
        Assert.Null(h.Snapshot.LastError);
        Assert.Equal(CarrierDecisionKind.Recover, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.LastDecision.To);
        Assert.Equal(5, h.Snapshot.TickCount);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.FakeTcp);
        Assert.Equal(CarrierKind.FakeTcp, h.Executor.Current);
        Assert.Contains(h.Publisher.Snapshots, s =>
            s.Stage == CarrierStage.Switching && s.ActiveCarrier is null && s.TargetCarrier == CarrierKind.FakeTcp);

        // A new AutoWire window starts on fake-tcp; the first normal tick does not probe or switch.
        await h.TickAsync(); // tick 6
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.ActiveCarrier);
        Assert.Equal(6, h.Snapshot.TickCount);
        Assert.Equal(new CarrierSampleRequest(CarrierKind.FakeTcp, null, false), h.Signals.SampleRequests[^1]);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.FakeTcp);
        Assert.Single(h.Signals.StartedProbes);
        await h.TickAsync(3); // ticks 7..9 still inside the fresh window after recovery
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.FakeTcp);
    }

    [Fact]
    public async Task SilentSwitchGuard_RefusesKnownUnavailableTarget_AndBlocks()
    {
        await using var h = new CarrierHarness();
        h.Udp.Silent = true;
        h.Udp.DeliveredBytesDelta = 0;
        h.Udp.RttNanoseconds = 0;
        h.FakeTcp.Silent = true;
        h.FakeTcp.DeliveredBytesDelta = 0;
        h.FakeTcp.RttNanoseconds = 0;
        await h.StartAsync();
        await h.TickAsync(); // tick 1: UDP silent -> probe fake-tcp
        Assert.Equal(CarrierStage.Probing, h.Snapshot.Stage);
        h.Signals.ProbeUp = true;
        await h.TickAsync(); // tick 2: probe reports up (health: fake-tcp available) -> silent immediate switch
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.ActiveCarrier);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.FakeTcp);

        // fake-tcp is now silent too. AutoWire's dead path asks to switch to UDP immediately,
        // but UDP was last measured silent, so the coordinator refuses the switch and blocks.
        await h.TickAsync(); // tick 3
        Assert.Equal(CarrierStage.Blocked, h.Snapshot.Stage);
        Assert.Null(h.Snapshot.ActiveCarrier);
        Assert.Null(h.Snapshot.TargetCarrier);
        Assert.Equal(CarrierBlockReason.AllCarriersUnavailable, h.Snapshot.BlockReason);
        Assert.Contains("refusing switch", h.Snapshot.BlockDetail);
        Assert.Equal(CarrierDecisionKind.Block, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.LastDecision.From);
        Assert.Equal(3, h.Snapshot.TickCount);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.FakeTcp);
        Assert.Single(h.Signals.StartedProbes);

        // Both recovery samples fail: stay blocked and do not ping-pong.
        await h.TickAsync();
        Assert.Equal(CarrierStage.Blocked, h.Snapshot.Stage);
        Assert.Equal(CarrierBlockReason.AllCarriersUnavailable, h.Snapshot.BlockReason);
        await h.TickAsync();
        Assert.Equal(CarrierStage.Blocked, h.Snapshot.Stage);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.FakeTcp);
        Assert.Equal(5, h.Snapshot.TickCount);
    }

    [Fact]
    public async Task FailedSwitch_RollsBackToStillUsableUdp_WithBackoff()
    {
        await using var h = new CarrierHarness();
        await h.StartAsync();
        await WarmLossyUdpAsync(h, 5);
        Assert.Equal(CarrierStage.Probing, h.Snapshot.Stage);
        h.Signals.ProbeUp = true;
        MakeFakeTcpGood(h);
        h.Executor.FailureForCall = (target, call) =>
            target == CarrierKind.FakeTcp && call == 2 ? new InvalidOperationException("fake-tcp unavailable") : null;

        await h.TickAsync(); // tick 6: switch to fake-tcp fails; rollback to still-usable UDP succeeds
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.ActiveCarrier);
        Assert.Null(h.Snapshot.TargetCarrier);
        Assert.Equal(CarrierBlockReason.None, h.Snapshot.BlockReason);
        Assert.Null(h.Snapshot.BlockDetail);
        Assert.Equal(CarrierDecisionKind.Rollback, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.LastDecision.From);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.LastDecision.To);
        Assert.Contains("rolled back to Udp", h.Snapshot.LastDecision.Reason);
        Assert.Equal("switching from Udp to FakeTcp failed: fake-tcp unavailable", h.Snapshot.LastError);
        Assert.Equal(6, h.Snapshot.TickCount);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.FakeTcp, CarrierKind.Udp);
        Assert.Equal(CarrierKind.Udp, h.Executor.Current);
        Assert.Equal(new[] { CarrierKind.FakeTcp }, h.Signals.StoppedProbes.ToArray());
        Assert.Null(h.Signals.ActiveProbe);
        Assert.Equal(2, h.Publisher.Snapshots.Count(s => s.Stage == CarrierStage.Switching && s.ActiveCarrier == CarrierKind.Udp));
        Assert.Contains(h.Publisher.Snapshots, s => s.Stage == CarrierStage.Switching && s.TargetCarrier == CarrierKind.Udp);
        Assert.DoesNotContain(h.Publisher.Snapshots, s => s.Stage == CarrierStage.Trial && s.Revision > 0 && s.TickCount == 6);

        // Rollback preserves UDP measurement history and backs off 5 ticks before probing again.
        await h.TickAsync(4); // ticks 7..10
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Single(h.Signals.StartedProbes);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.FakeTcp, CarrierKind.Udp);
        await h.TickAsync(); // tick 11: guard passes again -> probe restarts
        Assert.Equal(CarrierStage.Probing, h.Snapshot.Stage);
        Assert.Equal(2, h.Signals.StartedProbes.Count);
        Assert.Equal(11, h.Snapshot.TickCount);
        Assert.Equal(CarrierDecisionKind.Probe, h.Snapshot.LastDecision!.Kind);
    }

    [Fact]
    public async Task FailedSwitch_WithoutUsableCurrent_EntersBlocked_ThenRecovers()
    {
        await using var h = new CarrierHarness();
        h.Udp.Silent = true;
        h.Udp.DeliveredBytesDelta = 0;
        h.Udp.RttNanoseconds = 0;
        await h.StartAsync();
        await h.TickAsync(); // tick 1: silent UDP -> probe
        Assert.Equal(CarrierStage.Probing, h.Snapshot.Stage);
        h.Signals.ProbeUp = true;
        h.Executor.FailureForCall = (target, call) =>
            call == 2 ? new InvalidOperationException("fake-tcp bind failed") : null;
        await h.TickAsync(); // tick 2: fake-tcp probe up, but switching fails and UDP was measured unavailable
        Assert.Equal(CarrierStage.Blocked, h.Snapshot.Stage);
        Assert.Null(h.Snapshot.ActiveCarrier);
        Assert.Null(h.Snapshot.TargetCarrier);
        Assert.Equal(CarrierBlockReason.SwitchFailed, h.Snapshot.BlockReason);
        Assert.Contains("no carrier to roll back to", h.Snapshot.BlockDetail);
        Assert.Equal("switching from Udp to FakeTcp failed: fake-tcp bind failed", h.Snapshot.LastError);
        Assert.Equal(CarrierDecisionKind.Block, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.LastDecision.From);
        Assert.Null(h.Snapshot.LastDecision.To);
        Assert.Equal(2, h.Snapshot.TickCount);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.FakeTcp);
        Assert.Equal(new[] { CarrierKind.FakeTcp }, h.Signals.StoppedProbes.ToArray());

        // UDP is back: recovery sampling finds it reachable and switches.
        h.Udp.Silent = false;
        h.Udp.DeliveredBytesDelta = 1000;
        h.Udp.RttNanoseconds = 20 * Ms;
        await h.TickAsync(); // tick 3
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.ActiveCarrier);
        Assert.Equal(CarrierBlockReason.None, h.Snapshot.BlockReason);
        Assert.Null(h.Snapshot.BlockDetail);
        Assert.Null(h.Snapshot.LastError);
        Assert.Equal(CarrierDecisionKind.Recover, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.LastDecision.To);
        Assert.Equal(3, h.Snapshot.TickCount);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.FakeTcp, CarrierKind.Udp);
        Assert.Equal(new CarrierSampleRequest(CarrierKind.Udp, null, true), h.Signals.SampleRequests[^1]);
    }

    [Fact]
    public async Task InitialSwitchFailure_BlocksThenRecoversOnNextTick()
    {
        await using var h = new CarrierHarness();
        h.Executor.FailureForCall = (target, call) =>
            call == 1 ? new InvalidOperationException("udp bind failed") : null;
        await h.StartAsync();
        Assert.Equal(CarrierStage.Blocked, h.Snapshot.Stage);
        Assert.Null(h.Snapshot.ActiveCarrier);
        Assert.Null(h.Snapshot.TargetCarrier);
        Assert.Equal(CarrierBlockReason.InitialSwitchFailed, h.Snapshot.BlockReason);
        Assert.Equal("initial switch to Udp failed: udp bind failed", h.Snapshot.BlockDetail);
        Assert.Equal("initial switch to Udp failed: udp bind failed", h.Snapshot.LastError);
        Assert.Equal(CarrierDecisionKind.Block, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.LastDecision.To);
        Assert.Equal(0, h.Snapshot.TickCount);
        AssertCalls(h, CarrierKind.Udp);
        Assert.Empty(h.Signals.StartedProbes);
        Assert.Equal(CarrierStage.Starting, h.Publisher.Snapshots[0].Stage);
        Assert.Equal(CarrierStage.Blocked, h.Publisher.Snapshots[^1].Stage);
        Assert.Equal(h.Publisher.PublishCount, h.Publisher.Snapshots.Select(s => s.Revision).Distinct().Count());

        await h.TickAsync(); // tick 1: recovery sampling of UDP succeeds and the switch is retried
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.ActiveCarrier);
        Assert.Equal(CarrierBlockReason.None, h.Snapshot.BlockReason);
        Assert.Null(h.Snapshot.BlockDetail);
        Assert.Null(h.Snapshot.LastError);
        Assert.Equal(CarrierDecisionKind.Recover, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.LastDecision.To);
        Assert.Equal(1, h.Snapshot.TickCount);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.Udp);
        Assert.Equal(new CarrierSampleRequest(CarrierKind.Udp, null, true), h.Signals.SampleRequests[^1]);
    }

    [Fact]
    public async Task FailedConfirmReturn_RollsBackToFakeTcp()
    {
        await using var h = new CarrierHarness();
        await h.StartAsync();
        await WarmLossyUdpAsync(h, 5);
        h.Signals.ProbeUp = true;
        MakeFakeTcpGood(h);
        await h.TickAsync(); // tick 6 -> Trial on fake-tcp
        Assert.Equal(CarrierStage.Trial, h.Snapshot.Stage);
        await h.TickAsync(4); // ticks 7..10: fresh + three better ticks
        Assert.Equal(CarrierStage.Trial, h.Snapshot.Stage);
        h.Executor.FailureForCall = (target, call) =>
            target == CarrierKind.Udp && call == 3 ? new InvalidOperationException("udp switch failed") : null;
        await h.TickAsync(); // tick 11: trial completes, but switching back to UDP for confirmation fails
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.ActiveCarrier);
        Assert.Null(h.Snapshot.TargetCarrier);
        Assert.Equal(CarrierBlockReason.None, h.Snapshot.BlockReason);
        Assert.Equal(CarrierDecisionKind.Rollback, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.LastDecision.From);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.LastDecision.To);
        Assert.Contains("rolled back to FakeTcp", h.Snapshot.LastDecision.Reason);
        Assert.Equal("switching from FakeTcp to Udp failed: udp switch failed", h.Snapshot.LastError);
        Assert.Equal(11, h.Snapshot.TickCount);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.FakeTcp, CarrierKind.Udp, CarrierKind.FakeTcp);
        Assert.Equal(CarrierKind.FakeTcp, h.Executor.Current);
        Assert.Contains(h.Publisher.Snapshots, s =>
            s.Stage == CarrierStage.Switching && s.ActiveCarrier == CarrierKind.FakeTcp && s.TargetCarrier == CarrierKind.Udp && s.TickCount == 11);
        Assert.Contains(h.Publisher.Snapshots, s =>
            s.Stage == CarrierStage.Switching && s.ActiveCarrier == CarrierKind.FakeTcp && s.TargetCarrier == CarrierKind.FakeTcp && s.TickCount == 11);

        // The rolled-back fake-tcp stays active on subsequent ticks (fresh window, no immediate retry of the move).
        await h.TickAsync(3);
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.ActiveCarrier);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.FakeTcp, CarrierKind.Udp, CarrierKind.FakeTcp);
        Assert.Equal(14, h.Snapshot.TickCount);
    }

    [Fact]
    public async Task RollbackFailure_EntersBlocked_ThenRecovers()
    {
        await using var h = new CarrierHarness();
        await h.StartAsync();
        await WarmLossyUdpAsync(h, 5);
        h.Signals.ProbeUp = true;
        MakeFakeTcpGood(h);
        h.Executor.FailureForCall = (target, call) => call switch
        {
            2 => new InvalidOperationException("fake-tcp unavailable"),
            3 => new InvalidOperationException("udp rollback failed"),
            _ => null,
        };
        await h.TickAsync(); // tick 6: switch fails and the rollback switch fails too
        Assert.Equal(CarrierStage.Blocked, h.Snapshot.Stage);
        Assert.Null(h.Snapshot.ActiveCarrier);
        Assert.Null(h.Snapshot.TargetCarrier);
        Assert.Equal(CarrierBlockReason.RollbackFailed, h.Snapshot.BlockReason);
        Assert.Equal(
            "switch to FakeTcp failed (fake-tcp unavailable); rollback to Udp failed (udp rollback failed)",
            h.Snapshot.BlockDetail);
        Assert.Equal("switching from Udp to FakeTcp failed: fake-tcp unavailable", h.Snapshot.LastError);
        Assert.Equal(CarrierDecisionKind.Block, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.LastDecision.From);
        Assert.Null(h.Snapshot.LastDecision.To);
        Assert.Equal(6, h.Snapshot.TickCount);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.FakeTcp, CarrierKind.Udp);
        Assert.Equal(new[] { CarrierKind.FakeTcp }, h.Signals.StoppedProbes.ToArray());

        // Recovery sampling (Recovery=true) finds UDP delivering, and the next switch attempt succeeds.
        await h.TickAsync(); // tick 7
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.ActiveCarrier);
        Assert.Equal(CarrierBlockReason.None, h.Snapshot.BlockReason);
        Assert.Null(h.Snapshot.BlockDetail);
        Assert.Null(h.Snapshot.LastError);
        Assert.Equal(CarrierDecisionKind.Recover, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.LastDecision.To);
        Assert.Equal(7, h.Snapshot.TickCount);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.FakeTcp, CarrierKind.Udp, CarrierKind.Udp);
        Assert.Equal(new CarrierSampleRequest(CarrierKind.Udp, null, true), h.Signals.SampleRequests[^1]);
    }

    [Fact]
    public async Task RecoverySwitchFailure_StaysBlocked_ThenRecovers()
    {
        await using var h = new CarrierHarness();
        h.Udp.Silent = true;
        h.Udp.DeliveredBytesDelta = 0;
        h.Udp.RttNanoseconds = 0;
        h.FakeTcp.Silent = true;
        h.FakeTcp.DeliveredBytesDelta = 0;
        h.FakeTcp.RttNanoseconds = 0;
        await h.StartAsync();
        await h.TickAsync(3); // ticks 1..3 -> Blocked(AllCarriersUnavailable)
        Assert.Equal(CarrierStage.Blocked, h.Snapshot.Stage);
        Assert.Equal(CarrierBlockReason.AllCarriersUnavailable, h.Snapshot.BlockReason);
        string originalDetail = h.Snapshot.BlockDetail!;

        h.Udp.Silent = false;
        h.Udp.DeliveredBytesDelta = 1000;
        h.Udp.RttNanoseconds = 20 * Ms;
        h.Executor.FailureForCall = (target, call) =>
            call == 2 ? new InvalidOperationException("udp bind still busy") : null;
        await h.TickAsync(); // tick 4: UDP reachable, but the recovery switch fails
        Assert.Equal(CarrierStage.Blocked, h.Snapshot.Stage);
        Assert.Null(h.Snapshot.ActiveCarrier);
        Assert.Null(h.Snapshot.TargetCarrier);
        Assert.Equal(CarrierBlockReason.AllCarriersUnavailable, h.Snapshot.BlockReason);
        Assert.Equal(originalDetail + "; recovery switch to Udp failed: udp bind still busy", h.Snapshot.BlockDetail);
        Assert.Equal("recovery switch to Udp failed: udp bind still busy", h.Snapshot.LastError);
        Assert.Equal(CarrierDecisionKind.Block, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(4, h.Snapshot.TickCount);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.Udp);
        Assert.Contains(h.Publisher.Snapshots, s =>
            s.Stage == CarrierStage.Switching && s.ActiveCarrier is null && s.TargetCarrier == CarrierKind.Udp && s.TickCount == 4);

        // tick 5 probes fake-tcp (still silent); tick 6 wraps back to UDP and succeeds.
        await h.TickAsync();
        Assert.Equal(CarrierStage.Blocked, h.Snapshot.Stage);
        Assert.Equal(new CarrierSampleRequest(CarrierKind.FakeTcp, null, true), h.Signals.SampleRequests[^1]);
        await h.TickAsync();
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.ActiveCarrier);
        Assert.Equal(CarrierBlockReason.None, h.Snapshot.BlockReason);
        Assert.Null(h.Snapshot.BlockDetail);
        Assert.Null(h.Snapshot.LastError);
        Assert.Equal(CarrierDecisionKind.Recover, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(6, h.Snapshot.TickCount);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.Udp, CarrierKind.Udp);
    }

    [Fact]
    public async Task AutoWithUnsupportedFakeTcp_NeverPretendsToProbe_AndBlocksWhenUdpSilent()
    {
        await using var h = new CarrierHarness(fakeTcpSupported: false);
        await h.StartAsync();
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.False(h.Snapshot.FakeTcpSupported);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.ActiveCarrier);
        AssertCalls(h, CarrierKind.Udp);
        Assert.All(h.Publisher.Snapshots, s => Assert.False(s.FakeTcpSupported));

        MakeUdpLossy(h);
        await h.TickAsync(5); // AutoWire asks for a probe, but fake-tcp is unsupported on this platform
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Null(h.Snapshot.TargetCarrier);
        Assert.Empty(h.Signals.StartedProbes);
        Assert.Null(h.Signals.ActiveProbe);
        Assert.DoesNotContain(h.Publisher.Snapshots, s => s.Stage == CarrierStage.Probing);
        Assert.Equal(CarrierDecisionKind.Start, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(5, h.Snapshot.TickCount);
        AssertCalls(h, CarrierKind.Udp);

        await h.TickAsync(); // probe window tick 1: stays steady, no probe decision or target
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Null(h.Snapshot.TargetCarrier);
        Assert.Equal(CarrierDecisionKind.Start, h.Snapshot.LastDecision!.Kind);

        await h.TickAsync(); // probe window expires: Keep decision, still no probe calls and no switch
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierDecisionKind.Keep, h.Snapshot.LastDecision!.Kind);
        Assert.Contains("not supported", h.Snapshot.LastDecision.Reason);
        Assert.Equal(7, h.Snapshot.TickCount);
        Assert.Empty(h.Signals.StartedProbes);
        Assert.Empty(h.Signals.StoppedProbes);
        AssertCalls(h, CarrierKind.Udp);
        Assert.All(h.Publisher.Snapshots, s => Assert.DoesNotContain("probe for FakeTcp is up", s.LastDecision?.Reason ?? string.Empty));

        // Lossy UDP by itself is not a reason to fake a fallback; silence blocks fail-closed.
        h.Udp.Silent = true;
        h.Udp.DeliveredBytesDelta = 0;
        await h.TickAsync();
        Assert.Equal(CarrierStage.Blocked, h.Snapshot.Stage);
        Assert.Null(h.Snapshot.ActiveCarrier);
        Assert.Null(h.Snapshot.TargetCarrier);
        Assert.Equal(CarrierBlockReason.AllCarriersUnavailable, h.Snapshot.BlockReason);
        Assert.Contains("not supported", h.Snapshot.BlockDetail);
        Assert.Equal(CarrierDecisionKind.Block, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(8, h.Snapshot.TickCount);
        AssertCalls(h, CarrierKind.Udp);
        Assert.Empty(h.Signals.StartedProbes);

        // UDP itself returns: recovery uses only UDP and never reports fake-tcp as available.
        h.Udp.Silent = false;
        h.Udp.DeliveredBytesDelta = 1000;
        h.Udp.RttNanoseconds = 20 * Ms;
        h.Udp.Lossy = false;
        await h.TickAsync();
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.ActiveCarrier);
        Assert.Equal(CarrierBlockReason.None, h.Snapshot.BlockReason);
        Assert.Null(h.Snapshot.BlockDetail);
        Assert.Equal(CarrierDecisionKind.Recover, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.LastDecision.To);
        Assert.Equal(9, h.Snapshot.TickCount);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.Udp);
        Assert.Empty(h.Signals.StartedProbes);
    }

    [Fact]
    public async Task SamplingFailure_BlocksWithPortFailure_ThenRecovers()
    {
        await using var h = new CarrierHarness();
        await h.StartAsync();
        h.Signals.SampleHandler = (request, cancellationToken) =>
            ValueTask.FromException<CarrierSample>(new InvalidOperationException("sensor exploded"));
        await h.TickAsync(); // tick attempt: the sample source throws
        Assert.Equal(CarrierStage.Blocked, h.Snapshot.Stage);
        Assert.Null(h.Snapshot.ActiveCarrier);
        Assert.Null(h.Snapshot.TargetCarrier);
        Assert.Equal(CarrierBlockReason.PortFailure, h.Snapshot.BlockReason);
        Assert.Equal("sampling Udp failed: sensor exploded", h.Snapshot.BlockDetail);
        Assert.Equal(CarrierDecisionKind.Block, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.LastDecision.From);
        Assert.Equal(0, h.Snapshot.TickCount);
        AssertCalls(h, CarrierKind.Udp);
        Assert.Equal(new CarrierSampleRequest(CarrierKind.Udp, null, false), h.Signals.SampleRequests[^1]);

        h.Signals.SampleHandler = null;
        await h.TickAsync(); // tick 1: recovery sampling works and the coordinator leaves Blocked
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.ActiveCarrier);
        Assert.Equal(CarrierBlockReason.None, h.Snapshot.BlockReason);
        Assert.Null(h.Snapshot.BlockDetail);
        Assert.Null(h.Snapshot.LastError);
        Assert.Equal(CarrierDecisionKind.Recover, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(1, h.Snapshot.TickCount);
        AssertCalls(h, CarrierKind.Udp, CarrierKind.Udp);
        Assert.Equal(new CarrierSampleRequest(CarrierKind.Udp, null, true), h.Signals.SampleRequests[^1]);
    }
}
