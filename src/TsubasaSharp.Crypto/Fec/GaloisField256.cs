namespace TsubasaSharp.Crypto.Fec;

/// <summary>
/// GF(2^8) with the primitive polynomial 0x11D (x^8 + x^4 + x^3 + x^2 + 1),
/// as used by Tsubasa's FEC. Products are cached in a 64 KiB table for the
/// scalar path and for tests; the SIMD path derives nibble tables from it.
/// </summary>
public static class GaloisField256
{
    public const int Polynomial = 0x11D;

    private static readonly byte[] Exp = new byte[512];
    private static readonly byte[] Log = new byte[256];
    private static readonly byte[] Products = new byte[256 * 256];

    static GaloisField256()
    {
        var x = 1;
        for (var i = 0; i < 255; i++)
        {
            Exp[i] = (byte)x;
            Log[x] = (byte)i;
            x <<= 1;
            if ((x & 0x100) != 0) x ^= Polynomial;
        }
        for (var i = 255; i < 512; i++) Exp[i] = Exp[i - 255];

        for (var c = 1; c < 256; c++)
        {
            var row = c << 8;
            for (var v = 1; v < 256; v++) Products[row | v] = Exp[Log[c] + Log[v]];
        }
    }

    internal static byte[] ProductTable => Products;

    /// <summary>Field product of both byte operands. Value 0 always maps to 0.</summary>
    public static byte Multiply(byte coefficient, byte value) => Products[((coefficient & 0xFF) << 8) | value];

    public static byte Inverse(byte value)
    {
        if (value == 0) throw new DivideByZeroException("zero has no multiplicative inverse in GF(256)");
        return Exp[255 - Log[value]];
    }
}
