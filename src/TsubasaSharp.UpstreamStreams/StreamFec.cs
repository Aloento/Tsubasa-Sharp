namespace TsubasaSharp.UpstreamStreams;

/// <summary>One repair symbol of a stream FEC block: the coefficients' seed and the coded symbol.</summary>
/// <param name="Seed">The uint32 seed sent in a REPAIR frame.</param>
/// <param name="Coded">The coded symbol, <c>SymbolLength</c> bytes long.</param>
public readonly record struct StreamFecRepair(uint Seed, byte[] Coded);

/// <summary>
/// Forward error correction used by stream stripes. The field is GF(256) with polynomial 0x11D. Each
/// source is laid out as its two-byte big-endian length followed by its bytes, zero-extended to the
/// longest source's length. A repair is a seed-selected linear combination of all source symbols,
/// with coefficients from the splitmix64 generator (the stream layer's mixed scheme). A receiver
/// rebuilds missing sources from enough independent repairs. This is the seed-0 generation-relative
/// layout of upstream stream repairs: seeds are <c>RepairSeed(0, r)</c> and travel with the repair.
/// </summary>
public static class StreamFec
{
    /// <summary>Largest source count the GF(256) block supports; a whole-symbol stream stripe uses at most 256.</summary>
    public const int MaxSources = StreamProtocol.StripeMax * 2;

    /// <summary>Bytes each source symbol carries ahead of its payload.</summary>
    public const int LengthPrefixSize = 2;

    private static readonly byte[] Exp = CreateExp();
    private static readonly byte[] Log = CreateLog();

    private static byte[] CreateExp()
    {
        byte[] exp = new byte[512];
        int x = 1;
        for (int i = 0; i < 255; i++)
        {
            exp[i] = (byte)x;
            x <<= 1;
            if ((x & 0x100) != 0) x ^= 0x11D;
        }
        for (int i = 255; i < 512; i++) exp[i] = exp[i - 255];
        return exp;
    }

    private static byte[] CreateLog()
    {
        byte[] log = new byte[256];
        for (int i = 0; i < 255; i++) log[Exp[i]] = (byte)i;
        return log;
    }

    private static byte Multiply(byte a, byte b)
    {
        if (a == 0 || b == 0) return 0;
        return Exp[Log[a] + Log[b]];
    }

    private static byte Inverse(byte value)
    {
        if (value == 0) throw new DivideByZeroException();
        return Exp[255 - Log[value]];
    }

    /// <summary>The coefficient seed of repair index <paramref name="repairIndex"/> of a stream stripe (generation 0).</summary>
    public static uint RepairSeed(int repairIndex)
    {
        unchecked
        {
            ulong z = (uint)repairIndex;
            z = (z ^ (z >> 33)) * 0xff51afd7ed558ccdUL;
            z = (z ^ (z >> 33)) * 0xc4ceb9fe1a85ec53UL;
            z ^= z >> 33;
            return (uint)z;
        }
    }

    /// <summary>Writes one non-zero mixed coefficient per destination byte for the given seed.</summary>
    public static void FillCoefficients(Span<byte> destination, uint seed)
    {
        unchecked
        {
            const ulong lo7 = 0x7f7f7f7f7f7f7f7fUL;
            ulong x = (ulong)seed * 0x9e3779b97f4a7c15UL;
            for (int i = 0; i < destination.Length; i += 8)
            {
                x += 0x9e3779b97f4a7c15UL;
                ulong z = x;
                z = (z ^ (z >> 30)) * 0xbf58476d1ce4e5b9UL;
                z = (z ^ (z >> 27)) * 0x94d049bb133111ebUL;
                z ^= z >> 31;
                ulong zero = ~(((z & lo7) + lo7) | z | lo7);
                ulong v = z | (zero >> 7);
                for (int j = 0; j < 8 && i + j < destination.Length; j++)
                {
                    destination[i + j] = (byte)v;
                    v >>= 8;
                }
            }
        }
    }

    /// <summary>The coded symbol length for these sources: the longest source plus its length prefix.</summary>
    public static int SymbolLength(IReadOnlyList<ReadOnlyMemory<byte>> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        if (sources.Count == 0) throw new ArgumentException("at least one source is required", nameof(sources));
        if (sources.Count > MaxSources) throw new ArgumentOutOfRangeException(nameof(sources), "too many sources for a stream FEC block");
        int length = 0;
        for (int i = 0; i < sources.Count; i++)
            length = Math.Max(length, sources[i].Length + LengthPrefixSize);
        if (length > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(sources), "a source is too long for a stream FEC block");
        return length;
    }

    /// <summary>Builds one repair symbol for the given sources and seed.</summary>
    public static byte[] EncodeRepair(IReadOnlyList<ReadOnlyMemory<byte>> sources, int symbolLength, uint seed)
    {
        ArgumentNullException.ThrowIfNull(sources);
        if (sources.Count == 0 || sources.Count > MaxSources) throw new ArgumentOutOfRangeException(nameof(sources));
        if (symbolLength < LengthPrefixSize || symbolLength > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(symbolLength));
        byte[] coded = new byte[symbolLength];
        byte[] coefficients = new byte[sources.Count];
        FillCoefficients(coefficients, seed);
        for (int i = 0; i < sources.Count; i++)
        {
            ReadOnlyMemory<byte> source = sources[i];
            if (source.Length + LengthPrefixSize > symbolLength) throw new ArgumentException("a source does not fit the symbol length", nameof(sources));
            byte coefficient = coefficients[i];
            if (coefficient == 0) continue;
            coded[0] ^= Multiply(coefficient, (byte)(source.Length >> 8));
            coded[1] ^= Multiply(coefficient, (byte)source.Length);
            ReadOnlySpan<byte> payload = source.Span;
            for (int j = 0; j < payload.Length; j++) coded[LengthPrefixSize + j] ^= Multiply(coefficient, payload[j]);
        }
        return coded;
    }

    /// <summary>Builds the repairs numbered <paramref name="firstRepairIndex"/> through <c>+count-1</c> of a block.</summary>
    public static StreamFecRepair[] EncodeRepairs(IReadOnlyList<ReadOnlyMemory<byte>> sources, int symbolLength, int firstRepairIndex, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(firstRepairIndex);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        StreamFecRepair[] repairs = new StreamFecRepair[count];
        for (int i = 0; i < count; i++)
        {
            uint seed = RepairSeed(unchecked(firstRepairIndex + i));
            repairs[i] = new StreamFecRepair(seed, EncodeRepair(sources, symbolLength, seed));
        }
        return repairs;
    }

    /// <summary>
    /// Rebuilds missing sources of a block from repairs. <paramref name="have"/> holds one entry per source,
    /// null where the source is missing. Returns false while the repairs do not determine every missing
    /// source. For a data symbol the payload is returned without its length prefix.
    /// </summary>
    public static bool TryRebuild(IReadOnlyList<ReadOnlyMemory<byte>?> have, IReadOnlyList<StreamFecRepair> repairs, int symbolLength, out byte[]?[]? recovered)
    {
        ArgumentNullException.ThrowIfNull(have);
        ArgumentNullException.ThrowIfNull(repairs);
        recovered = null;
        int k = have.Count;
        if (k == 0 || k > MaxSources || symbolLength < LengthPrefixSize || symbolLength > ushort.MaxValue) return false;
        List<int> missing = new();
        for (int i = 0; i < k; i++)
        {
            if (have[i] is null) missing.Add(i);
            else if (have[i]!.Value.Length + LengthPrefixSize > symbolLength) return false;
        }
        if (missing.Count == 0)
        {
            byte[]?[] present = new byte[]?[k];
            for (int i = 0; i < k; i++) present[i] = have[i]!.Value.ToArray();
            recovered = present;
            return true;
        }
        int m = missing.Count;
        if (repairs.Count < m) return false;

        // Pick independent repair rows over the missing columns.
        byte[][] basisRows = new byte[m][];
        byte[][] basisFull = new byte[m][];
        int[] basisPivot = new int[m];
        int[] basisRepair = new int[m];
        int picked = 0;
        for (int r = 0; r < repairs.Count && picked < m; r++)
        {
            StreamFecRepair repair = repairs[r];
            if (repair.Coded is null || repair.Coded.Length != symbolLength) continue;
            byte[] full = new byte[k];
            FillCoefficients(full, repair.Seed);
            byte[] reduced = new byte[m];
            for (int t = 0; t < m; t++) reduced[t] = full[missing[t]];
            for (int b = 0; b < picked; b++)
            {
                byte factor = reduced[basisPivot[b]];
                if (factor == 0) continue;
                byte[] row = basisRows[b];
                for (int t = 0; t < m; t++) reduced[t] ^= Multiply(factor, row[t]);
            }
            int pivot = -1;
            for (int t = 0; t < m; t++)
            {
                if (reduced[t] != 0) { pivot = t; break; }
            }
            if (pivot < 0) continue;
            byte scale = Inverse(reduced[pivot]);
            for (int t = 0; t < m; t++) reduced[t] = Multiply(reduced[t], scale);
            basisRows[picked] = reduced;
            basisPivot[picked] = pivot;
            basisFull[picked] = full;
            basisRepair[picked] = r;
            picked++;
        }
        if (picked < m) return false;

        // Right-hand sides: coded symbol with every present source removed.
        byte[][] rhs = new byte[m][];
        for (int row = 0; row < m; row++)
        {
            byte[] cur = (byte[])repairs[basisRepair[row]].Coded.Clone();
            byte[] full = basisFull[row];
            for (int i = 0; i < k; i++)
            {
                if (have[i] is null) continue;
                byte coefficient = full[i];
                if (coefficient == 0) continue;
                ReadOnlySpan<byte> payload = have[i]!.Value.Span;
                cur[0] ^= Multiply(coefficient, (byte)(payload.Length >> 8));
                cur[1] ^= Multiply(coefficient, (byte)payload.Length);
                for (int j = 0; j < payload.Length; j++) cur[LengthPrefixSize + j] ^= Multiply(coefficient, payload[j]);
            }
            rhs[row] = cur;
        }

        // Gauss-Jordan elimination of the missing-column coefficient matrix.
        byte[][] matrix = new byte[m][];
        for (int row = 0; row < m; row++)
        {
            matrix[row] = new byte[m];
            for (int col = 0; col < m; col++) matrix[row][col] = basisFull[row][missing[col]];
        }
        for (int col = 0; col < m; col++)
        {
            int sel = col;
            while (sel < m && matrix[sel][col] == 0) sel++;
            if (sel == m) return false;
            if (sel != col)
            {
                (matrix[col], matrix[sel]) = (matrix[sel], matrix[col]);
                (rhs[col], rhs[sel]) = (rhs[sel], rhs[col]);
            }
            byte scale = Inverse(matrix[col][col]);
            for (int j = 0; j < m; j++) matrix[col][j] = Multiply(matrix[col][j], scale);
            for (int j = 0; j < symbolLength; j++) rhs[col][j] = Multiply(rhs[col][j], scale);
            for (int row = 0; row < m; row++)
            {
                if (row == col) continue;
                byte factor = matrix[row][col];
                if (factor == 0) continue;
                for (int j = 0; j < m; j++) matrix[row][j] ^= Multiply(factor, matrix[col][j]);
                for (int j = 0; j < symbolLength; j++) rhs[row][j] ^= Multiply(factor, rhs[col][j]);
            }
        }

        byte[]?[] result = new byte[]?[k];
        for (int i = 0; i < k; i++)
        {
            if (have[i] is { } presentSource) result[i] = presentSource.ToArray();
        }
        for (int t = 0; t < m; t++)
        {
            int length = (rhs[t][0] << 8) | rhs[t][1];
            if (length > symbolLength - LengthPrefixSize) return false;
            result[missing[t]] = rhs[t].AsSpan(LengthPrefixSize, length).ToArray();
        }
        recovered = result;
        return true;
    }
}
