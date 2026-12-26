using TsubasaSharp.App.Avalonia.Platforms.iOS;
using Xunit;

namespace TsubasaSharp.App.iOS.Tests;

public sealed class IosAdoptionGateTests
{
    [Fact]
    public async Task TryBegin_IsExclusiveUntilCompleted()
    {
        var gate = new IosAdoptionGate();
        TaskCompletionSource<bool>? first = gate.TryBegin();
        Assert.NotNull(first);
        Assert.True(gate.IsPending);
        Assert.Null(gate.TryBegin());

        Task waiter = gate.WaitAsync(CancellationToken.None);
        Assert.False(waiter.IsCompleted);

        gate.Complete(first!);
        await waiter;
        Assert.False(gate.IsPending);

        TaskCompletionSource<bool>? second = gate.TryBegin();
        Assert.NotNull(second);
        gate.Complete(second!);
    }

    [Fact]
    public async Task Complete_ReleasesEveryWaiter()
    {
        var gate = new IosAdoptionGate();
        TaskCompletionSource<bool> completion = gate.TryBegin()!;
        Task[] waiters = Enumerable.Range(0, 4).Select(_ => gate.WaitAsync(CancellationToken.None)).ToArray();
        Assert.All(waiters, waiter => Assert.False(waiter.IsCompleted));

        gate.Complete(completion);

        await Task.WhenAll(waiters);
        Assert.False(gate.IsPending);
    }

    [Fact]
    public async Task StaleCompletion_DoesNotReleaseTheCurrentPass()
    {
        var gate = new IosAdoptionGate();
        TaskCompletionSource<bool> stale = gate.TryBegin()!;
        gate.Complete(stale);
        TaskCompletionSource<bool> current = gate.TryBegin()!;
        Task waiter = gate.WaitAsync(CancellationToken.None);

        gate.Complete(stale);

        Assert.True(gate.IsPending);
        Assert.False(waiter.IsCompleted);
        gate.Complete(current);
        await waiter;
        Assert.False(gate.IsPending);
    }

    [Fact]
    public async Task CancellingOneWait_DoesNotCancelAdoptionOrOtherWaiters()
    {
        var gate = new IosAdoptionGate();
        TaskCompletionSource<bool> completion = gate.TryBegin()!;
        using var cts = new CancellationTokenSource();
        Task cancelled = gate.WaitAsync(cts.Token);
        Task survivor = gate.WaitAsync(CancellationToken.None);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);

        Assert.True(gate.IsPending);
        Assert.False(survivor.IsCompleted);
        Assert.Null(gate.TryBegin());

        gate.Complete(completion);
        await survivor;
        Assert.False(gate.IsPending);
    }

    [Fact]
    public async Task WaitAsync_ReturnsImmediatelyWithoutAnAdoptionPass()
    {
        var gate = new IosAdoptionGate();
        Task waiter = gate.WaitAsync(CancellationToken.None);
        Assert.True(waiter.IsCompletedSuccessfully);
        await waiter;
    }
}
