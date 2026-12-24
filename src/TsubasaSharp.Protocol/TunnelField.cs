namespace TsubasaSharp.Protocol;

public readonly record struct TunnelField(byte Tag, byte[] Value);

public readonly record struct FieldDecodeResult(IReadOnlyList<TunnelField> Fields, bool Complete, int BytesConsumed);

/// <summary>Field TLVs inside the plaintext trailer: tag u8 | length u8 | value[length].</summary>
public static class FieldCodec
{
    public static byte[] EncodeField(byte tag, ReadOnlySpan<byte> value)
    {
        if (value.Length > byte.MaxValue) throw new ArgumentException("a field value is at most 255 bytes", nameof(value));
        var field = new byte[2 + value.Length];
        field[0] = tag;
        field[1] = (byte)value.Length;
        value.CopyTo(field.AsSpan(2));
        return field;
    }

    public static byte[] EncodeFields(IEnumerable<TunnelField> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var list = new List<TunnelField>(fields);
        int total = 0;
        foreach (var f in list)
        {
            if (f.Value == null) throw new ArgumentException("field value must not be null", nameof(fields));
            if (f.Value.Length > byte.MaxValue) throw new ArgumentException("a field value is at most 255 bytes", nameof(fields));
            total += 2 + f.Value.Length;
        }
        var output = new byte[total];
        int p = 0;
        foreach (var f in list)
        {
            output[p++] = f.Tag;
            output[p++] = (byte)f.Value.Length;
            f.Value.CopyTo(output.AsSpan(p));
            p += f.Value.Length;
        }
        return output;
    }

    /// <summary>Decodes TLV fields until the end, skipping unknown tags. Complete is false if a TLV is truncated.</summary>
    public static FieldDecodeResult DecodeFields(ReadOnlySpan<byte> bytes)
    {
        var fields = new List<TunnelField>();
        int p = 0;
        while (p < bytes.Length)
        {
            if (bytes.Length - p < 2) break;
            int length = bytes[p + 1];
            if (bytes.Length - p - 2 < length) break;
            fields.Add(new TunnelField(bytes[p], bytes.Slice(p + 2, length).ToArray()));
            p += 2 + length;
        }
        return new FieldDecodeResult(fields, p == bytes.Length, p);
    }
}
