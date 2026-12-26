namespace TsubasaSharp.Carrier;

/// <summary>Construction-time policy for <see cref="CarrierCoordinator"/>.</summary>
public sealed record CarrierCoordinatorOptions
{
    /// <summary>Carrier policy. Defaults to <see cref="CarrierSelectionMode.Auto"/>.</summary>
    public CarrierSelectionMode Mode { get; init; } = CarrierSelectionMode.Auto;

    /// <summary>
    /// Whether this platform/process can use fake-TCP (Linux x64/arm64 with raw-socket and
    /// RST-suppression privilege, or Windows x64 with the required filter driver and elevation). When false, auto mode
    /// stays on UDP without pretending to probe, and fixed fake-TCP mode starts Blocked.
    /// </summary>
    public bool FakeTcpSupported { get; init; } = true;

    /// <summary>Clock and timer source. Tests inject a deterministic virtual provider; defaults to <see cref="TimeProvider.System"/>.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    internal void Validate()
    {
        if (Mode is not (CarrierSelectionMode.Udp or CarrierSelectionMode.FakeTcp or CarrierSelectionMode.Auto))
            throw new ArgumentOutOfRangeException(nameof(Mode), Mode, "Unknown carrier selection mode.");
        if (TimeProvider is null)
            throw new ArgumentException("TimeProvider must not be null.", nameof(TimeProvider));
    }
}
