namespace TsubasaSharp.Protocol.Tests;

public class SizeCalibrationTests
{
    private sealed class FakeClock
    {
        public TimeSpan Now;
    }

    private sealed class FakePath
    {
        public SizeWindow Window { get; init; } = new(312, 532);
        public int Mtu { get; init; } = 1452;
        public double Loss { get; init; }
        public Random Rng { get; init; } = new(99);
        public bool DropAll { get; set; }

        public bool Reachable(int wire) => wire <= Mtu && !Window.Contains(wire);

        public bool Arrives(int wire) =>
            !DropAll && Reachable(wire) && (Loss <= 0 || Rng.NextDouble() >= Loss);
    }

    private sealed class Rig
    {
        public Rig(SizeCalibrationSettings settings, FakePath? path = null)
        {
            Path = path ?? new FakePath();
            Cal = new SizeCalibrator(settings, Send, Results.Add);
        }

        public FakeClock Clock { get; } = new();
        public FakePath Path { get; }
        public SizeCalibrator Cal { get; }
        public List<(uint Generation, SizeProbeSpec[] Specs)> Requests { get; } = new();
        public List<SizeCalibrationResult> Results { get; } = new();
        public bool AutoRespond { get; set; } = true;
        public bool ThrowOnSend { get; set; }

        private void Send(uint generation, SizeProbeSpec[] specs)
        {
            Requests.Add((generation, specs.ToArray()));
            if (ThrowOnSend)
            {
                ThrowOnSend = false;
                throw new InvalidOperationException("send refused");
            }
            if (AutoRespond) Respond(generation, specs);
        }

        public void Respond(uint generation, SizeProbeSpec[] specs)
        {
            foreach (SizeProbeSpec spec in specs)
                for (int i = 0; i < spec.Count; i++)
                    if (Path.Arrives(spec.Size)) Cal.OnProbe(generation, spec.Size);
        }

        public bool Drive() => SizeCalibrationTests.Drive(Cal, ref Clock.Now);
    }

    private static bool Drive(SizeCalibrator calibrator, ref TimeSpan now)
    {
        long before = calibrator.CompletedRuns;
        for (int i = 0; i < 50_000; i++)
        {
            calibrator.Tick(now);
            if (calibrator.CompletedRuns > before) return true;
            if (calibrator.Phase == SizeCalibrationPhase.Idle && calibrator.CurrentGeneration == 0) return false;
            TimeSpan? due = calibrator.NextDue;
            if (due is null) return false;
            now = due.Value > now ? due.Value : now + TimeSpan.FromTicks(1);
        }
        throw new InvalidOperationException("calibration driver did not settle");
    }

    private static SizeCalibrationSettings Seeded(int seed, SizeCalibrationSettings? template = null) =>
        (template ?? new SizeCalibrationSettings()) with { Random = new Random(seed) };

    [Fact]
    public void CanonicalWindow_IsFoundToTheExactByte_AndScheduledAgain()
    {
        var rig = new Rig(Seeded(17));
        Assert.True(rig.Drive());

        SizeCalibrationResult result = Assert.Single(rig.Results);
        Assert.Equal(new SizeWindow(312, 532), result.Window);
        Assert.Equal(1452, result.MaxWire);
        Assert.True(result.Found);
        Assert.Equal(result.Window, rig.Cal.Window);
        Assert.Equal(1452, rig.Cal.MaxWire);
        Assert.True(rig.Cal.Found);
        Assert.Equal(1, rig.Cal.CompletedRuns);
        Assert.Equal(SizeCalibrationPhase.Idle, rig.Cal.Phase);
        Assert.Equal(0u, rig.Cal.CurrentGeneration);
        Assert.Null(rig.Cal.LastSendFailure);

        Assert.NotEmpty(rig.Requests);
        Assert.DoesNotContain(rig.Requests, r => r.Generation == 0);
        Assert.Equal(rig.Requests.Count, rig.Requests.Select(r => r.Generation).Distinct().Count());
        Assert.All(rig.Requests, r => Assert.All(r.Specs, s => Assert.True(s.Size > 0 && s.Count > 0)));
        // The edge questions reached the exact byte boundaries of the window.
        Assert.Contains(rig.Requests, r => r.Specs.Any(s => s.Size == 312));
        Assert.Contains(rig.Requests, r => r.Specs.Any(s => s.Size == 532));

        TimeSpan? due = rig.Cal.NextDue;
        Assert.NotNull(due);
        TimeSpan interval = rig.Cal.Settings.Interval;
        long ticks = (due!.Value - rig.Clock.Now).Ticks;
        Assert.True(ticks >= (long)(interval.Ticks * 0.8) - 2, "next run is due too early");
        Assert.True(ticks <= (long)(interval.Ticks * 1.2) + 2, "next run is due too late");
    }

    [Fact]
    public void AllPassingSizes_ProduceInactiveWindow_AndNotFound()
    {
        var rig = new Rig(Seeded(3), new FakePath { Window = new SizeWindow(0, 0), Mtu = 1452 });
        Assert.True(rig.Drive());

        SizeCalibrationResult result = Assert.Single(rig.Results);
        Assert.False(result.Found);
        Assert.False(result.Window.IsActive);
        Assert.Equal(new SizeWindow(0, 0), result.Window);
        Assert.Equal(1452, result.MaxWire);
        Assert.Equal(1, rig.Cal.CompletedRuns);
        Assert.False(rig.Cal.Found);
        Assert.Equal(0u, rig.Cal.CurrentGeneration);
        // Nothing failed confirmation and no MTU discovery was requested: one sweep only.
        Assert.Single(rig.Requests);
    }

    [Fact]
    public void MtuDiscovery_FindsTheLargestPassingWireSize()
    {
        var path = new FakePath { Window = new SizeWindow(312, 532), Mtu = 900 };
        var rig = new Rig(Seeded(5, new SizeCalibrationSettings { DiscoverMtu = true }), path);
        Assert.True(rig.Drive());

        SizeCalibrationResult result = Assert.Single(rig.Results);
        Assert.Equal(new SizeWindow(312, 532), result.Window);
        Assert.Equal(900, result.MaxWire);
        Assert.True(result.Found);
        Assert.Equal(900, rig.Cal.MaxWire);
        Assert.Contains(rig.Requests, r => r.Specs.Any(s => s.Size == 1452));
        Assert.Contains(rig.Requests, r => r.Specs.Any(s => s.Size == 533));
        Assert.Contains(rig.Requests, r => r.Specs.Any(s => s.Size == 900));
    }

    [Fact]
    public void MtuDiscovery_WhenTheCeilingPasses_KeepsTheConfiguredCeiling()
    {
        var rig = new Rig(
            Seeded(6, new SizeCalibrationSettings { DiscoverMtu = true }),
            new FakePath { Window = new SizeWindow(312, 532), Mtu = 1452 });
        Assert.True(rig.Drive());

        SizeCalibrationResult result = Assert.Single(rig.Results);
        Assert.Equal(new SizeWindow(312, 532), result.Window);
        Assert.Equal(1452, result.MaxWire);
        Assert.Contains(rig.Requests, r => r.Specs.Any(s => s.Size == 1452));
        // The ceiling question was the last one: no MTU floor/binary search followed it.
        Assert.Contains(rig.Requests[^1].Specs, s => s.Size == 1452);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(42)]
    public void LossyPath_ConfirmationFindsDropWindowExactly(int seed)
    {
        var path = new FakePath { Loss = 0.3, Rng = new Random(seed + 100) };
        var rig = new Rig(Seeded(seed), path);
        Assert.True(rig.Drive());

        SizeCalibrationResult result = Assert.Single(rig.Results);
        Assert.Equal(new SizeWindow(312, 532), result.Window);
        Assert.Equal(1452, result.MaxWire);
        Assert.True(result.Found);
        Assert.Equal(1, rig.Cal.CompletedRuns);
    }

    [Fact]
    public void ForgedStaleAndUnrequestedProbes_DoNotCount_AndDuplicatesAreBounded()
    {
        var rig = new Rig(Seeded(8));
        rig.AutoRespond = false;
        rig.Cal.Tick(rig.Clock.Now);
        Assert.Equal(SizeCalibrationPhase.Coarse, rig.Cal.Phase);
        var first = Assert.Single(rig.Requests);
        uint generation = first.Generation;
        Assert.NotEqual(0u, generation);
        Assert.Equal(generation, rig.Cal.CurrentGeneration);

        foreach (SizeProbeSpec spec in first.Specs)
        {
            rig.Cal.OnProbe(generation + 1, spec.Size);
            rig.Cal.OnProbe(generation + 1000, spec.Size);
        }
        Assert.DoesNotContain(first.Specs, s => s.Size == 65535);
        rig.Cal.OnProbe(generation, 65535);
        rig.Cal.OnProbe(0, 50); // a Look notice, not a probe count

        rig.Clock.Now = rig.Cal.NextDue!.Value;
        rig.Cal.Tick(rig.Clock.Now);
        Assert.Equal(0, rig.Cal.CompletedRuns);
        Assert.Equal(2, rig.Requests.Count);
        Assert.Equal(SizeCalibrationPhase.Coarse, rig.Cal.Phase);
        var second = rig.Requests[^1];
        Assert.NotEqual(generation, second.Generation);
        Assert.Equal(second.Generation, rig.Cal.CurrentGeneration);

        // Many copies of each reachable size: counts are capped at what was asked.
        foreach (SizeProbeSpec spec in second.Specs)
            for (int i = 0; i < spec.Count * 4; i++)
                if (rig.Path.Arrives(spec.Size)) rig.Cal.OnProbe(second.Generation, spec.Size);

        rig.Clock.Now = rig.Cal.NextDue!.Value;
        rig.Cal.Tick(rig.Clock.Now);
        Assert.Equal(0, rig.Cal.CompletedRuns);
        Assert.Equal(SizeCalibrationPhase.Confirm, rig.Cal.Phase);

        rig.AutoRespond = true;
        rig.Clock.Now = rig.Cal.NextDue!.Value;
        Assert.True(rig.Drive());
        Assert.Equal(new SizeWindow(312, 532), Assert.Single(rig.Results).Window);
        Assert.Equal(1, rig.Cal.CompletedRuns);
        // The Look received during the run was answered by that run and did not shortcut the interval.
        Assert.True((rig.Cal.NextDue!.Value - rig.Clock.Now).Ticks >= (long)(rig.Cal.Settings.Interval.Ticks * 0.8) - 2);
    }

    [Fact]
    public void WatchedMode_WaitsForLook_AndRepeatedLooksRespectReadiness()
    {
        bool watching = true;
        var rig = new Rig(
            Seeded(9, new SizeCalibrationSettings { Watched = () => watching }),
            new FakePath { Window = new SizeWindow(0, 0), Mtu = 1452 });
        rig.Cal.Tick(rig.Clock.Now);
        Assert.Empty(rig.Requests);
        Assert.Equal(0, rig.Cal.CompletedRuns);
        Assert.Null(rig.Cal.NextDue);

        rig.Cal.Look();
        Assert.True(rig.Drive());
        Assert.False(Assert.Single(rig.Results).Found);
        Assert.Equal(1, rig.Cal.CompletedRuns);
        Assert.Null(rig.Cal.NextDue); // nobody needs a run, and nothing is watched

        TimeSpan completedAt = rig.Clock.Now;
        rig.Cal.Look();
        rig.Cal.Tick(completedAt + TimeSpan.FromSeconds(1));
        Assert.Equal(1, rig.Cal.CompletedRuns);
        Assert.Single(rig.Requests);
        Assert.Equal(0u, rig.Cal.CurrentGeneration);
        Assert.Equal(completedAt + TimeSpan.FromSeconds(15), rig.Cal.NextDue);

        rig.Clock.Now = rig.Cal.NextDue!.Value;
        Assert.True(rig.Drive());
        Assert.Equal(2, rig.Cal.CompletedRuns);
        Assert.Equal(2, rig.Results.Count);
    }

    [Fact]
    public void WatchedMode_FoundWindow_ReschedulesWithoutLook()
    {
        bool watching = true;
        var rig = new Rig(Seeded(10, new SizeCalibrationSettings { Watched = () => watching }));
        rig.Cal.Look();
        Assert.True(rig.Drive());
        Assert.True(rig.Cal.Found);
        Assert.Equal(1, rig.Cal.CompletedRuns);

        TimeSpan? due = rig.Cal.NextDue;
        Assert.NotNull(due);
        long ticks = (due!.Value - rig.Clock.Now).Ticks;
        long interval = rig.Cal.Settings.Interval.Ticks;
        Assert.InRange(ticks, (long)(interval * 0.8) - 2, (long)(interval * 1.2) + 2);

        rig.Clock.Now = due.Value;
        Assert.True(rig.Drive());
        Assert.Equal(2, rig.Cal.CompletedRuns);
    }

    [Fact]
    public void FailedRun_KeepsLastResult_AndBacksOff()
    {
        var rig = new Rig(Seeded(11, new SizeCalibrationSettings { RoundTimeout = TimeSpan.FromMilliseconds(100) }));
        Assert.True(rig.Drive());
        Assert.Equal(new SizeWindow(312, 532), rig.Cal.Window);
        Assert.Equal(1, rig.Cal.CompletedRuns);
        int requestsBefore = rig.Requests.Count;

        rig.Path.DropAll = true;
        rig.Clock.Now = rig.Cal.NextDue!.Value;
        Assert.False(rig.Drive());
        Assert.Equal(1, rig.Cal.CompletedRuns);
        Assert.Equal(new SizeWindow(312, 532), rig.Cal.Window);
        Assert.True(rig.Cal.Found);
        Assert.Equal(SizeCalibrationPhase.Idle, rig.Cal.Phase);
        Assert.Equal(requestsBefore + 8, rig.Requests.Count); // eight coarse attempts
        Assert.Equal(rig.Clock.Now + TimeSpan.FromSeconds(15), rig.Cal.NextDue);

        rig.Clock.Now = rig.Cal.NextDue!.Value;
        Assert.False(rig.Drive());
        Assert.Equal(requestsBefore + 16, rig.Requests.Count);
        Assert.Equal(rig.Clock.Now + TimeSpan.FromSeconds(30), rig.Cal.NextDue);
        Assert.Equal(1, rig.Cal.CompletedRuns);
        Assert.Equal(new SizeWindow(312, 532), rig.Cal.Window);
    }

    [Fact]
    public void SendFailure_IsRecorded_AndRoundStillTimesOut()
    {
        var rig = new Rig(Seeded(12));
        rig.ThrowOnSend = true;
        rig.Cal.Tick(rig.Clock.Now);

        Assert.IsType<InvalidOperationException>(rig.Cal.LastSendFailure);
        Assert.Equal(SizeCalibrationPhase.Coarse, rig.Cal.Phase);
        Assert.Single(rig.Requests);
        Assert.Equal(rig.Clock.Now + rig.Cal.Settings.RoundTimeout, rig.Cal.NextDue);

        Assert.True(rig.Drive());
        Assert.Equal(new SizeWindow(312, 532), rig.Cal.Window);
        Assert.NotNull(rig.Cal.LastSendFailure);
    }

    [Fact]
    public async Task RunAsync_WaitsForLook_RejectsASecondRunner_AndStopsOnCancellation()
    {
        bool watching = true;
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var path = new FakePath { Window = new SizeWindow(0, 0), Mtu = 1452 };
        var settings = new SizeCalibrationSettings
        {
            Random = new Random(13),
            Watched = () => watching,
            Repeat = 1,
            RoundTimeout = TimeSpan.FromMilliseconds(25),
            Interval = TimeSpan.FromMinutes(1),
            Sizes = new[] { 64, 128, 256 },
        };
        SizeCalibrator? calibrator = null;
        calibrator = new SizeCalibrator(settings, (generation, specs) =>
        {
            sent.TrySetResult();
            foreach (SizeProbeSpec spec in specs)
                for (int i = 0; i < spec.Count; i++)
                    if (path.Arrives(spec.Size)) calibrator!.OnProbe(generation, spec.Size);
        });

        using var cts = new CancellationTokenSource();
        Task running = calibrator.RunAsync(cts.Token);
        await Task.Delay(60);
        Assert.False(sent.Task.IsCompleted);
        calibrator.Look();
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (calibrator.CompletedRuns == 0 && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.Equal(1, calibrator.CompletedRuns);
        Assert.False(calibrator.Found);
        Assert.Equal(SizeCalibrationPhase.Idle, calibrator.Phase);

        await Assert.ThrowsAsync<InvalidOperationException>(() => calibrator.RunAsync());
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void Settings_NormalizeDefaultsAndBounds()
    {
        var clamped = new SizeCalibrator(
            new SizeCalibrationSettings
            {
                Sizes = new[] { 0, -1, 2000 },
                Repeat = 0,
                RoundTimeout = TimeSpan.Zero,
                Interval = TimeSpan.Zero,
                MinWire = 0,
                MaxWire = 0,
            },
            (_, _) => { });
        Assert.Equal(3, clamped.Settings.Repeat);
        Assert.Equal(TimeSpan.FromMilliseconds(600), clamped.Settings.RoundTimeout);
        Assert.Equal(TimeSpan.FromMinutes(5), clamped.Settings.Interval);
        Assert.Equal(48, clamped.Settings.MinWire);
        Assert.Equal(1452, clamped.Settings.MaxWire);
        Assert.Equal(new[] { 1452 }, clamped.Settings.Sizes!.ToArray());

        var defaults = new SizeCalibrator(new SizeCalibrationSettings { Sizes = Array.Empty<int>() }, (_, _) => { });
        Assert.Equal(SizeCalibrationSettings.DefaultSizes.ToArray(), defaults.Settings.Sizes!.ToArray());

        var raised = new SizeCalibrator(
            new SizeCalibrationSettings { MinWire = 2000, MaxWire = 1000 },
            (_, _) => { });
        Assert.Equal(2000, raised.Settings.MinWire);
        Assert.Equal(2000, raised.Settings.MaxWire);

        var capped = new SizeCalibrator(
            new SizeCalibrationSettings { Interval = TimeSpan.FromSeconds(1), RoundTimeout = TimeSpan.FromSeconds(5) },
            (_, _) => { });
        Assert.Equal(TimeSpan.FromSeconds(1), capped.Settings.RoundTimeout);
    }

    [Fact]
    public void Responder_EmitsExactSizedProbes_CapsBursts_AndSendsLookNotices()
    {
        var frames = new List<byte[]>();
        var responder = new SizeProbeResponder(frames.Add, overhead: 28, maxProbesPerRequest: 8, random: new Random(5));
        var request = new SizeProbeRequest(77, new[] { new SizeProbeSpec(300, 3), new SizeProbeSpec(1400, 3), new SizeProbeSpec(10, 2) });
        int count = responder.Respond(request);
        Assert.Equal(6, count); // wire 10 is below the overhead and is skipped
        Assert.Equal(count, frames.Count);
        var sizes = new List<ushort>();
        foreach (byte[] frame in frames)
        {
            Assert.True(SizeProbeCodec.TryParseProbe(frame, out SizeProbeFrame? probe));
            SizeProbeFrame parsed = probe!.Value;
            Assert.Equal(77u, parsed.Generation);
            Assert.Equal(parsed.Size, frame.Length + 28);
            sizes.Add(parsed.Size);
            Assert.Contains(parsed.Size, new ushort[] { 300, 1400 });
        }
        Assert.Equal(3, sizes.Count(s => s == 300));
        Assert.Equal(3, sizes.Count(s => s == 1400));

        var cappedFrames = new List<byte[]>();
        var capped = new SizeProbeResponder(cappedFrames.Add, overhead: 28, maxProbesPerRequest: 8, random: new Random(6));
        int cappedCount = capped.Respond(new SizeProbeRequest(9, new[] { new SizeProbeSpec(300, 200) }));
        Assert.Equal(8, cappedCount);
        Assert.Equal(8, cappedFrames.Count);
        Assert.All(cappedFrames, f => Assert.Equal(300, f.Length + 28));

        var notices = new List<byte[]>();
        var noticeResponder = new SizeProbeResponder(notices.Add, overhead: 28, random: new Random(7));
        int noticeCount = noticeResponder.SendLookNotice();
        Assert.Equal(SizeProbeResponder.LookNoticeProbes, noticeCount);
        Assert.Equal(noticeCount, notices.Count);
        foreach (byte[] frame in notices)
        {
            Assert.True(SizeProbeCodec.TryParseProbe(frame, out SizeProbeFrame? probe));
            SizeProbeFrame parsed = probe!.Value;
            Assert.Equal(0u, parsed.Generation);
            Assert.InRange(parsed.Size, (ushort)100, (ushort)199);
            Assert.Equal(parsed.Size, frame.Length + 28);
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => noticeResponder.SendLookNotice(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => capped.SendLookNotice(9));
        Assert.Throws<ArgumentException>(() => responder.Respond(new SizeProbeRequest(1, null!)));
    }

    [Fact]
    public void BidirectionalRoundTrip_UsesRealFrames_AndFindsEachDirectionsWindow()
    {
        var forward = new FakePath { Window = new SizeWindow(312, 532), Rng = new Random(21) };
        var backward = new FakePath { Window = new SizeWindow(260, 420), Rng = new Random(22) };
        SizeCalibrator? client = null;
        SizeCalibrator? server = null;
        var serverResponder = new SizeProbeResponder(
            frame =>
            {
                Assert.True(SizeProbeCodec.TryParseProbe(frame, out SizeProbeFrame? probe));
                SizeProbeFrame parsed = probe!.Value;
                Assert.Equal(parsed.Size, frame.Length + 28);
                if (backward.Arrives(parsed.Size)) client!.OnProbe(parsed);
            },
            overhead: 28,
            random: new Random(31));
        var clientResponder = new SizeProbeResponder(
            frame =>
            {
                Assert.True(SizeProbeCodec.TryParseProbe(frame, out SizeProbeFrame? probe));
                SizeProbeFrame parsed = probe!.Value;
                Assert.Equal(parsed.Size, frame.Length + 28);
                if (forward.Arrives(parsed.Size)) server!.OnProbe(parsed);
            },
            overhead: 28,
            random: new Random(32));

        client = new SizeCalibrator(
            new SizeCalibrationSettings { Random = new Random(23), Watched = () => true },
            (generation, specs) =>
            {
                byte[] encoded = SizeProbeCodec.BuildProbeRequest(generation, specs);
                Assert.True(SizeProbeCodec.TryParseProbeRequest(encoded, out SizeProbeRequest? request));
                Assert.NotNull(request);
                Assert.Equal(generation, request!.Generation);
                serverResponder.Respond(request);
            });
        server = new SizeCalibrator(
            new SizeCalibrationSettings { Random = new Random(24), Watched = () => true },
            (generation, specs) =>
            {
                byte[] encoded = SizeProbeCodec.BuildProbeRequest(generation, specs);
                Assert.True(SizeProbeCodec.TryParseProbeRequest(encoded, out SizeProbeRequest? request));
                Assert.NotNull(request);
                Assert.Equal(generation, request!.Generation);
                clientResponder.Respond(request);
            });

        client.Look();
        server.Look();
        TimeSpan clientNow = TimeSpan.Zero;
        Assert.True(Drive(client, ref clientNow));
        // The client calibrates the server-to-client path on which its probes return.
        Assert.Equal(new SizeWindow(260, 420), client.Window);
        Assert.Equal(1, client.CompletedRuns);
        Assert.Equal(0, server.CompletedRuns);

        TimeSpan serverNow = TimeSpan.Zero;
        Assert.True(Drive(server, ref serverNow));
        Assert.Equal(new SizeWindow(312, 532), server.Window);
        Assert.Equal(1, server.CompletedRuns);
        Assert.True(client.Found);
        Assert.True(server.Found);
    }
}
