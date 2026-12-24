using TsubasaSharp.Cli;

namespace TsubasaSharp.Protocol.Tests;

public sealed class CliOutboundQueueTests
{
    [Fact]
    public async Task WriteAsync_WhenCapacityIsFull_WaitsInsteadOfDroppingOldest()
    {
        var queue = new TunnelOutboundQueue(2);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.True(await queue.WriteAsync(new byte[] { 1 }, cts.Token));
        Assert.True(await queue.WriteAsync(new byte[] { 2 }, cts.Token));
        Assert.Equal(0, queue.BackpressureWaits);

        ValueTask<bool> pending = queue.WriteAsync(new byte[] { 3 }, cts.Token);
        await Task.Delay(150, CancellationToken.None);
        Assert.False(pending.IsCompleted);
        Assert.Equal(1, queue.BackpressureWaits);

        Assert.Equal(new byte[] { 1 }, await queue.Reader.ReadAsync(cts.Token));
        Assert.True(await pending);
        Assert.Equal(new byte[] { 2 }, await queue.Reader.ReadAsync(cts.Token));
        Assert.Equal(new byte[] { 3 }, await queue.Reader.ReadAsync(cts.Token));
        Assert.False(queue.Reader.TryRead(out _));
    }

    [Fact]
    public async Task WriteAsync_WaitingForSpace_HonorsCancellationWithoutLosingQueuedItems()
    {
        var queue = new TunnelOutboundQueue(1);
        Assert.True(await queue.WriteAsync(new byte[] { 1 }, CancellationToken.None));
        using var cts = new CancellationTokenSource();
        ValueTask<bool> pending = queue.WriteAsync(new byte[] { 2 }, cts.Token);
        await Task.Delay(100, CancellationToken.None);
        Assert.False(pending.IsCompleted);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
        Assert.True(queue.Reader.TryRead(out byte[]? kept));
        Assert.Equal(new byte[] { 1 }, kept);
        Assert.False(queue.Reader.TryRead(out _));
        Assert.Equal(1, queue.BackpressureWaits);
    }

    [Fact]
    public async Task WriteAsync_AfterComplete_ReturnsFalse()
    {
        var queue = new TunnelOutboundQueue(1);
        queue.Complete();
        Assert.False(await queue.WriteAsync(new byte[] { 1 }, CancellationToken.None));
        Assert.False(queue.Reader.TryRead(out _));
    }
}
