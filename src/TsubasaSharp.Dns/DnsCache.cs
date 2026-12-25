namespace TsubasaSharp.Dns;

/// <summary>Canonical cache key: lower-cased ASCII name with trailing dot, plus type and class.</summary>
public readonly record struct DnsCacheKey(string Name, DnsType Type, DnsClass Class = DnsClass.IN)
{
    /// <summary>Creates a key with a normalized name (case-insensitive, single trailing dot).</summary>
    public static DnsCacheKey Create(string name, DnsType type, DnsClass @class = DnsClass.IN) =>
        new(DnsName.Normalize(name), type, @class);

    internal DnsCacheKey Canonical() => this with { Name = DnsName.Normalize(Name) };
}

public sealed record DnsCacheOptions
{
    /// <summary>Maximum number of stored responses; the least-recently-used entry is evicted first.</summary>
    public int MaxEntries { get; init; } = 1024;

    /// <summary>Upper bound applied to positive answer TTLs (seconds).</summary>
    public uint MaxTtlSeconds { get; init; } = 86_400;

    /// <summary>Upper bound applied to RFC 2308 negative-cache TTLs (seconds).</summary>
    public uint MaxNegativeTtlSeconds { get; init; } = 3_600;

    /// <summary>When false, TryStore rejects every response and TryGet always misses.</summary>
    public bool Enabled { get; init; } = true;
}

public sealed record DnsCacheStatistics(
    int Entries, long Hits, long Misses, long Stores, long Evictions, long Expirations, long Rejected);

/// <summary>
/// Thread-safe TTL-aware response cache with RFC 2308 negative caching.
/// Positive TTL = minimum TTL over answer records (capped by <see cref="DnsCacheOptions.MaxTtlSeconds"/>).
/// Negative TTL = min(SOA TTL, SOA MINIMUM) from the authority section (capped by
/// <see cref="DnsCacheOptions.MaxNegativeTtlSeconds"/>); negative responses without SOA are not
/// cached. SERVFAIL/REFUSED/FORMERR/truncated/query messages are not cached. Hits return copies
/// whose record TTLs are reduced by elapsed whole seconds. Only QNAME-insensitive, QTYPE/QCLASS
/// specific entries are kept; number of entries never exceeds MaxEntries. Expired entries are
/// dropped on lookup and during Put eviction/sweeps. The clock is an injectable monotonic
/// millisecond source.
/// </summary>
public sealed class DnsCache
{
    private readonly object _gate = new();
    private readonly Dictionary<DnsCacheKey, LinkedListNode<Entry>> _entries = new();
    private readonly LinkedList<Entry> _lru = new();
    private readonly DnsCacheOptions _options;
    private readonly Func<long> _clock;
    private long _hits;
    private long _misses;
    private long _stores;
    private long _evictions;
    private long _expirations;
    private long _rejected;
    private int _putsSinceSweep;

    public DnsCache(DnsCacheOptions? options = null, Func<long>? clock = null)
    {
        _options = options ?? new DnsCacheOptions();
        _clock = clock ?? (() => Environment.TickCount64);
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.MaxEntries, 1, nameof(options));
        if (_options.MaxTtlSeconds == 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxTtlSeconds must be positive.");
    }

    public DnsCacheOptions Options => _options;

    public int Count
    {
        get { lock (_gate) return _entries.Count; }
    }

    public bool TryGet(DnsCacheKey key, out DnsMessage message)
    {
        message = null!;
        if (!_options.Enabled)
        {
            Interlocked.Increment(ref _misses);
            return false;
        }
        DnsCacheKey canonical;
        try
        {
            canonical = key.Canonical();
        }
        catch (DnsFormatException)
        {
            Interlocked.Increment(ref _misses);
            return false;
        }

        lock (_gate)
        {
            if (!_entries.TryGetValue(canonical, out LinkedListNode<Entry>? node))
            {
                _misses++;
                return false;
            }
            long now = _clock();
            Entry entry = node.Value;
            if (now >= entry.ExpiresAtMs || now < entry.StoredAtMs)
            {
                RemoveNode(node);
                _expirations++;
                _misses++;
                return false;
            }
            _lru.Remove(node);
            _lru.AddLast(node);
            _hits++;
            message = Decrement(entry.Message, entry.StoredAtMs, entry.ExpiresAtMs, now, _options.MaxTtlSeconds);
            return true;
        }
    }

    public bool TryGet(string name, DnsType type, out DnsMessage message, DnsClass @class = DnsClass.IN) =>
        TryGet(DnsCacheKey.Create(name, type, @class), out message);

    /// <summary>
    /// Stores <paramref name="response"/> under <paramref name="key"/>. Returns false (and counts
    /// the response as rejected) when caching rules decline it. Cacheability is decided from the
    /// response RCODE, truncation flag and — for negative responses — the SOA in Authorities.
    /// </summary>
    public bool TryStore(DnsCacheKey key, DnsMessage response)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (!_options.Enabled)
        {
            Interlocked.Increment(ref _rejected);
            return false;
        }

        DnsCacheKey canonical;
        try
        {
            canonical = key.Canonical();
        }
        catch (DnsFormatException)
        {
            Interlocked.Increment(ref _rejected);
            return false;
        }

        uint ttl;
        bool negative;
        if (!response.IsResponse || response.Truncated || response.OpCode != DnsOpCode.Query)
            return Reject();
        if (response.HasCnameLoop(canonical.Name, 32))
            return Reject();
        if (response.RCode == DnsRCode.NameError)
        {
            negative = true;
        }
        else if (response.RCode == DnsRCode.NoError)
        {
            negative = !HasType(response.Answers, canonical.Type);
        }
        else
        {
            return Reject();
        }

        if (negative)
        {
            foreach (DnsResourceRecord record in response.Authorities)
            {
                if (record.Type == DnsType.SOA && record.SoaData is { } soa)
                {
                    ttl = Math.Min(record.Ttl, soa.Minimum);
                    ttl = Math.Min(ttl, _options.MaxNegativeTtlSeconds);
                    goto HaveTtl;
                }
            }
            // RFC 2308: without an SOA there is no authority-defined negative TTL, so do not cache.
            return Reject();
        }
        else
        {
            uint? minimum = null;
            foreach (DnsResourceRecord record in response.Answers)
            {
                if (record.Type == DnsType.OPT)
                    continue;
                minimum = minimum is null ? record.Ttl : Math.Min(minimum.Value, record.Ttl);
            }
            if (minimum is not uint positive)
                return Reject();
            ttl = Math.Min(positive, _options.MaxTtlSeconds);
        }

    HaveTtl:
        if (ttl == 0)
            return Reject();
        DnsMessage stored = response.Copy();

        lock (_gate)
        {
            long now = _clock();
            if (_entries.TryGetValue(canonical, out LinkedListNode<Entry>? existing))
                RemoveNode(existing);
            long expiresAt = now + (long)ttl * 1000;
            var node = new LinkedListNode<Entry>(new Entry(canonical, stored, now, expiresAt));
            _lru.AddLast(node);
            _entries.Add(canonical, node);
            _stores++;

            // Opportunistically sweep expired entries; the scan is capped so a Put stays O(n) at worst
            // and runs in full on every 64th store.
            _putsSinceSweep++;
            if (_putsSinceSweep >= 64)
            {
                _putsSinceSweep = 0;
                for (LinkedListNode<Entry>? current = _lru.First; current is not null;)
                {
                    LinkedListNode<Entry>? next = current.Next;
                    if (now >= current.Value.ExpiresAtMs)
                    {
                        RemoveNode(current);
                        _expirations++;
                    }
                    current = next;
                }
            }
            else
            {
                // Expiry order is unrelated to LRU order, so only inspect the oldest few nodes here.
                int inspected = 0;
                LinkedListNode<Entry>? current = _lru.First;
                while (current is not null && inspected < 4)
                {
                    LinkedListNode<Entry>? next = current.Next;
                    if (now >= current.Value.ExpiresAtMs)
                    {
                        RemoveNode(current);
                        _expirations++;
                    }
                    current = next;
                    inspected++;
                }
            }

            while (_entries.Count > _options.MaxEntries && _lru.First is not null)
            {
                LinkedListNode<Entry> oldest = _lru.First;
                bool expired = now >= oldest.Value.ExpiresAtMs;
                RemoveNode(oldest);
                if (expired)
                    _expirations++;
                else
                    _evictions++;
            }
        }
        return true;
    }

    public bool TryStore(string name, DnsType type, DnsMessage response, DnsClass @class = DnsClass.IN) =>
        TryStore(DnsCacheKey.Create(name, type, @class), response);

    public bool Remove(DnsCacheKey key)
    {
        DnsCacheKey canonical;
        try
        {
            canonical = key.Canonical();
        }
        catch (DnsFormatException)
        {
            return false;
        }
        lock (_gate)
        {
            if (_entries.TryGetValue(canonical, out LinkedListNode<Entry>? node))
            {
                RemoveNode(node);
                return true;
            }
            return false;
        }
    }

    public bool Remove(string name, DnsType type, DnsClass @class = DnsClass.IN) =>
        Remove(DnsCacheKey.Create(name, type, @class));

    /// <summary>Drops all entries and resets the LRU order; cumulative statistics are kept.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            _lru.Clear();
            _putsSinceSweep = 0;
        }
    }

    /// <summary>Removes entries whose expiry has been reached and returns how many were removed.</summary>
    public int PurgeExpired()
    {
        lock (_gate)
        {
            long now = _clock();
            int removed = 0;
            for (LinkedListNode<Entry>? current = _lru.First; current is not null;)
            {
                LinkedListNode<Entry>? next = current.Next;
                if (now >= current.Value.ExpiresAtMs)
                {
                    RemoveNode(current);
                    _expirations++;
                    removed++;
                }
                current = next;
            }
            return removed;
        }
    }

    public DnsCacheStatistics GetStatistics()
    {
        lock (_gate)
        {
            return new DnsCacheStatistics(_entries.Count, _hits, _misses, _stores, _evictions, _expirations, _rejected);
        }
    }

    private bool Reject()
    {
        Interlocked.Increment(ref _rejected);
        return false;
    }

    private static bool HasType(IReadOnlyList<DnsResourceRecord> records, DnsType type)
    {
        foreach (DnsResourceRecord record in records)
        {
            if (record.Type == type)
                return true;
        }
        return false;
    }

    private void RemoveNode(LinkedListNode<Entry> node)
    {
        _lru.Remove(node);
        _entries.Remove(node.Value.Key);
    }

    private static DnsMessage Decrement(DnsMessage stored, long storedAtMs, long expiresAtMs, long nowMs, uint maxTtlSeconds)
    {
        long elapsed = Math.Max(0, nowMs - storedAtMs) / 1000;
        long remaining = Math.Max(0, (expiresAtMs - nowMs) / 1000);
        return stored with
        {
            Answers = DecrementRecords(stored.Answers, elapsed, remaining, maxTtlSeconds),
            Authorities = DecrementRecords(stored.Authorities, elapsed, remaining, maxTtlSeconds),
            Additionals = DecrementRecords(stored.Additionals, elapsed, remaining, maxTtlSeconds),
        };
    }

    private static DnsResourceRecord[] DecrementRecords(
        IReadOnlyList<DnsResourceRecord> records, long elapsed, long remaining, uint maxTtlSeconds)
    {
        if (records.Count == 0)
            return [];
        var result = new DnsResourceRecord[records.Count];
        for (int i = 0; i < records.Count; i++)
        {
            DnsResourceRecord record = records[i];
            if (record.Type == DnsType.OPT)
            {
                result[i] = record;
                continue;
            }
            long ttl = Math.Min(record.Ttl, maxTtlSeconds) - elapsed;
            if (ttl > remaining)
                ttl = remaining;
            if (ttl < 0)
                ttl = 0;
            result[i] = record with { Ttl = (uint)ttl };
        }
        return result;
    }

    private sealed record Entry(DnsCacheKey Key, DnsMessage Message, long StoredAtMs, long ExpiresAtMs);
}
