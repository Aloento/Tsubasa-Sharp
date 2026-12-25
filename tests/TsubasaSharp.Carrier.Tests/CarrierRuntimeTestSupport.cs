using System.Threading.Channels;
using TsubasaSharp.Carrier;

namespace TsubasaSharp.Carrier.Tests;

/// <summary>Deterministic virtual clock with manually fired timers (no wall-clock sleeps).</summary>
internal sealed class VirtualTimeProvider : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<VirtualTimer> _timers = new();
    private long _timestamp;
    private DateTimeOffset _now;

    public VirtualTimeProvider(DateTimeOffset? start = null)
    {
        _now = start ?? new DateTimeOffset(2031, 2, 3, 4, 5, 6, TimeSpan.Zero);
    }

    /// <summary>When false, <see cref="Advance"/> moves the clock but does not fire timers (manual tick tests).</summary>
    public bool FireTimers { get; set; }

    public int LiveTimerCount
    {
        get
        {
            lock (_gate)
                return _timers.Count(timer => !timer.IsDisposed);
        }
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
            return _now;
    }

    public override long GetTimestamp()
    {
        lock (_gate)
            return _timestamp;
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);
        VirtualTimer timer = new(this, callback, state);
        lock (_gate)
            _timers.Add(timer);
        timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(TimeSpan delta)
    {
        if (delta < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(delta));
        DateTimeOffset target;
        lock (_gate)
            target = _now + delta;

        if (!FireTimers)
        {
            lock (_gate)
            {
                _timestamp += delta.Ticks;
                _now = target;
            }
            return;
        }

        while (true)
        {
            VirtualTimer? due = null;
            DateTimeOffset dueAt = default;
            lock (_gate)
            {
                foreach (VirtualTimer timer in _timers)
                {
                    if (timer.IsDisposed || timer.NextDue is null)
                        continue;
                    if (timer.NextDue.Value <= target && (due is null || timer.NextDue.Value < dueAt))
                    {
                        due = timer;
                        dueAt = timer.NextDue.Value;
                    }
                }
                if (due is not null)
                {
                    _timestamp += (dueAt - _now).Ticks;
                    _now = dueAt;
                }
                else
                {
                    _timestamp += (target - _now).Ticks;
                    _now = target;
                }
            }
            if (due is null)
                break;
            due.Fire();
        }
    }

    private sealed class VirtualTimer : ITimer
    {
        private readonly VirtualTimeProvider _provider;
        private readonly TimerCallback _callback;
        private readonly object? _state;

        public VirtualTimer(VirtualTimeProvider provider, TimerCallback callback, object? state)
        {
            _provider = provider;
            _callback = callback;
            _state = state;
        }

        public bool IsDisposed { get; private set; }
        public DateTimeOffset? NextDue { get; private set; }
        public TimeSpan Period { get; private set; } = Timeout.InfiniteTimeSpan;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (_provider._gate)
            {
                if (IsDisposed)
                    return false;
                Period = period;
                NextDue = dueTime == Timeout.InfiniteTimeSpan ? null : _provider._now + dueTime;
                return true;
            }
        }

        public void Fire()
        {
            bool fire;
            lock (_provider._gate)
            {
                if (IsDisposed || NextDue is null || NextDue.Value > _provider._now)
                    return;
                if (Period == Timeout.InfiniteTimeSpan || Period <= TimeSpan.Zero)
                    NextDue = null;
                else
                    NextDue = _provider._now + Period;
                fire = true;
            }
            if (fire)
                _callback(_state);
        }

        public void Dispose()
        {
            lock (_provider._gate)
            {
                IsDisposed = true;
                NextDue = null;
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>Fake measurement/probe source: per-carrier network state plus scripted hooks.</summary>
internal sealed class FakeSignalSource : ICarrierSignalSource
{
    private readonly object _gate = new();
    private readonly List<CarrierSampleRequest> _sampleRequests = new();
    private readonly List<CarrierKind> _startedProbes = new();
    private readonly List<CarrierKind> _stoppedProbes = new();
    private CarrierKind? _activeProbe;
    private bool _probeUp;

    public sealed class CarrierState
    {
        public ulong DeliveredBytesDelta { get; set; } = 1000;
        public long RttNanoseconds { get; set; } = 20_000_000;
        public bool Lossy { get; set; }
        public bool Silent { get; set; }
    }

    public CarrierState Udp { get; } = new();
    public CarrierState FakeTcp { get; } = new();
    public Func<CarrierSampleRequest, CarrierSample>? Sampler { get; set; }
    public Func<CarrierKind, CancellationToken, ValueTask>? StartProbeHandler { get; set; }
    public Func<CarrierKind, CancellationToken, ValueTask>? StopProbeHandler { get; set; }
    public Func<CarrierSampleRequest, CancellationToken, ValueTask<CarrierSample>>? SampleHandler { get; set; }

    public bool ProbeUp
    {
        get { lock (_gate) return _probeUp; }
        set { lock (_gate) _probeUp = value; }
    }

    public CarrierKind? ActiveProbe
    {
        get { lock (_gate) return _activeProbe; }
    }

    public IReadOnlyList<CarrierSampleRequest> SampleRequests
    {
        get { lock (_gate) return _sampleRequests.ToArray(); }
    }

    public IReadOnlyList<CarrierKind> StartedProbes
    {
        get { lock (_gate) return _startedProbes.ToArray(); }
    }

    public IReadOnlyList<CarrierKind> StoppedProbes
    {
        get { lock (_gate) return _stoppedProbes.ToArray(); }
    }

    public CarrierState StateOf(CarrierKind kind) => kind == CarrierKind.Udp ? Udp : FakeTcp;

    public async ValueTask<CarrierSample> SampleAsync(CarrierSampleRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Func<CarrierSampleRequest, CancellationToken, ValueTask<CarrierSample>>? handler;
        lock (_gate)
        {
            _sampleRequests.Add(request);
            handler = SampleHandler;
        }
        if (handler is not null)
            return await handler(request, cancellationToken);

        CarrierState state = StateOf(request.Carrier);
        Func<CarrierSampleRequest, CarrierSample>? sampler = Sampler;
        if (sampler is not null)
            return sampler(request);
        return new CarrierSample(
            state.DeliveredBytesDelta,
            state.RttNanoseconds,
            state.Lossy,
            state.Silent,
            request.ProbeCarrier is not null && ProbeUp);
    }

    public async ValueTask StartProbeAsync(CarrierKind candidate, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Func<CarrierKind, CancellationToken, ValueTask>? handler = StartProbeHandler;
        if (handler is not null)
            await handler(candidate, cancellationToken);
        lock (_gate)
        {
            _startedProbes.Add(candidate);
            _activeProbe = candidate;
        }
    }

    public async ValueTask StopProbeAsync(CarrierKind candidate, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Func<CarrierKind, CancellationToken, ValueTask>? handler = StopProbeHandler;
        if (handler is not null)
            await handler(candidate, cancellationToken);
        lock (_gate)
        {
            _stoppedProbes.Add(candidate);
            if (_activeProbe == candidate)
                _activeProbe = null;
        }
    }
}

/// <summary>Fake data-plane executor: records calls, can fail selected calls, can block via hooks.</summary>
internal sealed class FakeSwitchExecutor : ICarrierSwitchExecutor
{
    private readonly object _gate = new();
    private readonly List<CarrierKind> _switchCalls = new();
    private CarrierKind? _current = CarrierKind.Udp;
    private int _callCount;

    public Func<CarrierKind, int, Exception?>? FailureForCall { get; set; }
    public Func<CarrierKind, CancellationToken, ValueTask>? Handler { get; set; }
    public Action<CarrierKind, int>? OnCall { get; set; }

    public CarrierKind? Current
    {
        get { lock (_gate) return _current; }
        set { lock (_gate) _current = value; }
    }

    public IReadOnlyList<CarrierKind> SwitchCalls
    {
        get { lock (_gate) return _switchCalls.ToArray(); }
    }

    public int CallCount
    {
        get { lock (_gate) return _callCount; }
    }

    public async ValueTask SwitchAsync(CarrierKind target, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int call;
        lock (_gate)
        {
            _callCount++;
            call = _callCount;
            _switchCalls.Add(target);
        }
        OnCall?.Invoke(target, call);
        Func<CarrierKind, CancellationToken, ValueTask>? handler = Handler;
        if (handler is not null)
            await handler(target, cancellationToken);
        Exception? failure = FailureForCall?.Invoke(target, call);
        if (failure is not null)
            throw failure;
        lock (_gate)
            _current = target;
    }
}

/// <summary>Records snapshots and lets tests await a specific published snapshot without sleeping.</summary>
internal sealed class FakeStatePublisher : ICarrierStatePublisher
{
    private readonly object _gate = new();
    private readonly List<CarrierSnapshot> _snapshots = new();
    private TaskCompletionSource? _waiter;

    public bool ThrowOnPublish { get; set; }

    public IReadOnlyList<CarrierSnapshot> Snapshots
    {
        get { lock (_gate) return _snapshots.ToArray(); }
    }

    public int PublishCount
    {
        get { lock (_gate) return _snapshots.Count; }
    }

    public ValueTask PublishAsync(CarrierSnapshot snapshot, CancellationToken cancellationToken)
    {
        TaskCompletionSource? waiter;
        lock (_gate)
        {
            if (ThrowOnPublish)
                throw new InvalidOperationException("publisher failed");
            _snapshots.Add(snapshot);
            waiter = _waiter;
            _waiter = null;
        }
        waiter?.TrySetResult();
        return ValueTask.CompletedTask;
    }

    /// <summary>Waits for a snapshot at or after <paramref name="startIndex"/> matching the predicate.</summary>
    public async Task<CarrierSnapshot> WaitForAsync(Func<CarrierSnapshot, bool> predicate, int startIndex = 0)
    {
        while (true)
        {
            Task wait;
            lock (_gate)
            {
                for (int i = startIndex; i < _snapshots.Count; i++)
                {
                    if (predicate(_snapshots[i]))
                        return _snapshots[i];
                }
                _waiter ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                wait = _waiter.Task;
            }
            await wait.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }
}

/// <summary>Harness bundling deterministic fakes for coordinator tests.</summary>
internal sealed class CarrierHarness : IAsyncDisposable
{
    public CarrierHarness(
        CarrierSelectionMode mode = CarrierSelectionMode.Auto,
        bool fakeTcpSupported = true,
        bool fireTimers = false)
    {
        Time = new VirtualTimeProvider { FireTimers = fireTimers };
        Signals = new FakeSignalSource();
        Executor = new FakeSwitchExecutor();
        Publisher = new FakeStatePublisher();
        Coordinator = new CarrierCoordinator(Signals, Executor, Publisher, new CarrierCoordinatorOptions
        {
            Mode = mode,
            FakeTcpSupported = fakeTcpSupported,
            TimeProvider = Time,
        });
    }

    public VirtualTimeProvider Time { get; }
    public FakeSignalSource Signals { get; }
    public FakeSwitchExecutor Executor { get; }
    public FakeStatePublisher Publisher { get; }
    public CarrierCoordinator Coordinator { get; }

    public FakeSignalSource.CarrierState Udp => Signals.Udp;
    public FakeSignalSource.CarrierState FakeTcp => Signals.FakeTcp;
    public CarrierSnapshot Snapshot => Coordinator.Snapshot;

    public Task StartAsync(CancellationToken cancellationToken = default) =>
        Coordinator.StartAsync(cancellationToken);

    /// <summary>Manual tick: advances the virtual clock by one nominal tick (timers are disabled in this harness mode) then ticks.</summary>
    public async Task TickAsync(int count = 1)
    {
        for (int i = 0; i < count; i++)
        {
            Time.Advance(CarrierCoordinator.TickInterval);
            await Coordinator.TickAsync();
        }
    }

    public Task<CarrierSnapshot> WaitForSnapshotAsync(Func<CarrierSnapshot, bool> predicate, int startIndex = 0) =>
        Publisher.WaitForAsync(predicate, startIndex);

    public ValueTask DisposeAsync() => Coordinator.DisposeAsync();
}
