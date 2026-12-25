using TsubasaSharp.Carrier;
using Xunit;

namespace TsubasaSharp.Carrier.Tests;

/// <summary>
/// Lifecycle, cancellation, timer and concurrency tests for <see cref="CarrierCoordinator"/>.
/// Only virtual-time/deterministic primitives are used: no test sleeps, waits on wall-clock
/// timers, or touches real sockets.
/// </summary>
public sealed class CarrierCoordinatorLifecycleTests
{
    private const long Ms = 1_000_000;
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task StopBeforeStart_IsNoOp_AndDoesNotPreventStarting()
    {
        await using var h = new CarrierHarness();
        Assert.Equal(CarrierStage.Stopped, h.Snapshot.Stage);
        await h.Coordinator.StopAsync().WaitAsync(WaitLimit);
        Assert.Equal(CarrierStage.Stopped, h.Snapshot.Stage);
        Assert.Equal(0, h.Snapshot.Revision);
        Assert.Null(h.Snapshot.LastDecision);
        Assert.Equal(0, h.Publisher.PublishCount);
        Assert.Equal(0, h.Executor.CallCount);
        Assert.Equal(0, h.Time.LiveTimerCount);

        await h.StartAsync();
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.ActiveCarrier);
        await h.Coordinator.StopAsync();
    }

    [Fact]
    public async Task StartAsync_ConcurrentCallersShareOneStart_AndLaterStartIsIdempotent()
    {
        await using var h = new CarrierHarness();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Executor.Handler = (target, cancellationToken) =>
        {
            entered.TrySetResult();
            return new ValueTask(gate.Task);
        };

        Task[] starters = Enumerable.Range(0, 8).Select(_ => h.Coordinator.StartAsync()).ToArray();
        await entered.Task.WaitAsync(WaitLimit);
        Assert.Equal(CarrierStage.Starting, h.Snapshot.Stage);
        Assert.Equal(1, h.Executor.CallCount);
        Assert.All(starters, start => Assert.False(start.IsCompleted));

        gate.SetResult();
        await Task.WhenAll(starters).WaitAsync(WaitLimit);
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.ActiveCarrier);
        Assert.Equal(1, h.Executor.CallCount);
        Assert.Equal(new[] { CarrierKind.Udp }, h.Executor.SwitchCalls.ToArray());
        Assert.Equal(2, h.Publisher.PublishCount);
        Assert.Equal(1, h.Publisher.Snapshots.Count(s => s.Stage == CarrierStage.Starting));
        Assert.Equal(1, h.Publisher.Snapshots.Count(s => s.Stage == CarrierStage.Steady));
        Assert.Equal(1, h.Time.LiveTimerCount);

        await h.TickAsync();
        Assert.Equal(1, h.Snapshot.TickCount);
        int publishes = h.Publisher.PublishCount;
        await h.StartAsync(); // already running: no reset, no publish, no switch, no second timer
        Assert.Equal(1, h.Snapshot.TickCount);
        Assert.Equal(publishes, h.Publisher.PublishCount);
        Assert.Equal(1, h.Executor.CallCount);
        Assert.Equal(1, h.Time.LiveTimerCount);
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        await h.Coordinator.StopAsync();
    }

    [Fact]
    public async Task StartAsync_AlreadyCancelledToken_ThrowsWithoutStarting_ThenCanStart()
    {
        await using var h = new CarrierHarness();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.Coordinator.StartAsync(cts.Token));
        Assert.Equal(CarrierStage.Stopped, h.Snapshot.Stage);
        Assert.Equal(0, h.Snapshot.Revision);
        Assert.Null(h.Snapshot.ActiveCarrier);
        Assert.Equal(0, h.Executor.CallCount);
        Assert.Equal(0, h.Publisher.PublishCount);
        Assert.Equal(0, h.Time.LiveTimerCount);

        await h.StartAsync();
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.ActiveCarrier);
        Assert.Equal(0, h.Snapshot.TickCount);
        await h.Coordinator.StopAsync();
    }

    [Fact]
    public async Task StartAsync_CancellationDuringInitialSwitch_AbortsToStopped_AndAllowsRestart()
    {
        await using var h = new CarrierHarness();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Executor.Handler = (target, cancellationToken) =>
        {
            entered.TrySetResult();
            return new ValueTask(Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));
        };

        using var cts = new CancellationTokenSource();
        Task start = h.Coordinator.StartAsync(cts.Token);
        await entered.Task.WaitAsync(WaitLimit);
        Assert.Equal(CarrierStage.Starting, h.Snapshot.Stage);
        Assert.False(start.IsCompleted);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start.WaitAsync(WaitLimit));
        Assert.Equal(CarrierStage.Stopped, h.Snapshot.Stage);
        Assert.Null(h.Snapshot.ActiveCarrier);
        Assert.Null(h.Snapshot.LastDecision);
        Assert.Equal(CarrierStage.Stopped, h.Publisher.Snapshots[^1].Stage);
        Assert.Equal(1, h.Executor.CallCount);
        Assert.Equal(0, h.Time.LiveTimerCount);

        h.Executor.Handler = null;
        await h.StartAsync();
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.ActiveCarrier);
        Assert.Equal(0, h.Snapshot.TickCount);
        Assert.Equal(CarrierDecisionKind.Start, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(2, h.Executor.CallCount);
        Assert.Equal(1, h.Time.LiveTimerCount);
        await h.Coordinator.StopAsync();
    }

    [Fact]
    public async Task RunAsync_PreCancelledToken_ReturnsWithoutStarting()
    {
        await using var h = new CarrierHarness();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await h.Coordinator.RunAsync(cts.Token).WaitAsync(WaitLimit);
        Assert.Equal(CarrierStage.Stopped, h.Snapshot.Stage);
        Assert.Equal(0, h.Snapshot.Revision);
        Assert.Equal(0, h.Executor.CallCount);
        Assert.Equal(0, h.Publisher.PublishCount);
        Assert.Equal(0, h.Time.LiveTimerCount);
    }

    [Fact]
    public async Task RunAsync_CancellationStopsGracefully_AndConcurrentCallersJoinTheSameRun()
    {
        await using var h = new CarrierHarness();
        using var cts = new CancellationTokenSource();
        Task first = h.Coordinator.RunAsync(cts.Token);
        Task second = h.Coordinator.RunAsync(cts.Token);
        await h.WaitForSnapshotAsync(s => s.Stage == CarrierStage.Steady && s.TickCount == 0);
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        Assert.Equal(1, h.Executor.CallCount);
        Assert.Equal(1, h.Time.LiveTimerCount);

        cts.Cancel();
        await Task.WhenAll(first, second).WaitAsync(WaitLimit); // complete normally, no OperationCanceledException
        Assert.Equal(CarrierStage.Stopped, h.Snapshot.Stage);
        Assert.Null(h.Snapshot.ActiveCarrier);
        Assert.Equal(CarrierDecisionKind.Stop, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.LastDecision.From);
        Assert.Null(h.Snapshot.LastDecision.To);
        Assert.Equal(1, h.Executor.CallCount);
        Assert.Equal(0, h.Time.LiveTimerCount);
        Assert.Equal(CarrierStage.Stopped, h.Publisher.Snapshots[^1].Stage);
        Assert.Equal(1, h.Publisher.Snapshots.Count(s => s.Stage == CarrierStage.Stopped));
    }

    [Fact]
    public async Task RunAsync_CancellationDuringStartup_ReturnsNormally_AndLeavesCoordinatorStopped()
    {
        await using var h = new CarrierHarness();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Executor.Handler = (target, cancellationToken) =>
        {
            entered.TrySetResult();
            return new ValueTask(Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));
        };
        using var cts = new CancellationTokenSource();
        Task run = h.Coordinator.RunAsync(cts.Token);
        await entered.Task.WaitAsync(WaitLimit);
        Assert.Equal(CarrierStage.Starting, h.Snapshot.Stage);
        cts.Cancel();
        await run.WaitAsync(WaitLimit); // graceful shutdown on cancellation completes normally
        Assert.Equal(CarrierStage.Stopped, h.Snapshot.Stage);
        Assert.Null(h.Snapshot.ActiveCarrier);
        Assert.Equal(0, h.Snapshot.TickCount);
        Assert.Equal(CarrierStage.Stopped, h.Publisher.Snapshots[^1].Stage);
        Assert.Equal(1, h.Executor.CallCount);
        Assert.Equal(0, h.Time.LiveTimerCount);

        h.Executor.Handler = null;
        await h.StartAsync(); // the cancelled startup did not poison the coordinator
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(2, h.Executor.CallCount);
        await h.Coordinator.StopAsync();
    }

    [Fact]
    public async Task RunAsync_JoinsAlreadyRunningCoordinator_AndCancellationStopsIt()
    {
        await using var h = new CarrierHarness();
        await h.StartAsync();
        await h.TickAsync(2);
        using var cts = new CancellationTokenSource();
        Task run = h.Coordinator.RunAsync(cts.Token);
        Assert.False(run.IsCompleted);
        Assert.Equal(1, h.Executor.CallCount);
        Assert.Equal(2, h.Snapshot.TickCount);

        int publishes = h.Publisher.PublishCount;
        await h.TickAsync();
        Assert.Equal(3, h.Snapshot.TickCount);
        Assert.Equal(publishes + 1, h.Publisher.PublishCount);

        cts.Cancel();
        await run.WaitAsync(WaitLimit);
        Assert.Equal(CarrierStage.Stopped, h.Snapshot.Stage);
        Assert.Equal(CarrierDecisionKind.Stop, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.LastDecision.From);
        Assert.Equal(1, h.Executor.CallCount);
        Assert.Equal(0, h.Time.LiveTimerCount);
    }

    [Fact]
    public async Task StopAsync_ConcurrentCallersShareOneCleanup_AndLaterStopIsIdempotent()
    {
        await using var h = new CarrierHarness();
        await h.StartAsync();
        await h.TickAsync(2);
        Assert.Equal(2, h.Snapshot.TickCount);

        Task[] stops = Enumerable.Range(0, 4).Select(_ => h.Coordinator.StopAsync()).ToArray();
        await Task.WhenAll(stops).WaitAsync(WaitLimit);
        Assert.Equal(CarrierStage.Stopped, h.Snapshot.Stage);
        Assert.Null(h.Snapshot.ActiveCarrier);
        Assert.Null(h.Snapshot.TargetCarrier);
        Assert.Equal(CarrierBlockReason.None, h.Snapshot.BlockReason);
        Assert.Equal(CarrierDecisionKind.Stop, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.LastDecision.From);
        Assert.Null(h.Snapshot.LastDecision.To);
        Assert.Equal(1, h.Publisher.Snapshots.Count(s => s.Stage == CarrierStage.Stopping));
        Assert.Equal(1, h.Publisher.Snapshots.Count(s => s.Stage == CarrierStage.Stopped));
        Assert.Equal(CarrierStage.Stopped, h.Publisher.Snapshots[^1].Stage);
        Assert.Equal(0, h.Time.LiveTimerCount);

        int publishes = h.Publisher.PublishCount;
        long revision = h.Snapshot.Revision;
        await h.Coordinator.StopAsync();
        Assert.Equal(publishes, h.Publisher.PublishCount);
        Assert.Equal(revision, h.Snapshot.Revision);
        Assert.Equal(CarrierStage.Stopped, h.Snapshot.Stage);
    }

    [Fact]
    public async Task StopAsync_CancellationToken_CancelsOnlyTheCallerWait_ShutdownContinues()
    {
        await using var h = new CarrierHarness();
        await h.StartAsync();
        h.Udp.Silent = true;
        h.Udp.DeliveredBytesDelta = 0;
        h.Signals.ProbeUp = true;
        await h.TickAsync(); // tick 1: silent UDP -> probe fake-tcp
        Assert.Equal(CarrierStage.Probing, h.Snapshot.Stage);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Executor.Handler = (target, cancellationToken) =>
        {
            entered.TrySetResult();
            return new ValueTask(release.Task);
        };
        ValueTask tick = h.Coordinator.TickAsync();
        await entered.Task.WaitAsync(WaitLimit);
        Assert.Equal(CarrierStage.Switching, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.FakeTcp, h.Snapshot.TargetCarrier);

        using var cts = new CancellationTokenSource();
        Task stop = h.Coordinator.StopAsync(cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stop.WaitAsync(WaitLimit));
        // Cancellation only abandoned this caller's wait; the coordinator is still shutting down
        // behind the in-flight switch and has not reported Stopped yet.
        Assert.Equal(CarrierStage.Switching, h.Snapshot.Stage);
        Assert.Equal(0, h.Time.LiveTimerCount);
        Assert.DoesNotContain(h.Publisher.Snapshots, s => s.Stage == CarrierStage.Stopped);

        release.SetResult();
        await tick.AsTask().WaitAsync(WaitLimit); // the in-flight tick ends quietly on shutdown
        await h.Coordinator.StopAsync().WaitAsync(WaitLimit); // a later caller joins the shutdown and waits for cleanup
        Assert.Equal(CarrierStage.Stopped, h.Snapshot.Stage);
        Assert.Null(h.Snapshot.ActiveCarrier);
        Assert.Equal(CarrierDecisionKind.Stop, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.LastDecision.From);
        Assert.Equal(CarrierStage.Stopped, h.Publisher.Snapshots[^1].Stage);
        Assert.Equal(1, h.Publisher.Snapshots.Count(s => s.Stage == CarrierStage.Stopping));
        Assert.Equal(1, h.Publisher.Snapshots.Count(s => s.Stage == CarrierStage.Stopped));
        Assert.Equal(2, h.Executor.CallCount); // initial Udp + the in-flight FakeTcp attempt
        Assert.Single(h.Signals.StartedProbes);
        Assert.Equal(CarrierKind.FakeTcp, h.Signals.StartedProbes[0]);
        Assert.Equal(new[] { CarrierKind.FakeTcp }, h.Signals.StoppedProbes.ToArray());
    }

    [Fact]
    public async Task TickAsync_BeforeStartAndAfterStop_ThrowsInvalidOperation_WithoutSideEffects()
    {
        await using var h = new CarrierHarness();
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Coordinator.TickAsync().AsTask());
        Assert.Equal(0, h.Publisher.PublishCount);
        Assert.Equal(0, h.Executor.CallCount);

        await h.StartAsync();
        await h.Coordinator.TickAsync();
        Assert.Equal(1, h.Snapshot.TickCount);
        await h.Coordinator.StopAsync();
        Assert.Equal(CarrierStage.Stopped, h.Snapshot.Stage);
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Coordinator.TickAsync().AsTask());
        Assert.Equal(CarrierStage.Stopped, h.Snapshot.Stage);
        Assert.Equal(1, h.Snapshot.TickCount);
    }

    [Fact]
    public async Task ConcurrentManualTicks_AreSerialized_EachCountedExactlyOnce()
    {
        await using var h = new CarrierHarness();
        await h.StartAsync();
        h.Signals.SampleHandler = async (request, cancellationToken) =>
        {
            await Task.Yield();
            return new CarrierSample(1000, 20 * Ms, false, false, false);
        };

        Task[] ticks = Enumerable.Range(0, 10).Select(_ => h.Coordinator.TickAsync().AsTask()).ToArray();
        await Task.WhenAll(ticks).WaitAsync(WaitLimit);
        Assert.Equal(10, h.Snapshot.TickCount);
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.ActiveCarrier);
        Assert.Equal(new[] { CarrierKind.Udp }, h.Executor.SwitchCalls.ToArray());
        Assert.Equal(10, h.Signals.SampleRequests.Count);
        Assert.All(h.Signals.SampleRequests, request => Assert.Equal(CarrierKind.Udp, request.Carrier));
        Assert.Equal(
            Enumerable.Range(1, 10).Select(i => (long)i).ToArray(),
            h.Publisher.Snapshots.Where(s => s.TickCount > 0).Select(s => s.TickCount).ToArray());
        Assert.Equal(10, h.Publisher.Snapshots.Count(s => s.TickCount > 0));
        await h.Coordinator.StopAsync();
    }

    [Fact]
    public async Task VirtualTimers_DriveTicksAtTwoSecondCadence_WithVirtualTimestamps()
    {
        await using var h = new CarrierHarness(fireTimers: true);
        await h.StartAsync();
        Assert.Equal(0, h.Snapshot.TickCount);
        Assert.Equal(1, h.Time.LiveTimerCount);
        DateTimeOffset start = h.Time.GetUtcNow();
        int published = h.Publisher.PublishCount;

        h.Time.Advance(TimeSpan.FromMilliseconds(1999));
        Assert.Equal(0, h.Snapshot.TickCount); // timer is not due yet: no real sleeping needed
        Assert.Empty(h.Signals.SampleRequests);
        h.Time.Advance(TimeSpan.FromMilliseconds(1));
        CarrierSnapshot first = await h.WaitForSnapshotAsync(s => s.TickCount == 1, published);
        Assert.Equal(start.AddSeconds(2), first.UpdatedAt);
        Assert.Equal(CarrierStage.Steady, first.Stage);
        Assert.Equal(CarrierKind.Udp, first.ActiveCarrier);
        Assert.Equal(CarrierDecisionKind.Start, first.LastDecision!.Kind);
        Assert.NotNull(first.LastMeasurement);
        CarrierMeasurement measurement = first.LastMeasurement!.Value;
        Assert.Equal(CarrierKind.Udp, measurement.Carrier);
        Assert.Equal((ulong)1000, measurement.DeliveredBytesDelta);
        Assert.Equal(20 * Ms, measurement.RttNanoseconds);
        Assert.False(measurement.Lossy);
        Assert.False(measurement.Silent);
        Assert.Equal(1, h.Snapshot.TickCount);
        Assert.Equal(1, h.Publisher.PublishCount - published);

        int beforeSecond = h.Publisher.PublishCount;
        h.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, h.Snapshot.TickCount);
        h.Time.Advance(TimeSpan.FromSeconds(1));
        CarrierSnapshot second = await h.WaitForSnapshotAsync(s => s.TickCount == 2, beforeSecond);
        Assert.Equal(start.AddSeconds(4), second.UpdatedAt);
        Assert.Equal(start.AddSeconds(4), h.Time.GetUtcNow());
        Assert.Equal(new[] { 1L, 2L }, h.Publisher.Snapshots.Where(s => s.TickCount > 0).Select(s => s.TickCount).ToArray());
        Assert.Equal(2, h.Signals.SampleRequests.Count);

        for (int i = 1; i < h.Publisher.Snapshots.Count; i++)
        {
            Assert.True(h.Publisher.Snapshots[i].Revision > h.Publisher.Snapshots[i - 1].Revision);
            Assert.True(h.Publisher.Snapshots[i].UpdatedAt >= h.Publisher.Snapshots[i - 1].UpdatedAt);
        }

        await h.Coordinator.StopAsync().WaitAsync(WaitLimit);
        Assert.Equal(CarrierStage.Stopped, h.Snapshot.Stage);
        Assert.Equal(0, h.Time.LiveTimerCount);
        h.Time.Advance(TimeSpan.FromSeconds(10)); // a disposed timer must not tick after stop
        Assert.Equal(2, h.Snapshot.TickCount);
        Assert.Equal(2, h.Signals.SampleRequests.Count);
    }

    [Fact]
    public async Task RestartAfterStop_StartsAFreshWindow_WithMonotonicRevisionAndDecisionLog()
    {
        await using var h = new CarrierHarness();
        await h.StartAsync();
        h.Udp.Lossy = true;
        await h.TickAsync(5);
        Assert.Equal(CarrierStage.Probing, h.Snapshot.Stage);
        Assert.Equal(5, h.Snapshot.TickCount);
        Assert.Equal(CarrierKind.FakeTcp, h.Signals.ActiveProbe);

        long decisionBeforeStop = h.Snapshot.LastDecision!.Sequence;
        await h.Coordinator.StopAsync();
        long revisionAtStop = h.Snapshot.Revision;
        Assert.Equal(CarrierStage.Stopped, h.Snapshot.Stage);
        Assert.Null(h.Snapshot.ActiveCarrier);
        Assert.Equal(CarrierDecisionKind.Stop, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.LastDecision.From);
        Assert.True(h.Snapshot.LastDecision.Sequence > decisionBeforeStop);
        Assert.Equal(new[] { CarrierKind.FakeTcp }, h.Signals.StoppedProbes.ToArray());
        Assert.Null(h.Signals.ActiveProbe);

        h.Udp.Lossy = false;
        await h.StartAsync();
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(CarrierKind.Udp, h.Snapshot.ActiveCarrier);
        Assert.Null(h.Snapshot.TargetCarrier);
        Assert.Equal(0, h.Snapshot.TickCount);
        Assert.Equal(CarrierDecisionKind.Start, h.Snapshot.LastDecision!.Kind);
        Assert.True(h.Snapshot.Revision > revisionAtStop);
        Assert.True(h.Snapshot.LastDecision.Sequence > decisionBeforeStop);
        Assert.Equal(new[] { CarrierKind.Udp, CarrierKind.Udp }, h.Executor.SwitchCalls.ToArray());
        Assert.Equal(1, h.Time.LiveTimerCount);

        // A restarted run has a fresh AutoWire window: no stale probe state or tick history leaks over.
        await h.TickAsync();
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(1, h.Snapshot.TickCount);
        Assert.Equal(CarrierDecisionKind.Start, h.Snapshot.LastDecision!.Kind);
        Assert.Single(h.Signals.StartedProbes);
        await h.TickAsync(4);
        Assert.Equal(CarrierStage.Steady, h.Snapshot.Stage);
        Assert.Equal(5, h.Snapshot.TickCount);
        Assert.Single(h.Signals.StartedProbes);
        await h.Coordinator.StopAsync();
    }

    [Fact]
    public async Task DisposeAsync_IsIdempotent_AndBlocksFurtherStartRunTick()
    {
        var h = new CarrierHarness();
        await h.StartAsync();
        await h.TickAsync(2);
        await h.Coordinator.DisposeAsync().AsTask().WaitAsync(WaitLimit);
        Assert.Equal(CarrierStage.Stopped, h.Snapshot.Stage);
        Assert.Null(h.Snapshot.ActiveCarrier);
        Assert.Equal(CarrierDecisionKind.Stop, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(0, h.Time.LiveTimerCount);

        await h.Coordinator.DisposeAsync().AsTask().WaitAsync(WaitLimit); // second dispose is a no-op
        await h.Coordinator.StopAsync().WaitAsync(WaitLimit); // Stop stays safe after dispose
        await Assert.ThrowsAsync<ObjectDisposedException>(() => h.Coordinator.StartAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => h.Coordinator.RunAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => h.Coordinator.TickAsync().AsTask());
        Assert.Equal(CarrierStage.Stopped, h.Snapshot.Stage);
        Assert.Equal(CarrierStage.Stopped, h.Publisher.Snapshots[^1].Stage);
        Assert.Equal(1, h.Publisher.Snapshots.Count(s => s.Stage == CarrierStage.Stopped));
        await h.DisposeAsync(); // harness disposal delegates to the already disposed coordinator
    }

    [Fact]
    public async Task ObserverFailures_AreIsolated_FromDecisionsAndShutdown()
    {
        await using var h = new CarrierHarness();
        var seen = new List<CarrierSnapshot>();
        var decisions = new List<CarrierDecision>();
        h.Coordinator.Changed += _ => throw new InvalidOperationException("ui failed");
        h.Coordinator.DecisionMade += _ => throw new InvalidOperationException("metrics failed");
        h.Coordinator.Changed += seen.Add;
        h.Coordinator.DecisionMade += decisions.Add;

        await h.StartAsync();
        Assert.Equal(2, seen.Count); // Starting + Steady, even though the first Changed handler throws
        Assert.Single(decisions);
        Assert.Equal(CarrierDecisionKind.Start, decisions[0].Kind);

        h.Udp.Lossy = true;
        h.Publisher.ThrowOnPublish = true;
        await h.TickAsync(5); // StartProbe decision, but the state publisher throws
        Assert.Equal(CarrierStage.Probing, h.Snapshot.Stage);
        Assert.Equal(CarrierDecisionKind.Probe, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(new[] { CarrierKind.FakeTcp }, h.Signals.StartedProbes.ToArray());
        Assert.Equal(5, h.Snapshot.TickCount);
        Assert.Equal(2, decisions.Count);
        Assert.Contains(seen, s => s.Stage == CarrierStage.Probing && s.LastDecision!.Kind == CarrierDecisionKind.Probe);

        h.Publisher.ThrowOnPublish = false;
        await h.TickAsync(); // the loop keeps working once the publisher recovers
        Assert.Equal(6, h.Snapshot.TickCount);
        Assert.Equal(CarrierStage.Probing, h.Snapshot.Stage);
        Assert.Equal(CarrierStage.Probing, h.Publisher.Snapshots[^1].Stage);
        await h.Coordinator.StopAsync().WaitAsync(WaitLimit);
        Assert.Equal(CarrierStage.Stopped, h.Snapshot.Stage);
        Assert.Equal(CarrierStage.Stopped, h.Publisher.Snapshots[^1].Stage);
        Assert.Equal(CarrierDecisionKind.Stop, h.Snapshot.LastDecision!.Kind);
        Assert.Equal(new[] { CarrierKind.FakeTcp }, h.Signals.StoppedProbes.ToArray());
    }
}
