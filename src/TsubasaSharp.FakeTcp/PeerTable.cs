namespace TsubasaSharp.FakeTcp;

/// <summary>
/// Bounded, TTL-swept per-peer reliable-channel table for the server (portable, so
/// its limits are unit-testable without raw sockets).
/// </summary>
internal sealed class PeerTable
{
    private readonly object _gate = new();
    private readonly Dictionary<Ipv4EndPoint, Entry> _peers = new();
    private readonly int _maxPeers;
    private readonly TimeSpan _peerTtl;
    private readonly TimeSpan _sweepInterval;
    private readonly TimeProvider _timeProvider;
    private readonly ReliableTcpOptions _reliableOptions;
    private readonly Func<TimeSpan> _clock;
    private readonly Action<byte[], Ipv4Address> _send;
    private uint _nextIsn;
    private long _lastSweepTimestamp;

    public PeerTable(
        uint baseInitialSequenceNumber,
        int maxPeers,
        TimeSpan peerTtl,
        TimeSpan sweepInterval,
        TimeProvider timeProvider,
        ReliableTcpOptions? reliableOptions = null,
        Func<TimeSpan>? clock = null,
        Action<byte[], Ipv4Address>? send = null)
    {
        _nextIsn = baseInitialSequenceNumber;
        _maxPeers = maxPeers;
        _peerTtl = peerTtl;
        _sweepInterval = sweepInterval;
        _timeProvider = timeProvider;
        _reliableOptions = reliableOptions ?? FakeTcpDefaults.CreateOptions();
        _reliableOptions.Validate();
        _clock = clock ?? ReliableTcpClock.GetNow;
        _send = send ?? (static (_, _) => { });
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
    /// Returns the reliable channel for the segment's source, updating its last-seen
    /// time. Only a SYN from an unknown source creates state. A fresh SYN arriving
    /// after the prior flow closed starts a new channel (with a new ISN) for that
    /// 4-tuple. A full table drops new flows (never evicting a live one) and idle
    /// peers are swept before a new flow is added.
    /// </summary>
    public ReliableTcpChannel? GetOrCreate(in ParsedTcpPacket segment)
    {
        Ipv4EndPoint key = new(segment.SourceAddress, segment.SourcePort);
        lock (_gate)
        {
            long now = _timeProvider.GetTimestamp();
            if (_peers.TryGetValue(key, out Entry existing))
            {
                if ((segment.Flags & TcpFlags.Syn) != 0 && (segment.Flags & TcpFlags.Ack) == 0 &&
                    existing.Channel.State == ReliableTcpState.Closed)
                {
                    _nextIsn = unchecked(_nextIsn + 0x01000000);
                    ReliableTcpChannel replacement = CreateChannel(segment, _nextIsn);
                    _peers[key] = new Entry { Channel = replacement, LastSeen = now };
                    return replacement;
                }
                existing.LastSeen = now;
                _peers[key] = existing;
                return existing.Channel;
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
            ReliableTcpChannel channel = CreateChannel(segment, _nextIsn);
            _peers.Add(key, new Entry { Channel = channel, LastSeen = now });
            return channel;
        }
    }

    public bool TryGet(Ipv4EndPoint peer, out ReliableTcpChannel? channel)
    {
        lock (_gate)
        {
            if (_peers.TryGetValue(peer, out Entry entry))
            {
                channel = entry.Channel;
                return true;
            }
            channel = null;
            return false;
        }
    }

    /// <summary>Snapshot for the listener's RTO timer; channels are thread-safe.</summary>
    public List<ReliableTcpChannel> Snapshot()
    {
        lock (_gate)
        {
            List<ReliableTcpChannel> snapshot = new(_peers.Count);
            foreach (Entry entry in _peers.Values)
                snapshot.Add(entry.Channel);
            return snapshot;
        }
    }

    /// <summary>Removes all peers and aborts their pending sends/receives (listener shutdown).</summary>
    public void Clear()
    {
        List<ReliableTcpChannel> removed;
        lock (_gate)
        {
            removed = new List<ReliableTcpChannel>(_peers.Count);
            foreach (Entry entry in _peers.Values)
                removed.Add(entry.Channel);
            _peers.Clear();
        }
        foreach (ReliableTcpChannel channel in removed)
            channel.Abort();
    }

    private ReliableTcpChannel CreateChannel(in ParsedTcpPacket segment, uint initialSequenceNumber) =>
        new(
            segment.DestinationAddress,
            segment.DestinationPort,
            segment.SourceAddress,
            segment.SourcePort,
            initialSequenceNumber,
            isServer: true,
            _reliableOptions,
            _clock,
            _send);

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
        {
            ReliableTcpChannel channel = _peers[key].Channel;
            _peers.Remove(key);
            channel.Abort();
        }
    }

    private struct Entry
    {
        public ReliableTcpChannel Channel;
        public long LastSeen;
    }
}
