namespace TsubasaSharp.Carrier;

internal static class AutoWireMath
{
    internal static (AutoTick Lo, AutoTick Hi) Span(ReadOnlySpan<AutoTick> ticks)
    {
        if (ticks.IsEmpty)
            throw new InvalidOperationException("An auto-wire history span requires at least one tick.");

        ulong loBytes = ticks[0].Bytes;
        ulong hiBytes = ticks[0].Bytes;
        long loRtt = 0;
        long hiRtt = 0;
        foreach (AutoTick tick in ticks)
        {
            loBytes = Math.Min(loBytes, tick.Bytes);
            hiBytes = Math.Max(hiBytes, tick.Bytes);
            if (tick.RttNanoseconds > 0)
            {
                if (loRtt == 0 || tick.RttNanoseconds < loRtt)
                    loRtt = tick.RttNanoseconds;
                hiRtt = Math.Max(hiRtt, tick.RttNanoseconds);
            }
        }

        return (new AutoTick(loBytes, loRtt), new AutoTick(hiBytes, hiRtt));
    }

    internal static bool IsBetter(in AutoTick tick, in AutoTick lo, in AutoTick hi)
    {
        if (tick.Bytes > unchecked(hi.Bytes + unchecked(hi.Bytes - lo.Bytes)))
            return true;

        return tick.Bytes >= lo.Bytes
            && tick.RttNanoseconds > 0
            && lo.RttNanoseconds > 0
            && unchecked(tick.RttNanoseconds + unchecked(hi.RttNanoseconds - lo.RttNanoseconds)) < lo.RttNanoseconds;
    }

    internal static bool IsWorse(in AutoTick tick, in AutoTick lo, in AutoTick hi) =>
        tick.Bytes < lo.Bytes
        || (tick.Bytes <= hi.Bytes
            && tick.RttNanoseconds > 0
            && hi.RttNanoseconds > 0
            && tick.RttNanoseconds > hi.RttNanoseconds);

    internal static bool IsCarrying(ReadOnlySpan<AutoTick> ticks)
    {
        if (ticks.Length < AutoWire.TrialTicks)
            return false;

        for (int i = ticks.Length - AutoWire.TrialTicks; i < ticks.Length; i++)
        {
            if (ticks[i].Bytes == 0)
                return false;
        }
        return true;
    }
}
