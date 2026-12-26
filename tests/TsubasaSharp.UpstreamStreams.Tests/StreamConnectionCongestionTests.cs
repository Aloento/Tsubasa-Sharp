using Xunit;

namespace TsubasaSharp.UpstreamStreams.Tests;

/// <summary>
/// Deterministic StreamConnection wiring tests: a manual clock and synthetic TALLY or OPEN
/// packets make report classification, window/pacing decisions, idle restarts, and admission
/// limits observable without real sockets or timers.
/// </summary>
public sealed class StreamConnectionCongestionTests
{
    private sealed class TestClock { public long Now; }

    private static StreamConnection CreateConnection(TestClock clock, List<byte[]>? sent = null) =>
        new(new StreamConnectionOptions { NowMilliseconds = () => clock.Now },
            packet => sent?.Add(packet.ToArray()));

    private static void DeliverTally(StreamConnection connection, ulong largest, ulong settled, ulong next,
        IReadOnlyList<TallyStripe>? stripes = null)
    {
        connection.ReceivePacket(StreamPacket.ReportOnly(
            new TallyFrame(largest, settled, next, stripes ?? Array.Empty<TallyStripe>())).Encode());
    }

    [Fact]
    public async Task DeliveryReportFeedsRttDeliveryRateAndStartupPacing()
    {
        TestClock clock = new();
        List<byte[]> sent = new();
        StreamConnection connection = CreateConnection(clock, sent);
        StreamChannel channel = connection.Open("echo");
        await channel.WriteAsync(new byte[8 * StreamProtocol.DefaultMaxPacketSize]);
        ulong last = connection.LastSentPacketNumber;
        long initialWindow = connection.CongestionWindow;
        Assert.True(last > 1, "the open and data writes should produce several packets");

        clock.Now = 150;
        DeliverTally(connection, last, last + 1, last + 1);

        Assert.Equal(150d, connection.SmoothedRoundTripMilliseconds, 3);
        Assert.InRange(connection.MinimumRoundTripMilliseconds, 150d, 151d);
        Assert.Equal(CongestionControlPhase.Startup, connection.CongestionPhase);
        Assert.Equal(2.0, connection.PacingGain, 3);
        Assert.True(connection.CongestionWindow > initialWindow,
            $"acked delivery should grow startup window: {connection.CongestionWindow} vs {initialWindow}");
        Assert.True(connection.EstimatedBandwidthBytesPerSecond > 0);
        Assert.True(connection.BdpBytes > 0);
        Assert.Equal(connection.EstimatedBandwidthBytesPerSecond * 2.0, connection.PacingRateBytesPerSecond, 2);
        Assert.True(connection.IsApplicationLimited,
            "the writer stopped with no queued data below the window");
        Assert.Contains(sent, packet => StreamPacket.Parse(packet).Frames.Any(frame => frame is AckFrequencyFrame));
    }

    [Fact]
    public async Task MeasuredBurstLossHalvesWindowEntersRecoveryAndPausesSending()
    {
        TestClock clock = new();
        StreamConnection connection = CreateConnection(clock);
        StreamChannel channel = connection.Open("echo");
        await channel.WriteAsync(new byte[6 * StreamProtocol.DefaultMaxPacketSize]);
        ulong lastBefore = connection.LastSentPacketNumber;
        long windowBefore = connection.CongestionWindow;
        Assert.True(lastBefore >= 4, "expected an open plus several data packets");

        clock.Now = 150;
        // Next=0 says none of the numbered packets arrived; Settled retires all of them as lost.
        DeliverTally(connection, lastBefore, lastBefore + 1, 0);

        Assert.Equal(PathLossKind.Burst, connection.LastLossKind);
        Assert.Equal(CongestionControlPhase.Recovery, connection.CongestionPhase);
        Assert.Equal(1, connection.LossSpellCount);
        Assert.Equal(windowBefore / 2, connection.CongestionWindow);
        Assert.Equal(0.6, connection.PacingGain, 3);
        Assert.Equal(lastBefore, connection.LastSentPacketNumber);

        // The pacer was cleared for the loss spell. With the RTT still inside the recovery hold,
        // advancing time refills its budget and emits the replacement packets queued above.
        clock.Now = 260;
        connection.Tick();
        Assert.Equal(CongestionControlPhase.Recovery, connection.CongestionPhase);
        Assert.True(connection.LastSentPacketNumber > lastBefore,
            "recovery pacer did not resume sending after time advanced");
    }

    [Fact]
    public async Task IdleResumeGrantsBoundedRestartBurstAndReentersStartup()
    {
        TestClock clock = new();
        StreamConnection connection = CreateConnection(clock);
        StreamChannel channel = connection.Open("echo");
        await channel.WriteAsync(new byte[2 * StreamProtocol.DefaultMaxPacketSize]);
        ulong last = connection.LastSentPacketNumber;
        clock.Now = 120;
        DeliverTally(connection, last, last + 1, last + 1);
        Assert.True(connection.IsApplicationLimited);
        Assert.Equal(0L, connection.RestartCount);

        await channel.WriteAsync(new byte[200]);
        Assert.Equal(0L, connection.RestartCount);
        ulong afterShortWrite = connection.LastSentPacketNumber;

        clock.Now = 600; // idle for 480 ms, above both the 200 ms floor and 2*minRtt
        long windowBeforeRestart = connection.CongestionWindow;
        await channel.WriteAsync(new byte[4096]);

        long expectedBurst = Math.Min(windowBeforeRestart, 10L * StreamProtocol.DefaultMaxPacketSize);
        Assert.Equal(1L, connection.RestartCount);
        Assert.Equal(expectedBurst, connection.LastRestartBurstBytes);
        Assert.Equal(CongestionControlPhase.Startup, connection.CongestionPhase);
        Assert.Equal(2.0, connection.PacingGain, 3);
        Assert.True(connection.LastSentPacketNumber > afterShortWrite,
            "restart credit should allow new data to be emitted without waiting for an ACK");
    }

    [Fact]
    public async Task RaisedDefaultWindowsAreAdvertisedAndUnknownPeerStartsOnBaselineLimits()
    {
        TestClock clock = new();
        List<byte[]> sent = new();
        StreamConnection connection = CreateConnection(clock, sent);
        Assert.Equal(StreamProtocol.BaselineStreamWindow, connection.PeerStreamWindowBytes);
        Assert.Equal(StreamProtocol.BaselineConnectionWindow, connection.PeerConnectionWindowBytes);

        StreamChannel channel = connection.Open("echo");
        await channel.WriteAsync(new byte[128]);
        StreamPacket first = StreamPacket.Parse(sent[0]);
        Assert.Equal(new OpenFrame(1UL, "echo"), first.Frames[0]);
        Assert.IsType<MemberFrame>(first.Frames[1]);
        Assert.Contains(first.Frames, frame => frame is WindowsFrame advertised
            && advertised.StreamWindow == StreamProtocol.DefaultStreamWindow
            && advertised.ConnectionWindow == StreamProtocol.DefaultConnectionWindow);
        // The initial peer limits stay at the 310 baseline until this packet is received.
        Assert.Equal(StreamProtocol.BaselineStreamWindow, connection.PeerStreamWindowBytes);
        Assert.Equal(StreamProtocol.BaselineConnectionWindow, connection.PeerConnectionWindowBytes);

        connection.ReceivePacket(StreamPacket.Create(1, 0, new StreamFrame[] { new WindowsFrame(16UL << 20, 48UL << 20) }).Encode());
        Assert.Equal(16UL << 20, connection.PeerStreamWindowBytes);
        Assert.Equal(48UL << 20, connection.PeerConnectionWindowBytes);
    }

    [Fact]
    public async Task RepairPacketsBelowReportWatermarkCountAsArrivedNotLost()
    {
        TestClock clock = new();
        StreamConnection connection = CreateConnection(clock);
        StreamChannel channel = connection.Open("echo");
        await channel.WriteAsync(new byte[2 * StreamProtocol.DefaultMaxPacketSize]);
        ulong originalLast = connection.LastSentPacketNumber;

        clock.Now = 100;
        DeliverTally(connection, originalLast, originalLast + 1, 0);
        Assert.Equal(1, connection.LossSpellCount);

        // The recovery pacer emits numbered REPAIR packets after time advances.
        clock.Now = 200;
        connection.Tick();
        ulong sentWithRepairs = connection.LastSentPacketNumber;
        Assert.True(sentWithRepairs > originalLast, "the recovery pacer should have sent repair/follow-up packets");

        // Next covers the repair packet numbers. They are not stripe members, so this checks that
        // the connection credits arrival from the report watermark rather than calling them lost.
        clock.Now = 300;
        DeliverTally(connection, sentWithRepairs, sentWithRepairs + 1, sentWithRepairs + 1);
        Assert.Equal(PathLossKind.None, connection.LastLossKind);
        Assert.Equal(1, connection.LossSpellCount);
        Assert.NotEqual(CongestionControlPhase.Recovery, connection.CongestionPhase);
        // The window may now track a small measured BDP, but it must stay above the model floor.
        Assert.True(connection.CongestionWindow >= 2 * StreamProtocol.DefaultMaxPacketSize,
            $"credited repairs should not re-enter a loss backoff: {connection.CongestionWindow}");
    }

    [Fact]
    public async Task RepairsCoveredByACompletedStripeCountAsArrived()
    {
        TestClock clock = new();
        StreamConnection connection = CreateConnection(clock);
        StreamChannel channel = connection.Open("echo");
        await channel.WriteAsync(new byte[2 * StreamProtocol.DefaultMaxPacketSize]);
        ulong originalLast = connection.LastSentPacketNumber;

        clock.Now = 100;
        DeliverTally(connection, originalLast, originalLast + 1, 0);
        Assert.Equal(1, connection.LossSpellCount);

        clock.Now = 200;
        connection.Tick();
        ulong sentWithRepairs = connection.LastSentPacketNumber;
        Assert.True(sentWithRepairs > originalLast, "repairs should be emitted after the loss report");

        // Next stays at the first original packet, but both the prompt OPEN stripe and the
        // bulk stripe are complete. This credits repairs whose numbers are above Next.
        clock.Now = 300;
        DeliverTally(connection, sentWithRepairs, sentWithRepairs + 1, 1,
            new[] { new TallyStripe(1, true, 0, 0), new TallyStripe(2, true, 0, 0), new TallyStripe(5, true, 0, 0) });

        Assert.Equal(PathLossKind.None, connection.LastLossKind);
        Assert.Equal(1, connection.LossSpellCount);
        Assert.NotEqual(CongestionControlPhase.Recovery, connection.CongestionPhase);
    }

    [Fact]
    public async Task RaisedDefaultsAcceptMoreThanTheOldBacklogWithoutReset()
    {
        Assert.Equal(32UL << 20, StreamProtocol.DefaultStreamWindow);
        Assert.Equal(64UL << 20, StreamProtocol.DefaultConnectionWindow);
        Assert.Equal(32 << 20, StreamProtocol.DefaultSendBuffer);
        Assert.Equal(4096, StreamProtocol.DefaultMaxStreams);

        TestClock clock = new();
        StreamConnection server = new(new StreamConnectionOptions
        {
            IsClient = false,
            NowMilliseconds = () => clock.Now,
        }, _ => { });

        // 100 simultaneous client-opened streams exceed the old 64-entry accept backlog.
        for (ulong i = 0; i < 100; i++)
        {
            ulong streamId = 2 * i + 1;
            StreamPacket packet = StreamPacket.Create(i + 1, 0,
                new StreamFrame[] { new OpenFrame(streamId, $"service-{i}") });
            server.ReceivePacket(packet.Encode());
        }

        for (int i = 0; i < 100; i++)
        {
            ValueTask<StreamChannel> pending = server.AcceptAsync();
            Assert.True(pending.IsCompleted, $"stream {i} was not queued in the raised accept backlog");
            StreamChannel accepted = await pending;
            Assert.Equal(2UL * (ulong)i + 1, accepted.Id);
            Assert.False(accepted.IsReset);
        }
    }
}
