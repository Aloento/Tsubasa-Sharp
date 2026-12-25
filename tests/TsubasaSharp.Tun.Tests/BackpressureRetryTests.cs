using System.Diagnostics;

namespace TsubasaSharp.Tun.Tests;

public sealed class BackpressureRetryTests
{
    private sealed class FakeClock
    {
        public TimeSpan Now { get; private set; }

        public List<TimeSpan> Delays { get; } = [];

        public ValueTask Delay(TimeSpan delay, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Delays.Add(delay);
            Now += delay;
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task FirstAttemptSuccess_ReturnsTrue_WithoutDelaying()
    {
        var clock = new FakeClock();
        int attempts = 0;

        bool result = await BackpressureRetry.TryAsync(
            () => { attempts++; return true; },
            TimeSpan.FromSeconds(1),
            () => clock.Now,
            clock.Delay,
            default);

        Assert.True(result);
        Assert.Equal(1, attempts);
        Assert.Empty(clock.Delays);
    }

    [Fact]
    public async Task Retries_DoubleBackoff_AndAreCappedAtMaximumDelay()
    {
        var clock = new FakeClock();
        int attempts = 0;

        bool result = await BackpressureRetry.TryAsync(
            () => ++attempts >= 8,
            TimeSpan.FromSeconds(1),
            () => clock.Now,
            clock.Delay,
            default);

        Assert.True(result);
        Assert.Equal(8, attempts);
        Assert.Equal(
            new[] { 1, 2, 4, 8, 10, 10, 10 }.Select(ms => TimeSpan.FromMilliseconds(ms)).ToArray(),
            clock.Delays);
        Assert.Equal(TimeSpan.FromMilliseconds(45), clock.Now);
    }

    [Fact]
    public async Task PersistentContention_ReturnsFalse_OnceTimeoutElapsed()
    {
        var clock = new FakeClock();
        int attempts = 0;

        bool result = await BackpressureRetry.TryAsync(
            () => { attempts++; return false; },
            TimeSpan.FromMilliseconds(20),
            () => clock.Now,
            clock.Delay,
            default);

        Assert.False(result);
        Assert.Equal(6, attempts);
        Assert.Equal(
            new[] { 1, 2, 4, 8, 10 }.Select(ms => TimeSpan.FromMilliseconds(ms)).ToArray(),
            clock.Delays);
        Assert.True(clock.Now >= TimeSpan.FromMilliseconds(20));
    }

    [Fact]
    public async Task ZeroTimeout_MakesExactlyOneAttempt()
    {
        var clock = new FakeClock();
        int attempts = 0;

        bool result = await BackpressureRetry.TryAsync(
            () => { attempts++; return false; },
            TimeSpan.Zero,
            () => clock.Now,
            clock.Delay,
            default);

        Assert.False(result);
        Assert.Equal(1, attempts);
        Assert.Empty(clock.Delays);
    }

    [Fact]
    public async Task PreCanceledToken_Throws_WithoutAttempting()
    {
        var clock = new FakeClock();
        int attempts = 0;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await BackpressureRetry.TryAsync(
                () => { attempts++; return true; },
                TimeSpan.FromSeconds(1),
                () => clock.Now,
                clock.Delay,
                cts.Token);
        });

        Assert.Equal(0, attempts);
        Assert.Empty(clock.Delays);
    }

    [Fact]
    public async Task CancellationFromDelay_Propagates()
    {
        using var cts = new CancellationTokenSource();
        int attempts = 0;

        ValueTask Delay(TimeSpan _, CancellationToken token)
        {
            cts.Cancel();
            token.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }

        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await BackpressureRetry.TryAsync(
                () => { attempts++; return false; },
                TimeSpan.FromSeconds(100),
                () => TimeSpan.Zero,
                Delay,
                cts.Token);
        });

        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task RealTimeDelay_HonorsCancellationPromptly()
    {
        using var cts = new CancellationTokenSource();
        int attempts = 0;
        long started = Stopwatch.GetTimestamp();
        ValueTask<bool> run = BackpressureRetry.TryAsync(
            () => { Interlocked.Increment(ref attempts); return false; },
            TimeSpan.FromSeconds(30),
            () => Stopwatch.GetElapsedTime(started),
            static (delay, token) => new ValueTask(Task.Delay(delay, token)),
            cts.Token);

        Assert.False(run.IsCompleted);
        await Task.Delay(25);
        cts.Cancel();

        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { await run; });
        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(10));
        Assert.True(Volatile.Read(ref attempts) >= 1);
    }

    [Fact]
    public async Task InvalidArguments_AreRejected()
    {
        var clock = new FakeClock();

        _ = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
        {
            await BackpressureRetry.TryAsync(() => true, TimeSpan.FromMilliseconds(-1), () => clock.Now, clock.Delay, default);
        });

        _ = await Assert.ThrowsAsync<ArgumentNullException>(async () =>
        {
            await BackpressureRetry.TryAsync(null!, TimeSpan.Zero, () => clock.Now, clock.Delay, default);
        });

        _ = await Assert.ThrowsAsync<ArgumentNullException>(async () =>
        {
            await BackpressureRetry.TryAsync(() => true, TimeSpan.Zero, null!, clock.Delay, default);
        });

        _ = await Assert.ThrowsAsync<ArgumentNullException>(async () =>
        {
            await BackpressureRetry.TryAsync(() => true, TimeSpan.Zero, () => clock.Now, null!, default);
        });
    }

    [Fact]
    public void NextDelay_Doubles_AndCapsAtMaximum()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(1), BackpressureRetry.NextDelay(TimeSpan.Zero));
        Assert.Equal(TimeSpan.FromMilliseconds(2), BackpressureRetry.NextDelay(TimeSpan.FromMilliseconds(1)));
        Assert.Equal(TimeSpan.FromMilliseconds(4), BackpressureRetry.NextDelay(TimeSpan.FromMilliseconds(2)));
        Assert.Equal(TimeSpan.FromMilliseconds(8), BackpressureRetry.NextDelay(TimeSpan.FromMilliseconds(4)));
        Assert.Equal(TimeSpan.FromMilliseconds(10), BackpressureRetry.NextDelay(TimeSpan.FromMilliseconds(8)));
        Assert.Equal(TimeSpan.FromMilliseconds(10), BackpressureRetry.NextDelay(TimeSpan.FromMilliseconds(10)));
        Assert.Equal(TimeSpan.FromMilliseconds(10), BackpressureRetry.NextDelay(TimeSpan.FromSeconds(5)));
    }
}
