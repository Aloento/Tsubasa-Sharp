namespace TsubasaSharp.Carrier;

/// <summary>
/// Deterministic auto-carrier selection state machine. The caller advances it with
/// application-delivery, RTT, loss, silence and probe observations; the machine
/// returns an action and never reads a clock or performs I/O itself.
/// </summary>
public sealed class AutoWire
{
    public const long TickNanoseconds = 2_000_000_000L;
    public const int TrialTicks = 4;
    public const int ConfirmTicks = 2;
    public const int HistoryTicks = 64;
    public const int ProbeTicks = 2;
    public const int FirstWaitTicks = 1 + TrialTicks;
    public const int MaxWaitTicks = 64 * FirstWaitTicks;

    private readonly AutoTick[] _past = new AutoTick[HistoryTicks];
    private readonly AutoTick[] _tried = new AutoTick[TrialTicks];

    private bool _fake;
    private AutoWirePhase _phase;
    private int _age;
    private int _pastCount;
    private int _triedCount;
    private bool _dead;
    private int _wait;
    private int _rest;
    private ulong _last;
    private bool _counted;

    public AutoWire()
        : this(fake: false)
    {
    }

    /// <summary>
    /// Creates a machine already sitting on the requested wire and with empty measurement
    /// history. The runtime coordinator uses this to restart measurement on fake-TCP after
    /// recovering from Blocked without carrying stale pre-outage history forward.
    /// </summary>
    internal AutoWire(bool fake)
    {
        _fake = fake;
        _wait = FirstWaitTicks;
    }

    /// <summary>Steps the state machine once and returns the action to carry out.</summary>
    public AutoWireAction Step(AutoWireInput input)
    {
        // The first tick on a wire has no previous tick to diff against and includes
        // the wire change, so it is not counted. This ordering is intentional.
        bool fresh = !_counted;
        AutoTick tick = new(unchecked(input.DeliveredBytes - _last), input.RttNanoseconds);
        if (input.ElapsedNanoseconds > 0)
        {
            double scaled = (double)tick.Bytes * (double)TickNanoseconds / (double)input.ElapsedNanoseconds;
            tick = tick with { Bytes = unchecked((ulong)scaled) };
        }

        _last = input.DeliveredBytes;
        _counted = true;
        if (_rest > 0)
            _rest--;
        if (_phase != AutoWirePhase.Trial && !fresh)
            AppendPast(tick);

        switch (_phase)
        {
            case AutoWirePhase.Steady:
                if (!input.Silent)
                {
                    if (_rest > 0
                        || (!_fake && !input.Lossy)
                        || !AutoWireMath.IsCarrying(_past.AsSpan(0, _pastCount)))
                    {
                        return AutoWireAction.None;
                    }
                }

                _dead = input.Silent;
                if (_fake)
                    return TryOtherWire();

                _phase = AutoWirePhase.Probing;
                _age = 0;
                return AutoWireAction.StartProbe;

            case AutoWirePhase.Probing:
                _age++;
                if (_dead && !input.Silent)
                {
                    _phase = AutoWirePhase.Steady;
                    return AutoWireAction.StopProbe;
                }
                if (input.ProbeUp)
                    return TryOtherWire();
                if (_age >= ProbeTicks)
                {
                    Nothing(trial: false);
                    return AutoWireAction.StopProbe;
                }
                return AutoWireAction.None;

            case AutoWirePhase.Trial:
                if (fresh)
                    return AutoWireAction.None;

                (AutoTick lo, AutoTick hi) = AutoWireMath.Span(_past.AsSpan(0, _pastCount));
                if (!AutoWireMath.IsBetter(tick, lo, hi))
                {
                    Nothing(trial: true);
                    return Move();
                }

                _tried[_triedCount++] = tick;
                if (_triedCount == TrialTicks)
                {
                    _phase = AutoWirePhase.Confirm;
                    _age = 0;
                    return Move();
                }
                return AutoWireAction.None;

            case AutoWirePhase.Confirm:
                if (fresh)
                    return AutoWireAction.None;

                (lo, hi) = AutoWireMath.Span(_tried.AsSpan(0, _triedCount));
                bool worse = AutoWireMath.IsWorse(tick, lo, hi);
                _age++;
                if (worse && _age < ConfirmTicks)
                    return AutoWireAction.None;

                _phase = AutoWirePhase.Steady;
                _rest = MaxWaitTicks;
                if (worse)
                {
                    Array.Copy(_tried, _past, _triedCount);
                    _pastCount = _triedCount;
                    _triedCount = 0;
                    return Move();
                }

                _triedCount = 0;
                return AutoWireAction.None;
        }

        return AutoWireAction.None;
    }

    /// <summary>
    /// Reports that the wire move requested by the last Step could not be made.
    /// The session stayed on its previous wire; the machine rolls the move back.
    /// </summary>
    public void SwitchFailed()
    {
        _fake = !_fake;
        _counted = false;
        if (_phase == AutoWirePhase.Trial)
        {
            Nothing(trial: false);
            return;
        }

        _phase = AutoWirePhase.Steady;
        _pastCount = 0;
        _triedCount = 0;
    }

    /// <summary>Copies the complete internal state for diagnostics and tests.</summary>
    public AutoWireSnapshot CaptureSnapshot()
    {
        AutoTick[] past = new AutoTick[_pastCount];
        AutoTick[] tried = new AutoTick[_triedCount];
        Array.Copy(_past, past, _pastCount);
        Array.Copy(_tried, tried, _triedCount);
        return new AutoWireSnapshot(
            _fake, _phase, _age, _dead, _wait, _rest, _last, _counted, past, tried);
    }

    private void AppendPast(AutoTick tick)
    {
        if (_pastCount == HistoryTicks)
        {
            Array.Copy(_past, 1, _past, 0, HistoryTicks - 1);
            _pastCount--;
        }
        _past[_pastCount++] = tick;
    }

    private AutoWireAction TryOtherWire()
    {
        _phase = AutoWirePhase.Trial;
        _triedCount = 0;
        if (_dead)
        {
            _phase = AutoWirePhase.Steady;
            _pastCount = 0;
            _rest = FirstWaitTicks;
            _wait = 2 * FirstWaitTicks;
        }
        return Move();
    }

    private AutoWireAction Move()
    {
        _fake = !_fake;
        _counted = false;
        return _fake ? AutoWireAction.ToFakeTcp : AutoWireAction.ToUdp;
    }

    private void Nothing(bool trial)
    {
        _phase = AutoWirePhase.Steady;
        _triedCount = 0;
        if (_dead)
            return;

        if (trial)
        {
            _rest = MaxWaitTicks;
            return;
        }

        _rest = _wait;
        _wait = Math.Min(2 * _wait, MaxWaitTicks);
    }
}
