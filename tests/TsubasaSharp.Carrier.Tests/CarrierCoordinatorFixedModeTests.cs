using TsubasaSharp.Carrier;
using Xunit;

namespace TsubasaSharp.Carrier.Tests;

/// <summary>Fixed UDP / fixed fake-tcp modes only observe and fail closed; they never probe or switch.</summary>
public sealed class CarrierCoordinatorFixedModeTests
{
    private const long Ms = 1_000_000;

    private static void MakeLossy(CarrierHarness h, CarrierKind carrier)
    {
        FakeSignalSource.CarrierState state = h.Signals.StateOf(carrier);
        state.Lossy = true;
        state.DeliveredBytesDelta = 1000;
        state.RttNanoseconds = 20 * Ms;
    }

    [Fact]
    public async Task FixedUdp_KeepsLossyUdp_BlocksOnSilence_Recovers()
    {
        await using var h = new CarrierHarness(CarrierSelectionMode.Udp);
        await h.StartAsync();
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierSelectionMode.Udp, h.Snapshot.Mode);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.ActiveCarrier);
        Assert.Null(h.Snapshot.TargetCarrier);
        Assert.Equal(CarrierDecisionKind.Start, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.LastDecision.To);
        Assert.Equal(new[] { CarrierKind.Udp }, h.Executor.SwitchCalls.ToArray());
        Assert.Empty(h.Signals.StartedProbes);

        MakeLossy(h, CarrierKind.Udp);
        await h.TickAsync(10);
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.ActiveCarrier);
        Assert.Null(h.Snapshot.TargetCarrier);
        Assert.Equal(10, h.Snapshot.TickCount);
        Assert.Equal(CarrierDecisionKind.Start, h.Snapshot.LastDecision!.Kind);
        Assert.Empty(h.Signals.StartedProbes);
        Assert.Empty(h.Signals.StoppedProbes);
        Assert.Equal(new[] { CarrierKind.Udp }, h.Executor.SwitchCalls.ToArray());
        for (int i = 0; i < h.Signals.SampleRequests.Count; i++)
        {
            CarrierSampleRequest request = h.Signals.SampleRequests[i];
            Assert.Equal(CarrierKind.Udp, request.Carrier);
            Assert.Null(request.ProbeCarrier);
            Assert.False(request.Recovery);
        }
        Assert.Equal(10, h.Signals.SampleRequests.Count);

        // Delivering with loss is acceptable for a fixed carrier; silence is not: fail closed.
        h.Udp.Silent = true;
        h.Udp.DeliveredBytesDelta = 0;
        await h.TickAsync();
        Assert.Equal(CarrierStage.Blocked, h.Snapshot.Stage);
        Assert.Null(h.Snapshot.ActiveCarrier);
        Assert.Null(h.Snapshot.TargetCarrier);
        Assert.Equal(CarrierBlockReason.ConfiguredCarrierUnavailable, h.Snapshot.BlockReason);
        Assert.Equal("Udp is silent", h.Snapshot.BlockDetail);
        Assert.Equal(CarrierDecisionKind.Block, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.LastDecision.From);
        Assert.Null(h.Snapshot.LastDecision.To);
        Assert.Equal(11, h.Snapshot.TickCount);
        Assert.Equal(new[] { CarrierKind.Udp }, h.Executor.SwitchCalls.ToArray());
        Assert.Empty(h.Signals.StartedProbes);
        Assert.Equal(new CarrierSampleRequest(CarrierKind.Udp, null, false), h.Signals.SampleRequests[^1]);

        // The fixed carrier never switches: recovery samples the configured carrier with Recovery=true.
        h.Udp.Silent = false;
        h.Udp.DeliveredBytesDelta = 1000;
        h.Udp.RttNanoseconds = 20 * Ms;
        h.Udp.Lossy = false;
        await h.TickAsync();
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.ActiveCarrier);
        Assert.Null(h.Snapshot.TargetCarrier);
        Assert.Equal(CarrierBlockReason.None, h.Snapshot.BlockReason);
        Assert.Null(h.Snapshot.BlockDetail);
        Assert.Null(h.Snapshot.LastError);
        Assert.Equal(CarrierDecisionKind.Recover, h.Snapshot.LastDecision!.Kind);
        Assert.Null(h.Snapshot.LastDecision.From);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.LastDecision.To);
        Assert.Equal(12, h.Snapshot.TickCount);
        Assert.Equal(new[] { CarrierKind.Udp, CarrierKind.Udp }, h.Executor.SwitchCalls.ToArray());
        Assert.Equal(new CarrierSampleRequest(CarrierKind.Udp, null, true), h.Signals.SampleRequests[^1]);

        MakeLossy(h, CarrierKind.Udp);
        await h.TickAsync(5);
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.ActiveCarrier);
        Assert.Equal(17, h.Snapshot.TickCount);
        Assert.Equal(new[] { CarrierKind.Udp, CarrierKind.Udp }, h.Executor.SwitchCalls.ToArray());
        Assert.Empty(h.Signals.StartedProbes);
        Assert.Empty(h.Signals.StoppedProbes);
    }

    [Fact]
    public async Task FixedFakeTcp_StartsOnFakeTcp_KeepsLossy_BlocksOnSilence_Recovers()
    {
        await using var h = new CarrierHarness(CarrierSelectionMode.FakeTcp);
        await h.StartAsync();
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierSelectionMode.FakeTcp, h.Snapshot.Mode);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.ActiveCarrier);
        Assert.Null(h.Snapshot.TargetCarrier);
        Assert.Equal(CarrierDecisionKind.Start, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.LastDecision.To);
        Assert.Equal(new[] { CarrierKind.FakeTcp }, h.Executor.SwitchCalls.ToArray());
        Assert.Empty(h.Signals.StartedProbes);

        MakeLossy(h, CarrierKind.FakeTcp);
        await h.TickAsync(12);
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.ActiveCarrier);
        Assert.Equal(12, h.Snapshot.TickCount);
        Assert.Equal(CarrierDecisionKind.Start, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(new[] { CarrierKind.FakeTcp }, h.Executor.SwitchCalls.ToArray());
        Assert.Empty(h.Signals.StartedProbes);
        Assert.Empty(h.Signals.StoppedProbes);
        foreach (CarrierSampleRequest request in h.Signals.SampleRequests)
        {
            Assert.Equal(CarrierKind.FakeTcp, request.Carrier);
            Assert.Null(request.ProbeCarrier);
            Assert.False(request.Recovery);
        }

        h.FakeTcp.Silent = true;
        h.FakeTcp.DeliveredBytesDelta = 0;
        await h.TickAsync();
        Assert.Equal(CarrierStage.Blocked, h.Snapshot.Stage);
        Assert.Null(h.Snapshot.ActiveCarrier);
        Assert.Null(h.Snapshot.TargetCarrier);
        Assert.Equal(CarrierBlockReason.ConfiguredCarrierUnavailable, h.Snapshot.BlockReason);
        Assert.Equal("FakeTcp is silent", h.Snapshot.BlockDetail);
        Assert.Equal(CarrierDecisionKind.Block, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.LastDecision.From);
        Assert.Equal(13, h.Snapshot.TickCount);
        Assert.Equal(new[] { CarrierKind.FakeTcp }, h.Executor.SwitchCalls.ToArray());

        h.FakeTcp.Silent = false;
        h.FakeTcp.DeliveredBytesDelta = 1500;
        h.FakeTcp.RttNanoseconds = 10 * Ms;
        await h.TickAsync();
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.ActiveCarrier);
        Assert.Equal(CarrierBlockReason.None, h.Snapshot.BlockReason);
        Assert.Null(h.Snapshot.BlockDetail);
        Assert.Null(h.Snapshot.LastError);
        Assert.Equal(CarrierDecisionKind.Recover, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.LastDecision.To);
        Assert.Equal(14, h.Snapshot.TickCount);
        Assert.Equal(new[] { CarrierKind.FakeTcp, CarrierKind.FakeTcp }, h.Executor.SwitchCalls.ToArray());
        Assert.Equal(new CarrierSampleRequest(CarrierKind.FakeTcp, null, true), h.Signals.SampleRequests[^1]);
    }

    [Fact]
    public async Task FixedFakeTcp_Unsupported_StartsBlockedWithoutSwitchAttempt_AndStaysThere()
    {
        await using var h = new CarrierHarness(CarrierSelectionMode.FakeTcp, fakeTcpSupported: false);
        await h.StartAsync();
        Assert.Equal(CarrierStage.Blocked, h.Snapshot.Stage);
        Assert.Null(h.Snapshot.ActiveCarrier);
        Assert.Null(h.Snapshot.TargetCarrier);
        Assert.Equal(CarrierBlockReason.FakeTcpUnsupported, h.Snapshot.BlockReason);
        Assert.Equal("fake-tcp is not supported on this platform", h.Snapshot.BlockDetail);
        Assert.Null(h.Snapshot.LastError);
        Assert.Equal(CarrierDecisionKind.Block, h.Snapshot.LastDecision!.Kind);
        Assert.Null(h.Snapshot.LastDecision.From);
        Assert.Equal(0, h.Snapshot.TickCount);
        Assert.Equal(0, h.Executor.CallCount);
        Assert.Empty(h.Executor.SwitchCalls);
        Assert.Empty(h.Signals.StartedProbes);
        Assert.Equal(2, h.Publisher.PublishCount);
        Assert.Equal(CarrierStage.Starting, h.Publisher.Snapshots[0].Stage);
        Assert.Equal(CarrierStage.Blocked, h.Publisher.Snapshots[1].Stage);
        Assert.Equal(1, h.Time.LiveTimerCount);

        int publishes = h.Publisher.PublishCount;
        long sequence = h.Snapshot.LastDecision.Sequence;
        await h.TickAsync(); // unsupported fake-tcp: no recovery candidate, no sample, no publish, no tick count
        await h.TickAsync();
        Assert.Equal(CarrierStage.Blocked, h.Snapshot.Stage);
        Assert.Equal(0, h.Snapshot.TickCount);
        Assert.Equal(0, h.Executor.CallCount);
        Assert.Empty(h.Signals.SampleRequests);
        Assert.Equal(publishes, h.Publisher.PublishCount);
        Assert.Equal(sequence, h.Snapshot.LastDecision.Sequence);

        await h.Coordinator.StopAsync();
        Assert.Equal(CarrierStage.Stopped, h.Snapshot.Stage);
        Assert.Equal(CarrierBlockReason.None, h.Snapshot.BlockReason);
        Assert.Null(h.Snapshot.BlockDetail);
        Assert.Equal(CarrierStage.Stopped, h.Publisher.Snapshots[^1].Stage);
        Assert.Equal(CarrierDecisionKind.Stop, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(0, h.Executor.CallCount);
        Assert.Equal(0, h.Time.LiveTimerCount);
    }

    [Fact]
    public async Task FixedUdp_WorksWhenFakeTcpIsUnsupported()
    {
        await using var h = new CarrierHarness(CarrierSelectionMode.Udp, fakeTcpSupported: false);
        await h.StartAsync();
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.ActiveCarrier);
        Assert.False(h.Snapshot.FakeTcpSupported);
        MakeLossy(h, CarrierKind.Udp);
        await h.TickAsync(8);
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.ActiveCarrier);
        Assert.Equal(8, h.Snapshot.TickCount);
        Assert.Equal(CarrierDecisionKind.Start, h.Snapshot.LastDecision!.Kind);
        Assert.Empty(h.Signals.StartedProbes);
        Assert.Equal(new[] { CarrierKind.Udp }, h.Executor.SwitchCalls.ToArray());
    }
}
