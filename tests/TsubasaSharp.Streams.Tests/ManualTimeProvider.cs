namespace TsubasaSharp.Streams.Tests;

/// <summary>
/// Single-threaded time source for deterministic maintenance-timer tests. Timer callbacks run on the
/// caller of <see cref="Advance"/> in due-time order; no background thread or wall clock is involved.
/// </summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<ManualTimer> _timers = new();
    private long _timestamp;
    private DateTimeOffset _utcNow = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp()
    {
        lock (_gate) return _timestamp;
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate) return _utcNow;
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var timer = new ManualTimer(this, callback, state);
        lock (_gate)
        {
            _timers.Add(timer);
            timer.ScheduleLocked(dueTime, period);
        }
        return timer;
    }

    /// <summary>Moves time forward, synchronously firing every timer that becomes due.</summary>
    public void Advance(TimeSpan delta)
    {
        if (delta < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(delta));
        long target;
        lock (_gate) target = _timestamp + delta.Ticks;

        while (true)
        {
            ManualTimer? timer = null;
            long fireAt = 0;
            lock (_gate)
            {
                foreach (ManualTimer candidate in _timers)
                {
                    if (candidate.Disposed || candidate.NextDueTicks is not long due || due > target) continue;
                    if (timer is null || due < fireAt)
                    {
                        timer = candidate;
                        fireAt = due;
                    }
                }

                if (timer is null)
                {
                    if (_timestamp < target)
                    {
                        _utcNow += TimeSpan.FromTicks(target - _timestamp);
                        _timestamp = target;
                    }
                    return;
                }

                if (fireAt > _timestamp)
                {
                    _utcNow += TimeSpan.FromTicks(fireAt - _timestamp);
                    _timestamp = fireAt;
                }

                timer.NextDueTicks = timer.PeriodTicks is long period ? fireAt + period : null;
            }
            timer.Fire();
        }
    }

    private sealed class ManualTimer : ITimer
    {
        private readonly ManualTimeProvider _owner;
        private readonly TimerCallback _callback;
        private readonly object? _state;

        internal ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state)
        {
            _owner = owner;
            _callback = callback;
            _state = state;
        }

        internal long? NextDueTicks { get; set; }
        internal long? PeriodTicks { get; private set; }
        internal bool Disposed { get; private set; }

        internal void Fire() => _callback(_state);

        internal void ScheduleLocked(TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime < TimeSpan.Zero && dueTime != Timeout.InfiniteTimeSpan)
                throw new ArgumentOutOfRangeException(nameof(dueTime));
            if (period < TimeSpan.Zero && period != Timeout.InfiniteTimeSpan)
                throw new ArgumentOutOfRangeException(nameof(period));

            NextDueTicks = dueTime == Timeout.InfiniteTimeSpan
                ? null
                : _owner._timestamp + dueTime.Ticks;
            PeriodTicks = period == Timeout.InfiniteTimeSpan || period == TimeSpan.Zero ? null : period.Ticks;
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (_owner._gate)
            {
                if (Disposed) return false;
                ScheduleLocked(dueTime, period);
                return true;
            }
        }

        public void Dispose()
        {
            lock (_owner._gate)
            {
                if (Disposed) return;
                Disposed = true;
                NextDueTicks = null;
                _owner._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
