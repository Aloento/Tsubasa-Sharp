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
    public const ushort CurrentVersion = 1;

    public static byte[] Build(int redundancy, bool harq = true, bool keep = true, ushort lossQ16 = 0, ushort version = 1)
    {
        FecDeclarationFlags flags = FecDeclarationFlags.None;
        if (harq) flags |= FecDeclarationFlags.Harq;
        if (keep) flags |= FecDeclarationFlags.Keep;
        return BuildCore(redundancy, lossQ16, flags, version);
    }

    /// <summary>Builds a FieldFEC entry from a decoded declaration (flags carry HARQ/Keep/Rest/Wide).</summary>
    public static byte[] Build(FecDeclaration declaration) =>
        BuildCore(declaration.Redundancy, declaration.LossQ16, declaration.Flags, declaration.Version);

    /// <summary>Builds a FieldFEC entry with explicit flags and a loss in parts per million.</summary>
    public static byte[] Build(int redundancy, FecDeclarationFlags flags, int lossPpm, ushort version = CurrentVersion) =>
        BuildCore(redundancy, FecResidualMath.LossPpmToQ16(lossPpm), flags, version);

    private static byte[] BuildCore(int redundancy, ushort lossQ16, FecDeclarationFlags flags, int version)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(redundancy);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(redundancy, ushort.MaxValue);
        ArgumentOutOfRangeException.ThrowIfLessThan(version, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(version, ushort.MaxValue);
        var fields = new byte[EncodedSize];
        fields[0] = Tag;
        fields[1] = 7;
        BinaryPrimitives.WriteUInt16BigEndian(fields.AsSpan(2), (ushort)version);
        BinaryPrimitives.WriteUInt16BigEndian(fields.AsSpan(4), (ushort)redundancy);
        BinaryPrimitives.WriteUInt16BigEndian(fields.AsSpan(6), lossQ16);
        fields[8] = (byte)(flags & (FecDeclarationFlags)0x0F);
        return fields;
    }

    /// <summary>
    /// Decodes a FieldFEC value as carried after the TLV tag and length: version
    /// u16, redundancy u16, lossQ16 u16, flags u8 (7 bytes). Unknown versions are
    /// rejected.
    /// </summary>
    public static bool TryDecode(ReadOnlySpan<byte> value, out FecDeclaration declaration)
    {
        declaration = default;
        if (value.Length != 7) return false;
        int version = BinaryPrimitives.ReadUInt16BigEndian(value);
        if (version != CurrentVersion) return false;
        int redundancy = BinaryPrimitives.ReadUInt16BigEndian(value[2..]);
        ushort lossQ16 = BinaryPrimitives.ReadUInt16BigEndian(value[4..]);
        byte flags = value[6];
        declaration = new FecDeclaration(
            redundancy  <= FecResidualMath.MaxSources ? redundancy : FecResidualMath.MaxSources,
            FecResidualMath.LossQ16ToPpm(lossQ16),
            (FecDeclarationFlags)(flags & 0x0F),
            version);
        return true;
    }

    /// <summary>Decodes a declared full field entry (including tag and length).</summary>
    public static bool TryDecodeEntry(ReadOnlySpan<byte> entry, out FecDeclaration declaration)
    {
        declaration = default;
        if (entry.Length != EncodedSize || entry[0] != Tag || entry[1] != 7) return false;
        return TryDecode(entry[2..], out declaration);
    }
}
