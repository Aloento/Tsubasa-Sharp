using System.Diagnostics.CodeAnalysis;

namespace TsubasaSharp.Protocol;

/// <summary>Timing and limits for the receiver-driven NACK requester.</summary>
/// <remarks>
/// A generation is eligible once a newer generation has been seen or it has been
/// quiet for <see cref="Settle"/>. Each attempt carries <see cref="CopiesPerTry"/>
/// copies separated by <see cref="CopyGap"/>; after the copies the next Try waits
/// at least <see cref="RetryWait"/>. The requester stops after <see cref="MaxTries"/>
/// attempts or once <see cref="Deadline"/> has elapsed since the generation was
/// first observed. Unlike upstream, the wait is a configured interval rather than
/// twice a measured RTT and no request is made for a generation of which no frame
/// was ever observed (its size would be unknown).
/// </remarks>
public sealed record NackPolicy
{
    public static NackPolicy Default { get; } = new();

    public TimeSpan Settle { get; init; } = TimeSpan.FromMilliseconds(50);
    public TimeSpan CopyGap { get; init; } = TimeSpan.FromMilliseconds(20);
    public TimeSpan RetryWait { get; init; } = TimeSpan.FromMilliseconds(100);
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

    /// <summary>Maximum sealed generations kept for possible NACK answers.</summary>
    public int MaxRetainedGenerations { get; init; } = 64;
    /// <summary>Maximum sum of retained raw source lengths, in bytes.</summary>
    public int MaxRetainedBytes { get; init; } = 4 * 1024 * 1024;
    /// <summary>Age after which a sealed generation is dropped from retention.</summary>
    public TimeSpan Retention { get; init; } = TimeSpan.FromMilliseconds(800);
    /// <summary>Extra repairs allowed beyond the k static repairs sent at seal.</summary>
    public int ExtraRepairsPerGeneration { get; init; } = 8;
    public double InitialRepairTokens { get; init; } = 256;
    public double RepairTokenShare { get; init; } = 0.5;
    public double MaxRepairTokens { get; init; } = 256;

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
    }
}

/// <summary>
/// Tracks the generations this receiver could not decode yet and produces the
/// entries for fresh-repair requests. The Have value counts distinct observed
/// sources plus accepted repair equations (including dependent equations), which
/// is the same meaning upstream gives NackEntry.Have. It is not a source bitmap.
/// A generation with no repair yet has unknown k and is not requested.
/// Not thread-safe; drive it under the receiver/owner lock.
/// </summary>
public sealed class OuterFecHarqRequester
{
    private const int MaxSourceCount = 1024;
    private const int RepairAllowance = 8;

    private readonly NackPolicy _policy;
    private readonly int _maxGenerations;
    private readonly int _maxRetired;
    private readonly Dictionary<uint, GenerationState> _generations = new();
    private readonly Queue<uint> _order = new();
    private readonly HashSet<uint> _retired = new();
    private readonly Queue<uint> _retiredOrder = new();
    private uint _newest;
    private bool _hasNewest;

    public OuterFecHarqRequester(NackPolicy? policy = null, int maxGenerations = 32)
    {
        _policy = policy ?? NackPolicy.Default;
        _policy.Validate();
        ArgumentOutOfRangeException.ThrowIfLessThan(maxGenerations, 1);
        _maxGenerations = maxGenerations;
        _maxRetired = (int)Math.Max(16L, Math.Min((long)maxGenerations * 4, 65536L));
    }

    public NackPolicy Policy => _policy;
    public int OpenGenerations => _generations.Count;

    public int ShortfallGenerations
    {
        get
        {
            int count = 0;
            foreach (var state in _generations.Values)
                if (IsShort(state)) count++;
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
        if (_generations.Count == 0) return Array.Empty<NackEntry>();
        var due = new List<(uint Gen, GenerationState State)>();
        foreach (var pair in _generations)
        {
            if (IsShort(pair.Value)) due.Add((pair.Key, pair.Value));
        }
        if (due.Count == 0) return Array.Empty<NackEntry>();
        due.Sort((a, b) => a.Gen.CompareTo(b.Gen));

        var entries = new List<NackEntry>(Math.Min(due.Count, _policy.MaxShortfallsPerScan));
        foreach (var (gen, state) in due)
        {
            if (entries.Count >= _policy.MaxShortfallsPerScan) break;

            bool eligible = (_hasNewest && gen < _newest) || AtLeast(now, state.LastEvidence, _policy.Settle);
            if (!eligible) continue;
            if (AtLeast(now, state.FirstSeen, _policy.Deadline)) continue;

            if (state.CopiesSent == 0)
            {
                if (state.TryCount >= _policy.MaxTries) continue;
            }
            else if (state.CopiesSent < _policy.CopiesPerTry)
            {
                if (!AtLeast(now, state.LastSent, _policy.CopyGap)) continue;
            }
            else
            {
                if (!AtLeast(now, state.LastSent, _policy.RetryWait)) continue;
                state.TryCount++;
                state.CopiesSent = 0;
                if (state.TryCount >= _policy.MaxTries) continue;
            }

            int have = state.DistinctSources + state.RepairCount;
            entries.Add(new NackEntry(gen, (ushort)Math.Min(have, ushort.MaxValue), (byte)state.TryCount));
            state.CopiesSent++;
            state.LastSent = now;
        }
        return entries.Count == 0 ? Array.Empty<NackEntry>() : entries;
    }

    private bool IsShort(GenerationState state) =>
        state.Known && !state.Solved && state.DistinctSources < state.SourceCount;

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
                _retired.Add(oldest);
                _retiredOrder.Enqueue(oldest);
                while (_retired.Count > _maxRetired && _retiredOrder.Count > 0)
                    _retired.Remove(_retiredOrder.Dequeue());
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
        public TimeSpan LastSent;
        public int TryCount;
        public int CopiesSent;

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
