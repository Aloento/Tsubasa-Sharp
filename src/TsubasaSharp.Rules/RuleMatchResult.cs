namespace TsubasaSharp.Rules;

/// <summary>A rule that was reached but could not be evaluated because its required context material is unknown.</summary>
public sealed record SkippedRule(int RuleIndex, string RawRule, RuleType RuleType, string Value, string Reason);

/// <summary>
/// Complete explanation of one routing decision. RuleIndex/RawRule/RuleType/RuleValue/RuleAction describe
/// the rule that fired; Action is the effective action (which can differ from RuleAction only when a MATCH
/// rule with PROXY is downgraded to DIRECT by the private-destination default). Group is the group whose
/// selection produced ChosenNode, or null when no group was consulted.
/// </summary>
public sealed record RuleMatchResult(
    RoutingMode Mode,
    MatchKind Kind,
    MatchOutcome Outcome,
    DestinationScope Scope,
    int? RuleIndex,
    string? RawRule,
    RuleType? RuleType,
    string? RuleValue,
    RuleAction? RuleAction,
    RuleAction? Action,
    string? Group,
    string? ChosenNode,
    GroupSelection? Selection,
    MatchField? MatchedField,
    string? MatchedValue,
    IReadOnlyList<SkippedRule> Skipped,
    string? Reason)
{
    /// <summary>True only when the engine produced an executable Direct, Reject or Proxy outcome.</summary>
    public bool Available => Outcome is MatchOutcome.Direct or MatchOutcome.Reject or MatchOutcome.Proxy;

    /// <summary>True when the protected-destination classifier forced DIRECT regardless of mode rules.</summary>
    public bool ProtectedOverride => Kind == MatchKind.ProtectedOverride;

    /// <summary>True when the destination went DIRECT by the private-range default rather than an explicit rule.</summary>
    public bool PrivateDefault => Kind == MatchKind.PrivateDefault;
}
