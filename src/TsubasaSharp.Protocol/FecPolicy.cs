namespace TsubasaSharp.Protocol;

/// <summary>
/// Tail-loss sizing for outer FEC. Redundancy used to cover the expected number
/// of losses; the failures that matter are the binomial tail beyond it. Given a
/// loss probability p, a k-source generation and r repairs, ResidualLoss is the
/// fraction of source symbols an MDS decoder would fail to recover. RepairsFor
/// finds the fewest repairs whose residual stays at or below the target. These
/// are the same quantities upstream uses: a one-sided Wilson upper bound (z=1.645)
/// on the measured loss, sized for the peer's actual generation size.
/// </summary>
public static class FecResidualMath
{
    public const double WilsonZ = 1.645;
    public const double DefaultTarget = 1e-3;
    public const int MaxSources = 1024;
    private const int MaxFactorial = 4096;
    private static readonly double[] LogFactorials = BuildLogFactorials();

    private static double[] BuildLogFactorials()
    {
        var table = new double[MaxFactorial + 1];
        for (int i = 2; i <= MaxFactorial; i++) table[i] = table[i - 1] + Math.Log(i);
        return table;
    }

    /// <summary>One-sided Wilson score upper bound for a binomial proportion.</summary>
    public static double WilsonUpper(double p, int symbols, double z = WilsonZ)
    {
        if (symbols <= 0) return p;
        if (p < 0) p = 0;
        else if (p > 1) p = 1;
        double n = symbols;
        double z2 = z * z;
        double centre = p + z2 / (2 * n);
        double margin = z * Math.Sqrt(p * (1 - p) / n + z2 / (4 * n * n));
        double upper = (centre + margin) / (1 + z2 / n);
        // Even a clean sample has an upper bound: a thin sample cannot rule loss out.
        return upper > 1 ? 1 : upper;
    }

    /// <summary>
    /// Fraction of sources lost when every symbol of a k+r generation is erased
    /// independently with probability p and the code decodes from any k symbols.
    /// </summary>
    public static double ResidualLoss(double p, int k, int r)
    {
        if (k <= 0 || p <= 0) return 0;
        if (r < 0) r = 0;
        if (p >= 1) return 1;
        int n = k + r;
        if (n > MaxFactorial) return 1; // outside the supported generation range
        double logP = Math.Log(p);
        double logQ = Math.Log(1 - p);
        double logN = LogFactorials[n];
        double sum = 0;
        for (int j = r + 1; j <= n; j++)
        {
            double logCombination = logN - LogFactorials[j] - LogFactorials[n - j];
            double probability = Math.Exp(logCombination + j * logP + (n - j) * logQ);
            sum += probability * j;
        }
        return Math.Clamp(sum / n, 0, 1);
    }

    /// <summary>Fewest repairs per generation keeping ResidualLoss at or below target.</summary>
    public static int RepairsFor(double p, int k, double target, int minRepairs, int maxRepairs)
    {
        if (maxRepairs < 0) maxRepairs = 0;
        if (minRepairs > maxRepairs) minRepairs = maxRepairs;
        if (minRepairs < 0) minRepairs = 0;
        if (k <= 0 || !(p > 0)) return minRepairs;
        int lo = minRepairs, hi = maxRepairs;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (ResidualLoss(p, k, mid) <= target) hi = mid;
            else lo = mid + 1;
        }
        return lo;
    }

    /// <summary>Round a loss fraction up to the 16-bit declaration units (parts per million).</summary>
    public static int LossToPpm(double loss)
    {
        if (!(loss > 0)) return 0;
        if (loss >= 1) return 1_000_000;
        return (int)Math.Round(loss * 1_000_000.0, MidpointRounding.AwayFromZero);
    }

    public static ushort LossPpmToQ16(int lossPpm)
    {
        lossPpm = Math.Clamp(lossPpm, 0, 1_000_000);
        return (ushort)Math.Clamp((int)Math.Round(lossPpm * 65535.0 / 1_000_000.0, MidpointRounding.AwayFromZero), 0, 65535);
    }

    public static int LossQ16ToPpm(ushort lossQ16) =>
        (int)Math.Round(lossQ16 * 1_000_000.0 / 65535.0, MidpointRounding.AwayFromZero);
}

/// <summary>What a clean path has earned: nothing, wider generations, or rest.</summary>
public enum FecCalmLevel
{
    None = 0,
    Wide = 1,
    Rest = 2,
}

/// <summary>
/// Continuous clean-path controller (upstream relay's calm state machine). A
/// path that loses nothing long enough is asked to let generations widen, and a
/// thin stream is asked to rest: send no repairs at all and plain datagrams.
/// One packet missing ends a rest or wide guess at once; a missing packet that a
/// repair rebuilt inside the grace window costs the guess nothing. Each wrong
/// guess doubles the number of clean packets needed; eight times that many
/// undisturbed clean packets halve it again. This replaces the one-way
/// severe-loss latch: the ask is re-evaluated on every adaptation tick.
/// </summary>
public sealed class FecCalmController
{
    private readonly double _target;
    private readonly ulong _baseCount;
    private ulong _got, _of, _rebuilt, _clean, _wide, _bare;
    private FecCalmLevel _level;
    private bool _judging;
    private long _owed;
    private TimeSpan _due;

    public FecCalmController(double target = FecResidualMath.DefaultTarget)
    {
        if (!(target > 0) || !(target < 1) || double.IsNaN(target))
            throw new ArgumentOutOfRangeException(nameof(target));
        _target = target;
        _baseCount = (ulong)(3.0 / target) + 1;
        _wide = _bare = _baseCount;
    }

    public double Target => _target;
    public ulong BaseCount => _baseCount;
    public ulong WideThreshold => _wide;
    public ulong RestThreshold => _bare;
    public ulong Clean => _clean;
    public FecCalmLevel Level => _level;
    public bool Judging => _judging;
    public static TimeSpan Wait(TimeSpan flushInterval) => flushInterval * 2 + TimeSpan.FromMilliseconds(10);

    /// <summary>Feeds the session's (received, sent-to-date) packet counters and rebuilt count.</summary>
    public FecCalmLevel Look(TimeSpan now, ulong got, ulong of, ulong rebuilt, TimeSpan wait)
    {
        _wide = Math.Max(_wide, _baseCount);
        _bare = Math.Max(_bare, _baseCount);
        if (of < _of || got < _got || rebuilt < _rebuilt)
        {
            // Another session's counters: they begin again.
            _got = _of = _rebuilt = 0;
            _judging = false;
        }
        long gone = (long)(of - got) - (long)(_of - _got);
        long back = (long)(rebuilt - _rebuilt);
        ulong sent = of - _of;
        _got = got;
        _of = of;
        _rebuilt = rebuilt;
        if (gone > 0 && _level > FecCalmLevel.None && !_judging)
        {
            _bare = Math.Min(2 * _bare, 64 * _baseCount);
            _judging = true;
            _owed = 0;
            _due = now + wait;
        }
        if (_judging)
        {
            _owed += gone - back;
            if (_owed <= 0) _judging = false;
            else if (now >= _due)
            {
                _wide = Math.Min(2 * _wide, 64 * _baseCount);
                _bare = Math.Max(_bare, _wide);
                _judging = false;
            }
        }
        if (gone > 0)
        {
            _clean = 0;
            _level = FecCalmLevel.None;
            return _level;
        }
        _clean += sent;
        if (_clean >= _bare)
        {
            _level = FecCalmLevel.Rest;
            if (_bare > _baseCount && _clean >= 8 * _bare) _bare = Math.Max(_bare / 2, _wide);
        }
        else if (_clean >= _wide)
        {
            _level = FecCalmLevel.Wide;
        }
        if (_level > FecCalmLevel.None && _wide > _baseCount && _clean >= 8 * _wide) _wide /= 2;
        return _level;
    }

    public void Reset()
    {
        _got = _of = _rebuilt = _clean = 0;
        _wide = _bare = _baseCount;
        _level = FecCalmLevel.None;
        _judging = false;
        _owed = 0;
    }
}
