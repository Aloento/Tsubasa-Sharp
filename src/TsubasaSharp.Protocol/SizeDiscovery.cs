namespace TsubasaSharp.Protocol;

/// <summary>One probed wire size and how many of its requested probes arrived.</summary>
public readonly record struct SizeProbeOutcome(int WireSize, int Requested, int Arrived);

/// <summary>
/// Deterministic, conservative coarse window tracker over probe outcomes. It is NOT
/// the full upstream calib.Calibrator: it has no timers, randomness, canary or
/// statistical retry logic. It validates/clamps probe sizes to the configured MTU
/// ceiling and uses the coarse pass/drop transitions to set or clear a safe window:
/// the lower bound is one byte above the last passing probe (never below the true
/// edge), and the upper bound is the last failed probe or MaxWire when failure runs
/// to the ceiling. All passing probes clear the window again (widening).
/// </summary>
public sealed class SizeDiscoveryTracker
{
    public const int DefaultMinWire = 48;
    public const int DefaultMaxWire = PacketSizing.DefaultMaxWire;
    public const int DefaultRepeat = 3;
    public const int MaxRepeat = byte.MaxValue;

    public static IReadOnlyList<int> DefaultProbeSizes { get; } =
        new int[] { 64, 128, 256, 320, 384, 448, 512, 576, 704, 896, 1152, 1400 };

    public int ConfiguredMaxWire { get; }
    public int MinWire { get; }
    public int Repeat { get; }
    public int MaxWire { get; private set; }
    public SizeWindow Window { get; private set; }

    public SizeDiscoveryTracker(int maxWire = DefaultMaxWire, int minWire = DefaultMinWire, int repeat = DefaultRepeat)
    {
        if (maxWire <= 0 || maxWire > PacketSizing.MaxUdpPayload)
            throw new ArgumentOutOfRangeException(nameof(maxWire), maxWire, "maxWire must be in 1..65507");
        if (minWire <= 0 || minWire > maxWire)
            throw new ArgumentOutOfRangeException(nameof(minWire), minWire, "minWire must be positive and no greater than maxWire");
        if (repeat <= 0 || repeat > MaxRepeat)
            throw new ArgumentOutOfRangeException(nameof(repeat), repeat, "repeat must be in 1..255");
        ConfiguredMaxWire = maxWire;
        MaxWire = maxWire;
        MinWire = minWire;
        Repeat = repeat;
    }

    /// <summary>Builds the PROBEREQ specs, clamping sizes to the current legal wire range and deduplicating.</summary>
    public SizeProbeSpec[] BuildRequest(IReadOnlyList<int>? sizes = null, int? repeat = null)
    {
        int count = repeat ?? Repeat;
        if (count <= 0 || count > MaxRepeat)
            throw new ArgumentOutOfRangeException(nameof(repeat), count, "repeat must be in 1..255");
        IReadOnlyList<int> source = sizes ?? DefaultProbeSizes;
        var clean = new SortedSet<int>();
        foreach (int raw in source)
        {
            if (raw <= 0) continue;
            clean.Add(Math.Clamp(raw, MinWire, MaxWire));
        }
        if (clean.Count == 0) clean.Add(MinWire);
        var specs = new SizeProbeSpec[clean.Count];
        int i = 0;
        foreach (int size in clean) specs[i++] = new SizeProbeSpec((ushort)size, (byte)count);
        return specs;
    }

    /// <summary>
    /// Applies one coarse probe round. Outcomes with no requested probes, or with an
    /// arrived count outside 0..requested, are rejected. Sizes outside the configured
    /// wire range are ignored. Returns true when Window or MaxWire changed.
    /// </summary>
    public bool ApplyOutcomes(IReadOnlyList<SizeProbeOutcome> outcomes)
    {
        var arrivals = new SortedDictionary<int, int>();
        foreach (var outcome in outcomes)
        {
            if (outcome.Requested <= 0 || outcome.Requested > MaxRepeat || outcome.Arrived < 0 || outcome.Arrived > outcome.Requested)
                throw new ArgumentOutOfRangeException(nameof(outcomes), "probe counts out of range");
            if (outcome.WireSize < MinWire || outcome.WireSize > ConfiguredMaxWire) continue;
            arrivals[outcome.WireSize] = arrivals.GetValueOrDefault(outcome.WireSize) + outcome.Arrived;
        }
        if (arrivals.Count == 0) return false;

        var sizes = arrivals.Keys.ToArray();
        var passed = arrivals.Values.Select(v => v > 0).ToArray();
        bool allPassed = passed.All(p => p);
        if (allPassed)
        {
            var oldWindow = Window;
            int oldMax = MaxWire;
            Window = default;
            // Only raise a previously lowered MTU after the configured ceiling itself passed.
            if (arrivals.ContainsKey(ConfiguredMaxWire)) MaxWire = ConfiguredMaxWire;
            return Window != oldWindow || MaxWire != oldMax;
        }

        int transition = -1;
        for (int i = 0; i + 1 < sizes.Length; i++)
        {
            if (passed[i] && !passed[i + 1]) { transition = i; break; }
        }
        if (transition < 0) return false; // no pass->drop edge: inconclusive for this conservative tracker

        int firstFail = transition + 1;
        int lastFail = firstFail;
        while (lastFail + 1 < sizes.Length && !passed[lastFail + 1]) lastFail++;
        int lo = sizes[transition] + 1;
        int hi = lastFail + 1 < sizes.Length ? sizes[lastFail] : ConfiguredMaxWire;
        if (hi < lo) hi = lo;
        var newWindow = new SizeWindow(lo, hi);

        var previousWindow = Window;
        int previousMax = MaxWire;
        Window = newWindow;
        if (arrivals.TryGetValue(ConfiguredMaxWire, out int ceilingArrived))
        {
            if (ceilingArrived > 0) MaxWire = ConfiguredMaxWire;
            else
            {
                // Lower PMTU only when a passing probe exists above the discovered window;
                // never invent a lower floor or raise above the configured ceiling.
                int highestPass = -1;
                for (int i = 0; i < sizes.Length; i++)
                    if (passed[i] && sizes[i] > newWindow.Hi) highestPass = sizes[i];
                if (highestPass > 0) MaxWire = Math.Max(MinWire, Math.Min(ConfiguredMaxWire, highestPass));
            }
        }
        return Window != previousWindow || MaxWire != previousMax;
    }
}
