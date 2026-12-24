using System.Buffers.Binary;

namespace TsubasaSharp.UpstreamStreams;

/// <summary>
/// Unsigned LEB128 as used by Go binary.Uvarint: shortest form on encode, up to ten bytes,
/// non-shortest forms accepted by the reader exactly as Go accepts them.
/// </summary>
public static class Uvarint
{
    public const int MaxEncodedLength = 10;

    public static bool TryRead(ReadOnlySpan<byte> source, out ulong value, out int bytesConsumed)
    {
        value = 0;
        for (int i = 0; i < source.Length && i < MaxEncodedLength; i++)
        {
            byte b = source[i];
            if (b < 0x80)
            {
                if (i == MaxEncodedLength - 1 && b > 1)
                {
                    value = 0;
                    bytesConsumed = 0;
                    return false;
                }
                value |= (ulong)b << (7 * i);
                bytesConsumed = i + 1;
                return true;
            }
            value |= (ulong)(b & 0x7f) << (7 * i);
        }
        value = 0;
        bytesConsumed = 0;
        return false;
    }

    public static int Write(Span<byte> destination, ulong value)
    {
        int written = 0;
        while (value >= 0x80)
        {
            destination[written++] = (byte)(value | 0x80);
            value >>= 7;
        }
        destination[written++] = (byte)value;
        return written;
    }

    public static int EncodedLength(ulong value)
    {
        int length = 1;
        while (value >= 0x80)
        {
            length++;
            value >>= 7;
        }
        return length;
    }

    public static byte[] Encode(ulong value)
    {
        Span<byte> buffer = stackalloc byte[MaxEncodedLength];
        int length = Write(buffer, value);
        return buffer[..length].ToArray();
    }
}
