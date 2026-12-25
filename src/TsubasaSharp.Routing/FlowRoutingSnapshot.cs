using TsubasaSharp.Rules;

namespace TsubasaSharp.Routing;

/// <summary>
/// Immutable routing configuration used for one <see cref="RuleFlowRouter.Decide"/> call.
/// A provider may publish new snapshots with volatile reads or an equivalent lock-free mechanism;
/// an individual snapshot is never mutated.
/// </summary>
public sealed record FlowRoutingSnapshot
{
    public FlowRoutingSnapshot(RoutingMode mode, RuleRuntimeState? runtime = null)
    {
        Mode = mode;
        Runtime = runtime ?? RuleRuntimeState.Empty;
    }

    /// <summary>Rule, Global or Direct. Validated by the rules engine when the snapshot is used.</summary>
    public RoutingMode Mode { get; init; }

    /// <summary>Caller-supplied health and group-selection state; missing node state is unhealthy.</summary>
    public RuleRuntimeState Runtime { get; init; }

    /// <summary>Rule mode with an empty runtime state.</summary>
    public static FlowRoutingSnapshot Default { get; } = new(RoutingMode.Rule, RuleRuntimeState.Empty);
}
