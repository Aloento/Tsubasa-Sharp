using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.Dns;

/// <summary>An IPv4 CIDR block.</summary>
public readonly record struct Ipv4Cidr(uint Network, int PrefixLength)
{
    public static Ipv4Cidr Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        string[] parts = text.Trim().Split('/', 2);
        if (parts.Length == 0 || !IPAddress.TryParse(parts[0], out IPAddress? parsed)
            || parsed.AddressFamily != AddressFamily.InterNetwork)
            throw new FormatException("'" + text + "' is not an IPv4 address or CIDR block.");
        int prefix = 32;
        if (parts.Length == 2 && (!int.TryParse(parts[1], out prefix) || prefix is < 0 or > 32))
            throw new FormatException("'" + text + "' is not an IPv4 CIDR block with a prefix length from 0 to 32.");
        uint address = ToUInt32(parsed);
        return new Ipv4Cidr(address & Mask(prefix), prefix);
    }

    public static bool TryParse(string? text, out Ipv4Cidr cidr)
    {
        try
        {
            cidr = Parse(text!);
            return true;
        }
        catch (FormatException)
        {
            cidr = default;
            return false;
        }
        catch (ArgumentNullException)
        {
            cidr = default;
            return false;
        }
    }

    public bool Contains(uint address) => (address & Mask(PrefixLength)) == Network;

    public bool Contains(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (!address.IsIPv4MappedToIPv6)
                return false;
            address = address.MapToIPv4();
        }
        return Contains(ToUInt32(address));
    }

    /// <summary>First address in the block (the network address).</summary>
    public uint First => Network;

    /// <summary>Last address in the block (the broadcast address when prefix &lt;= 30).</summary>
    public uint Last => Network | ~Mask(PrefixLength);

    public override string ToString() =>
        new IPAddress(new[] { (byte)(Network >> 24), (byte)(Network >> 16), (byte)(Network >> 8), (byte)Network })
            .ToString() + "/" + PrefixLength.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static uint Mask(int prefixLength)
    {
        if (prefixLength < 0 || prefixLength > 32)
            throw new ArgumentOutOfRangeException(nameof(prefixLength));
        return prefixLength == 0 ? 0u : 0xFFFF_FFFFu << (32 - prefixLength);
    }

    public static uint ToUInt32(IPAddress address)
    {
        byte[] bytes = address.GetAddressBytes();
        return ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
    }

    public static IPAddress FromUInt32(uint address) =>
        new(new[] { (byte)(address >> 24), (byte)(address >> 16), (byte)(address >> 8), (byte)address });
}

public sealed record FakeIpOptions
{
    /// <summary>IPv4 CIDR served to the TUN. The default, 198.18.0.0/16, is the RFC 2544 benchmark range.</summary>
    public string Cidr { get; init; } = "198.18.0.0/16";

    /// <summary>CIDR blocks (or single IPv4 addresses) subtracted from <see cref="Cidr"/>.</summary>
    public IReadOnlyList<string> ExcludedCidrs { get; init; } = Array.Empty<string>();

    /// <summary>How long an allocated mapping lives after its most recent Acquire (seconds in DNS answers are rounded up).</summary>
    public TimeSpan Ttl { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Extra retention after the last lease is released, so reconnects keep the same fake IP.</summary>
    public TimeSpan GracePeriod { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Maximum number of domain mappings; also capped by the number of usable CIDR addresses.</summary>
    public int MaxEntries { get; init; } = 4096;

    /// <summary>The TTL placed into fake-IP A answers: the configured TTL rounded up to whole seconds, at least 1.</summary>
    public uint AnswerTtlSeconds => (uint)Math.Max(1d, Math.Ceiling(Ttl.TotalSeconds));
}

/// <summary>Snapshot of one fake-IP mapping; <see cref="GraceUntilMs"/> is <see cref="long.MaxValue"/> while referenced.</summary>
public sealed record FakeIpMappingInfo(
    string Domain, IPAddress Address, int ReferenceCount, long ExpiresAtMs, long GraceUntilMs);

/// <summary>A reference-counted lease over a fake-IP mapping. Dispose (or <see cref="FakeIpAllocator.Release"/>) once.</summary>
public sealed class FakeIpLease : IDisposable
{
    private readonly FakeIpAllocator _owner;
    private int _released;

    internal FakeIpLease(FakeIpAllocator owner, string domain, IPAddress address, long entryId)
    {
        _owner = owner;
        Domain = domain;
        Address = address;
        EntryId = entryId;
    }

    public string Domain { get; }
    public IPAddress Address { get; }
    public bool IsReleased => Volatile.Read(ref _released) != 0;
    internal long EntryId { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
            _owner.Release(this);
    }
}

/// <summary>Thrown by <see cref="FakeIpAllocator.Acquire"/> when every mapping is pinned by an unreleased lease.</summary>
public sealed class FakeIpCapacityException : InvalidOperationException
{
    public FakeIpCapacityException(string message) : base(message) { }
}

/// <summary>
/// Deterministic fake-IP allocator for TUN DNS answers.
/// - IPv4 only; addresses come from a CIDR (default 198.18.0.0/16) minus excluded ranges. For prefixes
///   up to /30 the network and broadcast addresses are never handed out; /31 and /32 use all addresses.
/// - One stable, normalized domain maps to one address while the mapping is alive. Acquisition is
///   reference counted and slides the TTL (now + TTL). Releasing the last lease starts a grace
///   period; the mapping (and address) stays alive until max(TTL expiry, grace expiry) while
///   unreferenced, and is never collected while a lease is outstanding.
/// - Capacity is min(MaxEntries, usable addresses). Expired mappings are purged first; if capacity
///   is still reached the unreferenced mapping with the earliest expiry (then lowest allocation
///   sequence) is evicted deterministically. If every mapping is pinned by references, Acquire
///   fails explicitly (null / <see cref="FakeIpCapacityException"/>).
/// - Addresses are handed out from a rotating cursor in CIDR order, so repeated Acquire calls for
///   the same domain are stable and allocation order is deterministic.
/// - Thread-safe (single lock); the clock is an injectable monotonic millisecond source.
/// All state is in memory and <see cref="Clear"/> drops every mapping (including grace-period ones);
/// nothing is persisted across restarts.
/// </summary>
public sealed class FakeIpAllocator
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _byDomain = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, Entry> _byAddress = new();
    private readonly Range[] _ranges;
    private readonly Func<long> _clock;
    private readonly long _ttlMs;
    private readonly long _graceMs;
    private readonly int _capacity;
    private uint _cursor;
    private bool _hasCursor;
    private long _nextSequence;
    private long _nextId = 1;

    public FakeIpAllocator(FakeIpOptions? options = null, Func<long>? clockMilliseconds = null)
    {
        Options = options ?? new FakeIpOptions();
        _clock = clockMilliseconds ?? (() => Environment.TickCount64);
        if (Options.Ttl <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "FakeIpOptions.Ttl must be positive.");
        if (Options.GracePeriod < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "FakeIpOptions.GracePeriod cannot be negative.");
        if (Options.MaxEntries < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "FakeIpOptions.MaxEntries must be at least 1.");

        _ttlMs = ToSaturatedMilliseconds(Options.Ttl, roundUp: true);
        _graceMs = ToSaturatedMilliseconds(Options.GracePeriod, roundUp: false);
        _ranges = BuildRanges(Options.Cidr, Options.ExcludedCidrs ?? Array.Empty<string>());
        long usable = 0;
        foreach (Range range in _ranges)
            usable += (long)range.End - range.Start + 1;
        _capacity = (int)Math.Min(Options.MaxEntries, usable);
        UsableAddressCount = usable;
    }

    public FakeIpOptions Options { get; }

    /// <summary>Number of addresses left after removing the network/broadcast addresses and exclusions.</summary>
    public long UsableAddressCount { get; }

    /// <summary>Effective maximum number of mappings (min of MaxEntries and usable addresses).</summary>
    public int Capacity => _capacity;

    public int Count
    {
        get { lock (_gate) return _byDomain.Count; }
    }

    /// <summary>Returns the existing or a fresh lease for <paramref name="domain"/>, or null when all mappings are pinned.</summary>
    public FakeIpLease? TryAcquire(string domain)
    {
        string key = NormalizeDomain(domain);
        lock (_gate)
        {
            long now = _clock();
            PurgeExpiredLocked(now);
            if (_byDomain.TryGetValue(key, out Entry? existing))
                return AcquireExisting(existing, now);

            if (_byDomain.Count >= _capacity)
            {
                Entry? victim = ChooseVictimLocked();
                if (victim is null)
                    return null;
                RemoveEntryLocked(victim);
            }

            if (!TryTakeAddress(out uint address))
                return null;

            var entry = new Entry
            {
                Domain = key,
                Address = Ipv4Cidr.FromUInt32(address),
                AddressKey = address,
                ReferenceCount = 1,
                ExpiresAtMs = AddSaturated(now, _ttlMs),
                GraceUntilMs = long.MaxValue,
                Sequence = _nextSequence++,
                Id = _nextId++,
            };
            _byDomain.Add(key, entry);
            _byAddress.Add(address, entry);
            return new FakeIpLease(this, key, entry.Address, entry.Id);
        }
    }

    /// <summary>Like <see cref="TryAcquire"/> but throws <see cref="FakeIpCapacityException"/> when all mappings are pinned.</summary>
    public FakeIpLease Acquire(string domain) =>
        TryAcquire(domain) ?? throw new FakeIpCapacityException(
            "All fake-IP mappings are pinned by outstanding leases; release a lease or raise MaxEntries.");

    internal void Release(FakeIpLease lease)
    {
        lock (_gate)
        {
            if (!_byDomain.TryGetValue(lease.Domain, out Entry? entry) || entry.Id != lease.EntryId)
                return;
            if (entry.ReferenceCount <= 0)
                return;
            entry.ReferenceCount--;
            if (entry.ReferenceCount == 0)
                entry.GraceUntilMs = AddSaturated(_clock(), _graceMs);
        }
    }

    /// <summary>Reverse lookup: the domain currently mapped to an IPv4 address (valid through TTL and grace).</summary>
    public bool TryGetDomain(IPAddress address, out string domain)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (!address.IsIPv4MappedToIPv6)
            {
                domain = string.Empty;
                return false;
            }
            address = address.MapToIPv4();
        }
        lock (_gate)
        {
            if (!_byAddress.TryGetValue(Ipv4Cidr.ToUInt32(address), out Entry? entry))
            {
                domain = string.Empty;
                return false;
            }
            if (IsGone(entry, _clock()))
            {
                RemoveEntryLocked(entry);
                domain = string.Empty;
                return false;
            }
            domain = entry.Domain;
            return true;
        }
    }

    public string? FindDomain(IPAddress address) => TryGetDomain(address, out string domain) ? domain : null;

    /// <summary>Forward lookup without taking a lease; returns false for expired, evicted or unknown domains.</summary>
    public bool TryGetAddress(string domain, out IPAddress address)
    {
        address = IPAddress.None;
        string key;
        try
        {
            key = NormalizeDomain(domain);
        }
        catch (ArgumentException)
        {
            return false;
        }
        lock (_gate)
        {
            if (!_byDomain.TryGetValue(key, out Entry? entry))
                return false;
            if (IsGone(entry, _clock()))
            {
                RemoveEntryLocked(entry);
                return false;
            }
            address = entry.Address;
            return true;
        }
    }

    /// <summary>Snapshot of the mapping for <paramref name="domain"/>, or null if unknown/expired.</summary>
    public FakeIpMappingInfo? GetMapping(string domain)
    {
        string key;
        try
        {
            key = NormalizeDomain(domain);
        }
        catch (ArgumentException)
        {
            return null;
        }
        lock (_gate)
        {
            if (!_byDomain.TryGetValue(key, out Entry? entry))
                return null;
            if (IsGone(entry, _clock()))
            {
                RemoveEntryLocked(entry);
                return null;
            }
            return new FakeIpMappingInfo(entry.Domain, entry.Address, entry.ReferenceCount, entry.ExpiresAtMs, entry.GraceUntilMs);
        }
    }

    /// <summary>Number of outstanding leases for <paramref name="domain"/>; 0 when unknown or expired.</summary>
    public int ReferenceCount(string domain)
    {
        string key;
        try
        {
            key = NormalizeDomain(domain);
        }
        catch (ArgumentException)
        {
            return 0;
        }
        lock (_gate)
        {
            if (!_byDomain.TryGetValue(key, out Entry? entry))
                return 0;
            if (IsGone(entry, _clock()))
            {
                RemoveEntryLocked(entry);
                return 0;
            }
            return entry.ReferenceCount;
        }
    }

    /// <summary>Removes every mapping that is unreferenced and past both its TTL and grace period; returns the count.</summary>
    public int PurgeExpired()
    {
        lock (_gate)
        {
            return PurgeExpiredLocked(_clock());
        }
    }

    /// <summary>Removes all mappings and resets the allocation cursor. Outstanding leases become inert.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _byDomain.Clear();
            _byAddress.Clear();
            _hasCursor = false;
            _cursor = 0;
            _nextSequence = 0;
        }
    }

    private FakeIpLease AcquireExisting(Entry entry, long now)
    {
        entry.ReferenceCount++;
        entry.ExpiresAtMs = AddSaturated(now, _ttlMs);
        entry.GraceUntilMs = long.MaxValue;
        return new FakeIpLease(this, entry.Domain, entry.Address, entry.Id);
    }

    private static string NormalizeDomain(string domain)
    {
        ArgumentNullException.ThrowIfNull(domain);
        if (!DnsName.TryNormalize(domain, out string normalized) || normalized == ".")
            throw new ArgumentException("The fake-IP domain must be a non-root DNS name.", nameof(domain));
        return normalized.TrimEnd('.');
    }

    private static bool IsGone(Entry entry, long now) =>
        entry.ReferenceCount == 0 && now >= entry.ExpiresAtMs && now >= entry.GraceUntilMs;

    private int PurgeExpiredLocked(long now)
    {
        List<Entry>? dead = null;
        foreach (Entry entry in _byDomain.Values)
        {
            if (IsGone(entry, now))
                (dead ??= new List<Entry>()).Add(entry);
        }
        if (dead is null)
            return 0;
        foreach (Entry entry in dead)
            RemoveEntryLocked(entry);
        return dead.Count;
    }

    private Entry? ChooseVictimLocked()
    {
        Entry? victim = null;
        foreach (Entry entry in _byDomain.Values)
        {
            if (entry.ReferenceCount != 0)
                continue;
            if (victim is null
                || entry.ExpiresAtMs < victim.ExpiresAtMs
                || (entry.ExpiresAtMs == victim.ExpiresAtMs && entry.Sequence < victim.Sequence))
                victim = entry;
        }
        return victim;
    }

    private void RemoveEntryLocked(Entry entry)
    {
        _byDomain.Remove(entry.Domain);
        if (_byAddress.TryGetValue(entry.AddressKey, out Entry? current) && ReferenceEquals(current, entry))
            _byAddress.Remove(entry.AddressKey);
    }

    private bool TryTakeAddress(out uint address)
    {
        if (_hasCursor && TryFindFreeAddress(_cursor, out address) && TryAdvanceCursor(address))
            return true;
        if (TryFindFreeAddress(0, out address) && TryAdvanceCursor(address))
            return true;
        address = 0;
        return false;
    }

    private bool TryAdvanceCursor(uint taken)
    {
        if (taken == uint.MaxValue)
        {
            _hasCursor = false;
            _cursor = 0;
        }
        else
        {
            _hasCursor = true;
            _cursor = taken + 1;
        }
        return true;
    }

    private bool TryFindFreeAddress(uint from, out uint found)
    {
        foreach (Range range in _ranges)
        {
            if (from > range.End)
                continue;
            uint candidate = Math.Max(from, range.Start);
            while (true)
            {
                if (!_byAddress.ContainsKey(candidate))
                {
                    found = candidate;
                    return true;
                }
                if (candidate == range.End)
                    break;
                candidate++;
            }
        }
        found = 0;
        return false;
    }

    private static long ToSaturatedMilliseconds(TimeSpan value, bool roundUp)
    {
        double milliseconds = value.TotalMilliseconds;
        if (milliseconds >= long.MaxValue / 2)
            return long.MaxValue / 4;
        if (milliseconds <= 0)
            return 0;
        return roundUp ? (long)Math.Ceiling(milliseconds) : (long)Math.Floor(milliseconds);
    }

    private static long AddSaturated(long value, long delta)
    {
        if (delta > 0 && value > long.MaxValue - delta)
            return long.MaxValue;
        return value + delta;
    }

    private static Range[] BuildRanges(string cidr, IReadOnlyList<string> exclusions)
    {
        Ipv4Cidr block = Ipv4Cidr.Parse(cidr);
        uint first;
        uint last;
        if (block.PrefixLength <= 30)
        {
            // Never hand out the network or broadcast address of a regular subnet.
            first = block.Network + 1;
            last = block.Last - 1;
        }
        else
        {
            // RFC 3021 point-to-point /31 and host /32: every address is usable.
            first = block.Network;
            last = block.Last;
        }
        var ranges = new List<Range> { new(first, last) };
        foreach (string exclusion in exclusions)
        {
            Ipv4Cidr excluded = Ipv4Cidr.Parse(exclusion);
            uint exFirst = excluded.Network;
            uint exLast = excluded.Last;
            var next = new List<Range>(ranges.Count + 1);
            foreach (Range range in ranges)
            {
                if (exLast < range.Start || exFirst > range.End)
                {
                    next.Add(range);
                    continue;
                }
                if (range.Start < exFirst)
                    next.Add(new Range(range.Start, exFirst - 1));
                if (exLast < range.End)
                    next.Add(new Range(exLast + 1, range.End));
            }
            ranges = next;
        }
        if (ranges.Count == 0)
            throw new ArgumentException("The fake-IP CIDR has no usable addresses after exclusions.", nameof(exclusions));
        return ranges.ToArray();
    }

    private readonly record struct Range(uint Start, uint End);

    private sealed class Entry
    {
        public required string Domain { get; init; }
        public required IPAddress Address { get; init; }
        public required uint AddressKey { get; init; }
        public required int ReferenceCount { get; set; }
        public required long ExpiresAtMs { get; set; }
        public required long GraceUntilMs { get; set; }
        public required long Sequence { get; init; }
        public required long Id { get; init; }
    }
}
