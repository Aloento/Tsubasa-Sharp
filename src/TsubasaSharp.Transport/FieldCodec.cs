using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.Transport;

internal static class FieldTags
{
    public const byte Report = 0x01;
    public const byte Seen = 0x02;
    public const byte Fec = 0x10;
    public const byte Addrs4 = 0x14;
    public const byte Addrs6 = 0x15;
}

internal readonly record struct FieldItem(byte Tag, byte[] Value);

/// <summary>
/// Session fields of generation 310: type, one-byte length, value, appended behind
/// a frame with the fields flag and a trailing u16 length. Versioned declarations
/// (tags 0x10 and above) carry a leading big-endian u16 version; a receiver names
/// every accepted (tag, version) in FieldSeen so the sender knows it arrived.
/// </summary>
internal static class FieldCodec
{
    public const ushort DeclarationVersion = 1;
    public const byte FecFlagHarq = 0x01;
    public const byte FecFlagRest = 0x02;
    public const byte FecFlagKeep = 0x04;
    public const byte FecFlagWide = 0x08;
    public const int ReportLength = 37;

    public static void Append(List<byte> buffer, byte tag, ReadOnlySpan<byte> value)
    {
        if (value.Length > 255) throw new ArgumentException("field value too long", nameof(value));
        buffer.Add(tag);
        buffer.Add((byte)value.Length);
        for (int i = 0; i < value.Length; i++) buffer.Add(value[i]);
    }

    public static bool TryReadAll(ReadOnlySpan<byte> data, List<FieldItem> target)
    {
        while (data.Length > 0)
        {
            if (data.Length < 2) return false;
            int length = data[1];
            if (2 + length > data.Length) return false;
            target.Add(new FieldItem(data[0], data.Slice(2, length).ToArray()));
            data = data[(2 + length)..];
        }
        return true;
    }

    public static bool TryGetVersioned(ReadOnlySpan<byte> value, out ushort version, out ReadOnlySpan<byte> payload)
    {
        if (value.Length < 2)
        {
            version = 0;
            payload = default;
            return false;
        }
        version = BinaryPrimitives.ReadUInt16BigEndian(value);
        payload = value[2..];
        return true;
    }

    public static byte[] BuildSeen(IReadOnlyCollection<(byte Tag, ushort Version)> seen)
    {
        var value = new byte[seen.Count * 3];
        int p = 0;
        foreach (var (tag, version) in seen)
        {
            value[p] = tag;
            BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(p + 1), version);
            p += 3;
        }
        return value;
    }

    public static bool TryParseSeen(ReadOnlySpan<byte> value, List<(byte Tag, ushort Version)> target)
    {
        if (value.Length % 3 != 0) return false;
        for (int p = 0; p < value.Length; p += 3)
            target.Add((value[p], BinaryPrimitives.ReadUInt16BigEndian(value[(p + 1)..])));
        return true;
    }

    /// <summary>Address declaration payload after the version: repeated address bytes followed by the prefix length byte.</summary>
    public static byte[] BuildAddressPayload(IEnumerable<InnerPrefix> prefixes, AddressFamily family)
    {
        int size = family == AddressFamily.InterNetwork ? 4 : 16;
        var body = new List<byte>();
        Span<byte> addr = stackalloc byte[16];
        foreach (InnerPrefix prefix in prefixes)
        {
            addr.Clear();
            if (prefix.Address.AddressFamily != family || prefix.Bits != size * 8) continue;
            if (!prefix.Address.TryWriteBytes(addr, out int written) || written != size) continue;
            for (int i = 0; i < size; i++) body.Add(addr[i]);
            body.Add((byte)prefix.Bits);
        }
        return body.ToArray();
    }

    /// <summary>Parses a versioned address field. Host routes only: any other prefix length is ignored.</summary>
    public static bool TryParseAddresses(ReadOnlySpan<byte> value, AddressFamily family, List<InnerPrefix> target)
    {
        if (!TryGetVersioned(value, out ushort version, out ReadOnlySpan<byte> body) || version != DeclarationVersion) return false;
        int size = family == AddressFamily.InterNetwork ? 4 : 16;
        int stride = size + 1;
        if (body.Length % stride != 0) return false;
        for (int p = 0; p < body.Length; p += stride)
        {
            int bits = body[p + size];
            if (bits != size * 8) continue;
            try
            {
                target.Add(new InnerPrefix(new IPAddress(body.Slice(p, size)), bits));
            }
            catch (ArgumentException)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>FEC declaration: version 1, redundancy, loss in Q16, flags. We never set Keep, so a peer applies SetRedundancy.</summary>
    public static byte[] BuildFecValue(int redundancy, bool harq)
    {
        var value = new byte[7];
        BinaryPrimitives.WriteUInt16BigEndian(value, DeclarationVersion);
        BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(2), (ushort)redundancy);
        BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(4), 0);
        value[6] = (byte)(harq ? FecFlagHarq : 0);
        return value;
    }

    public static bool TryParseFec(ReadOnlySpan<byte> value, out int redundancy, out int lossPpm, out byte flags)
    {
        redundancy = 0;
        lossPpm = 0;
        flags = 0;
        if (!TryGetVersioned(value, out ushort version, out ReadOnlySpan<byte> body) || version != DeclarationVersion) return false;
        if (body.Length < 5) return false;
        redundancy = BinaryPrimitives.ReadUInt16BigEndian(body);
        lossPpm = BinaryPrimitives.ReadUInt16BigEndian(body[2..]);
        flags = body[4];
        return true;
    }

    /// <summary>Latest FieldReport value: path, highest received counter, packet and byte counts, receive clock (us), hold (us).</summary>
    public static byte[] BuildReport(byte path, ulong counter, ulong packets, ulong bytes, ulong receivedAtMicroseconds, uint holdMicroseconds)
    {
        var value = new byte[ReportLength];
        value[0] = path;
        BinaryPrimitives.WriteUInt64BigEndian(value.AsSpan(1), counter);
        BinaryPrimitives.WriteUInt64BigEndian(value.AsSpan(9), packets);
        BinaryPrimitives.WriteUInt64BigEndian(value.AsSpan(17), bytes);
        BinaryPrimitives.WriteUInt64BigEndian(value.AsSpan(25), receivedAtMicroseconds);
        BinaryPrimitives.WriteUInt32BigEndian(value.AsSpan(33), holdMicroseconds);
        return value;
    }
}
