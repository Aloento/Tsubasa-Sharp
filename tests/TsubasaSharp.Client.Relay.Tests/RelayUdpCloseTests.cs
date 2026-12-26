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
            try { await disposeTask.WaitAsync(TimeSpan.FromMilliseconds(500)); returnedBeforeRelease = true; }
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
}
