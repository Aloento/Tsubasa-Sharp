using System.Collections.ObjectModel;

namespace TsubasaSharp.Rules;

/// <summary>Observed health and latency of one proxy node. A missing node entry is treated as unhealthy.</summary>
public sealed record NodeState
{
    public NodeState(bool Healthy, TimeSpan? Latency = null)
    {
        if (Latency.HasValue && Latency.Value < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(Latency), Latency, "Latency cannot be negative.");
        }

        this.Healthy = Healthy;
        this.Latency = Latency;
    }

    public bool Healthy { get; }

    public TimeSpan? Latency { get; }
}

/// <summary>
/// Dynamic routing inputs: per-node health/latency, per-group manual selections and the Global-mode group.
/// Instances are immutable snapshots; pass a new instance to reflect new measurements. The static
/// <see cref="Empty"/> state has no healthy nodes and no manual selections.
/// </summary>
public sealed record RuleRuntimeState
{
    private static readonly IReadOnlyDictionary<string, NodeState> EmptyNodes =
        new Dictionary<string, NodeState>(StringComparer.Ordinal).AsReadOnly();

    private static readonly IReadOnlyDictionary<string, string?> EmptySelections =
        new Dictionary<string, string?>(StringComparer.Ordinal).AsReadOnly();

    private IReadOnlyDictionary<string, NodeState>? _nodes;
    private IReadOnlyDictionary<string, string?>? _manualSelections;

    public static RuleRuntimeState Empty { get; } = new();

    /// <summary>Node name to health/latency. Missing entries are unhealthy.</summary>
    public IReadOnlyDictionary<string, NodeState> Nodes
    {
        get => _nodes ?? EmptyNodes;
        init => _nodes = value;
    }

    /// <summary>
    /// Group name to the manually selected node. A key with a null value explicitly clears the group's
    /// default selection. A present key (even null) replaces the group's default <c>selected=</c> node.
    /// </summary>
    public IReadOnlyDictionary<string, string?> ManualSelections
    {
        get => _manualSelections ?? EmptySelections;
        init => _manualSelections = value;
    }

    /// <summary>Group used by Global mode. When null or empty Global mode has no eligible group and fails closed.</summary>
    public string? GlobalGroup { get; init; }

    public RuleRuntimeState WithNode(string nodeName, NodeState state)
    {
        ArgumentNullException.ThrowIfNull(nodeName);
        ArgumentNullException.ThrowIfNull(state);
        var copy = new Dictionary<string, NodeState>(Nodes, StringComparer.Ordinal) { [nodeName] = state };
        return this with { Nodes = copy.AsReadOnly() };
    }

    public RuleRuntimeState WithNode(string nodeName, bool healthy, TimeSpan? latency = null) =>
        WithNode(nodeName, new NodeState(healthy, latency));

    public RuleRuntimeState WithManualSelection(string groupName, string? nodeName)
    {
        ArgumentNullException.ThrowIfNull(groupName);
        var copy = new Dictionary<string, string?>(ManualSelections, StringComparer.Ordinal) { [groupName] = nodeName };
        return this with { ManualSelections = copy.AsReadOnly() };
    }

    public RuleRuntimeState WithGlobalGroup(string? groupName) => this with { GlobalGroup = groupName };
}
