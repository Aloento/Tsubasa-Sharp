namespace TsubasaSharp.RelayPaths;

/// <summary>A full 64-bit relay packet counter split into its path, phase, and 56-bit number.</summary>
public readonly record struct RelayCounter
{
    public const int PathShift = 56;
    public const ulong NumberMask = (1UL << 56) - 1;
    public const ulong PhaseBit = 1UL << 63;
    public const ulong NumberSpace = 1UL << 56;
    public const int ShortNumberBits = 24;

    public RelayCounter(int phase, int path, ulong number)
    {
        if (phase is not (0 or 1)) throw new ArgumentOutOfRangeException(nameof(phase));
        if ((uint)path >= RelayWireConstants.MaxPaths) throw new ArgumentOutOfRangeException(nameof(path));
        if (number > NumberMask) throw new ArgumentOutOfRangeException(nameof(number));
        Phase = phase;
        Path = path;
        Number = number;
    }

    public int Phase { get; }
    public int Path { get; }
    public ulong Number { get; }

    public ulong Raw => ((ulong)Phase << 63) | ((ulong)Path << PathShift) | Number;

    public static bool TryFromRaw(ulong raw, out RelayCounter counter)
    {
        int path = (int)((raw >> PathShift) & 0x7f);
        if (path >= RelayWireConstants.MaxPaths)
        {
            counter = default;
            return false;
        }

        counter = new RelayCounter((int)(raw >> 63), path, raw & NumberMask);
        return true;
    }

    public static RelayCounter FromRaw(ulong raw)
    {
        if (!TryFromRaw(raw, out RelayCounter counter))
        {
            throw new ArgumentOutOfRangeException(nameof(raw), "The counter names a path outside 0..15.");
        }

        return counter;
    }
}