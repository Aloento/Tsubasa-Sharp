namespace TsubasaSharp.Protocol.Tests;

public class SizeDiscoveryTests
{
    [Fact]
    public void Defaults_MatchUpstreamCoarseSizesAndThreeProbes()
    {
        var tracker = new SizeDiscoveryTracker();
        Assert.Equal(1452, tracker.ConfiguredMaxWire);
        Assert.Equal(1452, tracker.MaxWire);
        Assert.Equal(48, tracker.MinWire);
        Assert.Equal(3, tracker.Repeat);
        Assert.False(tracker.Window.IsActive);
        Assert.Equal(12, SizeDiscoveryTracker.DefaultProbeSizes.Count);
        Assert.Equal(64, SizeDiscoveryTracker.DefaultProbeSizes[0]);
        Assert.Equal(1400, SizeDiscoveryTracker.DefaultProbeSizes[^1]);

        var specs = tracker.BuildRequest();
        Assert.Equal(12, specs.Length);
        Assert.All(specs, s => Assert.Equal(3, s.Count));
        Assert.Equal(new SizeProbeSpec(64, 3), specs[0]);
        Assert.Equal(new SizeProbeSpec(1400, 3), specs[^1]);
    }

    [Fact]
    public void BuildRequest_ClampsToMtuDeduplicatesAndHonoursRepeat()
    {
        var tracker = new SizeDiscoveryTracker();
        var specs = tracker.BuildRequest([1, 64, 1452, 2000, 64, 0], 2);
        Assert.Equal(new[] { new SizeProbeSpec(48, 2), new SizeProbeSpec(64, 2), new SizeProbeSpec(1452, 2) }, specs);
        Assert.Throws<ArgumentOutOfRangeException>(() => tracker.BuildRequest(repeat: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => tracker.BuildRequest(repeat: 256));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SizeDiscoveryTracker(maxWire: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SizeDiscoveryTracker(maxWire: 65508));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SizeDiscoveryTracker(maxWire: 100, minWire: 101));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SizeDiscoveryTracker(repeat: 256));
    }

    [Fact]
    public void CoarseResults_SetConservativeWindow_ThenAllPassWidensToNone()
    {
        var tracker = new SizeDiscoveryTracker();
        SizeProbeOutcome[] round =
        [
            new(64, 3, 3), new(320, 3, 1), new(512, 3, 0), new(576, 3, 0),
            new(704, 3, 0), new(1152, 3, 2), new(1452, 3, 3),
        ];
        Assert.True(tracker.ApplyOutcomes(round));
        Assert.Equal(new SizeWindow(321, 704), tracker.Window);
        Assert.Equal(1452, tracker.MaxWire);

        SizeProbeOutcome[] allPass =
        [
            new(64, 3, 3), new(320, 3, 3), new(512, 3, 3), new(576, 3, 3),
            new(704, 3, 3), new(1152, 3, 3), new(1452, 3, 3),
        ];
        Assert.True(tracker.ApplyOutcomes(allPass));
        Assert.False(tracker.Window.IsActive);
        Assert.Equal(1452, tracker.MaxWire);
        Assert.False(tracker.ApplyOutcomes(allPass));
    }

    [Fact]
    public void FailureThroughCeiling_ExtendsWindowToConfiguredMaxWire()
    {
        var tracker = new SizeDiscoveryTracker();
        Assert.True(tracker.ApplyOutcomes([new(64, 3, 3), new(128, 3, 0), new(256, 3, 0)]));
        Assert.Equal(new SizeWindow(65, 1452), tracker.Window);
        Assert.Equal(1452, tracker.MaxWire);
        // Conservative window still leaves legal datagrams in the canonical SizingParams.
        new SizingParams(28, 3, 9, tracker.MaxWire, tracker.Window).Validate();
    }

    [Fact]
    public void InconclusiveRounds_DoNotChangePreviousShaping()
    {
        var tracker = new SizeDiscoveryTracker();
        Assert.False(tracker.ApplyOutcomes([new(64, 3, 0), new(128, 3, 3)])); // no pass->drop transition
        Assert.False(tracker.Window.IsActive);
        Assert.True(tracker.ApplyOutcomes([new(128, 3, 3), new(256, 3, 0), new(512, 3, 0), new(700, 3, 3)]));
        var window = tracker.Window;
        Assert.Equal(new SizeWindow(129, 512), window);
        Assert.False(tracker.ApplyOutcomes([new(64, 3, 0), new(128, 3, 0), new(200, 3, 3)]));
        Assert.Equal(window, tracker.Window);
        Assert.False(tracker.ApplyOutcomes([]));
        Assert.Equal(window, tracker.Window);
    }

    [Fact]
    public void LoweringMtu_RequiresFailedCeilingAndPassingProbeAboveWindow()
    {
        var tracker = new SizeDiscoveryTracker(maxWire: 1452);
        SizeProbeOutcome[] round =
        [
            new(128, 3, 3), new(256, 3, 0), new(512, 3, 3), new(1452, 3, 0),
        ];
        Assert.True(tracker.ApplyOutcomes(round));
        Assert.Equal(new SizeWindow(129, 256), tracker.Window);
        Assert.Equal(512, tracker.MaxWire);

        // Subsequent requests clamp to the lowered MTU.
        Assert.Equal(
            new[] { new SizeProbeSpec(64, 3), new SizeProbeSpec(400, 3), new SizeProbeSpec(512, 3) },
            tracker.BuildRequest([64, 400, 700, 1452]));

        // A ceiling pass restores the configured ceiling after the path widens again.
        SizeProbeOutcome[] next =
        [
            new(128, 3, 3), new(256, 3, 0), new(512, 3, 3), new(1452, 3, 3),
        ];
        Assert.True(tracker.ApplyOutcomes(next));
        Assert.Equal(1452, tracker.MaxWire);
        Assert.Equal(new SizeWindow(129, 256), tracker.Window);
    }

    [Fact]
    public void CoalescedProbes_AnyArrivalPasses_AndMalformedCountsThrow()
    {
        var tracker = new SizeDiscoveryTracker();
        // Three repeated probes: one arrival is enough to pass, mirroring Calibrator's >=1 rule.
        Assert.True(tracker.ApplyOutcomes([new(64, 3, 1), new(128, 3, 0), new(256, 3, 0)]));
        Assert.Equal(new SizeWindow(65, 1452), tracker.Window);
        Assert.Throws<ArgumentOutOfRangeException>(() => tracker.ApplyOutcomes([new(64, 0, 0)]));
        Assert.Throws<ArgumentOutOfRangeException>(() => tracker.ApplyOutcomes([new(64, 3, 4)]));
        Assert.Throws<ArgumentOutOfRangeException>(() => tracker.ApplyOutcomes([new(64, 256, 0)]));
        Assert.False(tracker.ApplyOutcomes([new(1, 3, 0), new(65507, 3, 3)])); // outside configured range ignored -> no outcomes
    }
}
