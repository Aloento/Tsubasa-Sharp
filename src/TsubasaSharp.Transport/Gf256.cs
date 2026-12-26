namespace TsubasaSharp.Transport;

/// <summary>GF(256) arithmetic with the upstream polynomial 0x11D, repair seeds and the standard repair coefficients.</summary>
internal static class Gf256
{
    private static readonly byte[] ExpTable = BuildExp();
    private static readonly byte[] LogTable = BuildLog(ExpTable);

    private static byte[] BuildExp()
    {
        var exp = new byte[512];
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

    private static byte[] BuildLog(byte[] exp)
    {
        var log = new byte[256];
        for (int i = 0; i < 255; i++) log[exp[i]] = (byte)i;
        return log;
    }

    public static byte Mul(byte a, byte b) => a == 0 || b == 0 ? (byte)0 : ExpTable[LogTable[a] + LogTable[b]];
    public static byte Inv(byte a) => a == 0 ? throw new DivideByZeroException() : ExpTable[255 - LogTable[a]];

    /// <summary>Upstream RepairSeed(gen, repair ordinal): a 64-bit finalizer over gen &lt;&lt; 32 | ordinal.</summary>
    public static uint RepairSeed(uint generation, int repairIndex)
    {
        ulong z = ((ulong)generation << 32) | (uint)repairIndex;
        unchecked
        {
            z = (z ^ (z >> 33)) * 0xff51afd7ed558ccdUL;
            z = (z ^ (z >> 33)) * 0xc4ceb9fe1a85ec53UL;
            z ^= z >> 33;
        }
        return (uint)z;
    }

    /// <summary>Fills the standard (non-mixed) repair coefficients from a seed.</summary>
    public static void FillCoefficients(Span<byte> destination, uint seed)
    {
        ulong s = ((ulong)seed << 1) | 1;
        for (int i = 0; i < destination.Length; i++)
        {
            unchecked
            {
                s ^= s << 13;
                s ^= s >> 7;
                s ^= s << 17;
            }
            byte c = (byte)s;
            destination[i] = c == 0 ? (byte)1 : c;
        }
    }

    public static void XorScaled(Span<byte> destination, ReadOnlySpan<byte> source, byte factor)
    {
        if (factor == 0) return;
        if (factor == 1)
        {
            for (int i = 0; i < destination.Length; i++) destination[i] ^= source[i];
            return;
        }
        var logFactor = LogTable[factor];
        var exp = ExpTable;
        var log = LogTable;
        for (int i = 0; i < destination.Length; i++)
        {
            byte s = source[i];
            if (s != 0) destination[i] ^= exp[log[s] + logFactor];
        }
    }
}

/// <summary>
/// Solves one generation of up to 256 source symbols over GF(256) with Gaussian elimination.
/// Rows are added as they arrive (source equations and repair equations); <see cref="TrySolve"/>
/// succeeds once the rows span all k sources.
/// </summary>
internal sealed class GfBlockDecoder
{
    private readonly int _k;
    private readonly int _e;
    private readonly List<byte[]> _coefficients = new();
    private readonly List<byte[]> _right = new();

    public GfBlockDecoder(int k, int e)
    {
        if (k < 1 || k > 256) throw new ArgumentOutOfRangeException(nameof(k));
        if (e < 1 || e > 65535) throw new ArgumentOutOfRangeException(nameof(e));
        _k = k;
        _e = e;
    }

    public int K => _k;
    public int E => _e;
    public int Rows => _coefficients.Count;

    public void AddSource(int index, ReadOnlySpan<byte> symbol)
    {
        if (index < 0 || index >= _k) throw new ArgumentOutOfRangeException(nameof(index));
        if (symbol.Length != _e) throw new ArgumentException("symbol length is not E", nameof(symbol));
        var row = new byte[_k];
        row[index] = 1;
        _coefficients.Add(row);
        _right.Add(symbol.ToArray());
    }

    public void AddRepair(uint seed, ReadOnlySpan<byte> coded)
    {
        if (coded.Length != _e) throw new ArgumentException("repair length is not E", nameof(coded));
        var row = new byte[_k];
        Gf256.FillCoefficients(row, seed);
        _coefficients.Add(row);
        _right.Add(coded.ToArray());
    }

    /// <summary>Attempts a full solve of all k source symbols. Returns false when the rank is below k.</summary>
    public bool TrySolve(out byte[][]? sources)
    {
        sources = null;
        int rows = _coefficients.Count;
        if (rows < _k) return false;
        var matrix = new byte[rows][];
        var right = new byte[rows][];
        for (int i = 0; i < rows; i++)
        {
            matrix[i] = (byte[])_coefficients[i].Clone();
            right[i] = (byte[])_right[i].Clone();
        }
        var where = new int[_k];
        Array.Fill(where, -1);
        int current = 0;
        for (int column = 0; column < _k && current < rows; column++)
        {
            int selected = -1;
            for (int r = current; r < rows; r++)
            {
                if (matrix[r][column] != 0) { selected = r; break; }
            }
            if (selected < 0) continue;
            (matrix[current], matrix[selected]) = (matrix[selected], matrix[current]);
            (right[current], right[selected]) = (right[selected], right[current]);
            byte inverse = Gf256.Inv(matrix[current][column]);
            if (inverse != 1)
            {
                for (int c = column; c < _k; c++) matrix[current][c] = Gf256.Mul(matrix[current][c], inverse);
                Scale(right[current], inverse);
            }
            for (int r = 0; r < rows; r++)
            {
                if (r == current) continue;
                byte factor = matrix[r][column];
                if (factor == 0) continue;
                for (int c = column; c < _k; c++) matrix[r][c] ^= Gf256.Mul(factor, matrix[current][c]);
                Gf256.XorScaled(right[r], right[current], factor);
            }
            where[column] = current;
            current++;
        }
        for (int col = 0; col < _k; col++)
            if (where[col] < 0) return false;
        var solved = new byte[_k][];
        for (int col = 0; col < _k; col++) solved[col] = right[where[col]];
        foreach (byte[] row in solved)
            if (row.Length != _e) throw new InvalidOperationException("solver returned an invalid symbol");
        sources = solved;
        return true;
    }

    private static void Scale(byte[] data, byte factor)
    {
        if (factor == 1) return;
        for (int i = 0; i < data.Length; i++) data[i] = Gf256.Mul(data[i], factor);
    }
}
