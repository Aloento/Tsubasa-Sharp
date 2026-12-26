namespace TsubasaSharp.RelayPaths;

/// <summary>
/// Latest client-side hop picture. A relay's Hops reply is relative (its own next segment
/// is hop 0); receiving it shifts every entry by one and replaces the cached set. Snapshot
/// returns the caller's own hop 0 followed by cached segments in ascending hop order.
/// </summary>
public sealed class RelayHopChain
{
    private readonly Dictionary<int, HopStatus> _beyond = new();

    public int CachedCount => _beyond.Count;

    public void ReplaceBeyond(IReadOnlyList<HopStatus> relayReply)
    {
        ArgumentNullException.ThrowIfNull(relayReply);
        var table = new Dictionary<int, HopStatus>(relayReply.Count);
        foreach (HopStatus status in relayReply)
        {
            table[status.Hop + 1] = status with { Hop = status.Hop + 1 };
        }

        _beyond.Clear();
        foreach (KeyValuePair<int, HopStatus> entry in table) _beyond.Add(entry.Key, entry.Value);
    }

    public IReadOnlyList<HopStatus> Snapshot(HopStatus? own = null)
    {
        var output = new List<HopStatus>();
        if (own is HopStatus self) output.Add(self with { Hop = 0 });
        foreach (int hop in _beyond.Keys.Order()) output.Add(_beyond[hop]);
        return output;
    }

    public static IReadOnlyList<HopStatus> IncrementForClient(IReadOnlyList<HopStatus> relayReply)
    {
        ArgumentNullException.ThrowIfNull(relayReply);
        var output = new List<HopStatus>(relayReply.Count);
        foreach (HopStatus status in relayReply) output.Add(status with { Hop = status.Hop + 1 });
        return output;
    }
}