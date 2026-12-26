namespace TsubasaSharp.RelayPaths;

public enum ReplayVerdict
{
    Accepted,
    Duplicate,
    TooOld,
}

/// <summary>
/// The latest 8128-counter RFC 6479-style ring. It operates on packet numbers within one
/// counter phase and path; the caller must authenticate a packet before admitting its number.
/// </summary>
public sealed class ReplayWindow
{
    public const int BlockBits = 64;
    public const int RingBlocks = 128;
    public const int WindowSize = (RingBlocks - 1) * BlockBits;

    private readonly ulong[] _ring = new ulong[RingBlocks];

    public bool Initialized { get; private set; }
    public ulong Last { get; private set; }
    public ulong AdmittedCount { get; private set; }

    public ReplayVerdict Verdict(ulong number)
    {
        if (!Initialized)
        {
            Initialized = true;
            Last = number;
            Mark(number);
            return ReplayVerdict.Accepted;
        }

        if (number > Last)
        {
            // Clear every block after the old head through the new head, bounded by the ring.
            ulong cur = Last / BlockBits;
            ulong next = number / BlockBits;
            ulong b = cur + 1;
            int cleared = 0;
            while (b <= next && cleared < RingBlocks)
            {
                _ring[b % RingBlocks] = 0;
                b++;
                cleared++;
            }

            Last = number;
            Mark(number);
            return ReplayVerdict.Accepted;
        }

        if (Last - number >= WindowSize)
        {
            return ReplayVerdict.TooOld;
        }

        int block = (int)((number / BlockBits) % RingBlocks);
        ulong bit = 1UL << (int)(number % BlockBits);
        if ((_ring[block] & bit) != 0)
        {
            return ReplayVerdict.Duplicate;
        }

        _ring[block] |= bit;
        return ReplayVerdict.Accepted;
    }

    public ReplayVerdict Admit(ulong number)
    {
        ReplayVerdict verdict = Verdict(number);
        if (verdict == ReplayVerdict.Accepted) AdmittedCount++;
        return verdict;
    }

    private void Mark(ulong number)
    {
        _ring[(number / BlockBits) % RingBlocks] |= 1UL << (int)(number % BlockBits);
    }
}