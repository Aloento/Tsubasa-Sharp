namespace TsubasaSharp.RelayPaths;

/// <summary>A plaintext split into its frame/padding body and the fields behind it.</summary>
public sealed class DecodedRelayFrame
{
    internal DecodedRelayFrame(byte[] body, byte[] fields, bool wantsReport)
    {
        Body = body;
        Fields = fields;
        WantsReport = wantsReport;
    }

    public byte[] Body { get; }

    public byte[] Fields { get; }

    public bool WantsReport { get; }

    public byte FrameType => (byte)(Body[0] & RelayWireConstants.FrameTypeMask);
}

/// <summary>Joins fields behind a frame and splits them out with the latest two flag bits.</summary>
public static class RelayFrameFieldCodec
{
    public static byte[] Join(ReadOnlySpan<byte> body, ReadOnlySpan<byte> fields)
    {
        if (body.IsEmpty)
        {
            throw new ArgumentException("A frame body must contain its type byte.", nameof(body));
        }

        if (fields.Length > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(fields), "A field block cannot exceed 65535 bytes.");
        }

        byte[] joined = new byte[body.Length + fields.Length + 2];
        body.CopyTo(joined);
        joined[0] = (byte)(joined[0] | RelayWireConstants.FieldFrameFlag);
        fields.CopyTo(joined.AsSpan(body.Length));
        joined[body.Length + fields.Length] = (byte)(fields.Length >> 8);
        joined[body.Length + fields.Length + 1] = (byte)fields.Length;
        return joined;
    }

    public static DecodedRelayFrame? Split(ReadOnlySpan<byte> plaintext)
    {
        if (plaintext.IsEmpty)
        {
            return null;
        }

        byte first = plaintext[0];
        bool wantsReport = (first & RelayWireConstants.WantReportFlag) != 0;
        byte cleanType = (byte)(first & RelayWireConstants.FrameTypeMask);
        if ((first & RelayWireConstants.FieldFrameFlag) == 0)
        {
            byte[] plainBody = plaintext.ToArray();
            plainBody[0] = cleanType;
            return new DecodedRelayFrame(plainBody, [], wantsReport);
        }

        if (plaintext.Length < 3)
        {
            return null;
        }

        int fieldLength = (plaintext[^2] << 8) | plaintext[^1];
        if (fieldLength > plaintext.Length - 3)
        {
            return null;
        }

        int bodyLength = plaintext.Length - 2 - fieldLength;
        if (bodyLength <= 0)
        {
            return null;
        }

        byte[] body = plaintext[..bodyLength].ToArray();
        body[0] = cleanType;
        return new DecodedRelayFrame(body, plaintext.Slice(bodyLength, fieldLength).ToArray(), wantsReport);
    }
}
