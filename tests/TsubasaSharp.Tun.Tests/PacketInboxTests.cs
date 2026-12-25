namespace TsubasaSharp.Tun.Tests;

public sealed class PacketInboxTests
{
    private static byte[] RentCopy(byte[] payload)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(payload.Length);
        payload.CopyTo(buffer, 0);
        return buffer;
    }

    [Fact]
    public void Capacity_MustBePositive()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PacketInbox(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PacketInbox(-1));
    }

    [Fact]
    public async Task Read_ReturnsPostedPacketsInOrder_WithExactBoundaries()
    {
        var inbox = new PacketInbox(4);
        byte[] first = [1, 2, 3];
        byte[] second = [9, 8, 7, 6, 5, 4, 3, 2, 1, 0];

        Assert.True(await inbox.PostAsync(RentCopy(first), first.Length, default));
        Assert.True(await inbox.PostAsync(RentCopy(second), second.Length, default));

        byte[] buffer = new byte[64];
        int count = await inbox.ReadAsync(buffer, default);
        Assert.Equal(first.Length, count);
        Assert.Equal(first, buffer.AsSpan(0, count).ToArray());

        count = await inbox.ReadAsync(buffer, default);
        Assert.Equal(second.Length, count);
        Assert.Equal(second, buffer.AsSpan(0, count).ToArray());
    }

    [Fact]
    public async Task Read_PacketLargerThanBuffer_ReturnsMinusOne_AndDiscardsOnlyThatPacket()
    {
        var inbox = new PacketInbox(4);
        byte[] small = [1, 2, 3];
        byte[] large = [10, 11, 12, 13, 14, 15, 16, 17, 18, 19];
        byte[] tail = [7, 7, 7, 7];
        Assert.True(await inbox.PostAsync(RentCopy(small), small.Length, default));
        Assert.True(await inbox.PostAsync(RentCopy(large), large.Length, default));
        Assert.True(await inbox.PostAsync(RentCopy(tail), tail.Length, default));

        byte[] buffer = new byte[5];
        Assert.Equal(3, await inbox.ReadAsync(buffer, default));
        Assert.Equal(-1, await inbox.ReadAsync(buffer, default));
        Assert.Equal(4, await inbox.ReadAsync(buffer, default));
        Assert.Equal(tail, buffer.AsSpan(0, 4).ToArray());
    }

    [Fact]
    public async Task Complete_WithoutFailure_ReturnsZero_AndRejectsFurtherPosts()
    {
        var inbox = new PacketInbox(2);
        byte[] buffer = new byte[8];

        inbox.Complete();

        Assert.Equal(0, await inbox.ReadAsync(buffer, default));
        Assert.Equal(0, await inbox.ReadAsync(buffer, default));
        Assert.False(await inbox.PostAsync(RentCopy([1, 2]), 2, default));
    }

    [Fact]
    public async Task Complete_WithFailure_DeliversQueuedPackets_ThenThrowsSameInstanceRepeatedly()
    {
        var inbox = new PacketInbox(2);
        var failure = new IOException("pump failed");
        byte[] queued = [4, 5, 6];
        Assert.True(await inbox.PostAsync(RentCopy(queued), queued.Length, default));

        inbox.Complete(failure);

        byte[] buffer = new byte[8];
        Assert.Equal(3, await inbox.ReadAsync(buffer, default));
        Assert.Equal(queued, buffer.AsSpan(0, 3).ToArray());

        IOException first = await Assert.ThrowsAsync<IOException>(async () => { await inbox.ReadAsync(buffer, default); });
        IOException second = await Assert.ThrowsAsync<IOException>(async () => { await inbox.ReadAsync(buffer, default); });
        Assert.Same(failure, first);
        Assert.Same(failure, second);

        // A later completion without a failure must not overwrite the recorded one.
        inbox.Complete();
        IOException third = await Assert.ThrowsAsync<IOException>(async () => { await inbox.ReadAsync(buffer, default); });
        Assert.Same(failure, third);
    }

    [Fact]
    public async Task PendingRead_WakesWithZero_WhenCompletedWithoutFailure()
    {
        var inbox = new PacketInbox(2);
        ValueTask<int> read = inbox.ReadAsync(new byte[8], default);
        Assert.False(read.IsCompleted);

        inbox.Complete();

        Assert.Equal(0, await read);
    }

    [Fact]
    public async Task PendingRead_WakesWithFailure_WhenCompletedWithFailure()
    {
        var inbox = new PacketInbox(2);
        var failure = new InvalidOperationException("pump failed");
        ValueTask<int> read = inbox.ReadAsync(new byte[8], default);
        Assert.False(read.IsCompleted);

        inbox.Complete(failure);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => { await read; });
        Assert.Same(failure, ex);
    }

    [Fact]
    public async Task CanceledRead_ThrowsOperationCanceled_AndDoesNotConsumeLaterPacket()
    {
        var inbox = new PacketInbox(2);
        using var cts = new CancellationTokenSource();
        ValueTask<int> pending = inbox.ReadAsync(new byte[8], cts.Token);
        Assert.False(pending.IsCompleted);

        cts.Cancel();

        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { await pending; });

        byte[] packet = [42, 43, 44];
        Assert.True(await inbox.PostAsync(RentCopy(packet), packet.Length, default));
        byte[] buffer = new byte[8];
        Assert.Equal(3, await inbox.ReadAsync(buffer, default));
        Assert.Equal(packet, buffer.AsSpan(0, 3).ToArray());
    }

    [Fact]
    public async Task PreCanceledRead_ThrowsWithoutConsumingQueuedPacket()
    {
        var inbox = new PacketInbox(2);
        byte[] packet = [5, 6];
        Assert.True(await inbox.PostAsync(RentCopy(packet), packet.Length, default));

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await inbox.ReadAsync(new byte[8], cts.Token);
        });

        byte[] buffer = new byte[8];
        Assert.Equal(2, await inbox.ReadAsync(buffer, default));
        Assert.Equal(packet, buffer.AsSpan(0, 2).ToArray());
    }

    [Fact]
    public async Task Abort_DiscardsQueuedPackets_AndMakesFurtherReadsReturnZero()
    {
        var inbox = new PacketInbox(4);
        Assert.True(await inbox.PostAsync(RentCopy([1]), 1, default));
        Assert.True(await inbox.PostAsync(RentCopy([2]), 1, default));

        inbox.Abort();

        byte[] buffer = new byte[8];
        Assert.Equal(0, await inbox.ReadAsync(buffer, default));
        Assert.Equal(0, await inbox.ReadAsync(buffer, default));
        Assert.False(await inbox.PostAsync(RentCopy([3]), 1, default));
    }

    [Fact]
    public async Task Abort_WakesPendingReadWithZero()
    {
        var inbox = new PacketInbox(2);
        ValueTask<int> read = inbox.ReadAsync(new byte[8], default);
        Assert.False(read.IsCompleted);

        inbox.Abort();

        Assert.Equal(0, await read);
    }

    [Fact]
    public async Task Abort_AfterFailure_ReturnsZeroInsteadOfThrowing()
    {
        var inbox = new PacketInbox(2);
        inbox.Complete(new IOException("pump failed"));
        inbox.Abort();

        Assert.Equal(0, await inbox.ReadAsync(new byte[8], default));
    }

    [Fact]
    public async Task Post_WhenInboxIsFull_WaitsForSpace_AndHonorsCancellation()
    {
        var inbox = new PacketInbox(1);
        Assert.True(await inbox.PostAsync(RentCopy([1]), 1, default));

        ValueTask<bool> blocked = inbox.PostAsync(RentCopy([2]), 1, default);
        Assert.False(blocked.IsCompleted);

        using (var cts = new CancellationTokenSource())
        {
            ValueTask<bool> canceled = inbox.PostAsync(RentCopy([3]), 1, cts.Token);
            Assert.False(canceled.IsCompleted);

            cts.Cancel();
            _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { await canceled; });
        }

        byte[] buffer = new byte[8];
        Assert.Equal(1, await inbox.ReadAsync(buffer, default));
        Assert.Equal(1, buffer[0]);

        Assert.True(await blocked);

        Assert.Equal(1, await inbox.ReadAsync(buffer, default));
        Assert.Equal(2, buffer[0]);
    }

    [Fact]
    public async Task Abort_ReleasesPumpBlockedInPost()
    {
        var inbox = new PacketInbox(1);
        Assert.True(await inbox.PostAsync(RentCopy([1]), 1, default));
        ValueTask<bool> blocked = inbox.PostAsync(RentCopy([2]), 1, default);
        Assert.False(blocked.IsCompleted);

        inbox.Abort();

        Assert.False(await blocked);
        Assert.Equal(0, await inbox.ReadAsync(new byte[8], default));
    }

    [Fact]
    public async Task ConcurrentReads_AreSerialized_EachPacketDeliveredOnce()
    {
        var inbox = new PacketInbox(8);
        int[] lengths = [10, 20, 30, 40];
        foreach (int length in lengths)
        {
            byte[] packet = new byte[length];
            packet[0] = (byte)length;
            Assert.True(await inbox.PostAsync(RentCopy(packet), length, default));
        }

        static async Task<int> ReadOne(PacketInbox target)
        {
            byte[] buffer = new byte[64];
            int count = await target.ReadAsync(buffer, default);
            Assert.Equal((byte)count, buffer[0]);
            return count;
        }

        Task<int>[] readers = [.. lengths.Select(_ => Task.Run(() => ReadOne(inbox)))];
        inbox.Complete();

        int[] results = await Task.WhenAll(readers);
        Assert.Equal(lengths, results.OrderBy(x => x).ToArray());
    }
}
