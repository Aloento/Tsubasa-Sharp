namespace TsubasaSharp.Tun;

/// <summary>
/// Small bounded retry loop with exponential backoff for non-blocking writes that hit a full
/// transmit queue (EAGAIN) or Wintun send ring (ERROR_BUFFER_OVERFLOW). Time and delay are injected so
/// the state machine is deterministic and unit-testable without real devices or timers.
/// </summary>
internal static class BackpressureRetry
{
    internal static readonly TimeSpan InitialDelay = TimeSpan.FromMilliseconds(1);
    internal static readonly TimeSpan MaximumDelay = TimeSpan.FromMilliseconds(10);

    public static TimeSpan NextDelay(TimeSpan current)
    {
        if (current <= TimeSpan.Zero)
        {
            return InitialDelay;
        }

        double doubled = current.TotalMilliseconds * 2;
        return TimeSpan.FromMilliseconds(Math.Min(doubled, MaximumDelay.TotalMilliseconds));
    }

    /// <summary>
    /// Calls <paramref name="tryOnce"/> until it returns true or <paramref name="timeout"/> has elapsed.
    /// Returns false once the timeout is reached; throws whatever the token/delay/tryOnce throws
    /// (cancellation is never converted to a timeout result). A zero timeout performs one attempt.
    /// </summary>
    public static async ValueTask<bool> TryAsync(
        Func<bool> tryOnce,
        TimeSpan timeout,
        Func<TimeSpan> elapsed,
        Func<TimeSpan, CancellationToken, ValueTask> delay,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tryOnce);
        ArgumentNullException.ThrowIfNull(elapsed);
        ArgumentNullException.ThrowIfNull(delay);
        if (timeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "Timeout must be zero or positive.");
        }

        TimeSpan backoff = InitialDelay;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (tryOnce())
            {
                return true;
            }

            if (elapsed() >= timeout)
            {
                return false;
            }

            await delay(backoff, cancellationToken).ConfigureAwait(false);
            backoff = NextDelay(backoff);
        }
    }
}
