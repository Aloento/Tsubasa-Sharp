using TsubasaSharp.Crypto.Fec;

namespace TsubasaSharp.Protocol;

/// <summary>
/// Wraps DATA/FRAG inner frames into outer FEC generations compatible with the
/// upstream link layer's encoder (FECDATA/FECREPAIR frames, xorshift
/// coefficients). Each generation has at most generationSources sources and up
/// to repairCount systematic repair symbols. When HARQ is enabled it also keeps
/// a bounded window of sealed generations and answers NACKs with fresh repairs
/// at unused repair indices (and therefore new seeds).
/// </summary>
public sealed class OuterFecSender
{
    /// <summary>Outer FECDATA header: type + generation(u32) + index(u16).</summary>
    public const int FecDataHeaderSize = 7;
    /// <summary>Outer FECREPAIR header: type + gen(u32) + k(u16) + e(u16) + seed(u32).</summary>
    public const int FecRepairHeaderSize = 13;
    /// <summary>Extra bytes a repair frame needs over its largest source frame.</summary>
    public const int RepairWireReserve = (FecRepairHeaderSize - FecDataHeaderSize) + 2;

    private readonly FecStripeEncoder _encoder;
    private readonly int _generationSources;
    private readonly int _maxSourcesCapacity;
    private readonly int _maxRepairCapacity;
    private int _generationLimit;
    private int _repairCount;
    private readonly OuterFecHarqOptions? _harq;
    private byte[] _fields;
    private readonly List<byte[]>? _openSources;
    private readonly Dictionary<uint, RetainedGeneration> _retained = new();
    private readonly Queue<uint> _retainedOrder = new();
    private readonly Dictionary<uint, int> _answered = new();
    private long _retainedBytes;
    private double _repairTokens;

    /// <summary>
    /// Builds one outer FEC encoder. <paramref name="maxSourcesCapacity"/> and
    /// <paramref name="maxRepairCapacity"/> reserve the stripe buffers for
    /// adaptive senders whose generation size and repair count change per
    /// adaptation tick; zero keeps the fixed <paramref name="generationSources"/>
    /// and <paramref name="repairCount"/> sizes. Adaptive callers should use
    /// <see cref="AdaptiveFecController.CreateSender"/> so the capacities cover
    /// a widened generation.
    /// </summary>
    public OuterFecSender(int generationSources = 16, int repairCount = 1, int maxInnerFrameBytes = 1157, OuterFecHarqOptions? harq = null, ReadOnlyMemory<byte> fields = default, int maxSourcesCapacity = 0, int maxRepairCapacity = 0)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(generationSources, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(generationSources, 256);
        ArgumentOutOfRangeException.ThrowIfNegative(repairCount);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(repairCount, 256);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxInnerFrameBytes, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxInnerFrameBytes, 65533);
        ArgumentOutOfRangeException.ThrowIfNegative(maxSourcesCapacity);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxSourcesCapacity, 1024);
        ArgumentOutOfRangeException.ThrowIfNegative(maxRepairCapacity);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxRepairCapacity, 1024);
        harq?.Validate();
        _generationSources = generationSources;
        _generationLimit = generationSources;
        _maxSourcesCapacity = maxSourcesCapacity == 0 ? generationSources : maxSourcesCapacity;
        _repairCount = repairCount;
        _maxRepairCapacity = maxRepairCapacity == 0 ? repairCount : maxRepairCapacity;
        if (_maxSourcesCapacity < generationSources)
            throw new ArgumentOutOfRangeException(nameof(maxSourcesCapacity), "capacity must cover the generation size");
        if (_maxRepairCapacity < repairCount)
            throw new ArgumentOutOfRangeException(nameof(maxRepairCapacity), "capacity must cover the repair count");
        _harq = harq;
        _fields = fields.ToArray();
        if (harq != null)
        {
            _openSources = new List<byte[]>(generationSources);
            _repairTokens = harq.InitialRepairTokens;
        }
        _encoder = new FecStripeEncoder(_maxSourcesCapacity, _maxRepairCapacity, maxInnerFrameBytes);
    }

    public int GenerationSources => _generationSources;
    /// <summary>Sources that close the current generation. Mutable for adaptive sizing.</summary>
    public int GenerationLimit
    {
        get => _generationLimit;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, _maxSourcesCapacity);
            _generationLimit = value;
        }
    }
    /// <summary>Static repairs emitted when a generation closes (adaptive redundancy).</summary>
    public int RepairCount => _repairCount;
    public int RepairsPerGeneration
    {
        get => _repairCount;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, _maxRepairCapacity);
            _repairCount = value;
        }
    }
    public int MaxSourcesCapacity => _maxSourcesCapacity;
    public int MaxRepairCapacity => _maxRepairCapacity;
    /// <summary>Widest generation a clean, busy path may fill; null disables widening.</summary>
    public int? WideGeneration
    {
        get => _wideGeneration;
        set
        {
            if (value is int wide)
            {
                ArgumentOutOfRangeException.ThrowIfLessThan(wide, 1);
                ArgumentOutOfRangeException.ThrowIfGreaterThan(wide, _maxSourcesCapacity);
                ArgumentOutOfRangeException.ThrowIfLessThan(wide, _generationLimit);
            }
            _wideGeneration = value;
        }
    }
    /// <summary>The peer lets this end widen generations on a busy, clean path.</summary>
    public bool Wide { get; set; }
    /// <summary>The peer lets this end rest: send plain while thin, repair only while busy.</summary>
    public bool Resting { get; set; }
    /// <summary>Packet rate per flush interval at which a resting/widening sender stays FEC.</summary>
    public int BusyPerFlush { get; set; } = 16;
    /// <summary>Sources added since the last Flush, and their EWMA over the last intervals.</summary>
    public int SinceFlush { get; private set; }
    public double PerFlush { get; private set; }
    public ReadOnlyMemory<byte> Fields => _fields;
    public int EgressLossPpm { get; private set; }
    private int? _wideGeneration;
    public int PendingSources => _encoder.Pending;
    public uint Generation => _encoder.Generation;
    public int GenerationsSealed { get; private set; }
    public int RepairsSent { get; private set; }
    public bool HarqEnabled => _harq != null;
    public int RetainedGenerations => _retained.Count;
    public long RetainedBytes => _retainedBytes;
    public int RepairsAnswered { get; private set; }
    public int NackEntriesIgnored { get; private set; }
    public double RepairTokens => _repairTokens;

    /// <summary>Sets this sender's measured loss on the peer-to-us direction (0..1).</summary>
    public void SetEgressLoss(double loss) => EgressLossPpm = FecResidualMath.LossToPpm(loss);

    /// <summary>Sets the peer-reported loss of our egress direction in ppm (declaration loss field).</summary>
    public void SetEgressLossPpm(int lossPpm) => EgressLossPpm = Math.Clamp(lossPpm, 0, 1_000_000);

    /// <summary>Replaces the FieldFEC declaration carried by every outer frame.</summary>
    public void SetFields(ReadOnlyMemory<byte> fields)
    {
        if (fields.Length != 0 && fields.Length != FecFieldConfig.EncodedSize)
            throw new ArgumentException("fields must be empty or one encoded FieldFEC entry", nameof(fields));
        _fields = fields.ToArray();
    }

    /// <summary>Replaces the FieldFEC declaration carried by every outer frame.</summary>
    public void SetDeclaration(FecDeclaration declaration) => SetFields(FecFieldConfig.Build(declaration));

    /// <summary>
    /// Applies the peer's FieldFEC declaration to this sender's egress. A Keep
    /// declaration never lowers the repairs this end already sends; a full
    /// declaration sets them (clamped to 0..<paramref name="maxRedundancy"/>).
    /// Rest and Wide are always installed from the declaration's flags (Rest
    /// implies Wide). The loss field is the peer's measurement of this egress
    /// direction and drives the spare-repair rule. Returns whether egress
    /// behavior changed.
    /// </summary>
    public bool ApplyPeerDeclaration(FecDeclaration declaration, int maxRedundancy)
    {
        maxRedundancy = Math.Clamp(maxRedundancy, 0, _maxRepairCapacity);
        bool changed = false;
        int wanted = declaration.Keep
            ? (_repairCount < declaration.Redundancy ? Math.Min(declaration.Redundancy, maxRedundancy) : _repairCount)
            : Math.Clamp(declaration.Redundancy, 0, maxRedundancy);
        if (wanted != _repairCount)
        {
            _repairCount = wanted;
            changed = true;
        }
        if (Wide != declaration.Wide)
        {
            Wide = declaration.Wide;
            changed = true;
        }
        if (Resting != declaration.Rest)
        {
            Resting = declaration.Rest;
            changed = true;
        }
        SetEgressLossPpm(declaration.LossPpm);
        return changed;
    }

    /// <summary>
    /// Largest inner DATA/FRAG frame that keeps both its FECDATA wrapper and the
    /// largest repair covering it within <paramref name="maxWireDatagram"/> bytes
    /// including the v2 data-packet overhead.
    /// </summary>
    public static int MaxInnerFrameBytesForMtu(int maxWireDatagram = 1200)
    {
        if (maxWireDatagram <= ProtocolConstants.DataOverhead + FecRepairHeaderSize + 2)
            throw new ArgumentOutOfRangeException(nameof(maxWireDatagram));
        return maxWireDatagram - ProtocolConstants.DataOverhead - FecRepairHeaderSize - 2;
    }

    /// <summary>
    /// Adds one inner frame to the open generation and returns the plaintext outer
    /// frames to seal and send: always the FECDATA frame, followed by FECREPAIR
    /// frames when this source filled the generation.
    /// </summary>
    public IReadOnlyList<byte[]> Wrap(ReadOnlySpan<byte> innerFrame) => Wrap(innerFrame, Now());

    /// <summary>Deterministic-time overload used by retention tests and callers with their own clock.</summary>
    public IReadOnlyList<byte[]> Wrap(ReadOnlySpan<byte> innerFrame, TimeSpan now)
    {
        PruneRetained(now);
        SinceFlush++;
        if (Wide && Resting && PerFlush < BusyPerFlush && _encoder.Pending == 0)
        {
            // The path has earned rest and this stream is thin: send the inner
            // datagram plain, exactly as with FEC off. Sources of an open
            // generation must finish first so the peer can still tell it complete.
            return new[] { innerFrame.ToArray() };
        }
        int limit = _generationLimit;
        if (Wide && _wideGeneration is int wide && PerFlush >= BusyPerFlush)
            limit = Math.Min(_maxSourcesCapacity, Math.Max(wide, _generationLimit));
        uint generation = _encoder.Generation;
        int index = _encoder.AddSource(innerFrame);
        if (_openSources != null) _openSources.Add(innerFrame.ToArray());
        var output = new List<byte[]>(1 + _repairCount)
        {
            TunnelFrameCodec.BuildFecData(generation, (ushort)index, innerFrame, _fields),
        };
        if (_encoder.Pending >= limit)
            CloseGeneration(output, now);
        return output;
    }

    /// <summary>
    /// Closes a partially filled generation on the flush timer and returns its
    /// FECREPAIR frames. Returns an empty list when no sources are pending.
    /// </summary>
    public IReadOnlyList<byte[]> Flush() => Flush(Now());

    /// <summary>Deterministic-time overload of <see cref="Flush()"/>.</summary>
    public IReadOnlyList<byte[]> Flush(TimeSpan now)
    {
        PruneRetained(now);
        // A source added since the last flush is what the next interval's
        // widening and resting decisions see; an EWMA over the last few intervals
        // keeps one quiet moment from freezing an otherwise busy stream.
        PerFlush += (SinceFlush - PerFlush) / 4.0;
        SinceFlush = 0;
        if (_encoder.Pending == 0) return Array.Empty<byte[]>();
        var output = new List<byte[]>(_repairCount);
        CloseGeneration(output, now);
        return output;
    }

    /// <summary>
    /// Drops sealed generations older than the configured retention or beyond its
    /// count/byte bounds. Called lazily by Wrap, Flush and AnswerNack.
    /// </summary>
    public void PruneRetained(TimeSpan now)
    {
        if (_harq == null) return;
        while (_retainedOrder.Count > 0)
        {
            uint generation = _retainedOrder.Peek();
            if (!_retained.TryGetValue(generation, out RetainedGeneration? state))
            {
                _retainedOrder.Dequeue();
                continue;
            }
            if (now >= state.SealedAt && now - state.SealedAt >= _harq.Retention)
            {
                RemoveOldestRetained();
                continue;
            }
            break;
        }
        EnforceRetentionBounds();
    }

    /// <summary>
    /// Answers receiver NACK entries with fresh repair equations. Entries for
    /// generations that are not retained (or already expired), copies of a Try
    /// already answered, and requests beyond the repair/token budget are ignored.
    /// The returned FECREPAIR frames use new seeds and never repeat a static or
    /// previously emitted repair index. Duplicate copies of the same Try cost
    /// nothing; a higher Try asks again and adds a spare equation.
    /// </summary>
    public IReadOnlyList<byte[]> AnswerNack(ReadOnlySpan<NackEntry> entries) => AnswerNack(entries, Now());

    /// <summary>Deterministic-time overload of <see cref="AnswerNack(ReadOnlySpan{NackEntry})"/>.</summary>
    public IReadOnlyList<byte[]> AnswerNack(ReadOnlySpan<NackEntry> entries, TimeSpan now)
    {
        if (_harq == null) return Array.Empty<byte[]>();
        PruneRetained(now);
        if (entries.Length == 0) return Array.Empty<byte[]>();
        int spare = EgressLossPpm >= _harq.SpareLossPpm ? 1 : 0;
        List<byte[]>? output = null;
        for (int i = 0; i < entries.Length; i++)
        {
            NackEntry entry = entries[i];
            if (!_retained.TryGetValue(entry.Gen, out RetainedGeneration? state))
            {
                NackEntriesIgnored++;
                continue;
            }
            _answered.TryGetValue(entry.Gen, out int answeredTry);
            if (entry.Try < answeredTry)
            {
                NackEntriesIgnored++;
                continue;
            }

            int repairs = state.SourceCount - (int)entry.Have + spare + (entry.Try > 0 ? 1 : 0);
            if (repairs < 1) repairs = 1;
            int budget = (int)_repairTokens;
            if (repairs > budget) repairs = budget;
            if (repairs <= 0)
            {
                NackEntriesIgnored += entries.Length - i;
                break; // spent until more sources are sealed
            }
            int allowed = state.SourceCount + _harq.ExtraRepairsPerGeneration - state.NextRepairIndex;
            if (repairs > allowed) repairs = allowed;
            if (repairs <= 0)
            {
                NackEntriesIgnored++;
                continue; // its repair allowance is already exhausted
            }

            output ??= new List<byte[]>(repairs);
            for (int r = 0; r < repairs; r++)
            {
                output.Add(BuildFreshRepair(state, state.NextRepairIndex));
                state.NextRepairIndex++;
            }
            _repairTokens -= repairs;
            RepairsAnswered += repairs;
            _answered[entry.Gen] = entry.Try + 1;
        }
        return output == null ? Array.Empty<byte[]>() : output;
    }

    private void CloseGeneration(List<byte[]> output, TimeSpan now)
    {
        uint generation = _encoder.Generation;
        int sourceCount = _encoder.Pending;
        // More than k repairs cannot add useful rank for a k-source generation.
        int repairs = Math.Min(_repairCount, sourceCount);
        _encoder.Seal(repairs);
        GenerationsSealed++;
        for (int repair = 0; repair < repairs; repair++)
        {
            ReadOnlySpan<byte> coded = _encoder.GetRepair(repair);
            uint seed = FecStripeEncoder.RepairSeed(generation, repair);
            byte[] frame = TunnelFrameCodec.BuildFecRepair(
                generation,
                (ushort)sourceCount,
                checked((ushort)coded.Length),
                seed,
                coded,
                fields: _fields);
            output.Add(frame);
            RepairsSent++;
        }
        if (_harq != null)
        {
            _repairTokens = Math.Min(_harq.MaxRepairTokens, _repairTokens + _harq.RepairTokenShare * sourceCount);
            RetainGeneration(generation, sourceCount, repairs, now);
            _openSources!.Clear();
        }
    }

    private void RetainGeneration(uint generation, int sourceCount, int staticRepairs, TimeSpan now)
    {
        if (_harq == null) return;
        byte[][] sources = _openSources!.ToArray();
        int byteCount = 0;
        int symbolLength = 2;
        foreach (byte[] source in sources)
        {
            byteCount = checked(byteCount + source.Length);
            if (source.Length + 2 > symbolLength) symbolLength = source.Length + 2;
        }
        var state = new RetainedGeneration(generation, sourceCount, staticRepairs, sources, symbolLength, now, byteCount);
        _retained[generation] = state;
        _retainedOrder.Enqueue(generation);
        _retainedBytes += byteCount;
        EnforceRetentionBounds();
    }

    private void EnforceRetentionBounds()
    {
        if (_harq == null) return;
        while (_retainedOrder.Count > 0 &&
               (_retained.Count > _harq.MaxRetainedGenerations || _retainedBytes > _harq.MaxRetainedBytes))
            RemoveOldestRetained();
    }

    private void RemoveOldestRetained()
    {
        uint generation = _retainedOrder.Dequeue();
        if (!_retained.Remove(generation, out RetainedGeneration? state)) return;
        _retainedBytes -= state.ByteCount;
        _answered.Remove(generation);
    }

    private byte[] BuildFreshRepair(RetainedGeneration state, int repairIndex)
    {
        uint seed = FecStripeEncoder.RepairSeed(state.Generation, repairIndex);
        var coefficients = new byte[state.SourceCount];
        FecStripeEncoder.FillCoefficients(coefficients, seed);
        var coded = new byte[state.SymbolLength];
        for (int sourceIndex = 0; sourceIndex < state.SourceCount; sourceIndex++)
        {
            byte[] source = state.Sources[sourceIndex];
            byte coefficient = coefficients[sourceIndex];
            coded[0] ^= GaloisField256.Multiply(coefficient, (byte)(source.Length >> 8));
            coded[1] ^= GaloisField256.Multiply(coefficient, (byte)source.Length);
            for (int i = 0; i < source.Length; i++)
                coded[i + 2] ^= GaloisField256.Multiply(coefficient, source[i]);
        }
        return TunnelFrameCodec.BuildFecRepair(
            state.Generation,
            (ushort)state.SourceCount,
            (ushort)coded.Length,
            seed,
            coded,
            fields: _fields);
    }

    private static TimeSpan Now() => TimeSpan.FromMilliseconds(Environment.TickCount64);

    private sealed class RetainedGeneration
    {
        public RetainedGeneration(uint generation, int sourceCount, int nextRepairIndex, byte[][] sources, int symbolLength, TimeSpan sealedAt, int byteCount)
        {
            Generation = generation;
            SourceCount = sourceCount;
            NextRepairIndex = nextRepairIndex;
            Sources = sources;
            SymbolLength = symbolLength;
            SealedAt = sealedAt;
            ByteCount = byteCount;
        }

        public uint Generation { get; }
        public int SourceCount { get; }
        public int NextRepairIndex { get; set; }
        public byte[][] Sources { get; }
        public int SymbolLength { get; }
        public TimeSpan SealedAt { get; }
        public int ByteCount { get; }
    }
}

/// <summary>
/// Reassembles outer FEC generations into original inner frames. Not thread-safe;
/// a session feeds it from one receive loop (or under its owner's lock).
/// AddSource/AddRepair return each original inner frame at most once, including
/// sources reconstructed from repair symbols. With HARQ enabled it also tracks
/// per-generation shortfalls for the NACK requester and builds NACK frames.
/// </summary>
public sealed class OuterFecReceiver
{
    private const int LateGraceMs = 200;
    private const int RetireIdleMs = 400;
    private readonly FecStripeDecoder _decoder;
    private readonly OuterFecHarqRequester? _harq;
    private readonly FecLossEstimator _loss = new();
    private readonly Dictionary<uint, StripeObservation> _stripes = new();
    private readonly Queue<uint> _stripeOrder = new();
    private readonly HashSet<uint> _retiredStripes = new();
    private readonly Queue<uint> _retiredStripeOrder = new();
    private readonly int _stripeLimit;
    private readonly int _retiredStripeLimit;

    /// <summary>
    /// Builds a receiver. With HARQ enabled the default retention is upstream's
    /// 4096 generations (the channel decoder and the NACK requester both keep
    /// them); a caller passing some other explicit budget keeps that value.
    /// </summary>
    public OuterFecReceiver(int maxGenerations = 32, bool harq = false, NackPolicy? policy = null, Func<TimeSpan>? rttProvider = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxGenerations, 1);
        if (harq && maxGenerations == 32) maxGenerations = 4096;
        _decoder = new FecStripeDecoder(maxGenerations);
        if (harq) _harq = new OuterFecHarqRequester(policy, maxGenerations, rttProvider);
        _stripeLimit = (int)Math.Min(int.MaxValue, Math.Max(64L, (long)maxGenerations * 2));
        _retiredStripeLimit = (int)Math.Min(int.MaxValue, Math.Max(256L, (long)maxGenerations * 4));
    }

    public int OpenGenerations => _decoder.OpenGenerations;
    public long RecoveredSymbols { get; private set; }
    public long DeliveredSymbols { get; private set; }
    public bool HarqEnabled => _harq != null;
    public int ShortfallGenerations => _harq?.ShortfallGenerations ?? 0;
    /// <summary>Whether the peer's declaration announced NACK answers (the HARQ gate).</summary>
    public bool PeerHarqAllowed => _harq?.PeerHarqAllowed ?? false;
    /// <summary>Recent mean generation size the peer sends, learned from its repairs.</summary>
    public double SourceK => _loss.SourceK;
    /// <summary>Recent peer generation size rounded for redundancy sizing (0 until a repair reveals k).</summary>
    public int PeerSourceK
    {
        get
        {
            double k = _loss.SourceK;
            if (!(k > 0)) return 0;
            return Math.Clamp((int)Math.Round(k, MidpointRounding.AwayFromZero), 1, FecResidualMath.MaxSources);
        }
    }
    public long FinalizedStripes { get; private set; }

    /// <summary>Sets the peer's announced HARQ capability (upstream gates NACKs on it).</summary>
    public void SetPeerHarq(bool capable) => _harq?.SetPeerHarq(capable);

    /// <summary>Records the slowest path RTT; the retry wait is twice this with a 60 ms floor.</summary>
    public void UpdateRtt(TimeSpan rtt) => _harq?.UpdateRtt(rtt);

    /// <summary>Finalizes generations whose late-source grace has run out and returns the rolling loss sample.</summary>
    public FecLossSample GetLossSample(TimeSpan now)
    {
        FinalizeDue(now);
        return _loss.Sample();
    }

    /// <summary>Rolling loss sample using the wall clock for finalization.</summary>
    public FecLossSample LossSample => GetLossSample(TimeSpan.FromMilliseconds(Environment.TickCount64));

    /// <summary>Feeds one authenticated outer frame and returns any inner frames now deliverable.</summary>
    public IReadOnlyList<byte[]> Accept(TunnelFrame frame) => Accept(frame, TimeSpan.FromMilliseconds(Environment.TickCount64));

    /// <summary>Deterministic-time overload of <see cref="Accept(TunnelFrame)"/>.</summary>
    public IReadOnlyList<byte[]> Accept(TunnelFrame frame, TimeSpan now)
    {
        ArgumentNullException.ThrowIfNull(frame);
        bool isSource = frame.Type == (byte)TunnelFrameType.FecData;
        bool isRepair = frame.Type == (byte)TunnelFrameType.FecRepair;
        if (!isSource && !isRepair) return Array.Empty<byte[]>();
        if (isRepair && (frame.FecE == 0 || frame.FecE != frame.Data.Length)) return Array.Empty<byte[]>();

        bool lossTracked = ObserveStripeForLoss(frame, now);
        int missingBefore = 0;
        bool tracked = false;
        if (_harq != null)
        {
            missingBefore = _harq.MissingSourceCount(frame.FecGen);
            tracked = _harq.Observe(frame, now);
        }

        IReadOnlyList<FecRecoveredSymbol> recovered;
        if (isSource)
        {
            recovered = _decoder.AddSource(frame.FecGen, frame.FecIdx, frame.Data);
        }
        else
        {
            // The wire frame carries E and the coded bytes but no repair ordinal;
            // the decoder derives coefficients from the seed. Reject an E/Data
            // mismatch above so direct callers cannot bypass the codec check.
            recovered = _decoder.AddRepair(frame.FecGen, frame.FecK, repairIndex: 0, frame.FecSeed, frame.Data);
        }

        if (_harq != null && tracked && missingBefore > 0 && recovered.Count >= missingBefore)
            _harq.MarkSolved(frame.FecGen);
        if (lossTracked && recovered.Count > 0) MarkStripeSolved(frame.FecGen, now);
        FinalizeDue(now);
        if (recovered.Count == 0) return Array.Empty<byte[]>();
        var output = new byte[recovered.Count][];
        for (int i = 0; i < output.Length; i++)
        {
            output[i] = recovered[i].Payload;
            DeliveredSymbols++;
            if (recovered[i].Reconstructed) RecoveredSymbols++;
        }
        return output;
    }

    private bool ObserveStripeForLoss(TunnelFrame frame, TimeSpan now)
    {
        uint generation = frame.FecGen;
        if (_retiredStripes.Contains(generation)) return false;
        bool isSource = frame.Type == (byte)TunnelFrameType.FecData;
        if (!_stripes.TryGetValue(generation, out StripeObservation? state))
        {
            EvictStripeIfNeeded();
            state = new StripeObservation();
            _stripes.Add(generation, state);
            _stripeOrder.Enqueue(generation);
        }
        if (isSource)
        {
            int index = frame.FecIdx;
            if (index < 0 || index >= FecResidualMath.MaxSources) return false;
            if (state.Known && index >= state.K) return false;
            state.LastSeen = now;
            if (!state.AddSource(index)) return true;
            if (state.Known && state.Arrived >= state.K)
            {
                state.Solved = true;
                state.SolvedAt = now;
            }
            return true;
        }
        int k = frame.FecK;
        if (k < 1 || k > FecResidualMath.MaxSources) return false;
        if (frame.FecE == 0 || frame.FecE != frame.Data.Length) return false;
        if (state.Known && state.K != k) return false;
        state.LastSeen = now;
        if (!state.Known)
        {
            state.Known = true;
            state.K = k;
            if (state.Arrived >= k)
            {
                state.Solved = true;
                state.SolvedAt = now;
            }
        }
        _loss.ObserveRepair(k);
        return true;
    }

    private void MarkStripeSolved(uint generation, TimeSpan now)
    {
        if (_stripes.TryGetValue(generation, out StripeObservation? state) && !state.Solved)
        {
            state.Solved = true;
            state.SolvedAt = now;
        }
    }

    private void FinalizeDue(TimeSpan now)
    {
        if (_stripes.Count == 0) return;
        List<uint>? finished = null;
        foreach (var pair in _stripes)
        {
            StripeObservation state = pair.Value;
            bool final;
            if (state.Solved)
            {
                final = state.Known && (state.Arrived >= state.K ||
                    (now >= state.SolvedAt && now - state.SolvedAt >= TimeSpan.FromMilliseconds(LateGraceMs)));
            }
            else
            {
                final = (state.Known && state.Arrived >= state.K) ||
                    (now >= state.LastSeen && now - state.LastSeen >= TimeSpan.FromMilliseconds(RetireIdleMs));
            }
            if (final) (finished ??= new List<uint>(4)).Add(pair.Key);
        }
        if (finished == null) return;
        foreach (uint generation in finished)
        {
            if (!_stripes.Remove(generation, out StripeObservation? state)) continue;
            FinalizeStripe(state);
            RetireStripe(generation);
        }
    }

    private void EvictStripeIfNeeded()
    {
        while (_stripes.Count >= _stripeLimit && _stripeOrder.Count > 0)
        {
            uint oldest = _stripeOrder.Dequeue();
            if (!_stripes.Remove(oldest, out StripeObservation? state)) continue;
            FinalizeStripe(state);
            RetireStripe(oldest);
            break;
        }
    }

    private void FinalizeStripe(StripeObservation state)
    {
        if (state.Counted) return;
        state.Counted = true;
        FinalizedStripes++;
        if (state.Known) _loss.FinalizeKnown(state.Arrived, state.K);
        else _loss.FinalizeUnknown(state.Arrived);
    }

    private void RetireStripe(uint generation)
    {
        if (!_retiredStripes.Add(generation)) return;
        _retiredStripeOrder.Enqueue(generation);
        while (_retiredStripes.Count > _retiredStripeLimit && _retiredStripeOrder.Count > 0)
            _retiredStripes.Remove(_retiredStripeOrder.Dequeue());
    }

    private sealed class StripeObservation
    {
        private readonly bool[] _sources = new bool[FecResidualMath.MaxSources];
        public bool Known;
        public int K;
        public int Arrived;
        public bool Solved;
        public bool Counted;
        public TimeSpan SolvedAt;
        public TimeSpan LastSeen;

        public bool AddSource(int index)
        {
            if (_sources[index]) return false;
            _sources[index] = true;
            Arrived++;
            return true;
        }
    }

    /// <summary>
    /// Returns NACK entries whose first/second copy or retry is due at
    /// <paramref name="now"/>, and records that those copies were sent. Empty
    /// when HARQ was not enabled at construction.
    /// </summary>
    public IReadOnlyList<NackEntry> CollectDueNacks(TimeSpan now) =>
        _harq?.CollectDue(now) ?? (IReadOnlyList<NackEntry>)Array.Empty<NackEntry>();

    /// <summary>Builds authenticated-payload candidates for NACK frames (caller seals them).</summary>
    public IReadOnlyList<byte[]> BuildNackFrames(IReadOnlyList<NackEntry> entries, ReadOnlySpan<byte> fields = default)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (_harq == null || entries.Count == 0) return Array.Empty<byte[]>();
        int chunk = _harq.Policy.MaxEntriesPerFrame;
        var frames = new List<byte[]>((entries.Count + chunk - 1) / chunk);
        for (int offset = 0; offset < entries.Count; offset += chunk)
        {
            int Count = Math.Min(chunk, entries.Count - offset);
            var slice = new NackEntry[Count];
            for (int i = 0; i < Count; i++) slice[i] = entries[offset + i];
            frames.Add(TunnelFrameCodec.BuildNack(slice, fields: fields));
        }
        return frames;
    }

    /// <summary>Collects due entries and builds the chunked NACK frames for this scan.</summary>
    public IReadOnlyList<byte[]> CollectNackFrames(TimeSpan now, ReadOnlySpan<byte> fields = default)
    {
        IReadOnlyList<NackEntry> entries = CollectDueNacks(now);
        return entries.Count == 0 ? Array.Empty<byte[]>() : BuildNackFrames(entries, fields);
    }
}
