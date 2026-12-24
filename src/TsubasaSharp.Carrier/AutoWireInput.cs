namespace TsubasaSharp.Carrier;

/// <summary>Application bytes and measured round trip for one wire tick.</summary>
public readonly record struct AutoTick(ulong Bytes, long RttNanoseconds);

/// <summary>Counts supplied by the caller for one state-machine step.</summary>
public readonly record struct AutoWireInput(
    ulong DeliveredBytes,
    long ElapsedNanoseconds,
    long RttNanoseconds,
    bool Lossy,
    bool Silent,
    bool ProbeUp)
{
    /// <summary>Creates a nominal 2-second tick input with no latency scaling.</summary>
    public static AutoWireInput Tick(
        ulong deliveredBytes,
        long rttNanoseconds = 0,
        bool lossy = false,
        bool silent = false,
        bool probeUp = false) =>
        new(deliveredBytes, 0, rttNanoseconds, lossy, silent, probeUp);
}
