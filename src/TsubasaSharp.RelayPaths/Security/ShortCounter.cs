namespace TsubasaSharp.RelayPaths;

public static class ShortCounter
{
    public const ulong ShortNumbers = 1UL << RelayCounter.ShortNumberBits;
    public const ulong HalfNumbers = ShortNumbers / 2;

    /// <summary>The number ending in the three transmitted bytes that is nearest to next.</summary>
    public static ulong NearestNumber(ulong next, ulong low24)
    {
        ulong n = (next & ~(ShortNumbers - 1)) | (low24 & (ShortNumbers - 1));
        if (n + HalfNumbers <= next)
        {
            n += ShortNumbers;
        }
        else if (n > next + HalfNumbers && n >= ShortNumbers)
        {
            n -= ShortNumbers;
        }

        return n & RelayCounter.NumberMask;
    }

    public static ulong FullCounter(byte firstCounterByte, byte lowHigh, byte lowMid, byte lowLow, ulong next)
    {
        ulong low = ((ulong)lowHigh << 16) | ((ulong)lowMid << 8) | lowLow;
        return ((ulong)firstCounterByte << 56) | NearestNumber(next, low);
    }
}