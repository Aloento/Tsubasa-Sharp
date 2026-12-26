namespace TsubasaSharp.Protocol;

/// <summary>
/// Tuning for the loss-resilient relay datagram rail (<see cref="TunnelDatagramChannel"/>).
/// The defaults are the zero-loss baseline: no outer FEC, no HARQ, no reordering and no adaptive
/// probing, so the relay sends the same single encrypted DATA datagram per packet as a direct
/// basic tunnel. FEC/HARQ/reorder/adaptive are enabled only by explicit tuning. The eight-tuple
/// of defaults is intentionally the same as the direct CLI tunnel defaults for these switches
/// (protection off; see individual properties).
/// </summary>
public sealed record TunnelDatagramRailOptions
{
    /// <summary>Static outer-FEC repairs per generation. 0 disables outer FEC. Range 0..256. Default 0.</summary>
    public int FecRepairs { get; init; }

    /// <summary>Outer-FEC generation size in source frames. Range 1..256. Default 16 (the upstream-compatible generation).</summary>
    public int FecGeneration { get; init; } = AdaptivePathMonitor.DefaultGeneration;

    /// <summary>Retain sealed generations and answer authenticated NACKs with fresh repairs. Requires <see cref="FecRepairs"/> above zero.</summary>
    public bool Harq { get; init; }

    /// <summary>
    /// Measure delivery with the legacy delivery-probe latch and switch fixed FEC+HARQ on after
    /// loss is observed. This mode starts at zero protection and cannot be combined with
    /// <see cref="ContinuousAdaptive"/>.
    /// </summary>
    public bool Adaptive { get; init; }

    /// <summary>
    /// Enable continuous adaptive FEC and HARQ from the first datagram. Both directions publish
    /// FieldFEC declarations sized from measured finalized-generation loss; clean paths rest,
    /// busy paths can widen, and no probe or fixed redundancy is needed. Use this instead of
    /// <see cref="Adaptive"/> and fixed <see cref="FecRepairs"/> for lossy links.
    /// </summary>
    public bool ContinuousAdaptive { get; init; }

    /// <summary>Receive reordering window. Null disables reordering. Range depth 1..1048576.</summary>
    public ReorderConfig? Reorder { get; init; }

    /// <summary>Bound of the completed raw packets waiting for <see cref="TunnelDatagramChannel.ReceiveAsync"/>. Drops are counted when full.</summary>
    public int InboundQueueCapacity { get; init; } = TunnelDatagramChannel.DefaultQueueCapacity;

    /// <summary>Bound of the raw packets waiting to be messaged through <see cref="TunnelDatagramSender"/>. Senders wait or are refused when full.</summary>
    public int OutboundQueueCapacity { get; init; } = TunnelDatagramChannel.DefaultQueueCapacity;

    /// <summary>Periodic part-generation flush interval. Null keeps the rail default of 20 ms (same as <see cref="TunnelDatagramSender.FlushInterval"/>).</summary>
    public TimeSpan? FlushInterval { get; init; }

    /// <summary>Adaptive probe round interval. Null keeps the <see cref="AdaptivePathMonitor"/> default.</summary>
    public TimeSpan? AdaptiveProbeInterval { get; init; }

    /// <summary>Adaptive reply collection timeout. Null keeps the <see cref="AdaptivePathMonitor"/> default.</summary>
    public TimeSpan? AdaptiveResponseTimeout { get; init; }

    /// <summary>Spacing between adaptive probe replies. Null keeps the <see cref="AdaptivePathMonitor"/> default. Zero sends each burst at once.</summary>
    public TimeSpan? AdaptiveResponseSpacing { get; init; }

    /// <summary>Validates every tuning value before any queue, buffer or timer is allocated.</summary>
    public void Validate()
    {
        if (FecRepairs is < 0 or > 256)
            throw new ArgumentOutOfRangeException(nameof(FecRepairs), FecRepairs, "FecRepairs must be in 0..256.");
        if (FecGeneration is < 1 or > 256)
            throw new ArgumentOutOfRangeException(nameof(FecGeneration), FecGeneration, "FecGeneration must be in 1..256.");
        if (Harq && FecRepairs == 0)
            throw new ArgumentOutOfRangeException(nameof(Harq), "HARQ requires FecRepairs above zero.");
        if (ContinuousAdaptive && (Adaptive || FecRepairs != 0 || Harq))
            throw new ArgumentException("ContinuousAdaptive cannot be combined with Adaptive, FecRepairs or explicit Harq; it enables adaptive FEC and HARQ itself.");
        if (InboundQueueCapacity is < 1 or > 1_000_000)
            throw new ArgumentOutOfRangeException(nameof(InboundQueueCapacity), "InboundQueueCapacity must be in 1..1000000.");
        if (OutboundQueueCapacity is < 1 or > 1_000_000)
            throw new ArgumentOutOfRangeException(nameof(OutboundQueueCapacity), "OutboundQueueCapacity must be in 1..1000000.");
        if (FlushInterval is { } flush && flush <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(FlushInterval), "FlushInterval must be positive when set.");
        if (AdaptiveProbeInterval is { } probe && probe <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(AdaptiveProbeInterval), "AdaptiveProbeInterval must be positive when set.");
        if (AdaptiveResponseTimeout is { } timeout && timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(AdaptiveResponseTimeout), "AdaptiveResponseTimeout must be positive when set.");
        if (AdaptiveResponseSpacing is { } spacing && spacing < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(AdaptiveResponseSpacing), "AdaptiveResponseSpacing must not be negative.");
        if (Reorder is { } reorder)
        {
            if (reorder.Depth is < 1 or > ReorderBuffer.MaximumCapacity)
                throw new ArgumentOutOfRangeException(nameof(Reorder), reorder.Depth, "Reorder.Depth is outside the supported range.");
            if (reorder.Hold < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(Reorder), "Reorder.Hold must not be negative.");
            if (reorder.AcceptLate < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(Reorder), "Reorder.AcceptLate must not be negative.");
        }
    }
}
