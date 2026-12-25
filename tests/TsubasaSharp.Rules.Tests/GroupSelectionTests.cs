namespace TsubasaSharp.Rules.Tests;

public sealed class GroupSelectionTests
{
    private static ProxyGroup Group(string definition)
    {
        RuleEngine engine = TestEngines.Compile("GROUP " + definition + "\nRULE MATCH,DIRECT\n");
        return Assert.Single(engine.Groups);
    }

    private static TimeSpan Ms(double milliseconds) => TimeSpan.FromMilliseconds(milliseconds);

    [Fact]
    public void Manual_DefaultSelectedNode_IsChosenEvenWhenUnhealthy()
    {
        ProxyGroup group = Group("g type=manual nodes=a,b selected=a");

        GroupSelection selection = ProxyGroupSelector.Select(group, RuleRuntimeState.Empty);

        Assert.Equal(GroupSelectionStatus.Selected, selection.Status);
        Assert.True(selection.IsAvailable);
        Assert.Equal("g", selection.GroupName);
        Assert.Equal(ProxyGroupType.Manual, selection.GroupType);
        Assert.Equal("a", selection.ChosenNode);
        Assert.Contains("a", selection.Reason);
        Assert.Equal(2, selection.Candidates.Count);

        GroupCandidate first = selection.Candidates[0];
        Assert.Equal("a", first.Node);
        Assert.False(first.Healthy);
        Assert.Null(first.Latency);
        Assert.True(first.Eligible);
        Assert.Contains("manual", first.Note, StringComparison.OrdinalIgnoreCase);

        GroupCandidate second = selection.Candidates[1];
        Assert.Equal("b", second.Node);
        Assert.False(second.Eligible);
    }

    [Fact]
    public void Manual_RuntimeOverrideWinsOverDefault_AndHealthIsNotConsulted()
    {
        ProxyGroup group = Group("g type=manual nodes=a,b selected=a");
        RuleRuntimeState runtime = RuleRuntimeState.Empty
            .WithManualSelection("g", "b")
            .WithNode("a", true, Ms(5))
            .WithNode("b", false, Ms(99));

        GroupSelection selection = ProxyGroupSelector.Select(group, runtime);

        Assert.Equal(GroupSelectionStatus.Selected, selection.Status);
        Assert.Equal("b", selection.ChosenNode);
        Assert.Contains("b", selection.Reason);
        Assert.Contains("override", selection.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(GroupSelectionStatus.Selected, selection.Status);

        Assert.Equal("a", selection.Candidates[0].Node);
        Assert.True(selection.Candidates[0].Healthy);
        Assert.False(selection.Candidates[0].Eligible);
        Assert.Equal("b", selection.Candidates[1].Node);
        Assert.False(selection.Candidates[1].Healthy);
        Assert.Equal(Ms(99), selection.Candidates[1].Latency);
        Assert.True(selection.Candidates[1].Eligible);
    }

    [Fact]
    public void Manual_RuntimeNullSelection_ExplicitlyClearsDefaultInsteadOfFallingBack()
    {
        ProxyGroup group = Group("g type=manual nodes=a,b selected=a");
        RuleRuntimeState runtime = RuleRuntimeState.Empty
            .WithManualSelection("g", null)
            .WithNode("a", true, Ms(5));

        GroupSelection selection = ProxyGroupSelector.Select(group, runtime);

        Assert.Equal(GroupSelectionStatus.Unavailable, selection.Status);
        Assert.False(selection.IsAvailable);
        Assert.Null(selection.ChosenNode);
        Assert.All(selection.Candidates, c => Assert.False(c.Eligible));
        Assert.Contains("no selected node", selection.Reason);
    }

    [Fact]
    public void Manual_RuntimeSelectionNotAMember_IsUnavailableWithoutDefaultFallback()
    {
        ProxyGroup group = Group("g type=manual nodes=a,b selected=a");
        RuleRuntimeState runtime = RuleRuntimeState.Empty.WithManualSelection("g", "zzz");

        GroupSelection selection = ProxyGroupSelector.Select(group, runtime);

        Assert.Equal(GroupSelectionStatus.Unavailable, selection.Status);
        Assert.Null(selection.ChosenNode);
        Assert.Contains("zzz", selection.Reason);
        Assert.Contains("not a member", selection.Reason);
        Assert.All(selection.Candidates, c => Assert.False(c.Eligible));
    }

    [Fact]
    public void Manual_WithoutDefaultOrOverride_DoesNotPickAHealthyNode()
    {
        ProxyGroup group = Group("g type=manual nodes=a,b");
        RuleRuntimeState runtime = RuleRuntimeState.Empty
            .WithNode("a", true, Ms(5))
            .WithNode("b", true, Ms(1));

        GroupSelection selection = ProxyGroupSelector.Select(group, runtime);

        Assert.Equal(GroupSelectionStatus.Unavailable, selection.Status);
        Assert.Null(selection.ChosenNode);
        Assert.Contains("no selected node", selection.Reason);
        Assert.All(selection.Candidates, c => Assert.False(c.Eligible));
        Assert.All(selection.Candidates, c => Assert.True(c.Healthy));
    }

    [Fact]
    public void Manual_ManualSelectionForAnotherGroup_DoesNotAffectThisGroup()
    {
        ProxyGroup group = Group("g type=manual nodes=a,b selected=a");
        RuleRuntimeState runtime = RuleRuntimeState.Empty.WithManualSelection("other", "b");

        GroupSelection selection = ProxyGroupSelector.Select(group, runtime);

        Assert.Equal(GroupSelectionStatus.Selected, selection.Status);
        Assert.Equal("a", selection.ChosenNode);
    }

    [Fact]
    public void Latency_PicksLowestLatencyAmongHealthyNodesWithASample()
    {
        ProxyGroup group = Group("g type=latency nodes=slow,fast,noSample,unhealthy");
        RuleRuntimeState runtime = RuleRuntimeState.Empty
            .WithNode("slow", true, Ms(100))
            .WithNode("fast", true, Ms(20))
            .WithNode("noSample", true)
            .WithNode("unhealthy", false, Ms(1));

        GroupSelection selection = ProxyGroupSelector.Select(group, runtime);

        Assert.Equal(GroupSelectionStatus.Selected, selection.Status);
        Assert.Equal(ProxyGroupType.Latency, selection.GroupType);
        Assert.Equal("fast", selection.ChosenNode);
        Assert.Contains("fast", selection.Reason);
        Assert.Contains("lowest", selection.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(4, selection.Candidates.Count);

        GroupCandidate slow = selection.Candidates[0];
        Assert.Equal("slow", slow.Node);
        Assert.True(slow.Healthy);
        Assert.Equal(Ms(100), slow.Latency);
        Assert.True(slow.Eligible);
        Assert.Contains("higher latency", slow.Note);

        GroupCandidate fast = selection.Candidates[1];
        Assert.True(fast.Eligible);
        Assert.Contains("selected", fast.Note);
        Assert.Contains("lowest", fast.Note, StringComparison.OrdinalIgnoreCase);

        GroupCandidate noSample = selection.Candidates[2];
        Assert.True(noSample.Healthy);
        Assert.Null(noSample.Latency);
        Assert.False(noSample.Eligible);
        Assert.Contains("no latency sample", noSample.Note);

        GroupCandidate unhealthy = selection.Candidates[3];
        Assert.False(unhealthy.Healthy);
        Assert.Equal(Ms(1), unhealthy.Latency);
        Assert.False(unhealthy.Eligible);
        Assert.Contains("unhealthy", unhealthy.Note);
    }

    [Fact]
    public void Latency_EqualLatencies_TieGoesToFirstDeclaredNode()
    {
        ProxyGroup group = Group("g type=latency nodes=first,second,third");
        RuleRuntimeState runtime = RuleRuntimeState.Empty
            .WithNode("first", true, Ms(10))
            .WithNode("second", true, Ms(10))
            .WithNode("third", true, Ms(10));

        GroupSelection selection = ProxyGroupSelector.Select(group, runtime);

        Assert.Equal("first", selection.ChosenNode);
        Assert.True(selection.Candidates[0].Eligible);
        Assert.True(selection.Candidates[1].Eligible);
        Assert.Contains("first declared node", selection.Reason);
    }

    [Fact]
    public void Latency_UnhealthyOrMissingLatencyNodes_NeverWinEvenWithLowOrZeroLatency()
    {
        ProxyGroup group = Group("g type=latency nodes=down,zero,good");
        RuleRuntimeState runtime = RuleRuntimeState.Empty
            .WithNode("down", false, TimeSpan.Zero)
            .WithNode("zero", true, TimeSpan.Zero)
            .WithNode("good", true, Ms(50));

        GroupSelection selection = ProxyGroupSelector.Select(group, runtime);

        Assert.Equal("zero", selection.ChosenNode);
        Assert.Equal(2, selection.Candidates.Count(c => c.Eligible));
        Assert.False(selection.Candidates[0].Eligible);
        Assert.True(selection.Candidates[1].Eligible);
        Assert.True(selection.Candidates[2].Eligible);
    }

    [Fact]
    public void Latency_NoHealthyCandidateOrNoSamples_IsUnavailable()
    {
        ProxyGroup group = Group("g type=latency nodes=a,b");

        GroupSelection empty = ProxyGroupSelector.Select(group, RuleRuntimeState.Empty);
        Assert.Equal(GroupSelectionStatus.Unavailable, empty.Status);
        Assert.Null(empty.ChosenNode);
        Assert.All(empty.Candidates, c => Assert.False(c.Healthy));
        Assert.All(empty.Candidates, c => Assert.False(c.Eligible));
        Assert.Contains("healthy", empty.Reason);

        GroupSelection noSamples = ProxyGroupSelector.Select(group, RuleRuntimeState.Empty.WithNode("a", true).WithNode("b", false, Ms(5)));
        Assert.Equal(GroupSelectionStatus.Unavailable, noSamples.Status);
        Assert.Null(noSamples.ChosenNode);
        Assert.All(noSamples.Candidates, c => Assert.False(c.Eligible));
        Assert.Contains("latency", noSamples.Reason);

        GroupSelection unknownNodes = ProxyGroupSelector.Select(group, RuleRuntimeState.Empty.WithNode("other", true, Ms(5)));
        Assert.Equal(GroupSelectionStatus.Unavailable, unknownNodes.Status);
        Assert.Null(unknownNodes.ChosenNode);
    }

    [Fact]
    public void Fallback_FirstHealthyNodeInDeclaredOrderWinsRegardlessOfLatency()
    {
        ProxyGroup group = Group("g type=fallback nodes=down,up,fastest");
        RuleRuntimeState runtime = RuleRuntimeState.Empty
            .WithNode("down", false, Ms(1))
            .WithNode("up", true, Ms(300))
            .WithNode("fastest", true, Ms(5));

        GroupSelection selection = ProxyGroupSelector.Select(group, runtime);

        Assert.Equal(GroupSelectionStatus.Selected, selection.Status);
        Assert.Equal(ProxyGroupType.Fallback, selection.GroupType);
        Assert.Equal("up", selection.ChosenNode);
        Assert.Contains("up", selection.Reason);
        Assert.Contains("first healthy", selection.Reason, StringComparison.OrdinalIgnoreCase);

        Assert.Equal("down", selection.Candidates[0].Node);
        Assert.False(selection.Candidates[0].Eligible);
        Assert.Contains("unhealthy", selection.Candidates[0].Note);

        Assert.Equal("up", selection.Candidates[1].Node);
        Assert.True(selection.Candidates[1].Eligible);
        Assert.Contains("first healthy", selection.Candidates[1].Note);

        Assert.Equal("fastest", selection.Candidates[2].Node);
        Assert.True(selection.Candidates[2].Eligible);
        Assert.Contains("after", selection.Candidates[2].Note);
    }

    [Fact]
    public void Fallback_AllUnhealthyOrUnknownNodes_IsUnavailable()
    {
        ProxyGroup group = Group("g type=fallback nodes=a,b");

        GroupSelection empty = ProxyGroupSelector.Select(group, RuleRuntimeState.Empty);
        Assert.Equal(GroupSelectionStatus.Unavailable, empty.Status);
        Assert.False(empty.IsAvailable);
        Assert.Null(empty.ChosenNode);
        Assert.All(empty.Candidates, c => Assert.False(c.Eligible));
        Assert.Contains("healthy", empty.Reason);

        GroupSelection allDown = ProxyGroupSelector.Select(group, RuleRuntimeState.Empty.WithNode("a", false, Ms(1)).WithNode("b", false, Ms(2)));
        Assert.Equal(GroupSelectionStatus.Unavailable, allDown.Status);
        Assert.Null(allDown.ChosenNode);
    }

    [Fact]
    public void Select_NullRuntime_BehavesLikeEmptyState()
    {
        ProxyGroup manual = Group("m type=manual nodes=a,b selected=b");
        GroupSelection manualSelection = ProxyGroupSelector.Select(manual, null);
        Assert.Equal(GroupSelectionStatus.Selected, manualSelection.Status);
        Assert.Equal("b", manualSelection.ChosenNode);

        ProxyGroup latency = Group("l type=latency nodes=a,b");
        GroupSelection latencySelection = ProxyGroupSelector.Select(latency, null);
        Assert.Equal(GroupSelectionStatus.Unavailable, latencySelection.Status);
        Assert.Null(latencySelection.ChosenNode);
    }

    [Fact]
    public void Select_NullGroup_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => ProxyGroupSelector.Select(null!, RuleRuntimeState.Empty));
    }

    [Fact]
    public void NodeState_NegativeLatency_IsRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new NodeState(true, TimeSpan.FromMilliseconds(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new NodeState(true, TimeSpan.FromTicks(-1)));

        NodeState state = new(Healthy: true, Latency: TimeSpan.Zero);
        Assert.True(state.Healthy);
        Assert.Equal(TimeSpan.Zero, state.Latency);
        Assert.Equal(new NodeState(true, TimeSpan.Zero), state);
        Assert.NotEqual(new NodeState(true), new NodeState(false));
        Assert.Equal(new NodeState(true), new NodeState(true, Latency: null));
    }

    [Fact]
    public void RuntimeState_WithHelpers_ReturnNewSnapshotsAndNeverMutateTheSource()
    {
        RuleRuntimeState empty = RuleRuntimeState.Empty;
        Assert.Empty(empty.Nodes);
        Assert.Empty(empty.ManualSelections);
        Assert.Null(empty.GlobalGroup);

        RuleRuntimeState withNode = empty.WithNode("a", true, Ms(12));
        Assert.Empty(empty.Nodes);
        Assert.Single(withNode.Nodes);
        Assert.True(withNode.Nodes["a"].Healthy);
        Assert.Equal(Ms(12), withNode.Nodes["a"].Latency);

        RuleRuntimeState withSelection = withNode.WithManualSelection("g", "a").WithGlobalGroup("g");
        Assert.Empty(empty.ManualSelections);
        Assert.Null(empty.GlobalGroup);
        Assert.Empty(withNode.ManualSelections);
        Assert.Null(withNode.GlobalGroup);
        Assert.Equal("a", withSelection.ManualSelections["g"]);
        Assert.True(withSelection.ManualSelections.ContainsKey("g"));
        Assert.Equal("g", withSelection.GlobalGroup);
        Assert.True(withSelection.Nodes.ContainsKey("a"));

        RuleRuntimeState cleared = withSelection.WithManualSelection("g", null).WithGlobalGroup(null);
        Assert.True(cleared.ManualSelections.ContainsKey("g"));
        Assert.Null(cleared.ManualSelections["g"]);
        Assert.Equal("a", withSelection.ManualSelections["g"]);
        Assert.Null(cleared.GlobalGroup);

        RuleRuntimeState overwritten = withNode.WithNode("a", false);
        Assert.False(overwritten.Nodes["a"].Healthy);
        Assert.True(withNode.Nodes["a"].Healthy);

        RuleRuntimeState explicitNulls = new() { Nodes = null!, ManualSelections = null! };
        Assert.Empty(explicitNulls.Nodes);
        Assert.Empty(explicitNulls.ManualSelections);

        Assert.Throws<ArgumentNullException>(() => empty.WithNode(null!, true));
        Assert.Throws<ArgumentNullException>(() => empty.WithNode("a", null!));
        Assert.Throws<ArgumentNullException>(() => empty.WithManualSelection(null!, "a"));
    }
}
