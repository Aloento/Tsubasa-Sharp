namespace TsubasaSharp.App.Avalonia.Platforms.iOS;

/// <summary>Platform-neutral view of the Network Extension status values used by the session service.</summary>
internal enum IosObservedVpnStatus
{
    Unknown = 0,
    Invalid = 1,
    Disconnected = 2,
    Connecting = 3,
    Connected = 4,
    Reasserting = 5,
    Disconnecting = 6,
}

/// <summary>Outcome of a bounded stop observation. Only a verified stop may release session ownership.</summary>
internal enum IosStopResolution
{
    KeepOwnership = 0,
    VerifiedStopped = 1,
}

/// <summary>
/// Pure lifecycle decisions shared by the iOS session adapter and host state-machine tests. Adoption and
/// stop ownership are gated by the current phase/token and the observed VPN status, never by how many
/// commands have run over the service's lifetime.
/// </summary>
internal static class IosTunnelLifecyclePolicy
{
    internal static bool CanAdopt(bool disposed, IosTunnelPhase phase, bool hasSession, bool commandInFlight)
        => !disposed && !hasSession && !commandInFlight
            && phase is IosTunnelPhase.Stopped or IosTunnelPhase.Failed;

    internal static bool IsVerifiedStopped(IosObservedVpnStatus status)
        => status is IosObservedVpnStatus.Disconnected or IosObservedVpnStatus.Invalid;

    internal static IosStopResolution ResolveStop(IosObservedVpnStatus lastObserved, bool statusQueryFailed)
        => !statusQueryFailed && IsVerifiedStopped(lastObserved)
            ? IosStopResolution.VerifiedStopped
            : IosStopResolution.KeepOwnership;
}
