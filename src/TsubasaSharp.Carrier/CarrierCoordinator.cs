using System.Threading.Channels;

namespace TsubasaSharp.Carrier;

/// <summary>
/// Stateful runtime coordinator around the pure <see cref="AutoWire"/> selector. It advances the
/// selector once per nominal 2-second tick using an injected clock/timer, asks an injected signal
/// source for application-delivery measurements and probe results, executes carrier actions through
/// an injected switch executor, and publishes an immutable <see cref="CarrierSnapshot"/> to an
/// injected publisher and in-process events.
/// </summary>
/// <remarks>
/// <para>
/// AutoWire constants and decision rules are used unchanged: 2-second ticks, four better trial
/// ticks, two confirmation ticks, 64-tick history, two-tick probe window, and the 5..320 tick
/// wait/rest backoff. UDP is the auto starting wire. Fixed <see cref="CarrierSelectionMode.Udp"/>
/// and <see cref="CarrierSelectionMode.FakeTcp"/> modes never switch carriers: lossy-but-delivering
/// traffic is kept, and a silent configured carrier enters <see cref="CarrierStage.Blocked"/>
/// (fail-closed).
/// </para>
/// <para>
/// Runtime extensions over the pure selector, documented in the module README:
/// (1) a silent-switch guard refuses an immediate switch into a carrier whose latest observation
/// was <see cref="CarrierSample.Silent"/> when the current carrier is silent too (AutoWire dead-path
/// switches bypass trial hysteresis), entering Blocked instead of ping-ponging;
/// (2) AutoWire probe timeout on a silent current carrier, or any switch failure without a usable
/// previous carrier, enters Blocked with ActiveCarrier null and a <see cref="CarrierBlockReason"/>;
/// (3) while Blocked the loop keeps ticking, samples recovery candidates (Auto alternates UDP then
/// fake-TCP, one per tick), and after a successful recovery switch starts a fresh AutoWire
/// measurement window on the recovered carrier (no stale pre-outage history).
/// </para>
/// <para>
/// Lifecycle: <see cref="StartAsync"/> is idempotent while running and serializes concurrent
/// callers; <see cref="RunAsync"/> joins the background loop and completes normally when stopped or
/// when its token is cancelled; <see cref="StopAsync"/> is idempotent, and its token only cancels
/// the caller wait while shutdown continues; <see cref="DisposeAsync"/> stops and makes Start/Run/
/// Tick throw <see cref="ObjectDisposedException"/> while Stop/Dispose remain safe.
/// </para>
/// </remarks>
public sealed class CarrierCoordinator : IAsyncDisposable
{
    /// <summary>Nominal cadence of decision ticks, matching <see cref="AutoWire.TickNanoseconds"/>.</summary>
    public static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(2);

    private enum Lifecycle
    {
        Stopped,
        Starting,
        Running,
        Stopping,
    }

    private enum Health
    {
        Unknown,
        Available,
        Unavailable,
    }

    private readonly object _gate = new();
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly SemaphoreSlim _tickGate = new(1, 1);
    private readonly ICarrierSignalSource _signals;
    private readonly ICarrierSwitchExecutor _executor;
    private readonly ICarrierStatePublisher _publisher;
    private readonly CarrierCoordinatorOptions _options;
    private readonly TimeProvider _time;

    private CarrierSnapshot _snapshot;
    private Lifecycle _lifecycle = Lifecycle.Stopped;
    private Task? _stopTask;
    private CancellationTokenSource? _runCts;
    private ITimer? _timer;
    private Channel<bool>? _tickChannel;
    private Task? _loopTask;
    private int _disposed;

    private AutoWire _machine = new();
    private CarrierStage _stage = CarrierStage.Stopped;
    private CarrierKind? _activeCarrier;
    private CarrierKind? _targetCarrier;
    private CarrierBlockReason _blockReason = CarrierBlockReason.None;
    private string? _blockDetail;
    private string? _lastError;
    private CarrierMeasurement? _lastMeasurement;
    private CarrierDecision? _lastDecision;
    private long _revision;
    private long _decisionSequence;
    private long _tickCount;
    private ulong _deliveredAccumulator;
    private CarrierKind? _probeCarrier;
    private int _recoveryCursor;
    private Health _udpHealth = Health.Unknown;
    private Health _fakeTcpHealth = Health.Unknown;
    private long _lastRaisedDecisionSequence;

    /// <summary>Creates a coordinator over the injected ports and options.</summary>
    /// <param name="signals">Signal source supplying measurements, liveness and fake-TCP probes.</param>
    /// <param name="executor">Data-plane switch executor.</param>
    /// <param name="publisher">Optional state publisher; null uses a no-op publisher.</param>
    /// <param name="options">Optional policy; defaults to auto mode with <see cref="TimeProvider.System"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="signals"/> or <paramref name="executor"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The mode in <paramref name="options"/> is undefined.</exception>
    /// <exception cref="ArgumentException">The options carry a null <see cref="TimeProvider"/>.</exception>
    public CarrierCoordinator(
        ICarrierSignalSource signals,
        ICarrierSwitchExecutor executor,
        ICarrierStatePublisher? publisher = null,
        CarrierCoordinatorOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(signals);
        ArgumentNullException.ThrowIfNull(executor);
        _signals = signals;
        _executor = executor;
        _publisher = publisher ?? NullPublisher.Instance;
        _options = options ?? new CarrierCoordinatorOptions();
        _options.Validate();
        _time = _options.TimeProvider;
        _snapshot = new CarrierSnapshot(
            0,
            CarrierStage.Stopped,
            _options.Mode,
            _options.FakeTcpSupported,
            null,
            null,
            CarrierBlockReason.None,
            null,
            null,
            null,
            null,
            0,
            _time.GetUtcNow());
    }

    /// <summary>Raised after every snapshot change, never while internal locks are held. Handler exceptions are isolated.</summary>
    public event Action<CarrierSnapshot>? Changed;

    /// <summary>Raised when a decision newer than the last raised one is published. Handler exceptions are isolated.</summary>
    public event Action<CarrierDecision>? DecisionMade;

    /// <summary>Latest immutable snapshot; safe to read from any thread.</summary>
    public CarrierSnapshot Snapshot
    {
        get
        {
            lock (_gate)
                return _snapshot;
        }
    }

    /// <summary>
    /// Starts the background tick loop. Idempotent while running; concurrent callers serialize on
    /// the lifecycle gate. A cancelled token or disposal throws without starting. Operational
    /// failures (unsupported fake-TCP, initial switch throwing) are reported as Blocked snapshots,
    /// not exceptions.
    /// </summary>
    /// <param name="cancellationToken">Cancels waiting for/aborting startup.</param>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (_lifecycle == Lifecycle.Running)
                    return;
                if (_lifecycle != Lifecycle.Stopped)
                    throw new InvalidOperationException($"CarrierCoordinator cannot start while {_lifecycle}.");
            }
            await StartOwnedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>
    /// Runs the coordinator until it is stopped or <paramref name="cancellationToken"/> is
    /// cancelled. Starts the coordinator when it is stopped. Cancellation requests a graceful stop,
    /// waits for cleanup, and completes normally (no <see cref="OperationCanceledException"/>). An
    /// already cancelled token returns without starting. Concurrent calls join the same loop.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (cancellationToken.IsCancellationRequested)
            return;
        try
        {
            await StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        Task? loop;
        lock (_gate)
            loop = _loopTask;
        if (loop is null)
            return;
        if (!cancellationToken.CanBeCanceled)
        {
            await loop.ConfigureAwait(false);
            return;
        }

        using CancellationTokenSource stopWait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task cancellation = Task.Delay(Timeout.InfiniteTimeSpan, stopWait.Token);
        Task completed = await Task.WhenAny(loop, cancellation).ConfigureAwait(false);
        stopWait.Cancel(); // releases the delay timer and the registration on the caller token
        if (ReferenceEquals(completed, loop))
        {
            await loop.ConfigureAwait(false);
            return;
        }

        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        await loop.ConfigureAwait(false);
    }

    /// <summary>
    /// Stops the coordinator and awaits full cleanup. Idempotent; safe before start, while
    /// starting, while blocked and after disposal. Cancelling <paramref name="cancellationToken"/>
    /// only cancels this caller wait: shutdown continues in the background and a later call joins
    /// it.
    /// </summary>
    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        Task stop = BeginStop();
        return cancellationToken.CanBeCanceled ? stop.WaitAsync(cancellationToken) : stop;
    }

    /// <summary>
    /// Performs exactly one decision tick immediately, serialized with the background timer loop.
    /// Each call is one nominal 2-second AutoWire tick. Valid only while started; stops the
    /// coordinator by the time it throws <see cref="InvalidOperationException"/> after StopAsync.
    /// </summary>
    public async ValueTask TickAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        await _tickGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            CancellationToken runToken;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                if (_lifecycle != Lifecycle.Running || _runCts is null)
                    throw new InvalidOperationException("CarrierCoordinator is not running. Call StartAsync or RunAsync first.");
                runToken = _runCts.Token;
            }
            if (runToken.IsCancellationRequested)
                return;
            try
            {
                await TickCoreAsync(runToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (runToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                await FailSafeAsync(ex, runToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _tickGate.Release();
        }
    }

    /// <summary>Stops the coordinator and releases resources. Idempotent; after disposal Start/Run/Tick throw <see cref="ObjectDisposedException"/> while Stop/Dispose remain safe.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try
        {
            await StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _runCts?.Dispose();
                _runCts = null;
            }
        }
    }

    private sealed class NullPublisher : ICarrierStatePublisher
    {
        public static readonly NullPublisher Instance = new();

        public ValueTask PublishAsync(CarrierSnapshot snapshot, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    private Task BeginStop()
    {
        TaskCompletionSource? completion = null;
        lock (_gate)
        {
            if (_stopTask is not null)
                return _stopTask;
            if (_lifecycle == Lifecycle.Stopped)
                return Task.CompletedTask;
            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _stopTask = completion.Task;
        }
        _ = CompleteStopAsync(completion);
        return completion.Task;
    }

    private async Task CompleteStopAsync(TaskCompletionSource completion)
    {
        try
        {
            await StopOwnedAsync().ConfigureAwait(false);
            completion.TrySetResult();
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
        }
    }

    private async Task StartOwnedAsync(CancellationToken cancellationToken)
    {
        CarrierKind initial = _options.Mode == CarrierSelectionMode.FakeTcp ? CarrierKind.FakeTcp : CarrierKind.Udp;
        lock (_gate)
        {
            _lifecycle = Lifecycle.Starting;
            _stage = CarrierStage.Starting;
            _activeCarrier = null;
            _targetCarrier = null;
            _blockReason = CarrierBlockReason.None;
            _blockDetail = null;
            _lastError = null;
            _lastMeasurement = null;
            _lastDecision = null;
            _probeCarrier = null;
            _deliveredAccumulator = 0;
            _tickCount = 0;
            _recoveryCursor = 0;
            _udpHealth = Health.Unknown;
            _fakeTcpHealth = _options.FakeTcpSupported ? Health.Unknown : Health.Unavailable;
            _machine = new AutoWire(initial == CarrierKind.FakeTcp);
        }

        try
        {
            await PublishSnapshotAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            if (initial == CarrierKind.FakeTcp && !_options.FakeTcpSupported)
            {
                lock (_gate)
                {
                    _stage = CarrierStage.Blocked;
                    _blockReason = CarrierBlockReason.FakeTcpUnsupported;
                    _blockDetail = "fake-tcp is not supported on this platform";
                    RecordDecisionLocked(CarrierDecisionKind.Block, null, null, _blockDetail);
                }
            }
            else
            {
                string? failure = null;
                try
                {
                    await _executor.SwitchAsync(initial, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    failure = $"initial switch to {initial} failed: {ex.Message}";
                }

                cancellationToken.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    if (failure is null)
                    {
                        _activeCarrier = initial;
                        _stage = CarrierStage.Steady;
                        SetHealthLocked(initial, Health.Available);
                        RecordDecisionLocked(CarrierDecisionKind.Start, null, initial, $"initial carrier {initial}");
                    }
                    else
                    {
                        _stage = CarrierStage.Blocked;
                        _blockReason = CarrierBlockReason.InitialSwitchFailed;
                        _blockDetail = failure;
                        _lastError = failure;
                        RecordDecisionLocked(CarrierDecisionKind.Block, null, initial, failure);
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            CancellationTokenSource cts = new();
            Channel<bool> tickChannel = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropWrite,
            });
            lock (_gate)
            {
                _runCts = cts;
                _tickChannel = tickChannel;
            }
            ITimer timer = _time.CreateTimer(static state => ((CarrierCoordinator)state!).OnTimer(), this, TickInterval, TickInterval);
            lock (_gate)
            {
                _timer = timer;
                _loopTask = LoopAsync(tickChannel.Reader, cts.Token);
                _lifecycle = Lifecycle.Running;
            }
            await PublishSnapshotAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await AbortStartAsync().ConfigureAwait(false);
            throw;
        }
        catch
        {
            await AbortStartAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task AbortStartAsync()
    {
        CancellationTokenSource? cts;
        ITimer? timer;
        Channel<bool>? channel;
        Task? loop;
        lock (_gate)
        {
            cts = _runCts;
            timer = _timer;
            channel = _tickChannel;
            loop = _loopTask;
            _runCts = null;
            _timer = null;
            _tickChannel = null;
            _loopTask = null;
            _lifecycle = Lifecycle.Stopped;
            _stage = CarrierStage.Stopped;
            _activeCarrier = null;
            _targetCarrier = null;
            _blockReason = CarrierBlockReason.None;
            _blockDetail = null;
            _probeCarrier = null;
        }
        timer?.Dispose();
        channel?.Writer.TryComplete();
        if (cts is not null)
        {
            cts.Cancel();
            if (loop is not null)
            {
                try
                {
                    await loop.ConfigureAwait(false);
                }
                catch
                {
                }
            }
            cts.Dispose();
        }
        await PublishSnapshotAsync().ConfigureAwait(false);
    }

    private void OnTimer()
    {
        Channel<bool>? channel = Volatile.Read(ref _tickChannel);
        channel?.Writer.TryWrite(true);
    }

    private async Task LoopAsync(ChannelReader<bool> ticks, CancellationToken cancellationToken)
    {
        try
        {
            while (await ticks.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                while (ticks.TryRead(out _))
                {
                }
                try
                {
                    await TickSerializedAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async ValueTask TickSerializedAsync(CancellationToken runToken)
    {
        await _tickGate.WaitAsync(runToken).ConfigureAwait(false);
        try
        {
            if (runToken.IsCancellationRequested)
                return;
            lock (_gate)
            {
                if (_lifecycle != Lifecycle.Running)
                    return;
            }
            try
            {
                await TickCoreAsync(runToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (runToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                await FailSafeAsync(ex, runToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _tickGate.Release();
        }
    }

    private async Task StopOwnedAsync()
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            CancellationTokenSource? cts;
            ITimer? timer;
            Channel<bool>? channel;
            Task? loop;
            lock (_gate)
            {
                if (_lifecycle == Lifecycle.Stopped)
                    return;
                _lifecycle = Lifecycle.Stopping;
                cts = _runCts;
                timer = _timer;
                channel = _tickChannel;
                loop = _loopTask;
            }

            timer?.Dispose();
            channel?.Writer.TryComplete();
            try
            {
                cts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            if (loop is not null)
            {
                try
                {
                    await loop.ConfigureAwait(false);
                }
                catch
                {
                }
            }

            await _tickGate.WaitAsync().ConfigureAwait(false);
            try
            {
                CarrierKind? previousActive;
                CarrierKind? probe;
                lock (_gate)
                {
                    previousActive = _activeCarrier;
                    probe = _probeCarrier;
                    _probeCarrier = null;
                    _stage = CarrierStage.Stopping;
                    _activeCarrier = null;
                    _targetCarrier = null;
                    _blockReason = CarrierBlockReason.None;
                    _blockDetail = null;
                }
                await PublishSnapshotAsync().ConfigureAwait(false);

                if (probe is not null)
                {
                    try
                    {
                        await _signals.StopProbeAsync(probe.Value, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        lock (_gate)
                            _lastError = $"stopping probe for {probe} failed: {ex.Message}";
                    }
                }

                lock (_gate)
                {
                    _lifecycle = Lifecycle.Stopped;
                    _stage = CarrierStage.Stopped;
                    _activeCarrier = null;
                    _targetCarrier = null;
                    _blockReason = CarrierBlockReason.None;
                    _blockDetail = null;
                    _probeCarrier = null;
                    _machine = new AutoWire();
                    _deliveredAccumulator = 0;
                    _udpHealth = Health.Unknown;
                    _fakeTcpHealth = _options.FakeTcpSupported ? Health.Unknown : Health.Unavailable;
                    RecordDecisionLocked(CarrierDecisionKind.Stop, previousActive, null, "coordinator stopped");
                }
                await PublishSnapshotAsync().ConfigureAwait(false);

                lock (_gate)
                {
                    cts?.Dispose();
                    if (ReferenceEquals(_runCts, cts))
                        _runCts = null;
                    if (ReferenceEquals(_timer, timer))
                        _timer = null;
                    if (ReferenceEquals(_tickChannel, channel))
                        _tickChannel = null;
                    if (ReferenceEquals(_loopTask, loop))
                        _loopTask = null;
                }
            }
            finally
            {
                _tickGate.Release();
            }
        }
        finally
        {
            lock (_gate)
                _stopTask = null;
            _lifecycleGate.Release();
        }
    }

    private async ValueTask TickCoreAsync(CancellationToken runToken)
    {
        CarrierStage stage;
        CarrierKind? active;
        CarrierKind? probe;
        CarrierSelectionMode mode;
        bool fakeSupported;
        lock (_gate)
        {
            if (_lifecycle != Lifecycle.Running)
                return;
            stage = _stage;
            active = _activeCarrier;
            probe = _probeCarrier;
            mode = _options.Mode;
            fakeSupported = _options.FakeTcpSupported;
        }

        if (stage == CarrierStage.Blocked)
        {
            await BlockedTickAsync(runToken).ConfigureAwait(false);
            return;
        }
        if (active is null)
            return;
        CarrierKind current = active.Value;

        CarrierSample sample;
        try
        {
            sample = await _signals.SampleAsync(new CarrierSampleRequest(current, probe, false), runToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (runToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            await EnterBlockedAsync(CarrierBlockReason.PortFailure, $"sampling {current} failed: {ex.Message}", current, runToken).ConfigureAwait(false);
            return;
        }
        if (runToken.IsCancellationRequested)
            return;

        lock (_gate)
        {
            _tickCount++;
            _lastMeasurement = new CarrierMeasurement(
                current, sample.DeliveredBytesDelta, sample.RttNanoseconds, sample.Lossy, sample.Silent, probe is not null && sample.ProbeUp);
            SetHealthLocked(current, sample.Silent ? Health.Unavailable : Health.Available);
            if (probe is not null && sample.ProbeUp)
                SetHealthLocked(probe.Value, Health.Available);
        }

        if (mode != CarrierSelectionMode.Auto)
        {
            if (sample.Silent)
            {
                await EnterBlockedAsync(CarrierBlockReason.ConfiguredCarrierUnavailable, $"{current} is silent", current, runToken).ConfigureAwait(false);
                return;
            }
            lock (_gate)
            {
                _stage = CarrierStage.Steady;
                _targetCarrier = null;
            }
            await PublishSnapshotAsync().ConfigureAwait(false);
            return;
        }

        if (!fakeSupported && sample.Silent)
        {
            await EnterBlockedAsync(
                CarrierBlockReason.AllCarriersUnavailable,
                $"{current} is silent and fake-tcp is not supported on this platform",
                current,
                runToken).ConfigureAwait(false);
            return;
        }

        bool probeUp = probe is not null && sample.ProbeUp;
        AutoWireAction action;
        AutoWireSnapshot before;
        AutoWireSnapshot after;
        lock (_gate)
        {
            before = _machine.CaptureSnapshot();
            _deliveredAccumulator = unchecked(_deliveredAccumulator + sample.DeliveredBytesDelta);
            action = _machine.Step(new AutoWireInput(_deliveredAccumulator, 0, sample.RttNanoseconds, sample.Lossy, sample.Silent, probeUp));
            after = _machine.CaptureSnapshot();
        }
        if (runToken.IsCancellationRequested)
            return;

        switch (action)
        {
            case AutoWireAction.StartProbe:
                await HandleStartProbeAsync(current, sample, runToken).ConfigureAwait(false);
                return;
            case AutoWireAction.StopProbe:
                await HandleStopProbeAsync(current, after, sample, probe, runToken).ConfigureAwait(false);
                return;
            case AutoWireAction.ToFakeTcp:
            case AutoWireAction.ToUdp:
                CarrierKind target = action == AutoWireAction.ToFakeTcp ? CarrierKind.FakeTcp : CarrierKind.Udp;
                await HandleSwitchActionAsync(current, target, before, after, sample, probe, runToken).ConfigureAwait(false);
                return;
            default:
                await HandleNoActionAsync(current, before, after, runToken).ConfigureAwait(false);
                return;
        }
    }

    private async ValueTask HandleNoActionAsync(
        CarrierKind current,
        AutoWireSnapshot before,
        AutoWireSnapshot after,
        CancellationToken runToken)
    {
        CarrierStage stage = StageOf(after.Phase);
        if (after.Phase == AutoWirePhase.Probing && !_options.FakeTcpSupported)
            stage = CarrierStage.Steady;
        bool confirmKept = before.Phase == AutoWirePhase.Confirm && after.Phase == AutoWirePhase.Steady;
        lock (_gate)
        {
            _stage = stage;
            _targetCarrier = TargetOf(stage, current);
            if (confirmKept)
                RecordDecisionLocked(CarrierDecisionKind.Keep, current, current, $"confirmation passed; keeping {current}");
        }
        await PublishSnapshotAsync().ConfigureAwait(false);
    }

    private async ValueTask HandleStartProbeAsync(
        CarrierKind current,
        CarrierSample sample,
        CancellationToken runToken)
    {
        CarrierKind candidate = Other(current);
        if (!_options.FakeTcpSupported || candidate != CarrierKind.FakeTcp)
        {
            if (sample.Silent)
            {
                await EnterBlockedAsync(
                    CarrierBlockReason.AllCarriersUnavailable,
                    $"{current} is silent and fake-tcp is not supported on this platform",
                    current,
                    runToken).ConfigureAwait(false);
                return;
            }
            lock (_gate)
            {
                _stage = CarrierStage.Steady;
                _targetCarrier = null;
                SetHealthLocked(candidate, Health.Unavailable);
            }
            await PublishSnapshotAsync().ConfigureAwait(false);
            return;
        }

        string reason = sample.Silent
            ? $"{current} is silent; probing fake-tcp"
            : $"{current} is lossy; probing fake-tcp";
        lock (_gate)
        {
            _probeCarrier = candidate;
            _stage = CarrierStage.Probing;
            _targetCarrier = candidate;
            RecordDecisionLocked(CarrierDecisionKind.Probe, current, candidate, reason);
        }

        string? error = null;
        try
        {
            await _signals.StartProbeAsync(candidate, runToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (runToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            error = $"starting probe for {candidate} failed: {ex.Message}";
        }
        if (runToken.IsCancellationRequested)
            return;
        if (error is not null)
        {
            lock (_gate)
            {
                _lastError = error;
                SetHealthLocked(candidate, Health.Unavailable);
            }
        }
        await PublishSnapshotAsync().ConfigureAwait(false);
    }

    private async ValueTask HandleStopProbeAsync(
        CarrierKind current,
        AutoWireSnapshot after,
        CarrierSample sample,
        CarrierKind? probe,
        CancellationToken runToken)
    {
        if (probe is not null)
            await StopProbeAsync(probe.Value, runToken).ConfigureAwait(false);
        if (runToken.IsCancellationRequested)
            return;

        if (after.Dead && sample.Silent)
        {
            string detail = !_options.FakeTcpSupported
                ? $"{current} is silent and fake-tcp is not supported on this platform"
                : $"{current} is silent and the fake-tcp probe did not come up";
            await EnterBlockedAsync(CarrierBlockReason.AllCarriersUnavailable, detail, current, runToken).ConfigureAwait(false);
            return;
        }

        string reason;
        if (after.Dead && !sample.Silent)
            reason = $"{current} signal returned; probe stopped; keeping {current}";
        else if (!_options.FakeTcpSupported)
            reason = $"fake-tcp is not supported on this platform; keeping {current}";
        else
            reason = $"probe did not come up; keeping {current} and backing off";

        lock (_gate)
        {
            _probeCarrier = null;
            if (probe is not null && GetHealthLocked(probe.Value) != Health.Available)
                SetHealthLocked(probe.Value, Health.Unavailable);
            _stage = CarrierStage.Steady;
            _targetCarrier = null;
            RecordDecisionLocked(CarrierDecisionKind.Keep, current, current, reason);
        }
        await PublishSnapshotAsync().ConfigureAwait(false);
    }

    private async ValueTask HandleSwitchActionAsync(
        CarrierKind current,
        CarrierKind target,
        AutoWireSnapshot before,
        AutoWireSnapshot after,
        CarrierSample sample,
        CarrierKind? probe,
        CancellationToken runToken)
    {
        bool targetKnownUnavailable;
        lock (_gate)
            targetKnownUnavailable = sample.Silent && GetHealthLocked(target) == Health.Unavailable;
        if (targetKnownUnavailable)
        {
            lock (_gate)
                _machine.SwitchFailed();
            if (probe is not null)
                await StopProbeAsync(probe.Value, runToken).ConfigureAwait(false);
            await EnterBlockedAsync(
                CarrierBlockReason.AllCarriersUnavailable,
                $"{current} is silent and {target} is already known unavailable; refusing switch",
                current,
                runToken).ConfigureAwait(false);
            return;
        }

        if (probe is not null)
            await StopProbeAsync(probe.Value, runToken).ConfigureAwait(false);
        if (runToken.IsCancellationRequested)
            return;

        string reason = DescribeSwitch(before.Phase, after.Phase, current, target);
        lock (_gate)
        {
            _stage = CarrierStage.Switching;
            _targetCarrier = target;
        }
        await PublishSnapshotAsync().ConfigureAwait(false);
        if (runToken.IsCancellationRequested)
            return;

        try
        {
            await _executor.SwitchAsync(target, runToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (runToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            await RecoverFromSwitchFailureAsync(current, target, ex, runToken).ConfigureAwait(false);
            return;
        }
        if (runToken.IsCancellationRequested)
            return;

        CarrierStage stage = StageOf(after.Phase);
        lock (_gate)
        {
            _activeCarrier = target;
            SetHealthLocked(target, Health.Available);
            _stage = stage;
            _targetCarrier = TargetOf(stage, target);
            _probeCarrier = null;
            RecordDecisionLocked(CarrierDecisionKind.Switch, current, target, reason);
        }
        await PublishSnapshotAsync().ConfigureAwait(false);
    }

    private async ValueTask RecoverFromSwitchFailureAsync(
        CarrierKind current,
        CarrierKind target,
        Exception switchError,
        CancellationToken runToken)
    {
        bool currentUsable;
        lock (_gate)
        {
            _machine.SwitchFailed();
            _lastError = $"switching from {current} to {target} failed: {switchError.Message}";
            SetHealthLocked(target, Health.Unavailable);
            currentUsable = GetHealthLocked(current) == Health.Available;
        }

        if (!currentUsable)
        {
            await EnterBlockedAsync(
                CarrierBlockReason.SwitchFailed,
                $"switch to {target} failed ({switchError.Message}) and {current} is unavailable; no carrier to roll back to",
                current,
                runToken).ConfigureAwait(false);
            return;
        }

        lock (_gate)
        {
            _stage = CarrierStage.Switching;
            _targetCarrier = current;
            _probeCarrier = null;
        }
        await PublishSnapshotAsync().ConfigureAwait(false);
        if (runToken.IsCancellationRequested)
            return;

        try
        {
            await _executor.SwitchAsync(current, runToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (runToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception rollbackError)
        {
            await EnterBlockedAsync(
                CarrierBlockReason.RollbackFailed,
                $"switch to {target} failed ({switchError.Message}); rollback to {current} failed ({rollbackError.Message})",
                current,
                runToken).ConfigureAwait(false);
            return;
        }
        if (runToken.IsCancellationRequested)
            return;

        lock (_gate)
        {
            _activeCarrier = current;
            _stage = CarrierStage.Steady;
            _targetCarrier = null;
            SetHealthLocked(current, Health.Available);
            RecordDecisionLocked(
                CarrierDecisionKind.Rollback,
                target,
                current,
                $"switch to {target} failed ({switchError.Message}); rolled back to {current}");
        }
        await PublishSnapshotAsync().ConfigureAwait(false);
    }

    private async ValueTask EnterBlockedAsync(
        CarrierBlockReason reason,
        string detail,
        CarrierKind? from,
        CancellationToken runToken)
    {
        CarrierKind? probe;
        lock (_gate)
        {
            probe = _probeCarrier;
            _probeCarrier = null;
        }
        if (probe is not null)
        {
            try
            {
                await _signals.StopProbeAsync(probe.Value, runToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (runToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lock (_gate)
                    _lastError = $"stopping probe for {probe} failed: {ex.Message}";
            }
        }
        if (runToken.IsCancellationRequested)
            return;

        lock (_gate)
        {
            _stage = CarrierStage.Blocked;
            _activeCarrier = null;
            _targetCarrier = null;
            _blockReason = reason;
            _blockDetail = detail;
            _recoveryCursor = 0;
            RecordDecisionLocked(CarrierDecisionKind.Block, from, null, detail);
        }
        await PublishSnapshotAsync().ConfigureAwait(false);
    }

    private async ValueTask BlockedTickAsync(CancellationToken runToken)
    {
        CarrierKind candidate;
        lock (_gate)
        {
            candidate = SelectRecoveryCandidateLocked(out bool canRecover);
            if (!canRecover)
                return;
            _tickCount++;
        }

        CarrierSample sample;
        try
        {
            sample = await _signals.SampleAsync(new CarrierSampleRequest(candidate, null, true), runToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (runToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                _lastError = $"recovery sampling of {candidate} failed: {ex.Message}";
                SetHealthLocked(candidate, Health.Unavailable);
            }
            if (!runToken.IsCancellationRequested)
                await PublishSnapshotAsync().ConfigureAwait(false);
            return;
        }
        if (runToken.IsCancellationRequested)
            return;

        bool reachable = !sample.Silent;
        lock (_gate)
        {
            _lastMeasurement = new CarrierMeasurement(
                candidate, sample.DeliveredBytesDelta, sample.RttNanoseconds, sample.Lossy, sample.Silent, false);
            SetHealthLocked(candidate, reachable ? Health.Available : Health.Unavailable);
        }
        if (!reachable)
        {
            await PublishSnapshotAsync().ConfigureAwait(false);
            return;
        }

        lock (_gate)
        {
            _stage = CarrierStage.Switching;
            _targetCarrier = candidate;
        }
        await PublishSnapshotAsync().ConfigureAwait(false);
        if (runToken.IsCancellationRequested)
            return;

        try
        {
            await _executor.SwitchAsync(candidate, runToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (runToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                _lastError = $"recovery switch to {candidate} failed: {ex.Message}";
                SetHealthLocked(candidate, Health.Unavailable);
                _stage = CarrierStage.Blocked;
                _targetCarrier = null;
                string baseDetail = _blockDetail ?? "no carrier is usable";
                _blockDetail = $"{baseDetail}; recovery switch to {candidate} failed: {ex.Message}";
                if (_blockReason == CarrierBlockReason.None)
                    _blockReason = CarrierBlockReason.SwitchFailed;
            }
            await PublishSnapshotAsync().ConfigureAwait(false);
            return;
        }
        if (runToken.IsCancellationRequested)
            return;

        lock (_gate)
        {
            _activeCarrier = candidate;
            _stage = CarrierStage.Steady;
            _targetCarrier = null;
            _blockReason = CarrierBlockReason.None;
            _blockDetail = null;
            _lastError = null;
            _probeCarrier = null;
            _machine = new AutoWire(candidate == CarrierKind.FakeTcp);
            _deliveredAccumulator = 0;
            SetHealthLocked(candidate, Health.Available);
            RecordDecisionLocked(
                CarrierDecisionKind.Recover,
                null,
                candidate,
                $"{candidate} is reachable again; recovered from Blocked");
        }
        await PublishSnapshotAsync().ConfigureAwait(false);
    }

    private async ValueTask StopProbeAsync(CarrierKind probe, CancellationToken runToken)
    {
        try
        {
            await _signals.StopProbeAsync(probe, runToken).ConfigureAwait(false);
            lock (_gate)
            {
                if (_probeCarrier == probe)
                    _probeCarrier = null;
            }
        }
        catch (OperationCanceledException) when (runToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                if (_probeCarrier == probe)
                    _probeCarrier = null;
                _lastError = $"stopping probe for {probe} failed: {ex.Message}";
            }
        }
    }

    private async ValueTask FailSafeAsync(Exception exception, CancellationToken runToken)
    {
        if (runToken.IsCancellationRequested)
            return;
        try
        {
            CarrierKind? from;
            lock (_gate)
            {
                if (_lifecycle != Lifecycle.Running || _stage is CarrierStage.Stopped or CarrierStage.Blocked)
                    return;
                from = _activeCarrier;
            }
            await EnterBlockedAsync(CarrierBlockReason.PortFailure, $"unexpected coordinator failure: {exception.Message}", from, runToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (runToken.IsCancellationRequested)
        {
        }
    }

    private async ValueTask PublishSnapshotAsync()
    {
        CarrierSnapshot snapshot;
        CarrierDecision? decision = null;
        lock (_gate)
        {
            _revision++;
            snapshot = new CarrierSnapshot(
                _revision,
                _stage,
                _options.Mode,
                _options.FakeTcpSupported,
                _activeCarrier,
                _targetCarrier,
                _stage == CarrierStage.Blocked ? _blockReason : CarrierBlockReason.None,
                _stage == CarrierStage.Blocked ? _blockDetail : null,
                _lastMeasurement,
                _lastDecision,
                _lastError,
                _tickCount,
                _time.GetUtcNow());
            _snapshot = snapshot;
            if (_lastDecision is not null && _lastDecision.Sequence > _lastRaisedDecisionSequence)
            {
                decision = _lastDecision;
                _lastRaisedDecisionSequence = _lastDecision.Sequence;
            }
        }

        Action<CarrierSnapshot>? changed = Changed;
        if (changed is not null)
        {
            foreach (Delegate handler in changed.GetInvocationList())
            {
                try
                {
                    ((Action<CarrierSnapshot>)handler)(snapshot);
                }
                catch
                {
                }
            }
        }
        if (decision is not null)
        {
            Action<CarrierDecision>? decisionHandlers = DecisionMade;
            if (decisionHandlers is not null)
            {
                foreach (Delegate handler in decisionHandlers.GetInvocationList())
                {
                    try
                    {
                        ((Action<CarrierDecision>)handler)(decision);
                    }
                    catch
                    {
                    }
                }
            }
        }

        try
        {
            await _publisher.PublishAsync(snapshot, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Observers must not be able to alter carrier decisions.
        }
    }

    private CarrierKind SelectRecoveryCandidateLocked(out bool canRecover)
    {
        canRecover = true;
        switch (_options.Mode)
        {
            case CarrierSelectionMode.Udp:
                return CarrierKind.Udp;
            case CarrierSelectionMode.FakeTcp:
                canRecover = _options.FakeTcpSupported;
                return CarrierKind.FakeTcp;
            default:
                if (!_options.FakeTcpSupported)
                {
                    _recoveryCursor = 0;
                    return CarrierKind.Udp;
                }
                CarrierKind candidate = _recoveryCursor == 0 ? CarrierKind.Udp : CarrierKind.FakeTcp;
                _recoveryCursor = 1 - _recoveryCursor;
                return candidate;
        }
    }

    private CarrierDecision RecordDecisionLocked(
        CarrierDecisionKind kind,
        CarrierKind? from,
        CarrierKind? to,
        string reason)
    {
        _decisionSequence++;
        CarrierDecision decision = new(_decisionSequence, _time.GetUtcNow(), kind, from, to, reason);
        _lastDecision = decision;
        return decision;
    }

    private Health GetHealthLocked(CarrierKind carrier) =>
        carrier == CarrierKind.Udp ? _udpHealth : _fakeTcpHealth;

    private void SetHealthLocked(CarrierKind carrier, Health health)
    {
        if (carrier == CarrierKind.Udp)
            _udpHealth = health;
        else
            _fakeTcpHealth = health;
    }

    private static CarrierKind Other(CarrierKind carrier) =>
        carrier == CarrierKind.Udp ? CarrierKind.FakeTcp : CarrierKind.Udp;

    private static CarrierStage StageOf(AutoWirePhase phase) => phase switch
    {
        AutoWirePhase.Steady => CarrierStage.Steady,
        AutoWirePhase.Probing => CarrierStage.Probing,
        AutoWirePhase.Trial => CarrierStage.Trial,
        AutoWirePhase.Confirm => CarrierStage.Confirm,
        _ => throw new InvalidOperationException($"Unknown AutoWire phase {phase}."),
    };

    private static CarrierKind? TargetOf(CarrierStage stage, CarrierKind active) => stage switch
    {
        CarrierStage.Probing => Other(active),
        CarrierStage.Trial => active,
        CarrierStage.Confirm => Other(active),
        _ => null,
    };

    private static string DescribeSwitch(
        AutoWirePhase beforePhase,
        AutoWirePhase afterPhase,
        CarrierKind from,
        CarrierKind to) => beforePhase switch
    {
        AutoWirePhase.Probing => afterPhase == AutoWirePhase.Steady
            ? $"probe for {to} is up while {from} is silent; switching to {to}"
            : $"probe for {to} is up; switching to {to} for trial",
        AutoWirePhase.Trial => afterPhase == AutoWirePhase.Confirm
            ? $"trial on {from} met the improvement threshold; returning to {to} for confirmation"
            : $"trial on {from} did not improve; returning to {to}",
        AutoWirePhase.Confirm => $"confirmation failed on {from}; accepting {to}",
        AutoWirePhase.Steady => afterPhase == AutoWirePhase.Trial
            ? $"{from} steady window elapsed; returning to {to} for a trial"
            : $"{from} is silent; switching to {to}",
        _ => $"switching {from} -> {to}",
    };
}
