namespace TsubasaSharp.Carrier;

/// <summary>One observation window requested by <see cref="CarrierCoordinator"/>.</summary>
/// <param name="Carrier">Carrier described by the sample: the active carrier, or the recovery candidate while Blocked.</param>
/// <param name="ProbeCarrier">Candidate whose probe is currently open, or null when no probe is active.</param>
/// <param name="Recovery">True while Blocked; <see cref="CarrierSample.Silent"/> false then means the candidate is reachable again.</param>
public readonly record struct CarrierSampleRequest(CarrierKind Carrier, CarrierKind? ProbeCarrier, bool Recovery);

/// <summary>Application-delivery and liveness measurements for one nominal 2-second decision tick.</summary>
/// <param name="DeliveredBytesDelta">Application bytes delivered through the sampled carrier since its previous sample (a delta, not a cumulative counter).</param>
/// <param name="RttNanoseconds">Measured path RTT in nanoseconds; 0 means unmeasured (AutoWire ignores non-positive RTT).</param>
/// <param name="Lossy">Recent loss was observed on the sampled carrier (either direction).</param>
/// <param name="Silent">Data sent to the server was not answered; the sampled carrier is treated as unavailable.</param>
/// <param name="ProbeUp">True when <see cref="CarrierSampleRequest.ProbeCarrier"/> was non-null and that candidate probe is connected.</param>
public readonly record struct CarrierSample(
    ulong DeliveredBytesDelta,
    long RttNanoseconds,
    bool Lossy,
    bool Silent,
    bool ProbeUp = false);

/// <summary>
/// Sensor side of the coordinator: application-delivery measurements, liveness and the
/// fake-TCP reachability probe. Implementations perform the actual I/O; the coordinator never
/// reads a socket or a clock of its own beyond the injected <see cref="TimeProvider"/>.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="SampleAsync"/> is called once per decision tick. When
/// <see cref="CarrierSampleRequest.ProbeCarrier"/> is set the returned
/// <see cref="CarrierSample.ProbeUp"/> must report that candidate probe state. When
/// <see cref="CarrierSampleRequest.Recovery"/> is true the coordinator is Blocked and asks only
/// whether <see cref="CarrierSampleRequest.Carrier"/> is reachable again; a sample with
/// <see cref="CarrierSample.Silent"/> false makes the coordinator try to switch back to it.
/// </para>
/// <para>
/// The probe is a reachability check, not the carrier connection. The coordinator always calls
/// <see cref="StopProbeAsync"/> before leaving Probing, before switching, before entering Blocked
/// and on stop. Implementations must honor cancellation; throwing
/// <see cref="OperationCanceledException"/> for the supplied token aborts the current tick, while
/// any other exception is recorded as a port failure.
/// </para>
/// </remarks>
public interface ICarrierSignalSource
{
    /// <summary>Samples <see cref="CarrierSampleRequest.Carrier"/> for one decision tick.</summary>
    ValueTask<CarrierSample> SampleAsync(CarrierSampleRequest request, CancellationToken cancellationToken);

    /// <summary>Starts a probe of <paramref name="candidate"/> (fake-TCP); the probe lasts until <see cref="StopProbeAsync"/>.</summary>
    ValueTask StartProbeAsync(CarrierKind candidate, CancellationToken cancellationToken);

    /// <summary>Stops the probe of <paramref name="candidate"/>. Must be safe when no probe is active.</summary>
    ValueTask StopProbeAsync(CarrierKind candidate, CancellationToken cancellationToken);
}

/// <summary>Data-plane side of the coordinator: makes the requested carrier active.</summary>
/// <remarks>
/// <para>
/// <see cref="SwitchAsync"/> must be idempotent: if <paramref name="target"/> is already the
/// active carrier it completes successfully. When it throws, the coordinator assumes the
/// previously active carrier is still in place and, if that carrier was last measured as
/// available, calls <see cref="SwitchAsync"/> again with the previous carrier to roll back
/// explicitly. An executor may therefore either leave the old carrier untouched on failure or
/// restore it before throwing.
/// </para>
/// <para>
/// The coordinator never asks for a fallback protocol: <paramref name="target"/> is always one of
/// the two <see cref="CarrierKind"/> values. It also never calls this method to disable a dead
/// carrier; while Stage is Blocked the data plane must fail closed using the published snapshot.
/// </para>
/// </remarks>
public interface ICarrierSwitchExecutor
{
    /// <summary>Makes <paramref name="target"/> the active data-plane carrier.</summary>
    ValueTask SwitchAsync(CarrierKind target, CancellationToken cancellationToken);
}

/// <summary>Receives every published <see cref="CarrierSnapshot"/> in revision order.</summary>
/// <remarks>
/// Publish is awaited once per snapshot outside the coordinator locks. Exceptions thrown by the
/// publisher are isolated so an observability sink cannot alter carrier decisions; keep the
/// implementation fast and do not synchronously block on coordinator methods.
/// </remarks>
public interface ICarrierStatePublisher
{
    /// <summary>Publishes one immutable snapshot; <paramref name="cancellationToken"/> is always <see cref="CancellationToken.None"/>.</summary>
    ValueTask PublishAsync(CarrierSnapshot snapshot, CancellationToken cancellationToken);
}
