namespace TsubasaSharp.Protocol;

public enum ReplayVerdict
{
    Accepted = 0,
    Duplicate,
    TooOld,
}

/// <summary>
/// RFC 6479-style anti-replay filter with the upstream 8128-counter window: a ring of
/// 128 64-bit blocks. It is not thread-safe; Session guards each window with its lock.
/// </summary>
public sealed class ReplayWindow
{
    public const int BlockBits = 64;
    public const int RingBlocks = 128;
    public const int WindowSize = (RingBlocks - 1) * BlockBits; // 8128 counters

    private readonly ulong[] _ring = new ulong[RingBlocks];
    private ulong _last;
    private bool _initialized;
    private ulong _accepted;

    public int Size => WindowSize;
    public ulong AcceptedCount => _accepted;
    public ulong Highest => _last;
    public bool Initialized => _initialized;

    /// <summary>Checks and marks a counter. An accepted counter is never accepted a second time.</summary>
    public ReplayVerdict Admit(ulong counter)
    {
        var verdict = EvaluateAndMark(counter);
        if (verdict == ReplayVerdict.Accepted) _accepted++;
        return verdict;
    }

    private ReplayVerdict EvaluateAndMark(ulong counter)
    {
        if (!_initialized)
        {
            _initialized = true;
            _last = counter;
            Mark(counter);
            return ReplayVerdict.Accepted;
        }

        if (counter > _last)
        {
            ulong curBlock = _last / BlockBits;
            ulong nextBlock = counter / BlockBits;
            ulong distance = nextBlock - curBlock;
            int toClear = (int)Math.Min((ulong)RingBlocks, distance);
            for (int i = 1; i <= toClear; i++)
                _ring[(int)((curBlock + (ulong)i) % RingBlocks)] = 0;
            _last = counter;
            Mark(counter);
            return ReplayVerdict.Accepted;
        }

        if (_last - counter >= WindowSize) return ReplayVerdict.TooOld;
        int block = (int)((counter / BlockBits) % RingBlocks);
        ulong bit = 1UL << (int)(counter % BlockBits);
        if ((_ring[block] & bit) != 0) return ReplayVerdict.Duplicate;
        _ring[block] |= bit;
        return ReplayVerdict.Accepted;
    }

    private void Mark(ulong counter) =>
        _ring[(int)((counter / BlockBits) % RingBlocks)] |= 1UL << (int)(counter % BlockBits);
}
