namespace TsubasaSharp.Transport;

/// <summary>
/// Latest upstream reorder buffer for inner DATA sequence numbers: in-order delivery,
/// a bounded ring for out-of-order datagrams, a hold timer that gives up on gaps, and an
/// optional late window in which a skipped sequence may still be delivered once.
/// Not thread-safe; the session serializes every call.
/// </summary>
internal sealed class ReorderQueue
{
    private struct Slot
    {
        public byte[]? Payload;
        public TimeSpan At;
        public bool Full;
    }

    private readonly int _mask;
    private readonly TimeSpan _hold;
    private readonly Slot[] _ring;
    private readonly Dictionary<uint, TimeSpan> _skipped = new();
    private readonly List<uint> _skipOrder = new();
    private TimeSpan _late;
    private uint _head;
    private int _held;
    private int _span;
    private TimeSpan _since;

    public long Skipped { get; private set; }
    public long LateDelivered { get; private set; }
    public int Pending => _held;

    public ReorderQueue(int depth, TimeSpan hold, TimeSpan lateWindow)
    {
        int capacity = 8;
        while (capacity < depth) capacity <<= 1;
        _ring = new Slot[capacity];
        _mask = capacity - 1;
        _hold = hold < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : hold;
        _late = lateWindow;
    }

    public TimeSpan Deadline => _held == 0 ? TimeSpan.Zero : _since + _hold;

    public void Push(uint seq, byte[] payload, TimeSpan now, Action<byte[]> emit)
    {
        uint distance = unchecked(seq - _head);
        if (distance == 0)
        {
            emit(payload);
            _head = unchecked(_head + 1);
            if (_span > 0) _span--;
            Retire(emit);
            return;
        }
        if (unchecked((int)distance) < 0)
        {
            if (_skipped.Remove(seq, out TimeSpan at) && now - at <= _late)
            {
                LateDelivered++;
                emit(payload);
            }
            return;
        }
        if (distance >= (uint)_ring.Length)
        {
            SkipTo(unchecked(seq - (uint)_ring.Length + 1), now, emit);
            Push(seq, payload, now, emit);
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

    public void Release(TimeSpan now, Action<byte[]> emit)
    {
        while (_held > 0 && now - _since >= _hold)
        {
            uint first = _head;
            while (!_ring[(int)(first & (uint)_mask)].Full) first = unchecked(first + 1);
            SkipTo(first, now, emit);
        }
    }

    private void SkipTo(uint to, TimeSpan now, Action<byte[]> emit)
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
            emit(slot.Payload!);
            _ring[index] = default;
            _held--;
            gap = unchecked(seq + 1);
        }
        NoteSkipped(gap, to, now);
        _span -= (int)walk;
        _head = to;
        Retire(emit);
    }

    private void Retire(Action<byte[]> emit)
    {
        while (_span > 0)
        {
            int index = (int)(_head & (uint)_mask);
            if (!_ring[index].Full) break;
            byte[] payload = _ring[index].Payload!;
            _ring[index] = default;
            emit(payload);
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
        _since = found ? earliest : default;
    }

    private void NoteSkipped(uint from, uint to, TimeSpan now)
    {
        if (from == to) return;
        Skipped += unchecked(to - from);
        if (_late <= TimeSpan.Zero) return;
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
            if (_skipped.TryGetValue(seq, out TimeSpan at) && _skipOrder.Count - drop <= (int)limit && now - at <= _late) break;
            _skipped.Remove(seq);
            drop++;
        }
        if (drop > 0) _skipOrder.RemoveRange(0, drop);
    }
}
