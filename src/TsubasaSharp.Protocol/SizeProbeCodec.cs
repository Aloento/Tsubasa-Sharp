using System.Buffers.Binary;

namespace TsubasaSharp.Protocol;

/// <summary>One PROBEREQ entry: asks for Count probes padded to Size wire bytes.</summary>
public readonly record struct SizeProbeSpec(ushort Size, byte Count);

/// <summary>A decoded PROBEREQ frame (without any field trailer).</summary>
public sealed record SizeProbeRequest(uint Generation, SizeProbeSpec[] Specs);

/// <summary>A decoded PROBE frame: the generation it answers and its wire size.</summary>
public readonly record struct SizeProbeFrame(uint Generation, ushort Size);

/// <summary>
/// SIZES declaration (upstream frame.FieldShape, tag 0x11): the inclusive window
/// of wire payload sizes the peer drops, and the largest wire payload it receives
/// (0 keeps the previously declared maximum).
/// </summary>
public readonly record struct SizeShapeField(SizeWindow Window, ushort MaxWire);

/// <summary>
/// Builds and parses the inner plaintext of the packet-size probe frames and the
/// SIZES link declaration field. Callers seal returned frames inside the tunnel
/// AEAD; the optional fields trailer is handled by <see cref="TunnelFrameCodec"/>.
/// </summary>
public static class SizeProbeCodec
{
    public const byte ProbeRequestType = (byte)TunnelFrameType.ProbeRequest; // 0x04
    public const byte ProbeType = (byte)TunnelFrameType.Probe;               // 0x05
    public const byte ShapeFieldTag = LinkFieldTags.SizesDeclaration;        // 0x11
    public const int ProbeRequestHeaderSize = 6; // type + gen u32 + n u8
    public const int ProbeHeaderSize = 7;        // type + gen u32 + size u16
    public const int MaxProbeSpecs = byte.MaxValue;
    public const int ShapeFieldValueSize = 6;    // winLo u16 + winHi u16 + maxWire u16
    public const int ShapeFieldSize = 2 + ShapeFieldValueSize; // tag + len + value

    /// <summary>Builds PROBEREQ: type=0x04 | gen u32 | n u8 | n*(size u16, count u8) | zero pad.</summary>
    public static byte[] BuildProbeRequest(uint generation, ReadOnlySpan<SizeProbeSpec> specs, int padTo = 0)
    {
        if (specs.Length > MaxProbeSpecs)
            throw new ArgumentException("PROBEREQ carries at most 255 specs", nameof(specs));
        int need = ProbeRequestHeaderSize + 3 * specs.Length;
        int length = Math.Max(need, padTo);
        var bytes = new byte[length];
        bytes[0] = ProbeRequestType;
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(1), generation);
        bytes[5] = (byte)specs.Length;
        int off = ProbeRequestHeaderSize;
        foreach (var spec in specs)
        {
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(off), spec.Size);
            bytes[off + 2] = spec.Count;
            off += 3;
        }
        return bytes;
    }

    /// <summary>Builds PROBE: type=0x05 | gen u32 | size u16 | zero pad to padTo bytes.</summary>
    public static byte[] BuildProbe(uint generation, ushort size, int padTo = 0)
    {
        int length = Math.Max(ProbeHeaderSize, padTo);
        var bytes = new byte[length];
        bytes[0] = ProbeType;
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(1), generation);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(5), size);
        return bytes;
    }

    /// <summary>Parses an unsealed PROBEREQ body; trailing zero padding is accepted.</summary>
    public static bool TryParseProbeRequest(ReadOnlySpan<byte> plaintext, out SizeProbeRequest? request)
    {
        request = null;
        if (plaintext.Length < ProbeRequestHeaderSize) return false;
        if ((plaintext[0] & TunnelFrameCodec.TypeBits) != ProbeRequestType) return false;
        int count = plaintext[5];
        int need = ProbeRequestHeaderSize + 3 * count;
        if (plaintext.Length < need) return false;
        var specs = new SizeProbeSpec[count];
        int off = ProbeRequestHeaderSize;
        for (int i = 0; i < count; i++, off += 3)
        {
            ushort size = BinaryPrimitives.ReadUInt16BigEndian(plaintext[off..]);
            specs[i] = new SizeProbeSpec(size, plaintext[off + 2]);
        }
        request = new SizeProbeRequest(BinaryPrimitives.ReadUInt32BigEndian(plaintext[1..]), specs);
        return true;
    }

    /// <summary>Parses an unsealed PROBE body; trailing zero padding is accepted.</summary>
    public static bool TryParseProbe(ReadOnlySpan<byte> plaintext, out SizeProbeFrame? probe)
    {
        probe = null;
        if (plaintext.Length < ProbeHeaderSize) return false;
        if ((plaintext[0] & TunnelFrameCodec.TypeBits) != ProbeType) return false;
        probe = new SizeProbeFrame(
            BinaryPrimitives.ReadUInt32BigEndian(plaintext[1..]),
            BinaryPrimitives.ReadUInt16BigEndian(plaintext[5..]));
        return true;
    }

    /// <summary>Encodes the complete SIZES field: tag 0x11 | len 6 | winLo u16 | winHi u16 | maxWire u16 (big-endian).</summary>
    public static byte[] EncodeShapeField(SizeShapeField field)
    {
        var bytes = new byte[ShapeFieldSize];
        bytes[0] = ShapeFieldTag;
        bytes[1] = ShapeFieldValueSize;
        WriteShapeFieldValue(field, bytes.AsSpan(2));
        return bytes;
    }

    /// <summary>Encodes the 6-byte SIZES field value (the body of a tunnel field).</summary>
    public static byte[] EncodeShapeFieldValue(SizeShapeField field)
    {
        var value = new byte[ShapeFieldValueSize];
        WriteShapeFieldValue(field, value);
        return value;
    }

    /// <summary>Wraps a SIZES declaration as a tunnel trailer field.</summary>
    public static TunnelField EncodeShapeTunnelField(SizeShapeField field) =>
        new(ShapeFieldTag, EncodeShapeFieldValue(field));

    /// <summary>Decodes one complete SIZES TLV from the start of <paramref name="fields"/>.</summary>
    public static bool TryDecodeShapeField(ReadOnlySpan<byte> fields, out SizeShapeField? field, out int consumed)
    {
        field = null;
        consumed = 0;
        if (fields.Length < ShapeFieldSize || fields[0] != ShapeFieldTag || fields[1] != ShapeFieldValueSize) return false;
        if (!TryDecodeShapeFieldValue(fields.Slice(2, ShapeFieldValueSize), out SizeShapeField parsed)) return false;
        field = parsed;
        consumed = ShapeFieldSize;
        return true;
    }

    /// <summary>Decodes the 6-byte SIZES field value; the first six bytes are used, as upstream does.</summary>
    public static bool TryDecodeShapeFieldValue(ReadOnlySpan<byte> value, out SizeShapeField field)
    {
        field = default;
        if (value.Length < ShapeFieldValueSize) return false;
        int lo = BinaryPrimitives.ReadUInt16BigEndian(value);
        int hi = BinaryPrimitives.ReadUInt16BigEndian(value[2..]);
        ushort maxWire = BinaryPrimitives.ReadUInt16BigEndian(value[4..]);
        field = new SizeShapeField(new SizeWindow(lo, hi), maxWire);
        return true;
    }

    /// <summary>Decodes a SIZES trailer field (tag 0x11); other tags are rejected.</summary>
    public static bool TryDecodeShapeField(TunnelField tunnelField, out SizeShapeField field)
    {
        if (tunnelField.Tag != ShapeFieldTag || tunnelField.Value is null) { field = default; return false; }
        return TryDecodeShapeFieldValue(tunnelField.Value, out field);
    }

    private static void WriteShapeFieldValue(SizeShapeField field, Span<byte> value)
    {
        BinaryPrimitives.WriteUInt16BigEndian(value, ClampU16(field.Window.Lo));
        BinaryPrimitives.WriteUInt16BigEndian(value[2..], ClampU16(field.Window.Hi));
        BinaryPrimitives.WriteUInt16BigEndian(value[4..], field.MaxWire);
    }

    private static ushort ClampU16(int value) => value <= 0 ? (ushort)0 : value >= ushort.MaxValue ? ushort.MaxValue : (ushort)value;
}
