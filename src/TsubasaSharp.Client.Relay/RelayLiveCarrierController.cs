using TsubasaSharp.Carrier;

namespace TsubasaSharp.Client.Relay;

/// <summary>Result of one authenticated liveness/RTT probe round on the active carrier.</summary>
internal readonly record struct RelayCarrierPingResult(long RttNanoseconds, bool Lossy, bool Silent);

/// <summary>
/// Connects <see cref="CarrierCoordinator"/> to a live <see cref="RelayStreamClient"/>. Only the
/// auto carrier mode with a relay that negotiated <see cref="TsubasaSharp.Protocol.RelayLiveCarrierProtocol.Capability"/>
/// constructs this class. Delivery deltas come from bytes actually sent and successfully opened on each
/// carrier; loss and silence come from authenticated PingRequest/PingReply rounds. Switching is performed
/// in-place on the same Session and upper-layer mux/rail state.
/// </summary>
internal sealed class RelayLiveCarrierController : ICarrierSignalSource, ICarrierSwitchExecutor, IAsyncDisposable
{
    private readonly CarrierCoordinator _coordinator;
    private readonly Func<CarrierKind, CancellationToken, ValueTask<bool>> _switchCarrier;
    private readonly Func<CarrierKind, CancellationToken, ValueTask<RelayCarrierPingResult>> _measure;
    private readonly Func<CancellationToken, ValueTask<bool>> _probe;
    private readonly Func<CarrierKind, ulong> _takeDelivered;
    private readonly CancellationTokenSource _stop = new();
    private CancellationTokenSource? _probeCts;
    private Task _probeTask = Task.CompletedTask;
    private CarrierKind? _probeCandidate;
    private int _probeUp;
    private int _disposed;

    public RelayLiveCarrierController(
        Func<CarrierKind, CancellationToken, ValueTask<bool>> switchCarrier,
        Func<CarrierKind, CancellationToken, ValueTask<RelayCarrierPingResult>> measure,
        Func<CancellationToken, ValueTask<bool>> probe,
        Func<CarrierKind, ulong> takeDelivered,
        TimeProvider timeProvider,
        bool fakeTcpSupported)
    {
        _switchCarrier = switchCarrier;
        _measure = measure;
        _probe = probe;
        _takeDelivered = takeDelivered;
        _coordinator = new CarrierCoordinator(this, this, options: new CarrierCoordinatorOptions
        {
            Mode = CarrierSelectionMode.Auto,
            FakeTcpSupported = fakeTcpSupported,
            TimeProvider = timeProvider,
        });
    }

    public CarrierSnapshot Snapshot => _coordinator.Snapshot;
    public Task StartAsync() => _coordinator.StartAsync();
    public ValueTask TickAsync(CancellationToken ct = default) => _coordinator.TickAsync(ct);

    public async ValueTask<CarrierSample> SampleAsync(CarrierSampleRequest request, CancellationToken cancellationToken)
    {
        ulong delivered = _takeDelivered(request.Carrier);
        bool probeUp = request.ProbeCarrier is { } candidate && candidate == _probeCandidate && Volatile.Read(ref _probeUp) != 0;
        RelayCarrierPingResult result = await _measure(request.Carrier, cancellationToken).ConfigureAwait(false);
        return new CarrierSample(delivered, result.RttNanoseconds, result.Lossy, result.Silent, probeUp);
    }

    public ValueTask StartProbeAsync(CarrierKind candidate, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        StopProbeCore();
        _probeCandidate = candidate;
        Volatile.Write(ref _probeUp, 0);
        var probeCts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        _probeCts = probeCts;
        _probeTask = Task.Run(async () =>
        {
            bool up = false;
            try { up = await _probe(probeCts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception) { }
            if (!probeCts.IsCancellationRequested) Volatile.Write(ref _probeUp, up ? 1 : 0);
        }, CancellationToken.None);
        return ValueTask.CompletedTask;
    }

    public async ValueTask StopProbeAsync(CarrierKind candidate, CancellationToken cancellationToken)
    {
        Task task = StopProbeCore();
        try { await task.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { }
    }

    private Task StopProbeCore()
    {
        Volatile.Write(ref _probeUp, 0);
        _probeCandidate = null;
        CancellationTokenSource? probeCts = _probeCts;
        _probeCts = null;
        if (probeCts is not null)
        {
            try { probeCts.Cancel(); } catch (ObjectDisposedException) { }
            probeCts.Dispose();
        }
        Task task = _probeTask;
        _probeTask = Task.CompletedTask;
        return task;
    }

    public async ValueTask SwitchAsync(CarrierKind target, CancellationToken cancellationToken)
    {
        if (await _switchCarrier(target, cancellationToken).ConfigureAwait(false)) return;
        throw new InvalidOperationException($"live carrier switch to {target} failed; the previous carrier remains selected.");
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
        Task probe = StopProbeCore();
        try { await probe.ConfigureAwait(false); } catch (Exception) { }
        try { await _coordinator.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
        _stop.Dispose();
    }
}
