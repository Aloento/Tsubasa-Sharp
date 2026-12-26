using System.Collections.Concurrent;
using System.Diagnostics;
using TsubasaSharp.Protocol;
using Xunit;

namespace TsubasaSharp.Client.Relay.Tests;

public sealed class RelayUdpCloseTests
{
    [Fact]
    public async Task FlowDispose_DoesNotWaitForBlockedCloseTransmission_AndEventuallySendsClose()
    {
        using var closeEntered = new ManualResetEventSlim();
        using var releaseClose = new ManualResetEventSlim();
        var sentFrames = new ConcurrentQueue<byte[]>();
        int blockClose = 0;
        var datagrams = new RelayDatagramClient(
            frame =>
            {
                if (Volatile.Read(ref blockClose) != 0)
                {
                    closeEntered.Set();
                    releaseClose.Wait(TimeSpan.FromSeconds(10));
                }
                sentFrames.Enqueue(frame);
            },
            new RelayUdpOptions(),
            TimeProvider.System);

        Task<RelayUdpFlow> opening = datagrams.OpenAsync("example.test", 53, CancellationToken.None).AsTask();
        Assert.True(sentFrames.TryDequeue(out byte[]? openFrame));
        Assert.NotNull(openFrame);
        Assert.True(RelayDatagramProtocol.TryParseFrame(openFrame, out RelayDatagramPacket open));
        Assert.Equal(RelayDatagramPacketType.Open, open.Type);
        datagrams.HandleFrame(RelayDatagramProtocol.BuildOpenAckFrame(open.FlowId));
        RelayUdpFlow flow = await opening.WaitAsync(TimeSpan.FromSeconds(5));

        Volatile.Write(ref blockClose, 1);
        Task disposeTask = Task.Run(async () => await flow.DisposeAsync());
        try
        {
            Assert.True(closeEntered.Wait(TimeSpan.FromSeconds(5)), "the background pump should begin sending CLOSE");
            bool returnedBeforeRelease = false;
            // A hang-detection bound, not a performance target: thread-pool latency must not turn a
            // non-blocking disposal into a false failure. The stalled wire stays blocked until released below.
            try { await disposeTask.WaitAsync(TimeSpan.FromSeconds(8)); returnedBeforeRelease = true; }
            catch (TimeoutException) { }
            Assert.True(returnedBeforeRelease, "flow disposal must not block on a stalled wire send");
            await flow.DisposeAsync();
        }
        finally
        {
            Volatile.Write(ref blockClose, 0);
            releaseClose.Set();
        }
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));
        var wait = Stopwatch.StartNew();
        while (!sentFrames.Any(IsCloseFor) && wait.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(10);
        Assert.True(sentFrames.Any(IsCloseFor), "the queued CLOSE frame should be transmitted after the wire unblocks");
        Assert.Equal(0, datagrams.ActiveFlows);
        await datagrams.DisposeAsync();

        bool IsCloseFor(byte[] frame) =>
            RelayDatagramProtocol.TryParseFrame(frame, out RelayDatagramPacket packet)
            && packet.Type == RelayDatagramPacketType.Close
            && packet.FlowId == flow.FlowId;
    }

    [Fact]
    public async Task DatagramsDispose_DoesNotWaitForBlockedCloseTransmission_AndQueuesEveryLiveFlow()
    {
        using var closeEntered = new ManualResetEventSlim();
        using var releaseClose = new ManualResetEventSlim();
        var sentFrames = new ConcurrentQueue<byte[]>();
        int blockClose = 0;
        var datagrams = new RelayDatagramClient(
            frame =>
            {
                if (Volatile.Read(ref blockClose) != 0)
                {
                    closeEntered.Set();
                    releaseClose.Wait(TimeSpan.FromSeconds(10));
                }
                sentFrames.Enqueue(frame);
            },
            new RelayUdpOptions(),
            TimeProvider.System);

        Task<RelayUdpFlow> opening = datagrams.OpenAsync("example.test", 53, CancellationToken.None).AsTask();
        Assert.True(sentFrames.TryDequeue(out byte[]? openFrame));
        Assert.NotNull(openFrame);
        Assert.True(RelayDatagramProtocol.TryParseFrame(openFrame, out RelayDatagramPacket open));
        datagrams.HandleFrame(RelayDatagramProtocol.BuildOpenAckFrame(open.FlowId));
        RelayUdpFlow first = await opening.WaitAsync(TimeSpan.FromSeconds(5));
        Task<RelayUdpFlow> openingSecond = datagrams.OpenAsync("second.example.test", 53, CancellationToken.None).AsTask();
        Assert.True(sentFrames.TryDequeue(out byte[]? secondOpenFrame));
        Assert.NotNull(secondOpenFrame);
        Assert.True(RelayDatagramProtocol.TryParseFrame(secondOpenFrame, out RelayDatagramPacket secondOpen));
        datagrams.HandleFrame(RelayDatagramProtocol.BuildOpenAckFrame(secondOpen.FlowId));
        RelayUdpFlow second = await openingSecond.WaitAsync(TimeSpan.FromSeconds(5));

        Volatile.Write(ref blockClose, 1);
        Task disposeTask = Task.Run(async () => await datagrams.DisposeAsync());
        bool returnedBeforeRelease = false;
        try
        {
            Assert.True(closeEntered.Wait(TimeSpan.FromSeconds(5)), "disposal should use the background close pump");
            try { await disposeTask.WaitAsync(TimeSpan.FromSeconds(8)); returnedBeforeRelease = true; }
            catch (TimeoutException) { }
        }
        finally
        {
            Volatile.Write(ref blockClose, 0);
            releaseClose.Set();
        }
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(returnedBeforeRelease, "datagram client disposal must not block on a stalled wire send");
        Assert.Equal(0, datagrams.ActiveFlows);
        var wait = Stopwatch.StartNew();
        while (sentFrames.Count(frame => RelayDatagramProtocol.TryParseFrame(frame, out RelayDatagramPacket packet) && packet.Type == RelayDatagramPacketType.Close) < 2
               && wait.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(10);
        Assert.Equal(2, sentFrames.Count(frame => RelayDatagramProtocol.TryParseFrame(frame, out RelayDatagramPacket packet) && packet.Type == RelayDatagramPacketType.Close));
        await datagrams.DisposeAsync();
    }

    [Fact]
    public async Task BackpressuredCloseQueue_DropsOldestBestEffortNotifications_AndCountsDrops()
    {
        using var closeEntered = new ManualResetEventSlim();
        using var releaseClose = new ManualResetEventSlim();
        var sentFrames = new ConcurrentQueue<byte[]>();
        int blockCloses = 1;
        RelayDatagramClient datagrams = null!;
        datagrams = new RelayDatagramClient(
            frame =>
            {
                if (Volatile.Read(ref blockCloses) != 0
                    && RelayDatagramProtocol.TryParseFrame(frame, out RelayDatagramPacket packet)
                    && packet.Type == RelayDatagramPacketType.Close)
                {
                    closeEntered.Set();
                    releaseClose.Wait(TimeSpan.FromSeconds(10));
                    return;
                }
                sentFrames.Enqueue(frame);
                // Acknowledge OPEN synchronously from the test send sink. Under a loaded CI
                // thread pool, waiting for an OpenAsync continuation before injecting the ACK
                // can take longer than the test deadline even though the protocol exchange is
                // local; this keeps the backpressure test about CLOSE queueing only.
                if (RelayDatagramProtocol.TryParseFrame(frame, out RelayDatagramPacket sent)
                    && sent.Type == RelayDatagramPacketType.Open)
                {
                    datagrams.HandleFrame(RelayDatagramProtocol.BuildOpenAckFrame(sent.FlowId));
                }
            },
            new RelayUdpOptions(),
            TimeProvider.System);

        try
        {
            // The pump consumes one notification and blocks; more than the bounded queue's
            // 1024 slots of subsequent closes exercise the DropOldest callback.
            for (int i = 0; i < 1027; i++)
            {
                Task<RelayUdpFlow> opening = datagrams.OpenAsync($"flow-{i}.example.test", 53, CancellationToken.None).AsTask();
                Assert.True(sentFrames.TryDequeue(out byte[]? openFrame));
                Assert.NotNull(openFrame);
                Assert.True(RelayDatagramProtocol.TryParseFrame(openFrame, out RelayDatagramPacket open));
                datagrams.HandleFrame(RelayDatagramProtocol.BuildOpenAckFrame(open.FlowId));
                RelayUdpFlow flow = await opening.WaitAsync(TimeSpan.FromSeconds(5));
                await flow.DisposeAsync();
            }
            Assert.True(closeEntered.Wait(TimeSpan.FromSeconds(5)), "the first CLOSE should hold the background pump");
            Assert.True(datagrams.DroppedCloseFrames > 0, "overflowing the bounded best-effort close queue should be observable");
        }
        finally
        {
            Volatile.Write(ref blockCloses, 0);
            releaseClose.Set();
        }
        await datagrams.DisposeAsync();
        await datagrams.ClosePumpCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, datagrams.ActiveFlows);
    }
}
