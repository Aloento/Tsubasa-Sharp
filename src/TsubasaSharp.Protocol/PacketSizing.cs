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
/// Packet-size planning parameters: how many outer bytes (crypto and transport headers)
/// sit before the inner frame, the inner DATA and FRAG header sizes, the largest UDP
/// payload the path carries, the inclusive forbidden window and the reshaping policy.
/// Every size is a wire (UDP payload) byte count unless it is named plaintext.
/// </summary>
public readonly record struct SizingParams(
    int Overhead,
    int DataHeader,
    int FragHeader,
    int MaxWire,
    SizeWindow Window,
    SizePolicy Policy = SizePolicy.Auto)
{
    public int Wire(int plaintextBytes) => checked(Overhead + plaintextBytes);

    /// <summary>Throws when no legal datagram size exists or a parameter is unusable.</summary>
    public void Validate()
    {
        if (Overhead < 0)
            throw new ArgumentException($"Overhead {Overhead} must not be negative");
        if (DataHeader < 1)
            throw new ArgumentException($"DataHeader {DataHeader} must be positive");
        if (FragHeader < 1)
            throw new ArgumentException($"FragHeader {FragHeader} must be positive");
        if (Policy is not (SizePolicy.Auto or SizePolicy.PadUp or SizePolicy.Split))
            throw new ArgumentException($"unknown size policy {Policy}");
        if (MaxWire > PacketSizing.MaxUdpPayload)
            throw new ArgumentException($"MaxWire {MaxWire} exceeds max IPv4 UDP payload {PacketSizing.MaxUdpPayload}");
        if (MaxWire <= Overhead + FragHeader)
            throw new ArgumentException($"MaxWire {MaxWire} too small for overhead {Overhead} + frag header {FragHeader}");
        if (Window.Lo < 0 || Window.Hi < 0)
            throw new ArgumentException($"window {Window} must not use negative bounds");
        if (Window.IsActive && Window.Lo <= Overhead + FragHeader && Window.Hi >= MaxWire)
            throw new ArgumentException($"window {Window} swallows every legal size up to MaxWire {MaxWire}");
    }

    /// <summary>Returns the chunks needed for <paramref name="appBytes"/> application bytes.</summary>
    public IReadOnlyList<SizingChunk> Plan(int appBytes)
    {
        if (appBytes < 0) throw new ArgumentOutOfRangeException(nameof(appBytes), appBytes, "negative application length");
        long plainLong = (long)DataHeader + appBytes;
        long wireLong = (long)Overhead + plainLong;
        if (wireLong <= MaxWire)
        {
            int plain = (int)plainLong;
            int wire = (int)wireLong;
            if (!Window.Contains(wire))
                return [new SizingChunk(0, appBytes, false, plain)];

            if (Window.IsActive && Window.Hi + 1L <= MaxWire)
            {
                if (Policy == SizePolicy.Split)
                    return Split(appBytes);
                int padPlain = (int)Math.Max((long)Window.Hi + 1 - Overhead, plainLong);
                return [new SizingChunk(0, appBytes, false, padPlain)];
            }

            // The window reaches MaxWire: nothing can be padded above it.
            if (Policy == SizePolicy.PadUp)
                throw new InvalidOperationException($"pad-up impossible, window {Window} reaches MaxWire {MaxWire}");
            return Split(appBytes);
        }

        // A single DATA frame is simply too large for the path: split.
        return Split(appBytes);
    }

    private static int SplitChunkPayload(int targetWire, int overhead, int fragHeader)
    {
        int perChunk = targetWire - overhead - fragHeader;
        if (perChunk <= 0)
            throw new InvalidOperationException($"no legal chunk size (target={targetWire} overhead={overhead} fraghdr={fragHeader})");
        return perChunk;
    }

    private IReadOnlyList<SizingChunk> Split(int appBytes)
    {
        int target;
        if (Window.IsActive && Window.Hi < MaxWire) target = MaxWire;
        else if (Window.IsActive) target = Window.Lo - 1;
        else target = MaxWire;

        int perChunk = SplitChunkPayload(target, Overhead, FragHeader);
        var chunks = new List<SizingChunk>((int)Math.Min(1L + appBytes / perChunk, 4096));
        long off = 0;
        while (off < appBytes)
        {
            int n = (int)Math.Min(perChunk, appBytes - off);
            int plain = FragHeader + n;
            chunks.Add(new SizingChunk((int)off, n, true, FragPadTo(plain)));
            off += n;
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

/// <summary>Constants, address-family conversions and recomposition for the sizing parameters.</summary>
public static class PacketSizing
{
    public const int MaxUdpPayload = 65507;
    public const int DefaultMaxWire = 1452;
    public const int DefaultOverhead = 28;
    /// <summary>IPv4 header plus UDP header: IP total length = wire + 28.</summary>
    public const int Ipv4HeaderOverhead = 28;
    /// <summary>IPv6 header plus UDP header: IP total length = wire + 48.</summary>
    public const int Ipv6HeaderOverhead = 48;
    /// <summary>An IPv6 datagram has a 40-byte header instead of 20: 20 fewer wire bytes fit.</summary>
    public const int Ipv6PathReduction = Ipv6HeaderOverhead - Ipv4HeaderOverhead;

    /// <summary>Canonical drop window in wire bytes: IP total [340,560] minus 28.</summary>
    public static SizeWindow CanonicalWindow => new(312, 532);

    /// <summary>IP total length for a UDP payload of <paramref name="wireBytes"/>.</summary>
    public static int IpTotal(int wireBytes, bool ipv6 = false)
    {
        if (wireBytes < 0) throw new ArgumentOutOfRangeException(nameof(wireBytes));
        return checked(wireBytes + (ipv6 ? Ipv6HeaderOverhead : Ipv4HeaderOverhead));
    }

    /// <summary>UDP payload length inside an IP total of <paramref name="ipTotalBytes"/>.</summary>
    public static int WireFromIpTotal(int ipTotalBytes, bool ipv6 = false)
    {
        int header = ipv6 ? Ipv6HeaderOverhead : Ipv4HeaderOverhead;
        if (ipTotalBytes < header) throw new ArgumentOutOfRangeException(nameof(ipTotalBytes));
        return ipTotalBytes - header;
    }

    /// <summary>
    /// Largest wire payload on the family: the configured ceiling, less the 20 bytes an
    /// IPv6 header takes. Throws when no legal payload remains.
    /// </summary>
    public static int MaxWireForFamily(int configuredMaxWire = DefaultMaxWire, bool ipv6 = false)
    {
        if (configuredMaxWire <= 0 || configuredMaxWire > MaxUdpPayload)
            throw new ArgumentOutOfRangeException(nameof(configuredMaxWire), configuredMaxWire, $"must be in 1..{MaxUdpPayload}");
        int maxWire = ipv6 ? configuredMaxWire - Ipv6PathReduction : configuredMaxWire;
        if (maxWire <= 0) throw new ArgumentOutOfRangeException(nameof(configuredMaxWire), configuredMaxWire, "no wire payload remains over IPv6");
        return maxWire;
    }

    /// <summary>
    /// Rebuilds an application payload from the bytes each planned chunk carried.
    /// <paramref name="parts"/> is parallel to <paramref name="chunks"/>: every part must
    /// have exactly the chunk's Len bytes, and the chunks must tile [0,total) without a
    /// gap or an overlap. Chunk order does not matter. Returns false on any mismatch; the
    /// allocation is bounded by the largest chunk end.
    /// </summary>
    public static bool TryRecompose(
        IReadOnlyList<SizingChunk> chunks,
        IReadOnlyList<ReadOnlyMemory<byte>> parts,
        out byte[] payload)
    {
        payload = Array.Empty<byte>();
        if (chunks is null || parts is null || chunks.Count == 0 || chunks.Count != parts.Count) return false;
        long total = 0;
        for (int i = 0; i < chunks.Count; i++)
        {
            SizingChunk c = chunks[i];
            if (c.Off < 0 || c.Len < 0 || parts[i].Length != c.Len) return false;
            long end = (long)c.Off + c.Len;
            if (end > total) total = end;
        }
        if (total > Array.MaxLength) return false;
        var order = new int[chunks.Count];
        for (int i = 0; i < order.Length; i++) order[i] = i;
        Array.Sort(order, (a, b) => chunks[a].Off != chunks[b].Off ? chunks[a].Off.CompareTo(chunks[b].Off) : a.CompareTo(b));
        var result = new byte[(int)total];
        int cursor = 0;
        foreach (int i in order)
        {
            SizingChunk c = chunks[i];
            if (c.Off != cursor) return false;
            if (c.Len > 0) parts[i].Span.CopyTo(result.AsSpan(cursor, c.Len));
            cursor += c.Len;
        }
        if (cursor != total) return false;
        payload = result;
        return true;
    }
}
