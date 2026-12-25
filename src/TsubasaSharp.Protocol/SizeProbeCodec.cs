using System.Buffers.Binary;

namespace TsubasaSharp.Protocol;

/// <summary>PROBEREQ entry: request Count probes padded to Size wire bytes.</summary>
public readonly record struct SizeProbeSpec(ushort Size, byte Count);

/// <summary>A decoded PROBEREQ frame (without any field trailer).</summary>
public sealed record SizeProbeRequest(uint Generation, SizeProbeSpec[] Specs);

/// <summary>
/// A decoded PROBE frame. ReceivedRequests is a Tsubasa-Sharp private extension in
/// trailing padding bytes 7..9: how many PROBEREQ frames of this generation the
/// responder received. Upstream/legacy replies omit it and decode as zero.
/// </summary>
public readonly record struct SizeProbeFrame(uint Generation, ushort Size, ushort ReceivedRequests = 0);

/// <summary>
/// SIZES declaration (upstream frame.FieldShape, tag 0x11). The value starts with a
/// 2-byte declaration version and is followed by big-endian winLo, winHi and maxWire.
/// </summary>
public readonly record struct SizeShapeField(ushort Version, SizeWindow Window, ushort MaxWire);

/// <summary>
/// Builds and parses the unsealed inner plaintext of the packet-size probe frames and
/// the SIZES declaration field. Callers seal the returned bytes inside the tunnel AEAD;
/// frame flags and the optional fields trailer are handled by TunnelFrameCodec.
/// </summary>
public static class SizeProbeCodec
{
    public const byte ProbeRequestType = (byte)TunnelFrameType.ProbeRequest; // 0x04
    public const byte ProbeType = (byte)TunnelFrameType.Probe;               // 0x05
    public const byte ShapeFieldTag = 0x11;
    public const int ProbeRequestHeaderSize = 6; // type + gen u32 + n u8
    public const int ProbeHeaderSize = 7;        // type + gen u32 + size u16
    public const int MaxProbeSpecs = byte.MaxValue;
    public const int ShapeFieldSize = 10;        // tag + len + version + winLo + winHi + maxWire

    /// <summary>Builds PROBEREQ: type=0x04 | gen u32 | n u8 | n*(size u16,count u8) | zero pad.</summary>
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

    /// <summary>Builds PROBE: type=0x05 | gen u32 | size u16 | optional received-request count at bytes 7..9 | zero pad to padTo bytes.</summary>
    public static byte[] BuildProbe(uint generation, ushort size, int padTo = 0, ushort receivedRequests = 0)
    {
        int length = Math.Max(receivedRequests == 0 ? ProbeHeaderSize : ProbeHeaderSize + 2, padTo);
        var bytes = new byte[length];
        bytes[0] = ProbeType;
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(1), generation);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(5), size);
        if (receivedRequests != 0) BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(7), receivedRequests);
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
        ushort receivedRequests = plaintext.Length >= ProbeHeaderSize + 2
            ? BinaryPrimitives.ReadUInt16BigEndian(plaintext[7..])
            : (ushort)0;
        probe = new SizeProbeFrame(
            BinaryPrimitives.ReadUInt32BigEndian(plaintext[1..]),
            BinaryPrimitives.ReadUInt16BigEndian(plaintext[5..]),
            receivedRequests);
        return true;
    }

    /// <summary>Encodes the complete SIZES field: tag 0x11 | len 8 | version u16 | winLo u16 | winHi u16 | maxWire u16 (big-endian).</summary>
    public static byte[] EncodeShapeField(SizeShapeField field)
    {
        var bytes = new byte[ShapeFieldSize];
        bytes[0] = ShapeFieldTag;
        bytes[1] = 8;
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(2), field.Version);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(4), ClampU16(field.Window.Lo));
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(6), ClampU16(field.Window.Hi));
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(8), field.MaxWire);
        return bytes;
    }

    /// <summary>Decodes one SIZES field from the start of <paramref name="fields"/>; unknown/cut-short fields are rejected.</summary>
    public static bool TryDecodeShapeField(ReadOnlySpan<byte> fields, out SizeShapeField? field, out int consumed)
    {
        field = null;
        consumed = 0;
        if (fields.Length < 2 || fields[0] != ShapeFieldTag || fields[1] != 8) return false;
        if (fields.Length < ShapeFieldSize) return false;
        ushort version = BinaryPrimitives.ReadUInt16BigEndian(fields[2..]);
        int lo = BinaryPrimitives.ReadUInt16BigEndian(fields[4..]);
        int hi = BinaryPrimitives.ReadUInt16BigEndian(fields[6..]);
        ushort maxWire = BinaryPrimitives.ReadUInt16BigEndian(fields[8..]);
        field = new SizeShapeField(version, new SizeWindow(lo, hi), maxWire);
        consumed = ShapeFieldSize;
        return true;
    }

    private static ushort ClampU16(int value) => value <= 0 ? (ushort)0 : value >= ushort.MaxValue ? ushort.MaxValue : (ushort)value;
}
