namespace TsubasaSharp.Protocol;

/// <summary>How an oversized or in-window datagram is reshaped before it is sealed.</summary>
public enum SizePolicy
{
    /// <summary>Pad up out of the window when there is room below MaxWire; otherwise split.</summary>
    Auto = 0,
    /// <summary>Always pad above the window; fails when the window reaches MaxWire.</summary>
    PadUp = 1,
    /// <summary>Always split into FRAG chunks (used for in-window or oversized frames).</summary>
    Split = 2,
}

/// <summary>An inclusive forbidden window in on-wire UDP payload bytes. Zero or Lo &gt; Hi means no window.</summary>
public readonly record struct SizeWindow(int Lo, int Hi)
{
    public bool IsActive => Hi >= Lo && Hi > 0;

    public bool Contains(int wireBytes) => IsActive && wireBytes >= Lo && wireBytes <= Hi;

    public override string ToString() => IsActive ? $"[{Lo},{Hi}]" : "none";
}

/// <summary>One datagram planned by <see cref="SizingParams.Plan"/>.</summary>
/// <param name="Off">First application byte carried by this chunk.</param>
/// <param name="Len">Number of application bytes carried.</param>
/// <param name="Frag">True when this must be FRAG-framed instead of a standalone DATA frame.</param>
/// <param name="PadTo">Final inner plaintext length (header + application data + zero padding).</param>
public readonly record struct SizingChunk(int Off, int Len, bool Frag, int PadTo);

/// <summary>
/// Packet-size planning parameters, matching the upstream Go sizing.Params semantics.
/// All sizes are wire (UDP payload) bytes unless a property says it is plaintext.
/// </summary>
public readonly record struct SizingParams(
    int Overhead,
    int DataHeader,
    int FragHeader,
    int MaxWire,
    SizeWindow Window,
    SizePolicy Policy = SizePolicy.Auto)
{
    public int Wire(int plaintextBytes) => Overhead + plaintextBytes;

    /// <summary>Throws when no legal datagram size exists. Mirrors upstream sizing.Params.Validate.</summary>
    public void Validate()
    {
        if (MaxWire > PacketSizing.MaxUdpPayload)
            throw new ArgumentException($"MaxWire {MaxWire} exceeds max IPv4 UDP payload {PacketSizing.MaxUdpPayload}");
        if (MaxWire <= Overhead + FragHeader)
            throw new ArgumentException($"MaxWire {MaxWire} too small for overhead {Overhead} + frag header {FragHeader}");
        if (Window.IsActive && Window.Lo <= Overhead + FragHeader && Window.Hi >= MaxWire)
            throw new ArgumentException($"window {Window} swallows every legal size up to MaxWire {MaxWire}");
    }

    /// <summary>Returns the chunks needed for <paramref name="appBytes"/> application bytes.</summary>
    public IReadOnlyList<SizingChunk> Plan(int appBytes)
    {
        if (appBytes < 0) throw new ArgumentOutOfRangeException(nameof(appBytes), appBytes, "negative application length");
        int plain = DataHeader + appBytes;
        int wire = Wire(plain);
        if (wire <= MaxWire && !Window.Contains(wire))
            return [new SizingChunk(0, appBytes, false, plain)];

        int padTargetWire = Window.Hi + 1;
        bool canPadUp = Window.IsActive && padTargetWire <= MaxWire;
        if (Window.Contains(wire) && wire <= MaxWire)
        {
            switch (Policy)
            {
                case SizePolicy.Split:
                    return Split(appBytes);
                case SizePolicy.PadUp when !canPadUp:
                    throw new InvalidOperationException($"pad-up impossible, window {Window} reaches MaxWire {MaxWire}");
                case SizePolicy.PadUp:
                case SizePolicy.Auto when canPadUp:
                {
                    int padPlain = Math.Max(padTargetWire - Overhead, plain);
                    return [new SizingChunk(0, appBytes, false, padPlain)];
                }
                default:
                    // Auto and the window reaches MaxWire: split below the window.
                    return Split(appBytes);
            }
        }

        // A single DATA frame is simply too large for the path: split.
        return Split(appBytes);
    }

    private IReadOnlyList<SizingChunk> Split(int appBytes)
    {
        int target;
        if (Window.IsActive && Window.Hi < MaxWire) target = MaxWire;
        else if (Window.IsActive) target = Window.Lo - 1;
        else target = MaxWire;

        int perChunk = target - Overhead - FragHeader;
        if (perChunk <= 0)
            throw new InvalidOperationException($"no legal chunk size (target={target} overhead={Overhead} fraghdr={FragHeader})");

        var chunks = new List<SizingChunk>();
        for (int off = 0; off < appBytes; off += perChunk)
        {
            int n = Math.Min(perChunk, appBytes - off);
            int plain = FragHeader + n;
            chunks.Add(new SizingChunk(off, n, true, FragPadTo(plain)));
        }
        if (chunks.Count == 0)
            chunks.Add(new SizingChunk(0, 0, true, FragPadTo(FragHeader)));
        return chunks;
    }

    private int FragPadTo(int plain)
    {
        if (Window.Contains(Wire(plain)) && Window.Hi + 1 <= MaxWire)
        {
            int up = (Window.Hi + 1) - Overhead;
            if (up > plain) return up;
        }
        return plain;
    }
}

/// <summary>Constants and canonical defaults for the sizing parameters.</summary>
public static class PacketSizing
{
    public const int MaxUdpPayload = 65507;
    public const int DefaultMaxWire = 1452;
    public const int DefaultOverhead = 28;

    /// <summary>Canonical qbreak window in wire bytes: IP total [340,560] minus 28.</summary>
    public static SizeWindow CanonicalWindow => new(312, 532);
}
