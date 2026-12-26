namespace TsubasaSharp.RelayPaths;

/// <summary>One TLV field: tag, one-byte length, and an owned copy of the value.</summary>
public sealed class RelayWireField
{
    public RelayWireField(RelayFieldTag tag, ReadOnlySpan<byte> value)
        : this((byte)tag, value)
    {
    }

    public RelayWireField(byte tag, ReadOnlySpan<byte> value)
    {
        if (value.Length > RelayWireConstants.MaxFieldValueLength)
        {
            throw new ArgumentOutOfRangeException(nameof(value), "A field value cannot exceed 255 bytes.");
        }

        Tag = tag;
        Value = value.ToArray();
    }

    public byte Tag { get; }

    public byte[] Value { get; }

    public bool IsKnown => Tag <= (byte)RelayFieldTag.Hops || RelayFieldTags.IsDeclaration(Tag);

    public byte[] Encode()
    {
        byte[] encoded = new byte[2 + Value.Length];
        encoded[0] = Tag;
        encoded[1] = checked((byte)Value.Length);
        Value.CopyTo(encoded, 2);
        return encoded;
    }
}
