using System.Diagnostics.CodeAnalysis;

namespace TsubasaSharp.Protocol;

/// <summary>Timing and limits for the receiver-driven NACK requester.</summary>
/// <remarks>
/// A generation is eligible once a later one has begun arriving, or once it has
/// been quiet for <see cref="Settle"/>; the two newest positions are held back
/// when they are unseen or still quiet so repairs that are merely in flight are
/// not asked for. Each attempt carries <see cref="CopiesPerTry"/> copies
/// separated by <see cref="CopyGap"/>; after the copies the next Try waits
/// max(<see cref="MinRetryWait"/>, <see cref="RetryWait"/>, 2 x measured RTT).
/// The requester stops after <see cref="MaxTries"/> attempts or once
/// <see cref="Deadline"/> has elapsed since the generation was first observed.
/// Shortfalls include ids never seen at all between the lowest open generation
/// and the newest one, and generations whose repair has not yet revealed k: the
/// sender knows k for what it kept and answers from the Have count.
/// </remarks>
public sealed record NackPolicy
{
    public static NackPolicy Default { get; } = new();

    public TimeSpan Settle { get; init; } = TimeSpan.FromMilliseconds(50);
    public TimeSpan CopyGap { get; init; } = TimeSpan.FromMilliseconds(20);
    /// <summary>Optional explicit retry floor kept for callers that used the fixed wait; zero disables it.</summary>
    public TimeSpan RetryWait { get; init; } = TimeSpan.Zero;
    /// <summary>Shortest wait between tries, as upstream's harqMinWait (60 ms).</summary>
    public TimeSpan MinRetryWait { get; init; } = TimeSpan.FromMilliseconds(60);
    public TimeSpan Deadline { get; init; } = TimeSpan.FromMilliseconds(400);
    public int CopiesPerTry { get; init; } = 2;
    public int MaxTries { get; init; } = 3;
    public int MaxEntriesPerFrame { get; init; } = 32;
    public int MaxShortfallsPerScan { get; init; } = 256;

    public void Validate()
    {
        if (Settle < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(Settle));
        if (CopyGap < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(CopyGap));
        if (RetryWait < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(RetryWait));
        if (MinRetryWait < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(MinRetryWait));
        if (Deadline <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(Deadline));
        ArgumentOutOfRangeException.ThrowIfLessThan(CopiesPerTry, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(CopiesPerTry, 255);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxTries, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxTries, 255);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxEntriesPerFrame, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxEntriesPerFrame, TunnelFrameCodec.MaxNackEntries);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxShortfallsPerScan, 1);
    }
}

/// <summary>Retention and answer budget for the sender half of outer-FEC HARQ.</summary>
public sealed record OuterFecHarqOptions
{
    public static OuterFecHarqOptions Default { get; } = new();

    /// <summary>Maximum sealed generations kept for possible NACK answers (upstream keeps 4096).</summary>
    public int MaxRetainedGenerations { get; init; } = 4096;
    /// <summary>Maximum sum of retained raw source lengths, in bytes.</summary>
    public int MaxRetainedBytes { get; init; } = 8 * 1024 * 1024;
    /// <summary>Age after which a sealed generation is dropped from retention (2 x the 400 ms deadline).</summary>
    public TimeSpan Retention { get; init; } = TimeSpan.FromMilliseconds(800);
    /// <summary>Extra repairs allowed beyond the k static repairs sent at seal.</summary>
    public int ExtraRepairsPerGeneration { get; init; } = 8;
    public double InitialRepairTokens { get; init; } = 256;
    public double RepairTokenShare { get; init; } = 0.5;
    public double MaxRepairTokens { get; init; } = 256;
    /// <summary>Egress loss (ppm) from which an answer carries a spare repair (upstream: 3%).</summary>
    public int SpareLossPpm { get; init; } = 30000;

    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegative(MaxRetainedGenerations);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxRetainedBytes);
        if (Retention < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(Retention));
        ArgumentOutOfRangeException.ThrowIfNegative(ExtraRepairsPerGeneration);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ExtraRepairsPerGeneration, 1024);
        if (!double.IsFinite(InitialRepairTokens) || InitialRepairTokens < 0) throw new ArgumentOutOfRangeException(nameof(InitialRepairTokens));
        if (!double.IsFinite(RepairTokenShare) || RepairTokenShare < 0) throw new ArgumentOutOfRangeException(nameof(RepairTokenShare));
        if (!double.IsFinite(MaxRepairTokens) || MaxRepairTokens < 0) throw new ArgumentOutOfRangeException(nameof(MaxRepairTokens));
        ArgumentOutOfRangeException.ThrowIfNegative(SpareLossPpm);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(SpareLossPpm, 1_000_000);
    }
}

/// <summary>
/// Tracks the generations this receiver could not decode yet and produces the
/// entries for fresh-repair requests. The Have value counts distinct observed
/// sources plus accepted repair equations (including dependent equations), which
/// is the same meaning upstream gives NackEntry.Have. It is not a source bitmap.
/// Not thread-safe; drive it under the receiver/owner lock.
/// </summary>
public sealed class OuterFecHarqRequester
{
    private const int MaxSourceCount = 1024;
    private const int RepairAllowance = 8;

    private readonly NackPolicy _policy;
    private readonly int _maxGenerations;
    private readonly int _maxRetired;
    private readonly Func<TimeSpan>? _rttProvider;
    private readonly Dictionary<uint, GenerationState> _generations = new();
    private readonly Queue<uint> _order = new();
    private readonly HashSet<uint> _retired = new();
    private readonly Queue<uint> _retiredOrder = new();
    private readonly Dictionary<uint, AskState> _asks = new();
    private uint _newest;
    private bool _hasNewest;
    private TimeSpan _rtt;
    private bool _peerHarq = true;

    public OuterFecHarqRequester(NackPolicy? policy = null, int maxGenerations = 32, Func<TimeSpan>? rttProvider = null)
    {
        _policy = policy ?? NackPolicy.Default;
        _policy.Validate();
        ArgumentOutOfRangeException.ThrowIfLessThan(maxGenerations, 1);
        _maxGenerations = maxGenerations;
        _maxRetired = (int)Math.Max(16L, Math.Min((long)maxGenerations * 4, 65536L));
        _rttProvider = rttProvider;
    }

    public NackPolicy Policy => _policy;
    public int OpenGenerations => _generations.Count;
    /// <summary>False until the peer's declaration announced HARQ; no NACK is emitted while false.</summary>
    public bool PeerHarqAllowed => _peerHarq;
    /// <summary>The slowest measured round trip this receiver knows, if any.</summary>
    public TimeSpan Rtt { get { var r = _rttProvider?.Invoke() ?? _rtt; return r > TimeSpan.Zero ? r : TimeSpan.Zero; } }

    /// <summary>Sets the peer's announced HARQ capability. Upstream asks only a peer that has said it answers.</summary>
    public void SetPeerHarq(bool capable) => _peerHarq = capable;

    /// <summary>Records the slowest measured RTT to scale the wait between NACK tries (2 x RTT, floor 60 ms).</summary>
    public void UpdateRtt(TimeSpan rtt)
    {
        if (rtt < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(rtt));
        _rtt = rtt;
    }

    public int ShortfallGenerations
    {
        get
        {
            if (!TryGetScanRange(out uint low, out uint high)) return 0;
            int count = 0;
            for (uint gen = low; ; gen++)
            {
                if (_generations.TryGetValue(gen, out GenerationState? state))
                {
                    if (!state.Solved) count++;
                }
                else if (!_retired.Contains(gen))
                {
                    count++;
                }
                if (gen == high) break;
            }
            return count;
        }
    }

    /// <summary>
    /// Mirrors the decoder's acceptance of an outer source/repair frame enough to
    /// know Have, k, solved and retention. Returns true when the generation
    /// accepted the frame for accounting (duplicates of already known symbols may
    /// return true without changing Have).
    /// </summary>
    public bool Observe(TunnelFrame frame, TimeSpan now)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Type == (byte)TunnelFrameType.FecData)
        {
            int index = frame.FecIdx;
            if (index >= MaxSourceCount) return false;
            if (!TryGetGeneration(frame.FecGen, now, out GenerationState? state)) return false;
            if (state.Solved) return false;
            if (state.Known && index >= state.SourceCount) return false;
            state.LastEvidence = now;
            if (!state.HasSource(index))
            {
                state.AddSource(index);
                if (state.Known && state.DistinctSources >= state.SourceCount)
                    state.Solved = true;
            }
            return true;
        }

        if (frame.Type == (byte)TunnelFrameType.FecRepair)
        {
            int k = frame.FecK;
            int symbolLength = frame.Data.Length;
            if (k < 1 || k > MaxSourceCount) return false;
            if (symbolLength < 1 || symbolLength > 65535) return false;
            if (frame.FecE == 0 || frame.FecE != symbolLength) return false;
            if (!TryGetGeneration(frame.FecGen, now, out GenerationState? state)) return false;
            if (state.Solved) return false;
            if (state.Known)
            {
                if (k != state.SourceCount || symbolLength != state.SymbolLength) return false;
                if (state.Seeds.Contains(frame.FecSeed)) return false;
                if (state.RepairCount >= state.SourceCount + RepairAllowance) return false;
            }
            else
            {
                state.Known = true;
                state.SourceCount = k;
                state.SymbolLength = symbolLength;
                // Sources above the newly learned k were already delivered upward
                // but cannot take part in this generation's equations.
                for (int index = k; index < MaxSourceCount; index++)
                {
                    if (!state.HasSource(index)) continue;
                    state.RemoveSource(index);
                }
            }

            state.Seeds.Add(frame.FecSeed);
            state.RepairCount++;
            state.LastEvidence = now;
            if (state.DistinctSources >= state.SourceCount)
                state.Solved = true;
            return true;
        }

        return false;
    }

    /// <summary>Sources still missing before k is known is reported as zero.</summary>
    public int MissingSourceCount(uint generation)
    {
        if (!_generations.TryGetValue(generation, out GenerationState? state)) return 0;
        if (!state.Known || state.Solved) return 0;
        return Math.Max(0, state.SourceCount - state.DistinctSources);
    }

    /// <summary>Marks a generation solved (for example after the decoder rebuilt its missing sources).</summary>
    public void MarkSolved(uint generation)
    {
        if (_generations.TryGetValue(generation, out GenerationState? state))
            state.Solved = true;
    }

    /// <summary>Returns the NACK entries whose next copy or retry is due at <paramref name="now"/>.</summary>
    public IReadOnlyList<NackEntry> CollectDue(TimeSpan now)
    {
        if (!_peerHarq || _generations.Count == 0) return Array.Empty<NackEntry>();
        Expire(now);
        if (_generations.Count == 0 || !TryGetScanRange(out uint low, out uint high)) return Array.Empty<NackEntry>();

        var live = new HashSet<uint>();
        var due = new List<(uint Gen, int Have)>(Math.Min(_policy.MaxShortfallsPerScan, 32));
        for (uint gen = low; ; gen++)
        {
            if (due.Count >= _policy.MaxShortfallsPerScan) break;
            if (_generations.TryGetValue(gen, out GenerationState? state))
            {
                if (!state.Solved)
                {
                    live.Add(gen);
                    due.Add((gen, state.DistinctSources + state.RepairCount));
                }
            }
            else if (!_retired.Contains(gen))
            {
                live.Add(gen);
                due.Add((gen, 0));
            }
            if (gen == high) break;
        }
        // Forget the send state of generations decoded or given up on.
        if (_asks.Count > 0)
        {
            List<uint>? stale = null;
            foreach (uint gen in _asks.Keys)
                if (!live.Contains(gen)) (stale ??= new List<uint>()).Add(gen);
            if (stale != null) foreach (uint gen in stale) _asks.Remove(gen);
        }
        if (due.Count == 0) return Array.Empty<NackEntry>();

        TimeSpan wait = RetryWaitFor();
        var entries = new List<NackEntry>(due.Count);
        foreach ((uint gen, int have) in due)
        {
            GenerationState? state;
            _generations.TryGetValue(gen, out state);
            bool unseen = state == null;
            // The newest two positions may still be filling, or repairs may be in flight.
            if (_hasNewest && _newest - gen < 2 &&
                (unseen || (now >= state!.LastEvidence && now - state.LastEvidence < _policy.Settle)))
                continue;
            if (!unseen && AtLeast(now, state!.FirstSeen, _policy.Deadline)) continue;

            _asks.TryGetValue(gen, out AskState? ask);
            ask ??= new AskState();
            if (ask.Sent == 1 && !AtLeast(now, ask.LastSent, _policy.CopyGap)) continue;
            if (ask.Sent >= 2 && !AtLeast(now, ask.LastSent, wait)) continue;
            if (ask.Sent >= 2)
            {
                ask.Try++;
                ask.Sent = 0;
            }
            if (ask.Try >= _policy.MaxTries)
            {
                _asks[gen] = ask;
                continue;
            }
            entries.Add(new NackEntry(gen, (ushort)Math.Clamp(have, 0, ushort.MaxValue), (byte)ask.Try));
            ask.Sent++;
            ask.LastSent = now;
            _asks[gen] = ask;
        }
        return entries.Count == 0 ? Array.Empty<NackEntry>() : entries;
    }

    private TimeSpan RetryWaitFor()
    {
        TimeSpan wait = _policy.RetryWait > _policy.MinRetryWait ? _policy.RetryWait : _policy.MinRetryWait;
        TimeSpan rttWait = Rtt * 2;
        return rttWait > wait ? rttWait : wait;
    }

    private bool TryGetScanRange(out uint low, out uint high)
    {
        low = 0; high = 0;
        if (!_hasNewest || _generations.Count == 0) return false;
        bool found = false;
        uint smallest = uint.MaxValue;
        foreach (var pair in _generations)
        {
            if (pair.Value.Solved) continue;
            if (!found || pair.Key < smallest) { smallest = pair.Key; found = true; }
        }
        if (!found) return false;
        high = _newest;
        uint span = (uint)Math.Min(4L * _maxGenerations, uint.MaxValue);
        low = _newest - smallest > span ? _newest - span : smallest;
        return low <= high;
    }

    private void Expire(TimeSpan now)
    {
        List<uint>? expired = null;
        foreach (var pair in _generations)
        {
            if (pair.Value.Solved) continue;
            if (!AtLeast(now, pair.Value.FirstSeen, _policy.Deadline)) continue;
            (expired ??= new List<uint>()).Add(pair.Key);
        }
        if (expired == null) return;
        foreach (uint gen in expired)
        {
            _generations.Remove(gen);
            Retire(gen);
        }
    }

    private void Retire(uint generation)
    {
        _retired.Add(generation);
        _retiredOrder.Enqueue(generation);
        while (_retired.Count > _maxRetired && _retiredOrder.Count > 0)
            _retired.Remove(_retiredOrder.Dequeue());
    }

    private static bool AtLeast(TimeSpan now, TimeSpan then, TimeSpan interval)
    {
        if (interval <= TimeSpan.Zero) return true;
        return now >= then && now - then >= interval;
    }

    private bool TryGetGeneration(uint generation, TimeSpan now, [NotNullWhen(true)] out GenerationState? state)
    {
        if (_generations.TryGetValue(generation, out state)) return true;
        if (_retired.Contains(generation))
        {
            state = null;
            return false;
        }

        if (_generations.Count >= _maxGenerations)
        {
            while (_order.Count > 0)
            {
                uint oldest = _order.Dequeue();
                if (!_generations.Remove(oldest)) continue;
                Retire(oldest);
                break;
            }
        }

        state = new GenerationState(generation, now);
        _generations.Add(generation, state);
        _order.Enqueue(generation);
        if (!_hasNewest || generation > _newest)
        {
            _newest = generation;
            _hasNewest = true;
        }
        return true;
    }

    private sealed class AskState
    {
        public int Try;
        public int Sent;
        public TimeSpan LastSent;
    }

    private sealed class GenerationState
    {
        private readonly bool[] _sources = new bool[MaxSourceCount];

        public GenerationState(uint generation, TimeSpan now)
        {
            Generation = generation;
            FirstSeen = now;
            LastEvidence = now;
        }

        public uint Generation { get; }
        public bool Known;
        public int SourceCount;
        public int SymbolLength;
        public bool Solved;
        public int DistinctSources;
        public int RepairCount;
        public HashSet<uint> Seeds = new();
        public TimeSpan FirstSeen { get; }
        public TimeSpan LastEvidence;

        public bool HasSource(int index) => _sources[index];

        public void AddSource(int index)
        {
            _sources[index] = true;
            DistinctSources++;
        }

        public void RemoveSource(int index)
        {
            _sources[index] = false;
            DistinctSources--;
        }
    }
}
