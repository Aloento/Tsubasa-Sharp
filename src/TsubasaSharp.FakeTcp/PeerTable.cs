namespace TsubasaSharp.FakeTcp;

/// <summary>
/// Bounded, TTL-swept per-peer Endpoint table for the server (portable, so its
/// limits are unit-testable without raw sockets).
/// </summary>
internal sealed class PeerTable
{
    private readonly object _gate = new();
    private readonly Dictionary<Ipv4EndPoint, Entry> _peers = new();
    private readonly int _maxPeers;
    private readonly TimeSpan _peerTtl;
    private readonly TimeSpan _sweepInterval;
    private readonly TimeProvider _timeProvider;
    private uint _nextIsn;
    private long _lastSweepTimestamp;

    public PeerTable(uint baseInitialSequenceNumber, int maxPeers, TimeSpan peerTtl, TimeSpan sweepInterval, TimeProvider timeProvider)
    {
        _nextIsn = baseInitialSequenceNumber;
        _maxPeers = maxPeers;
        _peerTtl = peerTtl;
        _sweepInterval = sweepInterval;
        _timeProvider = timeProvider;
        _lastSweepTimestamp = timeProvider.GetTimestamp();
    }

    public int Count
    {
        get
        {
            lock (_gate)
                return _peers.Count;
        }
    }

    /// <summary>
    /// Returns the endpoint for the segment's source, updating its last-seen time.
    /// Only a SYN from an unknown source creates state. A full table drops new flows
    /// (never evicting a live one) and idle peers are swept before a new flow is added.
    /// </summary>
    public Endpoint? GetOrCreate(in ParsedTcpPacket segment)
    {
        Ipv4EndPoint key = new(segment.SourceAddress, segment.SourcePort);
        lock (_gate)
        {
            long now = _timeProvider.GetTimestamp();
            if (_peers.TryGetValue(key, out Entry existing))
            {
                existing.LastSeen = now;
                _peers[key] = existing;
                return existing.Endpoint;
            }
            if ((segment.Flags & TcpFlags.Syn) == 0)
                return null;
            if (_timeProvider.GetElapsedTime(_lastSweepTimestamp, now) > _sweepInterval)
            {
                SweepLocked(now);
                _lastSweepTimestamp = now;
            }
            if (_peers.Count >= _maxPeers)
                return null;

            _nextIsn = unchecked(_nextIsn + 0x01000000);
            Endpoint endpoint = new(
                segment.DestinationAddress,
                segment.DestinationPort,
                segment.SourceAddress,
                segment.SourcePort,
                _nextIsn,
                isServer: true);
            _peers.Add(key, new Entry { Endpoint = endpoint, LastSeen = now });
            return endpoint;
        }
    }

    public bool TryGet(Ipv4EndPoint peer, out Endpoint? endpoint)
    {
        lock (_gate)
        {
            if (_peers.TryGetValue(peer, out Entry entry))
            {
                endpoint = entry.Endpoint;
                return true;
            }
            endpoint = null;
            return false;
        }
    }

    public void Clear()
    {
        lock (_gate)
            _peers.Clear();
    }

    private void SweepLocked(long now)
    {
        List<Ipv4EndPoint>? expired = null;
        foreach (KeyValuePair<Ipv4EndPoint, Entry> pair in _peers)
        {
            if (_timeProvider.GetElapsedTime(pair.Value.LastSeen, now) > _peerTtl)
                (expired ??= new List<Ipv4EndPoint>()).Add(pair.Key);
        }
        if (expired is null)
            return;
        foreach (Ipv4EndPoint key in expired)
            _peers.Remove(key);
    }

    private struct Entry
    {
        public Endpoint Endpoint;
        public long LastSeen;
    }
}

