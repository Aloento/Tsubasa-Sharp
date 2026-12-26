namespace TsubasaSharp.RelayPaths;

public static class RelayExplorationTimings
{
    public static readonly TimeSpan FirstTrialWait = TimeSpan.FromSeconds(4);
    public static readonly TimeSpan MostTrialWait = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan LookEvery = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan TryFor = TimeSpan.FromSeconds(40);
    public static readonly TimeSpan LeftFor = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan BusyWindow = TimeSpan.FromSeconds(2);
}

/// <summary>Latest exploration's deterministic place catalogue, carry flags, and wait schedule.</summary>
public static class RelayExplorationPlan
{
    /// <summary>
    /// Expands the primary server address over its advertised ports, and adds each Also
    /// address (port zero fans over all server ports; a fixed port is kept). Also entries
    /// for the primary address at port zero or the primary port are omitted, as upstream does.
    /// </summary>
    public static IReadOnlyList<RelayEndpoint> Places(
        RelayEndpoint server,
        IReadOnlyList<ushort> serverPorts,
        IReadOnlyList<RelayEndpoint>? also = null)
    {
        ArgumentNullException.ThrowIfNull(serverPorts);
        var candidates = new List<RelayEndpoint> { new(server.Address, 0) };
        if (also is not null)
        {
            foreach (RelayEndpoint address in also)
            {
                if (address.SameAddress(server) && (address.Port == 0 || address.Port == server.Port)) continue;
                candidates.Add(address);
            }
        }

        var places = new List<RelayEndpoint>();
        foreach (RelayEndpoint candidate in candidates)
        {
            if (candidate.Port != 0)
            {
                places.Add(candidate);
                continue;
            }

            foreach (ushort port in serverPorts)
            {
                places.Add(new RelayEndpoint(candidate.Address, port));
            }
        }

        return places;
    }

    /// <summary>Few is set when the server has fewer than two ports though other ways make a trial worthwhile.</summary>
    public static RelayCarryDeclaration CarryDeclaration(int desiredPaths, int serverPortCount, bool alone = false)
        => RelayCarryDeclaration.FromOptions(alone, serverPortCount < 2, desiredPaths);

    /// <summary>Wait after the draws-th trial: min((draws+1)*4s, 10min).</summary>
    public static TimeSpan WaitAfterTrials(int draws)
    {
        if (draws < 0) throw new ArgumentOutOfRangeException(nameof(draws));
        long ticks = checked(((long)draws + 1) * RelayExplorationTimings.FirstTrialWait.Ticks);
        return ticks >= RelayExplorationTimings.MostTrialWait.Ticks ? RelayExplorationTimings.MostTrialWait : TimeSpan.FromTicks(ticks);
    }
}