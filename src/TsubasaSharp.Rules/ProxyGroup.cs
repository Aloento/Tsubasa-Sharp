namespace TsubasaSharp.Rules;

/// <summary>
/// A proxy group: an ordered list of proxy node names plus a selection strategy. Groups are created by
/// RuleEngine.Compile and never contain DIRECT, REJECT, datasets or other groups.
/// </summary>
public sealed class ProxyGroup
{
    internal ProxyGroup(string name, ProxyGroupType type, IReadOnlyList<string> nodes, string? selectedNode)
    {
        Name = name;
        Type = type;
        Nodes = nodes;
        SelectedNode = selectedNode;
    }

    public string Name { get; }
    public ProxyGroupType Type { get; }

    /// <summary>Declared node order; also the fallback order and the latency tie-break order.</summary>
    public IReadOnlyList<string> Nodes { get; }

    /// <summary>The manual group's default node, or null.</summary>
    public string? SelectedNode { get; }
}

/// <summary>One node as considered by a group selection, with the reason it was or was not eligible.</summary>
public sealed record GroupCandidate(string Node, bool Healthy, TimeSpan? Latency, bool Eligible, string Note);

/// <summary>A complete, explainable group selection outcome.</summary>
public sealed record GroupSelection
{
    internal GroupSelection(
        string groupName,
        ProxyGroupType groupType,
        GroupSelectionStatus status,
        string? chosenNode,
        string reason,
        IReadOnlyList<GroupCandidate> candidates)
    {
        GroupName = groupName;
        GroupType = groupType;
        Status = status;
        ChosenNode = chosenNode;
        Reason = reason;
        Candidates = candidates;
    }

    public string GroupName { get; }
    public ProxyGroupType GroupType { get; }
    public GroupSelectionStatus Status { get; }
    public string? ChosenNode { get; }
    public string Reason { get; }
    public IReadOnlyList<GroupCandidate> Candidates { get; }

    public bool IsAvailable => Status == GroupSelectionStatus.Selected;
}

/// <summary>
/// Deterministic group selection over caller-supplied runtime state. No network, probing or timing happens
/// here: latency and health are inputs.
/// </summary>
public static class ProxyGroupSelector
{
    public static GroupSelection Select(ProxyGroup group, RuleRuntimeState? runtime)
    {
        ArgumentNullException.ThrowIfNull(group);
        runtime ??= RuleRuntimeState.Empty;
        return group.Type switch
        {
            ProxyGroupType.Manual => SelectManual(group, runtime),
            ProxyGroupType.Latency => SelectLatency(group, runtime),
            ProxyGroupType.Fallback => SelectFallback(group, runtime),
            _ => throw new InvalidOperationException("Unknown proxy group type."),
        };
    }

    private static GroupSelection SelectManual(ProxyGroup group, RuleRuntimeState runtime)
    {
        bool hasOverride = runtime.ManualSelections.TryGetValue(group.Name, out string? overrideNode);
        string? chosen = hasOverride ? overrideNode : group.SelectedNode;
        bool member = chosen is not null && group.Nodes.Contains(chosen, StringComparer.Ordinal);

        string? reason;
        if (chosen is null)
        {
            reason = "manual group '" + group.Name + "' has no selected node.";
        }
        else if (!member)
        {
            reason = hasOverride
                ? "manual selection '" + chosen + "' is not a member of group '" + group.Name + "'."
                : "default selection '" + chosen + "' is not a member of group '" + group.Name + "'.";
        }
        else
        {
            reason = hasOverride
                ? "manual selection '" + chosen + "' (runtime override; health is not consulted)."
                : "manual default selection '" + chosen + "' (health is not consulted).";
        }

        var candidates = new List<GroupCandidate>(group.Nodes.Count);
        foreach (string node in group.Nodes)
        {
            NodeState state = GetState(runtime, node);
            bool eligible = member && string.Equals(node, chosen, StringComparison.Ordinal);
            string note = eligible
                ? "selected manually (health is not consulted)"
                : member
                    ? "not selected manually"
                    : "not the selected node";
            candidates.Add(new GroupCandidate(node, state.Healthy, state.Latency, eligible, note));
        }

        if (chosen is not null && member)
        {
            return new GroupSelection(group.Name, group.Type, GroupSelectionStatus.Selected, chosen, reason, candidates.AsReadOnly());
        }

        return new GroupSelection(group.Name, group.Type, GroupSelectionStatus.Unavailable, null, reason, candidates.AsReadOnly());
    }

    private static GroupSelection SelectLatency(ProxyGroup group, RuleRuntimeState runtime)
    {
        string? chosen = null;
        TimeSpan? best = null;
        foreach (string node in group.Nodes)
        {
            NodeState state = GetState(runtime, node);
            if (state.Healthy && state.Latency is { } latency && (best is null || latency < best.Value))
            {
                best = latency;
                chosen = node;
            }
        }

        var candidates = new List<GroupCandidate>(group.Nodes.Count);
        foreach (string node in group.Nodes)
        {
            NodeState state = GetState(runtime, node);
            bool eligible = state.Healthy && state.Latency is not null;
            string note;
            if (!state.Healthy)
            {
                note = "unhealthy";
            }
            else if (state.Latency is null)
            {
                note = "no latency sample";
            }
            else if (eligible && string.Equals(node, chosen, StringComparison.Ordinal))
            {
                note = "selected: lowest healthy latency" + (best is null ? string.Empty : " (" + FormatLatency(best.Value) + ")");
            }
            else
            {
                note = "higher latency (" + FormatLatency(state.Latency.Value) + "); tie-break is declared order";
            }

            candidates.Add(new GroupCandidate(node, state.Healthy, state.Latency, eligible, note));
        }

        if (chosen is not null)
        {
            string reason = "lowest latency among healthy nodes: '" + chosen + "' (" + FormatLatency(best!.Value) + "); ties go to the first declared node.";
            return new GroupSelection(group.Name, group.Type, GroupSelectionStatus.Selected, chosen, reason, candidates.AsReadOnly());
        }

        return new GroupSelection(
            group.Name,
            group.Type,
            GroupSelectionStatus.Unavailable,
            null,
            "no node in group '" + group.Name + "' is both healthy and has a latency sample.",
            candidates.AsReadOnly());
    }

    private static GroupSelection SelectFallback(ProxyGroup group, RuleRuntimeState runtime)
    {
        string? chosen = null;
        foreach (string node in group.Nodes)
        {
            if (GetState(runtime, node).Healthy)
            {
                chosen = node;
                break;
            }
        }

        var candidates = new List<GroupCandidate>(group.Nodes.Count);
        foreach (string node in group.Nodes)
        {
            NodeState state = GetState(runtime, node);
            bool eligible = state.Healthy;
            string note = !state.Healthy
                ? "unhealthy"
                : string.Equals(node, chosen, StringComparison.Ordinal)
                    ? "selected: first healthy node in declared order"
                    : "healthy, but after the selected node";
            candidates.Add(new GroupCandidate(node, state.Healthy, state.Latency, eligible, note));
        }

        if (chosen is not null)
        {
            return new GroupSelection(
                group.Name,
                group.Type,
                GroupSelectionStatus.Selected,
                chosen,
                "first healthy node in declared order: '" + chosen + "'.",
                candidates.AsReadOnly());
        }

        return new GroupSelection(
            group.Name,
            group.Type,
            GroupSelectionStatus.Unavailable,
            null,
            "no node in group '" + group.Name + "' is healthy.",
            candidates.AsReadOnly());
    }

    private static NodeState GetState(RuleRuntimeState runtime, string node) =>
        runtime.Nodes.TryGetValue(node, out NodeState? state) && state is not null ? state : new NodeState(false);

    private static string FormatLatency(TimeSpan latency) =>
        latency.TotalMilliseconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + " ms";
}
