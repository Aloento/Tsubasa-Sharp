using System.Threading.Channels;

namespace TsubasaSharp.Protocol;

/// <summary>Which question a calibration run is working on.</summary>
public enum SizeCalibrationPhase
{
    Idle = 0,
    Coarse,
    Confirm,
    LowerEdge,
    UpperEdge,
    MtuCeiling,
    MtuFloor,
    MtuSearch,
}

/// <summary>
/// Tuning for <see cref="SizeCalibrator"/>. Zero or negative values select the
/// upstream defaults; out-of-range values are clamped. Sizes are wire (UDP payload)
/// bytes. <see cref="Watched"/>, when set, says somebody watches for sizes that do
/// not arrive and calls <see cref="SizeCalibrator.Look"/>; without it runs are made
/// unasked every <see cref="Interval"/> give or take 20 percent.
/// </summary>
public sealed record SizeCalibrationSettings
{
    public static IReadOnlyList<int> DefaultSizes { get; } =
        new int[] { 64, 128, 256, 320, 384, 448, 512, 576, 704, 896, 1152, 1400 };

    /// <summary>Coarse sweep sizes; each run perturbs each by up to a quarter of the gap to its neighbour.</summary>
    public IReadOnlyList<int>? Sizes { get; init; }
    /// <summary>Probes per size in one request; one arrival means the size passes.</summary>
    public int Repeat { get; init; } = 3;
    /// <summary>How long one PROBEREQ waits for its probes before the counts are taken.</summary>
    public TimeSpan RoundTimeout { get; init; } = TimeSpan.FromMilliseconds(600);
    /// <summary>Gap between full re-calibrations when nobody watches for vanishing lengths.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromMinutes(5);
    /// <summary>Smallest wire size the coarse sweep and the bisection probe.</summary>
    public int MinWire { get; init; } = 48;
    /// <summary>Largest wire size the path may carry; the MTU ceiling.</summary>
    public int MaxWire { get; init; } = PacketSizing.DefaultMaxWire;
    /// <summary>Also probe for the largest non-fragmenting wire size (path MTU discovery).</summary>
    public bool DiscoverMtu { get; init; }
    /// <summary>True when the caller reports vanishing lengths and will call Look.</summary>
    public Func<bool>? Watched { get; init; }
    /// <summary>Deterministic size jitter, probe order and interval jitter; null uses a fresh Random.</summary>
    public Random? Random { get; init; }

    internal static SizeCalibrationSettings Normalize(SizeCalibrationSettings? raw)
    {
        SizeCalibrationSettings s = raw ?? new SizeCalibrationSettings();
        IReadOnlyList<int> source = s.Sizes is { Count: > 0 } ? s.Sizes : DefaultSizes;
        int repeat = s.Repeat <= 0 ? 3 : Math.Min(s.Repeat, byte.MaxValue);
        TimeSpan roundTimeout = s.RoundTimeout <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(600) : s.RoundTimeout;
        TimeSpan interval = s.Interval <= TimeSpan.Zero ? TimeSpan.FromMinutes(5) : s.Interval;
        long maxIntervalTicks = TimeSpan.FromDays(3650).Ticks;
        if (interval.Ticks > maxIntervalTicks) interval = TimeSpan.FromTicks(maxIntervalTicks);
        if (roundTimeout > interval) roundTimeout = interval;
        int minWire = s.MinWire <= 0 ? 48 : Math.Min(s.MinWire, ushort.MaxValue);
        int maxWire = s.MaxWire <= 0 ? PacketSizing.DefaultMaxWire : Math.Min(s.MaxWire, ushort.MaxValue);
        if (maxWire < minWire) maxWire = minWire;

        var clean = new List<int>(source.Count);
        foreach (int rawSize in source)
        {
            if (rawSize <= 0) continue;
            clean.Add(rawSize < minWire ? minWire : rawSize > maxWire ? maxWire : rawSize);
        }
        if (clean.Count == 0) clean.Add(minWire);
        clean.Sort();
        var dedup = new List<int>(clean.Count);
        foreach (int size in clean)
            if (dedup.Count == 0 || dedup[^1] != size) dedup.Add(size);

        return s with
        {
            Sizes = dedup,
            Repeat = repeat,
            RoundTimeout = roundTimeout,
            Interval = interval,
            MinWire = minWire,
            MaxWire = maxWire,
        };
    }
}

/// <summary>A completed calibration: the wire drop window (possibly inactive) and usable MTU.</summary>
public readonly record struct SizeCalibrationResult(SizeWindow Window, int MaxWire, bool Found);

/// <summary>
/// Drives the PROBEREQ/PROBE drop-window calibration: a coarse sweep, confirmation of
/// every coarse failure beside a known-passing canary, then a byte-accurate binary
/// search of both window edges and, when enabled, of the usable path MTU. Every
/// question is a PROBEREQ sent through <c>sendRequest</c>; arriving PROBE frames are
/// fed to <see cref="OnProbe"/>. When <see cref="Tick"/> is driven directly the object
/// is fully deterministic and needs no timers; <see cref="RunAsync"/> drives the same
/// state machine with periodic and retry scheduling.
/// </summary>
public sealed class SizeCalibrator
{
    private const int AskAttempts = 8;
    private const int AskRounds = 24;
    private const int MaxAsk = 16;
    private const double DropDoubt = 1e-6;
    private const int CoarseJitter = 16;
    private const double IntervalSpread = 0.2;
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DefaultClockOrigin = TimeSpan.Zero;
    private static readonly long ClockStart = System.Diagnostics.Stopwatch.GetTimestamp();

    private enum Question { None, CoarseRound, DroppedAsk }

    private enum DropPurpose { None, ConfirmCoarse, LowerEdge, UpperEdge, MtuCeiling, MtuFloor, MtuSearch }

    private readonly object _gate = new();
    private readonly SizeCalibrationSettings _s;
    private readonly Action<uint, SizeProbeSpec[]> _send;
    private readonly Action<SizeCalibrationResult>? _onResult;
    private readonly Func<TimeSpan> _clock;
    private readonly Random _rng;
    private readonly Channel<byte> _wake = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.DropWrite,
    });

    // Scheduling.
    private bool _initialized;
    private bool _lookQueued;
    private bool _running;
    private TimeSpan _readyAt = TimeSpan.MinValue;
    private TimeSpan? _againAt;
    private TimeSpan _retry = RetryAfter;
    private TimeSpan _rest = RetryAfter;
    private int _runActive;

    // Published state.
    private SizeCalibrationPhase _phase = SizeCalibrationPhase.Idle;
    private SizeWindow _window;
    private int _maxWire;
    private bool _found;
    private long _completedRuns;
    private Exception? _lastSendFailure;

    // Current question.
    private uint _gen;
    private bool _waiting;
    private TimeSpan _deadline;
    private Question _question;
    private Dictionary<int, int>? _counts;
    private Dictionary<int, int>? _requested;

    // Run state.
    private int _canary;
    private int[] _coarseSizes = Array.Empty<int>();
    private bool[] _passed = Array.Empty<bool>();
    private bool _anyPass;
    private int _coarseAttempts;
    private int _confirmIndex;
    private int _hiIdx;
    private int _loPass;
    private int _hiDrop;
    private int _upLoDrop;
    private int _upHiPass;
    private int _winLo;
    private int _winHi;
    private int _mtuCeiling;
    private int _mtuLo;
    private int _mtuHi;
    private int _dropSize;
    private int _dropCount;
    private int _dropLost;
    private int _dropCanarySent;
    private int _dropCanaryGot;
    private int _dropEmpty;
    private int _dropRounds;
    private DropPurpose _dropPurpose;

    // Work produced while holding _gate and dispatched after releasing it.
    private List<(uint Generation, SizeProbeSpec[] Specs)>? _outSends;
    private List<SizeCalibrationResult>? _outResults;

    /// <summary>
    /// Builds a calibrator. <paramref name="sendRequest"/> must emit one PROBEREQ with the
    /// given generation and specs; exceptions it throws are remembered and the round is
    /// still waited out. <paramref name="onResult"/> receives every completed run; state
    /// is only published when a run answers every question. <paramref name="clock"/> is
    /// the time source for <see cref="RunAsync"/> (monotonic by default).
    /// </summary>
    public SizeCalibrator(
        SizeCalibrationSettings? settings,
        Action<uint, SizeProbeSpec[]> sendRequest,
        Action<SizeCalibrationResult>? onResult = null,
        Func<TimeSpan>? clock = null)
    {
        ArgumentNullException.ThrowIfNull(sendRequest);
        _s = SizeCalibrationSettings.Normalize(settings);
        _send = sendRequest;
        _onResult = onResult;
        _clock = clock ?? DefaultClock;
        _rng = _s.Random ?? new Random();
        _maxWire = _s.MaxWire;
    }

    /// <summary>The normalized settings in effect.</summary>
    public SizeCalibrationSettings Settings => _s;

    /// <summary>The window from the last completed run (possibly inactive).</summary>
    public SizeWindow Window { get { lock (_gate) return _window; } }

    /// <summary>The largest usable wire size from the last completed run.</summary>
    public int MaxWire { get { lock (_gate) return _maxWire; } }

    /// <summary>True when the last run found a window or a path MTU below the configured ceiling.</summary>
    public bool Found { get { lock (_gate) return _found; } }

    /// <summary>Number of completed (fully answered) runs.</summary>
    public long CompletedRuns { get { lock (_gate) return _completedRuns; } }

    /// <summary>Which question the current run is on; Idle between runs.</summary>
    public SizeCalibrationPhase Phase { get { lock (_gate) return _phase; } }

    /// <summary>The generation of the question currently waiting for probes (0 when none).</summary>
    public uint CurrentGeneration { get { lock (_gate) return _waiting ? _gen : 0; } }

    /// <summary>The last exception thrown by the send callback, if any.</summary>
    public Exception? LastSendFailure { get { lock (_gate) return _lastSendFailure; } }

    /// <summary>When Tick next has work to do; null means Tick waits only for Look.</summary>
    public TimeSpan? NextDue { get { lock (_gate) return ComputeNextDue(); } }

    /// <summary>
    /// Has a run made as soon as one may be again: datagrams of some size do not arrive.
    /// Calls coalesce; a Look said while a run is in progress is answered by that run.
    /// A PROBE of generation 0 is a Look from the peer.
    /// </summary>
    public void Look()
    {
        lock (_gate) _lookQueued = true;
        _wake.Writer.TryWrite(0);
    }

    /// <summary>Records an arriving PROBE: generation 0 is a Look; others count for the pending question.</summary>
    public void OnProbe(uint generation, int size)
    {
        if (generation == 0) { Look(); return; }
        if (size <= 0 || size > ushort.MaxValue) return;
        lock (_gate)
        {
            if (!_waiting || generation != _gen || _counts is null || _requested is null) return;
            if (!_requested.TryGetValue(size, out int requested)) return;
            int got = _counts.GetValueOrDefault(size);
            if (got < requested) _counts[size] = got + 1;
        }
    }

    /// <summary>Records an arriving PROBE frame.</summary>
    public void OnProbe(SizeProbeFrame probe) => OnProbe(probe.Generation, probe.Size);

    /// <summary>
    /// Advances the state machine to <paramref name="now"/>: completes a question whose
    /// round timeout is due, starts the next question, and starts a run when Look or the
    /// schedule makes one due. Produces no work before a due time; clock is supplied by
    /// the caller so the whole calibration can be driven by a fake clock.
    /// </summary>
    public void Tick(TimeSpan now)
    {
        List<(uint Generation, SizeProbeSpec[] Specs)>? sends = null;
        List<SizeCalibrationResult>? results = null;
        lock (_gate)
        {
            if (!_initialized)
            {
                _initialized = true;
                if (!Watched()) _lookQueued = true;
            }

            for (int guard = 0; guard < 4096; guard++)
            {
                if (_waiting)
                {
                    if (now < _deadline) break;
                    CompleteRequest(now);
                    continue;
                }
                if (!_running)
                {
                    if (_againAt is { } again && now >= again)
                    {
                        StartRun(now);
                        continue;
                    }
                    if (_lookQueued && now >= _readyAt)
                    {
                        _lookQueued = false;
                        StartRun(now);
                        continue;
                    }
                }
                break;
            }

            sends = _outSends;
            _outSends = null;
            results = _outResults;
            _outResults = null;
        }

        if (sends is not null)
        {
            foreach ((uint generation, SizeProbeSpec[] specs) in sends)
            {
                try { _send(generation, specs); }
                catch (Exception ex) { lock (_gate) _lastSendFailure = ex; }
            }
        }
        if (results is not null)
        {
            foreach (SizeCalibrationResult result in results) _onResult?.Invoke(result);
        }
    }

    /// <summary>
    /// Runs the schedule until cancelled: awaits the next due time or Look, then calls
    /// Tick with the clock value. Cancellation stops the loop cleanly. Only one call may
    /// run at a time.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _runActive, 1) != 0)
            throw new InvalidOperationException("the calibrator is already running");
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                Tick(_clock());
                cancellationToken.ThrowIfCancellationRequested();
                TimeSpan? due = NextDue;
                if (due is null)
                {
                    await _wake.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }
                TimeSpan now = _clock();
                TimeSpan remaining = due.Value > now ? due.Value - now : TimeSpan.Zero;
                if (remaining <= TimeSpan.Zero) continue;

                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                Task delay = Task.Delay(remaining, linked.Token);
                Task wake = WaitForWakeAsync(linked.Token);
                await Task.WhenAny(delay, wake).ConfigureAwait(false);
                linked.Cancel();
                await IgnoreCancellationAsync(delay).ConfigureAwait(false);
                await IgnoreCancellationAsync(wake).ConfigureAwait(false);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _runActive, 0);
        }
    }

    private async Task WaitForWakeAsync(CancellationToken cancellationToken)
    {
        await _wake.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false);
        while (_wake.Reader.TryRead(out _)) { }
    }

    private static async Task IgnoreCancellationAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }

    private static TimeSpan DefaultClock() =>
        System.Diagnostics.Stopwatch.GetElapsedTime(ClockStart);

    private bool Watched() => _s.Watched is { } watched && watched();

    private TimeSpan? ComputeNextDue()
    {
        if (_waiting) return _deadline;
        TimeSpan? due = _againAt;
        if (_lookQueued && (due is null || _readyAt < due.Value)) due = _readyAt;
        return due;
    }

    private static TimeSpan AddClamped(TimeSpan a, TimeSpan b)
    {
        if (b > TimeSpan.Zero && a > TimeSpan.MaxValue - b) return TimeSpan.MaxValue;
        if (b < TimeSpan.Zero && a < TimeSpan.MinValue - b) return TimeSpan.MinValue;
        return a + b;
    }

    private TimeSpan NextInterval()
    {
        double spread = 1 - IntervalSpread + 2 * IntervalSpread * _rng.NextDouble();
        double ticks = _s.Interval.Ticks * spread;
        if (ticks < 1) ticks = 1;
        if (ticks > TimeSpan.MaxValue.Ticks) ticks = TimeSpan.MaxValue.Ticks;
        return TimeSpan.FromTicks((long)ticks);
    }

    // ---- scheduling ----

    private void StartRun(TimeSpan now)
    {
        _running = true;
        _lookQueued = false;
        _againAt = null;
        _phase = SizeCalibrationPhase.Coarse;
        _canary = 0;
        _coarseSizes = Coarse();
        _passed = new bool[_coarseSizes.Length];
        _anyPass = false;
        _coarseAttempts = 0;
        _confirmIndex = 0;
        _hiIdx = -1;
        _winLo = 0;
        _winHi = 0;
        SendCoarseRound(now);
    }

    private void CompleteRun(SizeWindow window, int maxWire, TimeSpan now)
    {
        _found = window.IsActive || maxWire < _s.MaxWire;
        _window = window;
        _maxWire = maxWire;
        _completedRuns++;
        _running = false;
        _waiting = false;
        _question = Question.None;
        _counts = null;
        _requested = null;
        _phase = SizeCalibrationPhase.Idle;
        _lookQueued = false;
        _retry = RetryAfter;
        if (_found) _rest = RetryAfter;
        _readyAt = AddClamped(now, _rest);
        if (!_found)
            _rest = _rest < _s.Interval - _rest ? _rest + _rest : _s.Interval;
        _againAt = _found || !Watched() ? AddClamped(now, NextInterval()) : null;
        (_outResults ??= new List<SizeCalibrationResult>()).Add(new SizeCalibrationResult(window, maxWire, _found));
    }

    private void FailRun(TimeSpan now)
    {
        _running = false;
        _waiting = false;
        _question = Question.None;
        _counts = null;
        _requested = null;
        _phase = SizeCalibrationPhase.Idle;
        _lookQueued = false;
        TimeSpan interval = NextInterval();
        TimeSpan delay = _retry < interval ? _retry : interval;
        _againAt = AddClamped(now, delay);
        long cap = Math.Max(_s.Interval.Ticks, RetryAfter.Ticks);
        if (cap > long.MaxValue / 4) cap = long.MaxValue / 4;
        cap *= 2;
        _retry = _retry.Ticks >= cap / 2 ? TimeSpan.FromTicks(cap) : TimeSpan.FromTicks(_retry.Ticks * 2);
    }

    // ---- one run ----

    private int[] Coarse()
    {
        int[] baseSizes = new int[_s.Sizes!.Count];
        for (int i = 0; i < baseSizes.Length; i++) baseSizes[i] = _s.Sizes[i];
        var outSizes = new int[baseSizes.Length];
        for (int i = 0; i < baseSizes.Length; i++)
        {
            int size = baseSizes[i];
            int gap = CoarseJitter * 4;
            if (i > 0) gap = Math.Min(gap, size - baseSizes[i - 1]);
            if (i + 1 < baseSizes.Length) gap = Math.Min(gap, baseSizes[i + 1] - size);
            int jitter = gap / 4;
            if (jitter > 0) size += _rng.Next(2 * jitter + 1) - jitter;
            outSizes[i] = Math.Clamp(size, _s.MinWire, _s.MaxWire);
        }
        Array.Sort(outSizes);
        int unique = 0;
        for (int i = 0; i < outSizes.Length; i++)
            if (unique == 0 || outSizes[unique - 1] != outSizes[i]) outSizes[unique++] = outSizes[i];
        return unique == outSizes.Length ? outSizes : outSizes[..unique];
    }

    private void SendCoarseRound(TimeSpan now)
    {
        var specs = new SizeProbeSpec[_coarseSizes.Length];
        for (int i = 0; i < specs.Length; i++)
            specs[i] = new SizeProbeSpec((ushort)_coarseSizes[i], (byte)_s.Repeat);
        StartRequest(specs, Question.CoarseRound, now);
    }

    private void StartRequest(SizeProbeSpec[] specs, Question question, TimeSpan now)
    {
        for (int i = specs.Length - 1; i > 0; i--)
        {
            int j = _rng.Next(i + 1);
            (specs[i], specs[j]) = (specs[j], specs[i]);
        }
        unchecked
        {
            _gen++;
            if (_gen == 0) _gen = 1; // generation 0 is reserved for a Look notice
        }
        _counts = new Dictionary<int, int>(specs.Length);
        _requested = new Dictionary<int, int>(specs.Length);
        foreach (SizeProbeSpec spec in specs)
            _requested[spec.Size] = _requested.GetValueOrDefault(spec.Size) + spec.Count;
        _waiting = true;
        _question = question;
        _deadline = AddClamped(now, _s.RoundTimeout);
        (_outSends ??= new List<(uint, SizeProbeSpec[])>()).Add((_gen, specs));
    }

    private void CompleteRequest(TimeSpan now)
    {
        Dictionary<int, int> counts = _counts ?? new Dictionary<int, int>();
        Question question = _question;
        _waiting = false;
        _question = Question.None;
        _counts = null;
        _requested = null;
        switch (question)
        {
            case Question.CoarseRound: ProcessCoarse(counts, now); break;
            case Question.DroppedAsk: ProcessDroppedAsk(counts, now); break;
        }
    }

    private void ProcessCoarse(Dictionary<int, int> counts, TimeSpan now)
    {
        for (int i = 0; i < _coarseSizes.Length; i++)
        {
            if (counts.GetValueOrDefault(_coarseSizes[i]) > 0)
            {
                _passed[i] = true;
                _anyPass = true;
            }
        }
        if (!_anyPass)
        {
            _coarseAttempts++;
            if (_coarseAttempts < AskAttempts) SendCoarseRound(now);
            else FailRun(now);
            return;
        }
        _canary = 0;
        for (int i = 0; i < _coarseSizes.Length; i++)
        {
            if (_passed[i]) { _canary = _coarseSizes[i]; break; }
        }
        _confirmIndex = 0;
        _phase = SizeCalibrationPhase.Confirm;
        AdvanceConfirm(now);
    }

    private void AdvanceConfirm(TimeSpan now)
    {
        while (_confirmIndex < _coarseSizes.Length && _passed[_confirmIndex]) _confirmIndex++;
        if (_confirmIndex >= _coarseSizes.Length)
        {
            BeginDetect(now);
            return;
        }
        BeginDropped(_coarseSizes[_confirmIndex], DropPurpose.ConfirmCoarse, now);
    }

    private void BeginDetect(TimeSpan now)
    {
        int n = _coarseSizes.Length;
        int loIdx = -1;
        for (int i = 0; i + 1 < n; i++)
        {
            if (_passed[i] && !_passed[i + 1]) { loIdx = i; break; }
        }
        if (loIdx < 0)
        {
            _winLo = 0;
            _winHi = 0;
            AfterWindow(now);
            return;
        }
        int hiIdx = -1;
        for (int j = loIdx + 1; j + 1 < n; j++)
        {
            if (!_passed[j] && _passed[j + 1]) { hiIdx = j; break; }
        }
        _hiIdx = hiIdx;
        _loPass = Math.Max(_coarseSizes[loIdx], _s.MinWire);
        _hiDrop = _coarseSizes[loIdx + 1];
        _phase = SizeCalibrationPhase.LowerEdge;
        if (_hiDrop - _loPass > 1)
            BeginDropped(_loPass + (_hiDrop - _loPass) / 2, DropPurpose.LowerEdge, now);
        else
        {
            _winLo = _hiDrop;
            BeginUpper(now);
        }
    }

    private void BeginUpper(TimeSpan now)
    {
        if (_hiIdx >= 0)
        {
            _upLoDrop = _coarseSizes[_hiIdx];
            _upHiPass = _coarseSizes[_hiIdx + 1];
            _phase = SizeCalibrationPhase.UpperEdge;
            if (_upHiPass - _upLoDrop > 1)
                BeginDropped(_upLoDrop + (_upHiPass - _upLoDrop) / 2, DropPurpose.UpperEdge, now);
            else
            {
                _winHi = _upLoDrop;
                AfterWindow(now);
            }
        }
        else
        {
            _winHi = _s.MaxWire;
            AfterWindow(now);
        }
    }

    private void AfterWindow(TimeSpan now)
    {
        if (_winHi < _winLo) _winHi = _winLo;
        if (_s.DiscoverMtu)
        {
            _mtuCeiling = _s.MaxWire;
            _phase = SizeCalibrationPhase.MtuCeiling;
            BeginDropped(_s.MaxWire, DropPurpose.MtuCeiling, now);
            return;
        }
        CompleteRun(new SizeWindow(_winLo, _winHi), _s.MaxWire, now);
    }

    private void BeginDropped(int size, DropPurpose purpose, TimeSpan now)
    {
        _dropSize = size;
        _dropCount = _s.Repeat;
        _dropLost = 0;
        _dropCanarySent = 0;
        _dropCanaryGot = 0;
        _dropEmpty = 0;
        _dropRounds = 0;
        _dropPurpose = purpose;
        _phase = purpose switch
        {
            DropPurpose.ConfirmCoarse => SizeCalibrationPhase.Confirm,
            DropPurpose.LowerEdge => SizeCalibrationPhase.LowerEdge,
            DropPurpose.UpperEdge => SizeCalibrationPhase.UpperEdge,
            DropPurpose.MtuCeiling => SizeCalibrationPhase.MtuCeiling,
            DropPurpose.MtuFloor => SizeCalibrationPhase.MtuFloor,
            DropPurpose.MtuSearch => SizeCalibrationPhase.MtuSearch,
            _ => _phase,
        };
        SendDroppedAsk(now);
    }

    private void SendDroppedAsk(TimeSpan now)
    {
        _dropRounds++;
        var specs = new SizeProbeSpec[(_canary != 0 && _dropSize != _canary) ? 2 : 1];
        specs[0] = new SizeProbeSpec((ushort)_dropSize, (byte)_dropCount);
        if (specs.Length == 2) specs[1] = new SizeProbeSpec((ushort)_canary, (byte)_dropCount);
        StartRequest(specs, Question.DroppedAsk, now);
    }

    private void ProcessDroppedAsk(Dictionary<int, int> counts, TimeSpan now)
    {
        if (counts.GetValueOrDefault(_dropSize) > 0)
        {
            FinishDropped(false, true, now);
            return;
        }
        bool canaryCame = _canary != 0 && _dropSize != _canary && counts.GetValueOrDefault(_canary) > 0;
        if (canaryCame)
        {
            _dropEmpty = 0;
            _dropLost += _dropCount;
            _dropCanarySent += _dropCount;
            _dropCanaryGot += Math.Min(counts.GetValueOrDefault(_canary), _dropCount);
            double loss = (double)(_dropCanarySent - _dropCanaryGot + 1) / (_dropCanarySent + 2);
            double needDouble = Math.Ceiling(Math.Log(DropDoubt) / Math.Log(loss));
            int need = needDouble >= int.MaxValue ? int.MaxValue : (int)needDouble;
            if (_dropLost >= need)
            {
                FinishDropped(true, true, now);
                return;
            }
            _dropCount = Math.Min(Math.Max(need - _dropLost, _s.Repeat), MaxAsk);
        }
        else
        {
            _dropEmpty++;
        }
        if (_dropEmpty >= AskAttempts || _dropRounds >= AskRounds)
        {
            FinishDropped(false, false, now);
            return;
        }
        SendDroppedAsk(now);
    }

    private void FinishDropped(bool dropped, bool ok, TimeSpan now)
    {
        if (!ok)
        {
            FailRun(now);
            return;
        }
        switch (_dropPurpose)
        {
            case DropPurpose.ConfirmCoarse:
                _passed[_confirmIndex] = !dropped;
                _confirmIndex++;
                _phase = SizeCalibrationPhase.Confirm;
                AdvanceConfirm(now);
                break;

            case DropPurpose.LowerEdge:
                if (dropped) _hiDrop = _dropSize; else _loPass = _dropSize;
                if (_hiDrop - _loPass > 1)
                    BeginDropped(_loPass + (_hiDrop - _loPass) / 2, DropPurpose.LowerEdge, now);
                else
                {
                    _winLo = _hiDrop;
                    BeginUpper(now);
                }
                break;

            case DropPurpose.UpperEdge:
                if (dropped) _upLoDrop = _dropSize; else _upHiPass = _dropSize;
                if (_upHiPass - _upLoDrop > 1)
                    BeginDropped(_upLoDrop + (_upHiPass - _upLoDrop) / 2, DropPurpose.UpperEdge, now);
                else
                {
                    _winHi = _upLoDrop;
                    AfterWindow(now);
                }
                break;

            case DropPurpose.MtuCeiling:
                if (!dropped)
                {
                    CompleteRun(new SizeWindow(_winLo, _winHi), _mtuCeiling, now);
                    break;
                }
                {
                    int floor = _s.MinWire;
                    if (_winHi >= _winLo && _winHi > 0 && _winHi + 1 > floor) floor = _winHi + 1;
                    if (floor >= _mtuCeiling)
                    {
                        CompleteRun(new SizeWindow(_winLo, _winHi), _mtuCeiling, now);
                        break;
                    }
                    BeginDropped(floor, DropPurpose.MtuFloor, now);
                }
                break;

            case DropPurpose.MtuFloor:
                if (dropped)
                {
                    CompleteRun(new SizeWindow(_winLo, _winHi), _mtuCeiling, now);
                    break;
                }
                _mtuLo = _dropSize;
                _mtuHi = _mtuCeiling;
                BeginMtuSearch(now);
                break;

            case DropPurpose.MtuSearch:
                if (dropped) _mtuHi = _dropSize; else _mtuLo = _dropSize;
                if (_mtuHi - _mtuLo > 1)
                    BeginDropped(_mtuLo + (_mtuHi - _mtuLo) / 2, DropPurpose.MtuSearch, now);
                else
                    CompleteRun(new SizeWindow(_winLo, _winHi), _mtuLo, now);
                break;
        }
    }

    private void BeginMtuSearch(TimeSpan now)
    {
        if (_mtuHi - _mtuLo > 1)
        {
            _phase = SizeCalibrationPhase.MtuSearch;
            BeginDropped(_mtuLo + (_mtuHi - _mtuLo) / 2, DropPurpose.MtuSearch, now);
        }
        else
        {
            CompleteRun(new SizeWindow(_winLo, _winHi), _mtuLo, now);
        }
    }
}
