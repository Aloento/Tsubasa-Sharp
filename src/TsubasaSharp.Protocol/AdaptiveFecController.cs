namespace TsubasaSharp.Protocol;

/// <summary>
/// Continuous outer-FEC policy (upstream relay's FECConfig, independently
/// implemented). Both ends measure the loss on their inbound direction and push
/// a FieldFEC ask to the peer: the redundancy sized for the tail of the loss
/// distribution at <see cref="ResidualTarget"/> from a Wilson upper bound, or
/// a calm ask (widen/rest) once the path has been clean long enough. There is no
/// fixed latch: every adaptation tick re-evaluates the ask, and any loss ends a
/// calm ask at once.
/// </summary>
public sealed record FecAdaptiveOptions
{
    public static FecAdaptiveOptions Default { get; } = new();

    /// <summary>Sources in a normal generation (upstream default 16).</summary>
    public int MaxGeneration { get; init; } = 16;
    /// <summary>Least repairs asked per generation; 0 (default) means one, and lets calm rest the path.</summary>
    public int MinRedundancy { get; init; }
    /// <summary>Cap on repairs asked per generation; 0 means MaxGeneration.</summary>
    public int MaxRedundancy { get; init; }
    public TimeSpan AdaptInterval { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan FlushInterval { get; init; } = TimeSpan.FromMilliseconds(25);
    /// <summary>Residual-loss budget redundancy is sized for; 0 means 1e-3.</summary>
    public double ResidualTarget { get; init; } = FecResidualMath.DefaultTarget;
    /// <summary>
    /// Finalized symbols a sample needs before an ask is sized from it. A thinner
    /// sample would only measure its own noise: at a few dozen symbols the Wilson
    /// upper bound is nearly 1 and the first ask would be sized at the cap for
    /// seconds. Until this many symbols exist the ask keeps the least redundancy,
    /// and the controller asks again as soon as the sample reaches it instead of
    /// waiting out the rest of the interval. 0 sizes from any non-empty sample.
    /// </summary>
    public int FirstSampleSymbols { get; init; } = 384;
    /// <summary>Ask for and answer HARQ. Takes effect only when both ends run it.</summary>
    public bool Harq { get; init; }

    public TimeSpan EffectiveAdaptInterval => AdaptInterval <= TimeSpan.Zero ? TimeSpan.FromSeconds(2) : AdaptInterval;
    public TimeSpan EffectiveFlushInterval => FlushInterval <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(25) : FlushInterval;
    public double EffectiveTarget => ResidualTarget <= 0 ? FecResidualMath.DefaultTarget : ResidualTarget;
    public int EffectiveMinRedundancy => MinRedundancy <= 0 ? 1 : MinRedundancy;
    public int EffectiveMaxRedundancy => MaxRedundancy <= 0 ? MaxGeneration : Math.Min(MaxRedundancy, MaxGeneration);

    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxGeneration, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxGeneration, 256);
        ArgumentOutOfRangeException.ThrowIfNegative(MinRedundancy);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MinRedundancy, MaxGeneration);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxRedundancy);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxRedundancy, MaxGeneration);
        if (MinRedundancy > 0 && MaxRedundancy > 0 && MinRedundancy > MaxRedundancy)
            throw new ArgumentException("MinRedundancy exceeds MaxRedundancy");
        if (double.IsNaN(ResidualTarget) || ResidualTarget < 0 || ResidualTarget >= 1)
            throw new ArgumentOutOfRangeException(nameof(ResidualTarget));
        ArgumentOutOfRangeException.ThrowIfNegative(FirstSampleSymbols);
    }
}

/// <summary>
/// The asking half of continuous outer-FEC adaptation. One controller per
/// sender: it computes this end's FieldFEC ask from the receiver's loss sample
/// and packet counters, installs it on the sender so every outer frame carries
/// it, and applies the peer's FieldFEC declaration to the sender's egress
/// (redundancy, rest/wide flags, egress loss for the HARQ spare rule).
///
/// The caller drives it. <see cref="Tick"/> asks at most once per AdaptInterval;
/// <see cref="IsStirred"/> plus <see cref="Ask"/> let a packet missing after a
/// calm ask push the correction immediately, as upstream does.
/// </summary>
public sealed class AdaptiveFecController
{
    /// <summary>Most sources a generation takes while the peer allows widening.</summary>
    public const int WideGeneration = 128;
    /// <summary>Packets per flush interval from which a resting/widening sender stays FEC.</summary>
    public const int BusyAt = 16;
    private const int DeclarationVersion = 1;

    private readonly OuterFecSender _sender;
    private readonly FecAdaptiveOptions _options;
    private readonly FecCalmController _calm;
    private TimeSpan _nextAdaptAt;
    private bool _awaitingSizingSample;

    public AdaptiveFecController(OuterFecSender sender, FecAdaptiveOptions? options = null)
    {
        _sender = sender ?? throw new ArgumentNullException(nameof(sender));
        _options = options ?? FecAdaptiveOptions.Default;
        _options.Validate();
        int wide = Math.Max(WideGeneration, _options.MaxGeneration);
        if (sender.MaxSourcesCapacity < wide)
            throw new ArgumentException("sender capacity must cover a widened generation; use CreateSender", nameof(sender));
        if (sender.MaxRepairCapacity < _options.EffectiveMaxRedundancy)
            throw new ArgumentException("sender repair capacity is below MaxRedundancy; use CreateSender", nameof(sender));
        _calm = new FecCalmController(_options.EffectiveTarget);
        _sender.WideGeneration = WideGeneration;
        _sender.BusyPerFlush = BusyAt;
    }

    public OuterFecSender Sender => _sender;
    public FecAdaptiveOptions Options => _options;
    public FecCalmController Calm => _calm;
    public FecDeclaration? CurrentDeclaration { get; private set; }
    public FecDeclaration? PeerDeclaration { get; private set; }
    public TimeSpan LastAdaptAt { get; private set; }
    public TimeSpan NextAdaptAt => _nextAdaptAt;
    public bool HasAdapted { get; private set; }
    public TimeSpan Wait => FecCalmController.Wait(_options.EffectiveFlushInterval);

    /// <summary>
    /// Builds a sender with the capacities continuous adaptation needs: enough
    /// sources for a widened (128+) generation and enough repairs for the
    /// configured cap. Fixed-FEC callers keep using the OuterFecSender constructor.
    /// </summary>
    public static OuterFecSender CreateSender(
        FecAdaptiveOptions options,
        int maxInnerFrameBytes,
        OuterFecHarqOptions? harq = null,
        ReadOnlyMemory<byte> fields = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        int wide = Math.Max(WideGeneration, options.MaxGeneration);
        var sender = new OuterFecSender(
            options.MaxGeneration,
            options.EffectiveMinRedundancy,
            maxInnerFrameBytes,
            harq,
            fields,
            wide,
            options.EffectiveMaxRedundancy);
        sender.WideGeneration = WideGeneration;
        sender.BusyPerFlush = BusyAt;
        return sender;
    }

    /// <summary>Wilson-bounded, tail-sized repairs for one sample (no state change).</summary>
    public int RepairsForSample(FecLossSample sample, int peerSourceK)
    {
        int minR = _options.EffectiveMinRedundancy;
        int maxR = _options.EffectiveMaxRedundancy;
        int k = peerSourceK > 0 ? Math.Clamp(peerSourceK, 1, FecResidualMath.MaxSources) : _options.MaxGeneration;
        double p = sample.Symbols > 0 ? FecResidualMath.WilsonUpper(sample.Loss, sample.Symbols) : Math.Clamp(sample.Loss, 0, 1);
        return FecResidualMath.RepairsFor(p, k, _options.EffectiveTarget, minR, maxR);
    }

    /// <summary>
    /// True when an ask is due at <paramref name="now"/>: the interval elapsed, or
    /// the first ask is still waiting for enough symbols to size from and this
    /// sample has reached them. Callers that gate an ask themselves (for example
    /// to fold it into their own tick loop) use this instead of the interval alone.
    /// </summary>
    public bool IsDue(TimeSpan now, FecLossSample sample) =>
        !HasAdapted || now >= _nextAdaptAt ||
        (_awaitingSizingSample && sample.Symbols >= _options.FirstSampleSymbols);

    /// <summary>
    /// Re-evaluates the ask when it is due. Returns true if this call asked (and
    /// installed a new FieldFEC declaration on the sender).
    /// </summary>
    public bool Tick(TimeSpan now, FecLossSample sample, ulong got, ulong of, ulong rebuilt, int peerSourceK, bool force = false)
    {
        if (!force && !IsDue(now, sample)) return false;
        Ask(now, sample, got, of, rebuilt, peerSourceK);
        return true;
    }

    /// <summary>
    /// Computes and installs this end's FieldFEC ask now. The ask tells the peer
    /// what to send toward us: Rest (thin stream, no repairs, plain), Keep (no
    /// counter sample yet), Wide (clean path may widen) or normal redundancy
    /// sized from the Wilson upper bound at the residual target.
    /// </summary>
    public FecDeclaration Ask(TimeSpan now, FecLossSample sample, ulong got, ulong of, ulong rebuilt, int peerSourceK)
    {
        int minR = _options.EffectiveMinRedundancy;
        int maxR = _options.EffectiveMaxRedundancy;
        double loss = Math.Clamp(sample.Loss, 0, 1);
        int symbols = Math.Max(0, sample.Symbols);
        FecCalmLevel level = _calm.Look(now, got, of, rebuilt, Wait);
        // An explicit minimum redundancy above zero is the opt-out from calm.
        if (_options.MinRedundancy > 0) level = FecCalmLevel.None;
        int k = peerSourceK > 0 ? Math.Clamp(peerSourceK, 1, FecResidualMath.MaxSources) : _options.MaxGeneration;
        FecDeclarationFlags flags = _options.Harq ? FecDeclarationFlags.Harq : FecDeclarationFlags.None;
        FecDeclaration declaration;
        if (level == FecCalmLevel.Rest)
        {
            declaration = new FecDeclaration(minR, 0, flags | FecDeclarationFlags.Rest, DeclarationVersion);
        }
        else if (symbols == 0 || symbols < _options.FirstSampleSymbols)
        {
            flags |= FecDeclarationFlags.Keep;
            if (level == FecCalmLevel.Wide) flags |= FecDeclarationFlags.Wide;
            declaration = new FecDeclaration(minR, 0, flags, DeclarationVersion);
        }
        else
        {
            double p = FecResidualMath.WilsonUpper(loss, symbols);
            int repairs = FecResidualMath.RepairsFor(p, k, _options.EffectiveTarget, minR, maxR);
            if (level == FecCalmLevel.Wide) flags |= FecDeclarationFlags.Wide;
            declaration = new FecDeclaration(repairs, FecResidualMath.LossToPpm(loss), flags, DeclarationVersion);
        }
        CurrentDeclaration = declaration;
        _sender.SetDeclaration(declaration);
        LastAdaptAt = now;
        HasAdapted = true;
        _awaitingSizingSample = level != FecCalmLevel.Rest && _options.FirstSampleSymbols > 0 && symbols < _options.FirstSampleSymbols;
        _nextAdaptAt = now + _options.EffectiveAdaptInterval;
        return declaration;
    }

    /// <summary>
    /// True when the calm state had earned something and a packet has gone
    /// missing since its last look (a wrong guess ended): the caller should
    /// <see cref="Ask"/> now rather than at the next interval. Also advances the
    /// calm judgement, as upstream's stirred/look does.
    /// </summary>
    public bool IsStirred(TimeSpan now, ulong got, ulong of, ulong rebuilt)
    {
        if (_calm.Level == FecCalmLevel.None && !_calm.Judging) return false;
        FecCalmLevel was = _calm.Level;
        FecCalmLevel current = _calm.Look(now, got, of, rebuilt, Wait);
        return was != FecCalmLevel.None && current == FecCalmLevel.None;
    }

    /// <summary>
    /// Applies the peer's FieldFEC declaration to this sender's egress. Keep never
    /// lowers what is already sent; Rest/Wide are installed from its flags (Rest
    /// implies Wide); its loss field is the peer's measurement of this egress
    /// direction (drives the HARQ spare rule). Returns whether egress changed.
    /// </summary>
    public bool ApplyPeerDeclaration(FecDeclaration declaration)
    {
        PeerDeclaration = declaration;
        return _sender.ApplyPeerDeclaration(declaration, _options.EffectiveMaxRedundancy);
    }
}
