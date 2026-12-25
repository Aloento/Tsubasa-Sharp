using TsubasaSharp.Client.Net;
using VpnHood.Net.Packets;

namespace TsubasaSharp.TcpStack.Tests;

public sealed class PacketTests
{
    private static ITcpConnectionHandler UnusedHandler()
        => new DelegateHandler(static (_, _) => ValueTask.FromResult<Stream>(new MemoryStream()));

    private static void TouchBuffer(IpPacket packet)
    {
        _ = packet.Buffer;
    }

    [Fact]
    public async Task HandlePacket_ForwardsCopiedTcpPacket_DisposesOwnedPacketAndReturnsEmpty()
    {
        await using AdapterHarness harness = await AdapterHarness.StartAsync(UnusedHandler());
        byte[] raw = TestPackets.Tcp(payload: [1, 2, 3, 4]);
        TcpPacketInfo info = TestPackets.TcpInfo(raw);

        TcpTerminationResult result = await harness.Terminator.HandlePacketAsync(info);

        Assert.True(result.IsEmpty);
        Assert.False(result.IsRejected);
        Assert.Equal(0, result.Packets.Length);
        byte[] forwarded = Assert.Single(harness.Stack.Received);
        Assert.Equal(raw, forwarded);
        Assert.NotSame(raw, forwarded);
        Assert.Equal(1, harness.Stack.ProcessIncomingCalls);
        Assert.Throws<ObjectDisposedException>(() => harness.Stack.ReadLastPacketLength());

        // The adapter must not retain the caller's input buffer after the call returns.
        raw.AsSpan().Fill(0xAA);
        Assert.Equal(forwarded, Assert.Single(harness.Stack.Received));

        TcpTerminatorStatistics stats = harness.Terminator.GetStatistics();
        Assert.Equal(1, stats.TcpPacketsProcessed);
        Assert.Equal(0, stats.InvalidPacketsIgnored);
        Assert.Equal(0, stats.NonTcpPacketsIgnored);
        Assert.Equal(0, stats.StackProcessingErrors);
    }

    [Fact]
    public async Task HandlePacket_WithUdpPacket_IsIgnoredWithoutFeedingTheStack()
    {
        await using AdapterHarness harness = await AdapterHarness.StartAsync(UnusedHandler());
        // TcpPacketInfo can only be constructed for TCP input; replace the raw bytes with an
        // IPv4 UDP packet after construction to prove the adapter classifies what it parses.
        byte[] raw = TestPackets.Tcp();
        TcpPacketInfo info = TestPackets.TcpInfo(raw);
        raw[9] = 17; // IPv4 protocol field: UDP.

        TcpTerminationResult result = await harness.Terminator.HandlePacketAsync(info);

        Assert.True(result.IsEmpty);
        Assert.Equal(0, harness.Stack.ProcessIncomingCalls);
        Assert.Empty(harness.Stack.Received);
        TcpTerminatorStatistics stats = harness.Terminator.GetStatistics();
        Assert.Equal(1, stats.NonTcpPacketsIgnored);
        Assert.Equal(0, stats.InvalidPacketsIgnored);
        Assert.Equal(0, stats.TcpPacketsProcessed);
    }

    [Fact]
    public async Task HandlePacket_WithMalformedBytes_IsIgnoredWithoutThrowing()
    {
        await using AdapterHarness harness = await AdapterHarness.StartAsync(UnusedHandler());
        byte[] raw = TestPackets.Tcp();
        TcpPacketInfo info = TestPackets.TcpInfo(raw);
        Array.Clear(raw);

        TcpTerminationResult result = await harness.Terminator.HandlePacketAsync(info);

        Assert.True(result.IsEmpty);
        Assert.Equal(0, harness.Stack.ProcessIncomingCalls);
        TcpTerminatorStatistics stats = harness.Terminator.GetStatistics();
        Assert.Equal(1, stats.InvalidPacketsIgnored);
        Assert.Equal(0, stats.StackProcessingErrors);
        Assert.Equal(0, stats.TcpPacketsProcessed);
    }

    [Fact]
    public async Task HandlePacket_WhenStackThrows_IsolatesFailureAndCountsIt()
    {
        await using AdapterHarness harness = await AdapterHarness.StartAsync(UnusedHandler());
        harness.Stack.OnProcessIncoming = static _ => throw new InvalidOperationException("fake stack failure");
        TcpPacketInfo info = TestPackets.TcpInfo(TestPackets.Tcp(payload: [5, 6, 7]));

        TcpTerminationResult result = await harness.Terminator.HandlePacketAsync(info);

        Assert.True(result.IsEmpty);
        TcpTerminatorStatistics stats = harness.Terminator.GetStatistics();
        Assert.Equal(1, stats.StackProcessingErrors);
        Assert.Equal(0, stats.TcpPacketsProcessed);
        Assert.Equal(0, stats.InvalidPacketsIgnored);
        Assert.Throws<ObjectDisposedException>(() => harness.Stack.ReadLastPacketLength());
    }

    [Fact]
    public async Task HandlePacket_WhenCallerCancels_ThrowsWithoutFeedingStack()
    {
        await using AdapterHarness harness = await AdapterHarness.StartAsync(UnusedHandler());
        TcpPacketInfo info = TestPackets.TcpInfo(TestPackets.Tcp());
        using CancellationTokenSource cts = new();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => harness.Terminator.HandlePacketAsync(info, cts.Token).AsTask());

        Assert.Equal(0, harness.Stack.ProcessIncomingCalls);
        Assert.Equal(0, harness.Terminator.GetStatistics().TcpPacketsProcessed);
    }

    [Fact]
    public async Task OnPacketSend_CopiesWritesInOrderAndDisposesEachPacket()
    {
        RecordingSink sink = new();
        await using AdapterHarness harness = await AdapterHarness.StartAsync(UnusedHandler(), sink);
        Action<IpPacket> callback = harness.Stack.OnPacketSend ?? throw new InvalidOperationException("OnPacketSend was not installed.");
        byte[][] raw =
        [
            TestPackets.Tcp(payload: [0, 10]),
            TestPackets.Tcp(payload: [1, 11]),
            TestPackets.Tcp(payload: [2, 12]),
        ];
        IpPacket[] owned = [.. raw.Select(TestPackets.OwnedPacket)];

        for (int i = 0; i < owned.Length; i++)
        {
            callback(owned[i]);
            Assert.Throws<ObjectDisposedException>(() => TouchBuffer(owned[i]));
        }

        for (int i = 0; i < raw.Length; i++)
        {
            Assert.Equal(raw[i], await sink.ReadPacketAsync());
        }

        await TestTimeout.UntilAsync(
            () => harness.Terminator.GetStatistics().EmittedPacketsWritten == raw.Length,
            "three emitted packets to be written");

        TcpTerminatorStatistics stats = harness.Terminator.GetStatistics();
        Assert.Equal(3, stats.EmittedPacketsQueued);
        Assert.Equal(3, stats.EmittedPacketsWritten);
        Assert.Equal(0, stats.EmittedPacketsDropped);
        Assert.Equal(0, stats.EmittedOverflowDrops);
        Assert.Equal(0, stats.EmittedPacketsDroppedAfterStop);
        Assert.Equal(1, sink.MaxConcurrentWrites);
        await sink.DisposeAsync();
    }

    [Fact]
    public async Task OnPacketSend_WhenQueueIsFull_DropsAndCountsWithoutBlockingTheCallback()
    {
        TaskCompletionSource firstWriteStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        RecordingSink sink = new()
        {
            OnWrite = async (_, cancellationToken) =>
            {
                firstWriteStarted.TrySetResult();
                await release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            },
        };
        VpnHoodTcpTerminatorOptions options = new() { MaxEmittedPackets = 2, MaxEmittedBytes = 1024 * 1024 };
        await using AdapterHarness harness = await AdapterHarness.StartAsync(UnusedHandler(), sink, options);
        Action<IpPacket> callback = harness.Stack.OnPacketSend ?? throw new InvalidOperationException("OnPacketSend was not installed.");
        byte[][] raw = Enumerable.Range(0, 4).Select(i => TestPackets.Tcp(payload: [(byte)i])).ToArray();
        IpPacket[] owned = [.. raw.Select(TestPackets.OwnedPacket)];

        callback(owned[0]);
        await firstWriteStarted.Task.WithTimeout("the first emitted packet to reach the blocked sink");
        callback(owned[1]);
        await Task.Run(() =>
        {
            callback(owned[2]);
            callback(owned[3]);
        }).WithTimeout("overflowing emits to return without blocking the callback");

        foreach (IpPacket packet in owned)
        {
            Assert.Throws<ObjectDisposedException>(() => TouchBuffer(packet));
        }

        TcpTerminatorStatistics beforeRelease = harness.Terminator.GetStatistics();
        Assert.Equal(2, beforeRelease.EmittedPacketsQueued);
        Assert.Equal(0, beforeRelease.EmittedPacketsWritten);
        Assert.Equal(2, beforeRelease.EmittedPacketsDropped);
        Assert.Equal(2, beforeRelease.EmittedOverflowDrops);
        Assert.Equal(0, beforeRelease.EmittedPacketsDroppedAfterStop);
        Assert.Equal(0, beforeRelease.EmitWriterErrors);

        release.TrySetResult();
        Assert.Equal(raw[0], await sink.ReadPacketAsync());
        Assert.Equal(raw[1], await sink.ReadPacketAsync());
        await TestTimeout.UntilAsync(
            () => harness.Terminator.GetStatistics().EmittedPacketsWritten == 2,
            "both queued packets to be written");
        TcpTerminatorStatistics afterRelease = harness.Terminator.GetStatistics();
        Assert.Equal(2, afterRelease.EmittedPacketsQueued);
        Assert.Equal(2, afterRelease.EmittedPacketsWritten);
        Assert.Equal(2, afterRelease.EmittedPacketsDropped);
        Assert.Equal(2, afterRelease.EmittedOverflowDrops);
        await sink.DisposeAsync();
    }

    [Fact]
    public async Task OnPacketSend_EnforcesTheEmittedByteBudget()
    {
        TaskCompletionSource firstWriteStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        RecordingSink sink = new()
        {
            OnWrite = async (_, cancellationToken) =>
            {
                firstWriteStarted.TrySetResult();
                await release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            },
        };
        byte[][] raw = Enumerable.Range(0, 3)
            .Select(i => TestPackets.Tcp(payload: Enumerable.Repeat((byte)i, 16).ToArray()))
            .ToArray();
        Assert.All(raw, packet => Assert.Equal(raw[0].Length, packet.Length));
        VpnHoodTcpTerminatorOptions options = new()
        {
            MaxEmittedPackets = 10,
            MaxEmittedBytes = raw[0].Length * 2,
        };
        await using AdapterHarness harness = await AdapterHarness.StartAsync(UnusedHandler(), sink, options);
        Action<IpPacket> callback = harness.Stack.OnPacketSend ?? throw new InvalidOperationException("OnPacketSend was not installed.");
        IpPacket[] owned = [.. raw.Select(TestPackets.OwnedPacket)];

        callback(owned[0]);
        await firstWriteStarted.Task.WithTimeout("the first emitted packet to reach the blocked sink");
        callback(owned[1]);
        await Task.Run(() => callback(owned[2])).WithTimeout("the over-budget emit to return");

        Assert.Throws<ObjectDisposedException>(() => TouchBuffer(owned[2]));
        TcpTerminatorStatistics beforeRelease = harness.Terminator.GetStatistics();
        Assert.Equal(2, beforeRelease.EmittedPacketsQueued);
        Assert.Equal(1, beforeRelease.EmittedPacketsDropped);
        Assert.Equal(1, beforeRelease.EmittedOverflowDrops);
        Assert.Equal(0, beforeRelease.EmittedPacketsWritten);

        release.TrySetResult();
        Assert.Equal(raw[0], await sink.ReadPacketAsync());
        Assert.Equal(raw[1], await sink.ReadPacketAsync());
        await TestTimeout.UntilAsync(
            () => harness.Terminator.GetStatistics().EmittedPacketsWritten == 2,
            "both in-budget packets to be written");
        Assert.Equal(1, harness.Terminator.GetStatistics().EmittedOverflowDrops);
        await sink.DisposeAsync();
    }

    [Fact]
    public async Task OnPacketSend_WhenSinkThrows_CountsFailureAndContinuesWithTheNextPacket()
    {
        int attempts = 0;
        TaskCompletionSource firstAttemptFailed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        RecordingSink sink = new()
        {
            OnWrite = (_, _) =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    firstAttemptFailed.TrySetResult();
                    throw new InvalidOperationException("fake sink failure");
                }

                return ValueTask.CompletedTask;
            },
        };
        await using AdapterHarness harness = await AdapterHarness.StartAsync(UnusedHandler(), sink);
        Action<IpPacket> callback = harness.Stack.OnPacketSend ?? throw new InvalidOperationException("OnPacketSend was not installed.");
        byte[] firstRaw = TestPackets.Tcp(payload: [1]);
        byte[] secondRaw = TestPackets.Tcp(payload: [2]);
        IpPacket first = TestPackets.OwnedPacket(firstRaw);
        IpPacket second = TestPackets.OwnedPacket(secondRaw);

        callback(first);
        await firstAttemptFailed.Task.WithTimeout("the failing sink attempt");
        callback(second);
        Assert.Equal(secondRaw, await sink.ReadPacketAsync());
        await TestTimeout.UntilAsync(
            () => harness.Terminator.GetStatistics().EmittedPacketsWritten == 1,
            "the packet after the failed sink write to be written");

        TcpTerminatorStatistics stats = harness.Terminator.GetStatistics();
        Assert.Equal(2, stats.EmittedPacketsQueued);
        Assert.Equal(1, stats.EmittedPacketsWritten);
        Assert.Equal(1, stats.EmittedPacketsDropped);
        Assert.Equal(1, stats.EmittedWriteFailures);
        Assert.Equal(0, stats.EmittedOverflowDrops);
        Assert.Equal(2, sink.WriteCalls);
        Assert.Equal(secondRaw, Assert.Single(sink.Written));
        Assert.Throws<ObjectDisposedException>(() => TouchBuffer(first));
        Assert.Throws<ObjectDisposedException>(() => TouchBuffer(second));
        await sink.DisposeAsync();
    }

    [Fact]
    public async Task OnPacketSend_WithoutSink_DropsUntilASinkIsAttached()
    {
        await using AdapterHarness harness = await AdapterHarness.StartAsync(UnusedHandler());
        Action<IpPacket> callback = harness.Stack.OnPacketSend ?? throw new InvalidOperationException("OnPacketSend was not installed.");
        byte[] firstRaw = TestPackets.Tcp(payload: [1]);
        byte[] secondRaw = TestPackets.Tcp(payload: [2]);
        IpPacket first = TestPackets.OwnedPacket(firstRaw);

        callback(first);

        Assert.Throws<ObjectDisposedException>(() => TouchBuffer(first));
        TcpTerminatorStatistics beforeAttach = harness.Terminator.GetStatistics();
        Assert.Equal(0, beforeAttach.EmittedPacketsQueued);
        Assert.Equal(0, beforeAttach.EmittedPacketsWritten);
        Assert.Equal(1, beforeAttach.EmittedPacketsDropped);
        Assert.Equal(0, beforeAttach.EmittedOverflowDrops);
        Assert.Equal(0, beforeAttach.EmittedPacketsDroppedAfterStop);

        RecordingSink sink = new();
        harness.Terminator.AttachSink(sink);
        harness.Terminator.AttachSink(sink);
        IpPacket second = TestPackets.OwnedPacket(secondRaw);
        callback(second);
        Assert.Equal(secondRaw, await sink.ReadPacketAsync());
        await TestTimeout.UntilAsync(
            () => harness.Terminator.GetStatistics().EmittedPacketsWritten == 1,
            "the packet after attaching the sink to be written");

        TcpTerminatorStatistics afterAttach = harness.Terminator.GetStatistics();
        Assert.Equal(1, afterAttach.EmittedPacketsQueued);
        Assert.Equal(1, afterAttach.EmittedPacketsWritten);
        Assert.Equal(1, afterAttach.EmittedPacketsDropped);
        await sink.DisposeAsync();
    }

    [Fact]
    public async Task AttachSink_IsSingleAssignment_AndRejectedAfterDisposal()
    {
        await using AdapterHarness harness = await AdapterHarness.StartAsync(UnusedHandler());
        RecordingSink sink = new();
        RecordingSink other = new();

        harness.Terminator.AttachSink(sink);
        harness.Terminator.AttachSink(sink);
        Assert.Throws<InvalidOperationException>(() => harness.Terminator.AttachSink(other));

        await harness.Terminator.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => harness.Terminator.AttachSink(new RecordingSink()));
        Assert.False(sink.Disposed);
        await sink.DisposeAsync();
        await other.DisposeAsync();
    }

    [Fact]
    public async Task AfterDispose_EmitIsSafeAndHandlePacketRejects()
    {
        RecordingSink sink = new();
        await using AdapterHarness harness = await AdapterHarness.StartAsync(UnusedHandler(), sink);
        Action<IpPacket> callback = harness.Stack.OnPacketSend ?? throw new InvalidOperationException("OnPacketSend was not installed.");
        byte[] raw = TestPackets.Tcp(payload: [9, 8, 7]);
        TcpPacketInfo info = TestPackets.TcpInfo(raw);

        await harness.Terminator.DisposeAsync();
        IpPacket packet = TestPackets.OwnedPacket(raw);
        callback(packet);
        Assert.Throws<ObjectDisposedException>(() => TouchBuffer(packet));
        TcpTerminationResult result = await harness.Terminator.HandlePacketAsync(info);

        Assert.True(result.IsRejected);
        TcpTerminatorStatistics stats = harness.Terminator.GetStatistics();
        Assert.Equal(1, stats.EmittedPacketsDropped);
        Assert.Equal(1, stats.EmittedPacketsDroppedAfterStop);
        Assert.Equal(0, stats.EmittedOverflowDrops);
        Assert.Equal(0, stats.EmittedPacketsQueued);
        Assert.Equal(0, stats.EmittedPacketsWritten);
        Assert.Equal(0, stats.TcpPacketsProcessed);
        Assert.Equal(0, stats.InvalidPacketsIgnored);
        Assert.Equal(1, stats.PacketsAfterDispose);
        Assert.Equal(0, harness.Stack.ProcessIncomingCalls);
        Assert.False(sink.Disposed);
        await sink.DisposeAsync();
    }

    [Fact]
    public async Task OnPacketSend_ConcurrentProducers_UseOneWriterAndPreservePerProducerOrder()
    {
        const int producerCount = 4;
        const int packetsPerProducer = 20;
        RecordingSink sink = new();
        await using AdapterHarness harness = await AdapterHarness.StartAsync(UnusedHandler(), sink);
        Action<IpPacket> callback = harness.Stack.OnPacketSend ?? throw new InvalidOperationException("OnPacketSend was not installed.");
        byte[][][] raw = new byte[producerCount][][];
        for (int producer = 0; producer < producerCount; producer++)
        {
            raw[producer] = new byte[packetsPerProducer][];
            for (int sequence = 0; sequence < packetsPerProducer; sequence++)
            {
                raw[producer][sequence] = TestPackets.Tcp(payload: [(byte)producer, (byte)sequence, 0xAA, 0x55, 1, 2, 3, 4]);
            }
        }

        Task[] emitters = [.. Enumerable.Range(0, producerCount).Select(producer => Task.Run(() =>
        {
            for (int sequence = 0; sequence < packetsPerProducer; sequence++)
            {
                callback(TestPackets.OwnedPacket(raw[producer][sequence]));
            }
        }))];
        await Task.WhenAll(emitters).WithTimeout("all concurrent emitters");

        int total = producerCount * packetsPerProducer;
        await TestTimeout.UntilAsync(
            () => harness.Terminator.GetStatistics().EmittedPacketsWritten == total && sink.Written.Length == total,
            "all concurrently emitted packets to be written");

        TcpTerminatorStatistics stats = harness.Terminator.GetStatistics();
        Assert.Equal(total, stats.EmittedPacketsQueued);
        Assert.Equal(total, stats.EmittedPacketsWritten);
        Assert.Equal(0, stats.EmittedPacketsDropped);
        Assert.Equal(1, sink.MaxConcurrentWrites);

        int[] nextSequence = new int[producerCount];
        foreach (byte[] packet in sink.Written)
        {
            Assert.True(packet.Length >= 8);
            int producer = packet[^8];
            int sequence = packet[^7];
            Assert.InRange(producer, 0, producerCount - 1);
            Assert.Equal(nextSequence[producer], sequence);
            nextSequence[producer]++;
        }

        Assert.All(nextSequence, seen => Assert.Equal(packetsPerProducer, seen));
        await sink.DisposeAsync();
    }
}
