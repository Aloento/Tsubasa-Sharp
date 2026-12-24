namespace TsubasaSharp.Carrier;

/// <summary>
/// Immutable copy of all state fields. Field names mirror the upstream Go state
/// machine so oracle snapshots can be compared directly.
/// </summary>
public readonly record struct AutoWireSnapshot(
    bool Fake,
    AutoWirePhase Phase,
    int Age,
    bool Dead,
    int Wait,
    int Rest,
    ulong Last,
    bool Counted,
    AutoTick[] Past,
    AutoTick[] Tried);
