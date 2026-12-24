using System.Buffers.Binary;

namespace TsubasaSharp.Protocol;

/// <summary>
/// Encodes the upstream-compatible FieldFEC declaration (tag 0x10). The returned
/// bytes are a fields payload for TunnelFrameCodec.JoinFields: tag, inner length
/// 7, version u16, redundancy u16, lossQ16 u16 and flags u8. JoinFields adds the
/// two-byte outer field-length suffix, so enabling fields costs 11 wire bytes.
/// </summary>
public static class FecFieldConfig
{
    public const byte Tag = 0x10;
    public const byte FlagHarq = 0x01;
    public const byte FlagRest = 0x02;
    public const byte FlagKeep = 0x04;
    public const byte FlagWide = 0x08;
    /// <summary>Size of one FieldFEC entry: tag + length + version + 5 value bytes.</summary>
    public const int EncodedSize = 9;
    /// <summary>Bytes added on the wire by carrying one fields payload: encoded entry plus u16 length.</summary>
    public const int WireOverhead = EncodedSize + 2;

    public static byte[] Build(int redundancy, bool harq = true, bool keep = true, ushort lossQ16 = 0, ushort version = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(redundancy);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(redundancy, ushort.MaxValue);
        var fields = new byte[EncodedSize];
        fields[0] = Tag;
        fields[1] = 7;
        BinaryPrimitives.WriteUInt16BigEndian(fields.AsSpan(2), version);
        BinaryPrimitives.WriteUInt16BigEndian(fields.AsSpan(4), (ushort)redundancy);
        BinaryPrimitives.WriteUInt16BigEndian(fields.AsSpan(6), lossQ16);
        fields[8] = (byte)((harq ? FlagHarq : 0) | (keep ? FlagKeep : 0));
        return fields;
    }
}
