namespace TsubasaSharp.RelayPaths;

/// <summary>Codec for a sequence of tag-length-value fields, without the outer frame.</summary>
public static class FieldBlockCodec
{
    public static byte[] Encode(IEnumerable<RelayWireField> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);

        using var stream = new MemoryStream();
        foreach (RelayWireField field in fields)
        {
            ArgumentNullException.ThrowIfNull(field);
            if (field.Value.Length > RelayWireConstants.MaxFieldValueLength)
            {
                throw new ArgumentOutOfRangeException(nameof(fields), "A field value cannot exceed 255 bytes.");
            }

            if (stream.Length + 2 + field.Value.Length > ushort.MaxValue)
            {
                throw new ArgumentOutOfRangeException(nameof(fields), "The encoded field block cannot exceed 65535 bytes.");
            }

            stream.WriteByte(field.Tag);
            stream.WriteByte((byte)field.Value.Length);
            stream.Write(field.Value);
        }

        return stream.ToArray();
    }

    /// <summary>
    /// Reads complete fields from the start of the block, mirroring the latest receiver's
    /// behaviour of stopping at the first truncated field while retaining earlier fields.
    /// </summary>
    public static IReadOnlyList<RelayWireField> Decode(ReadOnlySpan<byte> block, out bool complete)
    {
        var fields = new List<RelayWireField>();
        int offset = 0;
        while (offset < block.Length)
        {
            if (block.Length - offset < 2)
            {
                complete = false;
                return fields;
            }

            int length = block[offset + 1];
            if (block.Length - offset < 2 + length)
            {
                complete = false;
                return fields;
            }

            fields.Add(new RelayWireField(block[offset], block.Slice(offset + 2, length)));
            offset += 2 + length;
        }

        complete = true;
        return fields;
    }
}
