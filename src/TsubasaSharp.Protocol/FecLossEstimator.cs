namespace TsubasaSharp.Protocol;

/// <summary>A rolling loss estimate and how many source symbols it rests on.</summary>
public readonly record struct FecLossSample(double Loss, int Symbols)
{
    public static FecLossSample None => new(0, 0);
}

/// <summary>
/// Rolling inbound-loss estimate learned from finalized outer-FEC generations.
/// A generation whose repair was seen is scored against its k sources; a
/// generation whose repair never arrived is charged at the recent generation
/// size so a burst that took the repair with the sources is not invisible. The
/// peer's generation size is learned from repairs (EWMA, alpha 1/64), and
/// SourceK is the source-weighted mean (mean(k^2)/mean(k)) so flush remnants do
/// not pull the size, and with it the redundancy, far below what the peer sends.
/// The counters halve after 4096 expired symbols so the estimate tracks recent
/// conditions. Finalization is the caller's responsibility (finished, rebuilt
/// after the late grace, or retired) so this class holds no clock.
/// </summary>
public sealed class FecLossEstimator
{
    private const double MeanAlpha = 1.0 / 64.0;
    private const int DecaySymbols = 4096;
    private const int MaxSourceCount = 1024;

    private double _meanK;
    private double _meanK2;
    private long _lossExpired;
    private long _lossReceived;

    public double AverageK => _meanK;
    public double SourceK => _meanK > 0 ? _meanK2 / _meanK : 0;
    public int Symbols => (int)Math.Min(int.MaxValue, _lossExpired);

    /// <summary>Folds one observed repair's k into the running generation-size means.</summary>
    public void ObserveRepair(int k)
    {
        if (k < 1 || k > MaxSourceCount) return;
        double kf = k;
        if (_meanK == 0)
        {
            _meanK = kf;
            _meanK2 = kf * kf;
        }
        else
        {
            _meanK += (kf - _meanK) * MeanAlpha;
            _meanK2 += (kf * kf - _meanK2) * MeanAlpha;
        }
    }

    /// <summary>Scores a generation whose dimensions were learned from a repair.</summary>
    public void FinalizeKnown(int arrivedSources, int k)
    {
        if (k < 1 || k > MaxSourceCount) return;
        _lossExpired += k;
        _lossReceived += Math.Clamp(arrivedSources, 0, k);
        Decay();
    }

    /// <summary>
    /// Scores a generation whose repair never arrived. Until a repair has taught
    /// the generation size nothing is charged (the category is not dropped from
    /// the protocol: it is charged once a size is known, at max(recent k, arrived)).
    /// </summary>
    public void FinalizeUnknown(int arrivedSources)
    {
        int k = (int)(_meanK + 0.5);
        if (k <= 0) return;
        _lossExpired += Math.Max(k, Math.Max(0, arrivedSources));
        _lossReceived += Math.Max(0, arrivedSources);
        Decay();
    }

    public FecLossSample Sample()
    {
        if (_lossExpired == 0) return FecLossSample.None;
        double loss = 1.0 - (double)_lossReceived / _lossExpired;
        return new FecLossSample(Math.Clamp(loss, 0, 1), (int)Math.Min(int.MaxValue, _lossExpired));
    }

    public void Reset()
    {
        _meanK = 0;
        _meanK2 = 0;
        _lossExpired = 0;
        _lossReceived = 0;
    }

    private void Decay()
    {
        if (_lossExpired > DecaySymbols)
        {
            _lossExpired /= 2;
            _lossReceived /= 2;
        }
    }
}
