namespace TsubasaSharp.Protocol;

/// <summary>
/// Receive-side reorder buffer for the inner datagram sequence carried by
/// DATA/FRAG frames (not the wire/session frame counter). The state machine
/// mirrors the upstream Go <c>internal/reorder</c> buffer: in-order data is
/// emitted immediately, out-of-order data is held up to the ring depth, and
/// a hold timer skips gaps that do not fill in time. Skipped sequences remain
/// eligible for late delivery for the configured late window.
///
/// Timestamps are explicit <see cref="TimeSpan"/> values; a caller can feed
/// Environment.TickCount64-based monotonic time for deterministic tests. This
/// type is not thread-safe; the owner must serialize calls (the CLI receiver
/// protects its instance with its own lock).</summary>
public sealed class ReorderBuffer
{
    public const int MinimumCapacity = 8;
    public const int MaximumCapacity = 1 << 20;

    private struct Slot
    {
        public byte[]? Payload;
        public TimeSpan At;
        public bool Full;
    }

    private readonly struct Sink
    {
        private readonly List<byte[]>? _list;
        private readonly Action<byte[]>? _action;

        public Sink(List<byte[]> list)
        {
            ArgumentNullException.ThrowIfNull(list);
            _list = list;
            _action = null;
        }

        public Sink(Action<byte[]> action)
        {
            ArgumentNullException.ThrowIfNull(action);
            _list = null;
            _action = action;
        }

        public void Emit(byte[] payload)
        {
            if (_list != null) _list.Add(payload);
            else _action!(payload);
        }
    }

    private readonly uint _start;
    private readonly int _mask;
    private readonly TimeSpan _hold;
    private readonly Slot[] _ring;
    private readonly Dictionary<uint, TimeSpan> _skipped = new();
    private readonly List<uint> _skipOrder = new();
    private uint _head;
    private int _held;
    private int _span;
    private TimeSpan _since;
    private TimeSpan _late;

    /// <summary>Creates a buffer starting at <paramref name="start"/>.</summary>
    /// <remarks>Like upstream, a depth below 8 becomes 8 and the ring is rounded
    /// up to a power of two; a hold below one millisecond becomes one millisecond.
    /// Depth above <see cref="MaximumCapacity"/> is rejected to bound allocation.
    /// The initial late window is zero (no late delivery) until
    /// <see cref="AcceptLate"/> is called.</remarks>
    public ReorderBuffer(uint start, int depth, TimeSpan hold)
    {
        int capacity = MinimumCapacity;
        while (capacity < depth)
        {
            if (capacity >= MaximumCapacity)
                throw new ArgumentOutOfRangeException(nameof(depth), depth, $"Reorder depth must not exceed {MaximumCapacity}.");
            capacity <<= 1;
        }

        _start = start;
        _head = start;
        _ring = new Slot[capacity];
        _mask = capacity - 1;
        _hold = hold < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : hold;
        _late = TimeSpan.Zero;
    }

    /// <summary>Number of ring slots (power of two, at least 8).</summary>
    public int Capacity => _ring.Length;

    /// <summary>Number of received datagrams still held (upstream Pending).</summary>
    public int Pending => _held;

    /// <summary>Earliest time at which <see cref="Release"/> must run, or zero when nothing is pending.</summary>
    public TimeSpan Deadline => _held == 0 ? TimeSpan.Zero : _since + _hold;

    /// <summary>Offers one inner datagram; emits zero or more payloads in order.</summary>
    public void Push(uint seq, byte[] payload, TimeSpan now, Action<byte[]> emit)
    {
        ArgumentNullException.ThrowIfNull(payload);
        PushCore(seq, payload, now, new Sink(emit));
    }

    /// <summary>Offers one inner datagram, appending emitted payloads to <paramref name="output"/>.</summary>
    public void Push(uint seq, byte[] payload, TimeSpan now, List<byte[]> output)
    {
        ArgumentNullException.ThrowIfNull(payload);
        PushCore(seq, payload, now, new Sink(output));
    }

    /// <summary>Skips gaps whose hold deadline has elapsed; emits held data in order.</summary>
    public void Release(TimeSpan now, Action<byte[]> emit)
        => ReleaseCore(now, new Sink(emit));

    /// <summary>Skips overdue gaps, appending emitted payloads to <paramref name="output"/>.</summary>
    public void Release(TimeSpan now, List<byte[]> output)
        => ReleaseCore(now, new Sink(output));

    /// <summary>Sets how long skipped sequences remain acceptable; zero or less clears the remembered set.</summary>
    public void AcceptLate(TimeSpan window)
    {
        _late = window;
        if (window > TimeSpan.Zero) return;
        _skipped.Clear();
        _skipOrder.Clear();
    }

    /// <summary>Clears all pending data and skipped-history, retaining the same start, depth, hold and late window.</summary>
    public void Reset()
    {
        _head = _start;
        _held = 0;
        _span = 0;
        _since = default;
        Array.Clear(_ring, 0, _ring.Length);
        _skipped.Clear();
        _skipOrder.Clear();
    }

    private void PushCore(uint seq, byte[] payload, TimeSpan now, Sink sink)
    {
        uint distance = unchecked(seq - _head);
        if (distance == 0)
        {
            sink.Emit(payload);
            _head = unchecked(_head + 1);
            if (_span > 0) _span--;
            Retire(sink);
            return;
        }

        if (unchecked((int)distance) < 0)
        {
            // Behind the head: only a previously skipped sequence can still be
            // delivered, and only once, within the late window.
            if (_skipped.Remove(seq, out TimeSpan at) && now - at <= _late)
                sink.Emit(payload);
            return;
        }

        if (distance >= (uint)_ring.Length)
        {
            SkipTo(unchecked(seq - (uint)_ring.Length + 1), now, sink);
            PushCore(seq, payload, now, sink);
            return;
        }

        int index = (int)(seq & (uint)_mask);
        if (_ring[index].Full) return;
        _ring[index].Payload = payload;
        _ring[index].At = now;
        _ring[index].Full = true;
        if (_held == 0) _since = now;
        _held++;
        if ((int)distance + 1 > _span) _span = (int)distance + 1;
    }

    private void ReleaseCore(TimeSpan now, Sink sink)
    {
        while (_held > 0 && now - _since >= _hold)
        {
            uint first = _head;
            while (!_ring[(int)(first & (uint)_mask)].Full) first = unchecked(first + 1);
            SkipTo(first, now, sink);
        }
    }

    private void SkipTo(uint to, TimeSpan now, Sink sink)
    {
        uint gap = _head;
        uint walk = Math.Min(unchecked(to - _head), (uint)_span);
        for (uint i = 0; i < walk; i++)
        {
            uint seq = unchecked(_head + i);
            int index = (int)(seq & (uint)_mask);
            Slot slot = _ring[index];
            if (!slot.Full) continue;
            NoteSkipped(gap, seq, now);
            sink.Emit(slot.Payload!);
            _ring[index] = default;
            _held--;
            gap = unchecked(seq + 1);
        }

        NoteSkipped(gap, to, now);
        _span -= (int)walk;
        _head = to;
        Retire(sink);
    }

    private void Retire(Sink sink)
    {
        while (_span > 0)
        {
            int index = (int)(_head & (uint)_mask);
            if (!_ring[index].Full) break;
            byte[] payload = _ring[index].Payload!;
            _ring[index] = default;
            sink.Emit(payload);
            _held--;
            _head = unchecked(_head + 1);
            _span--;
        }

        if (_held == 0)
        {
            _span = 0;
            _since = default;
            return;
        }

        bool found = false;
        TimeSpan earliest = default;
        for (int i = 0; i < _span; i++)
        {
            uint seq = unchecked(_head + (uint)i);
            ref readonly Slot slot = ref _ring[(int)(seq & (uint)_mask)];
            if (!slot.Full) continue;
            if (!found || slot.At < earliest)
            {
                earliest = slot.At;
                found = true;
            }
        }

        System.Diagnostics.Debug.Assert(found);
        _since = found ? earliest : default;
    }

    private void NoteSkipped(uint from, uint to, TimeSpan now)
    {
        if (_late <= TimeSpan.Zero || from == to) return;
        uint limit = (uint)(4 * _ring.Length);
        if (unchecked(to - from) > limit) from = unchecked(to - limit);
        for (uint seq = from; seq != to; seq = unchecked(seq + 1))
        {
            _skipped[seq] = now;
            _skipOrder.Add(seq);
        }

        int drop = 0;
        while (drop < _skipOrder.Count)
        {
            uint seq = _skipOrder[drop];
            if (_skipped.TryGetValue(seq, out TimeSpan at)
                && _skipOrder.Count - drop <= (int)limit
                && now - at <= _late)
                break;
            _skipped.Remove(seq);
            drop++;
        }
        if (drop > 0) _skipOrder.RemoveRange(0, drop);
    }
}
