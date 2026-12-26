using System.Buffers.Binary;

namespace TsubasaSharp.Transport;

internal static class FrameTypes
{
    public const byte None = 0x00;
    public const byte Data = 0x01;
    public const byte Frag = 0x02;
    public const byte Keepalive = 0x03;
    public const byte FecData = 0x07;
    public const byte FecRepair = 0x08;
    public const byte Nack = 0x0D;
    public const byte Kem = 0x0E;
    public const byte ShortData = 0x14;
    public const byte ShortFecData = 0x15;
    public const byte ShortFecRepair = 0x16;

    public const byte FlagFields = 0x80;
    public const byte FlagWant = 0x40;
    public const byte TypeBits = 0x3F;

    public const int DataHeaderSize = 7;
    public const int ShortDataHeaderSize = 4;
    public const int FragHeaderSize = 13;
    public const int FecDataHeaderSize = 7;
    public const int ShortFecDataHeaderSize = 4;
    public const int FecRepairHeaderSize = 13;
    public const int ShortFecRepairHeaderSize = 5;
    public const int KemHeaderSize = 9;
    public const int NackHeaderSize = 2;
    public const int NackEntrySize = 7;
}

internal enum FrameKind
{
    Unknown,
    None,
    Data,
    Frag,
    Keepalive,
    FecData,
    FecRepair,
    Nack,
    Kem,
}

internal readonly record struct NackEntry(uint Generation, ushort Have, byte Try);

internal sealed class ParsedFrame
{
    public FrameKind Kind;
    public byte RawType;
    public bool IsShort;
    public bool WantsReport;
    public uint Seq;
    public ushort MessageId;
    public uint Offset;
    public uint Total;
    public byte[] Data = [];
    public uint FecGeneration;
    public int FecIndex;
    public ushort FecK;
    public ushort FecE;
    public uint FecSeed;
    public byte[] Coded = [];
    public byte KemKind;
    public byte KemN;
    public byte KemIdx;
    public uint KemSeed;
    public byte[] KemData = [];
    public NackEntry[] Nacks = [];
}

/// <summary>
/// Latest frame codec: long frames, the Cap312 short DATA/FECDATA/FECREPAIR forms, the shared
/// fields trailer and short-frame number reconstruction. Short numbers for DATA use the local
/// next send sequence as anchor; FEC numbers use the newest known generation.
/// </summary>
internal static class FrameCodec
{
    public static bool TrySplitPlaintext(ReadOnlySpan<byte> plaintext, out ReadOnlySpan<byte> body, out ReadOnlySpan<byte> fields)
    {
        body = default;
        fields = default;
        if (plaintext.Length == 0) return false;
        byte first = plaintext[0];
        if ((first & FrameTypes.FlagFields) != 0)
        {
            if (plaintext.Length < 3) return false;
            int fieldLength = BinaryPrimitives.ReadUInt16BigEndian(plaintext[^2..]);
            if (fieldLength > plaintext.Length - 3) return false;
            int bodyLength = plaintext.Length - 2 - fieldLength;
            if (bodyLength == 0) return false;
            body = plaintext[..bodyLength];
            fields = plaintext.Slice(bodyLength, fieldLength);
            return true;
        }
        body = plaintext;
        fields = default;
        return true;
    }

    public static byte[] JoinFields(byte[] frame, ReadOnlySpan<byte> fields, bool wantsReport = false)
    {
        if (frame.Length == 0) throw new ArgumentException("a frame needs its type byte", nameof(frame));
        byte flags = (byte)(wantsReport ? FrameTypes.FlagWant : 0);
        if (fields.Length == 0)
        {
            frame[0] = (byte)((frame[0] & FrameTypes.TypeBits) | flags);
            return frame;
        }
        if (fields.Length > ushort.MaxValue) throw new ArgumentException("fields trailer too long", nameof(fields));
        var result = new byte[frame.Length + fields.Length + 2];
        frame.CopyTo(result, 0);
        fields.CopyTo(result.AsSpan(frame.Length));
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(frame.Length + fields.Length), (ushort)fields.Length);
        result[0] = (byte)((result[0] & FrameTypes.TypeBits) | flags | FrameTypes.FlagFields);
        return result;
    }

    public static byte[] BuildData(uint seq, ReadOnlySpan<byte> data, bool shortForm)
    {
        if (data.Length > ushort.MaxValue) throw new ArgumentException("DATA payload too large", nameof(data));
        if (shortForm)
        {
            var frame = new byte[FrameTypes.ShortDataHeaderSize + data.Length];
            frame[0] = FrameTypes.ShortData;
            frame[1] = (byte)(seq >> 16);
            frame[2] = (byte)(seq >> 8);
            frame[3] = (byte)seq;
            data.CopyTo(frame.AsSpan(FrameTypes.ShortDataHeaderSize));
            return frame;
        }
        var longFrame = new byte[FrameTypes.DataHeaderSize + data.Length];
        longFrame[0] = FrameTypes.Data;
        BinaryPrimitives.WriteUInt16BigEndian(longFrame.AsSpan(1), (ushort)data.Length);
        BinaryPrimitives.WriteUInt32BigEndian(longFrame.AsSpan(3), seq);
        data.CopyTo(longFrame.AsSpan(FrameTypes.DataHeaderSize));
        return longFrame;
    }

    public static byte[] BuildFrag(ushort messageId, uint seq, int offset, int total, ReadOnlySpan<byte> data)
    {
        if (total < 0 || total > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(total));
        if ((long)offset + data.Length > total) throw new ArgumentException("fragment exceeds its message total", nameof(data));
        if (data.Length > ushort.MaxValue) throw new ArgumentException("fragment payload too large", nameof(data));
        var frame = new byte[FrameTypes.FragHeaderSize + data.Length];
        frame[0] = FrameTypes.Frag;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(1), messageId);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(3), seq);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(7), (ushort)offset);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(9), (ushort)total);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(11), (ushort)data.Length);
        data.CopyTo(frame.AsSpan(FrameTypes.FragHeaderSize));
        return frame;
    }

    public static byte[] BuildFecData(uint generation, int index, ReadOnlySpan<byte> inner, bool shortForm)
    {
        if (shortForm)
        {
            if (index < 0 || index > 255) throw new ArgumentOutOfRangeException(nameof(index));
            var frame = new byte[FrameTypes.ShortFecDataHeaderSize + inner.Length];
            frame[0] = FrameTypes.ShortFecData;
            frame[1] = (byte)(generation >> 8);
            frame[2] = (byte)generation;
            frame[3] = (byte)index;
            inner.CopyTo(frame.AsSpan(FrameTypes.ShortFecDataHeaderSize));
            return frame;
        }
        var longFrame = new byte[FrameTypes.FecDataHeaderSize + inner.Length];
        longFrame[0] = FrameTypes.FecData;
        BinaryPrimitives.WriteUInt32BigEndian(longFrame.AsSpan(1), generation);
        BinaryPrimitives.WriteUInt16BigEndian(longFrame.AsSpan(5), (ushort)index);
        inner.CopyTo(longFrame.AsSpan(FrameTypes.FecDataHeaderSize));
        return longFrame;
    }

    public static byte[] BuildFecRepair(uint generation, ushort k, int repairIndex, uint seed, ReadOnlySpan<byte> coded, bool shortForm)
    {
        if (shortForm)
        {
            if (repairIndex < 0 || repairIndex > 255) throw new ArgumentOutOfRangeException(nameof(repairIndex));
            var frame = new byte[FrameTypes.ShortFecRepairHeaderSize + coded.Length];
            frame[0] = FrameTypes.ShortFecRepair;
            frame[1] = (byte)(generation >> 8);
            frame[2] = (byte)generation;
            frame[3] = (byte)(k - 1);
            frame[4] = (byte)repairIndex;
            coded.CopyTo(frame.AsSpan(FrameTypes.ShortFecRepairHeaderSize));
            return frame;
        }
        var longFrame = new byte[FrameTypes.FecRepairHeaderSize + coded.Length];
        longFrame[0] = FrameTypes.FecRepair;
        BinaryPrimitives.WriteUInt32BigEndian(longFrame.AsSpan(1), generation);
        BinaryPrimitives.WriteUInt16BigEndian(longFrame.AsSpan(5), k);
        BinaryPrimitives.WriteUInt16BigEndian(longFrame.AsSpan(7), (ushort)coded.Length);
        BinaryPrimitives.WriteUInt32BigEndian(longFrame.AsSpan(9), seed);
        coded.CopyTo(longFrame.AsSpan(FrameTypes.FecRepairHeaderSize));
        return longFrame;
    }

    public static byte[] BuildNack(ReadOnlySpan<NackEntry> entries)
    {
        if (entries.Length > 255) throw new ArgumentException("at most 255 NACK entries per frame", nameof(entries));
        var frame = new byte[FrameTypes.NackHeaderSize + FrameTypes.NackEntrySize * entries.Length];
        frame[0] = FrameTypes.Nack;
        frame[1] = (byte)entries.Length;
        int p = FrameTypes.NackHeaderSize;
        foreach (NackEntry e in entries)
        {
            BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(p), e.Generation);
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(p + 4), e.Have);
            frame[p + 6] = e.Try;
            p += FrameTypes.NackEntrySize;
        }
        return frame;
    }

    public static byte[] BuildKeepalive() => new[] { FrameTypes.Keepalive };

    public static byte[] BuildNone() => new[] { FrameTypes.None };

    public static byte[] BuildPaddedKem(byte kind, byte n, byte idx, uint seed, ReadOnlySpan<byte> data, int padTo)
    {
        if (data.Length > 255) throw new ArgumentException("KEM data too long");
        int length = Math.Max(padTo, FrameTypes.KemHeaderSize + data.Length);
        var frame = new byte[length];
        frame[0] = FrameTypes.Kem;
        frame[1] = kind;
        frame[2] = n;
        frame[3] = idx;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(4), seed);
        frame[8] = (byte)data.Length;
        data.CopyTo(frame.AsSpan(FrameTypes.KemHeaderSize));
        return frame;
    }

    /// <summary>Parses one frame body (fields already removed). Unknown types become FrameKind.Unknown.</summary>
    public static bool TryParse(ReadOnlySpan<byte> body, bool wantsReport, bool shortAllowed, uint dataAnchor, uint fecAnchor, out ParsedFrame? frame)
    {
        frame = null;
        if (body.Length == 0) return false;
        byte type = (byte)(body[0] & FrameTypes.TypeBits);
        var result = new ParsedFrame { RawType = type, WantsReport = wantsReport };
        switch (type)
        {
            case FrameTypes.None:
                result.Kind = FrameKind.None;
                break;
            case FrameTypes.Keepalive:
                result.Kind = FrameKind.Keepalive;
                break;
            case FrameTypes.Data:
            {
                if (body.Length < FrameTypes.DataHeaderSize) return false;
                int length = BinaryPrimitives.ReadUInt16BigEndian(body[1..]);
                if (FrameTypes.DataHeaderSize + length > body.Length) return false;
                result.Kind = FrameKind.Data;
                result.Seq = BinaryPrimitives.ReadUInt32BigEndian(body[3..]);
                result.Data = body.Slice(FrameTypes.DataHeaderSize, length).ToArray();
                break;
            }
            case FrameTypes.Frag:
            {
                if (body.Length < FrameTypes.FragHeaderSize) return false;
                int length = BinaryPrimitives.ReadUInt16BigEndian(body[11..]);
                int total = BinaryPrimitives.ReadUInt16BigEndian(body[9..]);
                int offset = BinaryPrimitives.ReadUInt16BigEndian(body[7..]);
                if (FrameTypes.FragHeaderSize + length > body.Length || offset + length > total) return false;
                result.Kind = FrameKind.Frag;
                result.MessageId = BinaryPrimitives.ReadUInt16BigEndian(body[1..]);
                result.Seq = BinaryPrimitives.ReadUInt32BigEndian(body[3..]);
                result.Offset = (uint)offset;
                result.Total = (uint)total;
                result.Data = body.Slice(FrameTypes.FragHeaderSize, length).ToArray();
                break;
            }
            case FrameTypes.FecData:
            {
                if (body.Length < FrameTypes.FecDataHeaderSize) return false;
                result.Kind = FrameKind.FecData;
                result.FecGeneration = BinaryPrimitives.ReadUInt32BigEndian(body[1..]);
                result.FecIndex = BinaryPrimitives.ReadUInt16BigEndian(body[5..]);
                result.Data = body[FrameTypes.FecDataHeaderSize..].ToArray();
                break;
            }
            case FrameTypes.FecRepair:
            {
                if (body.Length < FrameTypes.FecRepairHeaderSize) return false;
                int e = BinaryPrimitives.ReadUInt16BigEndian(body[7..]);
                if (e == 0 || FrameTypes.FecRepairHeaderSize + e > body.Length) return false;
                result.Kind = FrameKind.FecRepair;
                result.FecGeneration = BinaryPrimitives.ReadUInt32BigEndian(body[1..]);
                result.FecK = BinaryPrimitives.ReadUInt16BigEndian(body[5..]);
                result.FecE = (ushort)e;
                result.FecSeed = BinaryPrimitives.ReadUInt32BigEndian(body[9..]);
                result.Coded = body.Slice(FrameTypes.FecRepairHeaderSize, e).ToArray();
                break;
            }
            case FrameTypes.Kem:
            {
                if (body.Length < FrameTypes.KemHeaderSize) return false;
                int length = body[8];
                if (FrameTypes.KemHeaderSize + length > body.Length) return false;
                result.Kind = FrameKind.Kem;
                result.KemKind = body[1];
                result.KemN = body[2];
                result.KemIdx = body[3];
                result.KemSeed = BinaryPrimitives.ReadUInt32BigEndian(body[4..]);
                result.KemData = body.Slice(FrameTypes.KemHeaderSize, length).ToArray();
                break;
            }
            case FrameTypes.Nack:
            {
                if (body.Length < FrameTypes.NackHeaderSize) return false;
                int count = body[1];
                if (FrameTypes.NackHeaderSize + count * FrameTypes.NackEntrySize > body.Length) return false;
                var entries = new NackEntry[count];
                int p = FrameTypes.NackHeaderSize;
                for (int i = 0; i < count; i++)
                {
                    entries[i] = new NackEntry(BinaryPrimitives.ReadUInt32BigEndian(body[p..]), BinaryPrimitives.ReadUInt16BigEndian(body[(p + 4)..]), body[p + 6]);
                    p += FrameTypes.NackEntrySize;
                }
                result.Kind = FrameKind.Nack;
                result.Nacks = entries;
                break;
            }
            case FrameTypes.ShortData:
            {
                if (!shortAllowed) { result.Kind = FrameKind.Unknown; break; }
                if (body.Length < FrameTypes.ShortDataHeaderSize) return false;
                uint low24 = ((uint)body[1] << 16) | ((uint)body[2] << 8) | body[3];
                result.Kind = FrameKind.Data;
                result.IsShort = true;
                result.Seq = PacketLayer.ReconstructLowBits(dataAnchor, low24, 24);
                result.Data = body[FrameTypes.ShortDataHeaderSize..].ToArray();
                break;
            }
            case FrameTypes.ShortFecData:
            {
                if (!shortAllowed) { result.Kind = FrameKind.Unknown; break; }
                if (body.Length < FrameTypes.ShortFecDataHeaderSize) return false;
                uint low16 = ((uint)body[1] << 8) | body[2];
                result.Kind = FrameKind.FecData;
                result.IsShort = true;
                result.FecGeneration = PacketLayer.ReconstructLowBits(fecAnchor, low16, 16);
                result.FecIndex = body[3];
                result.Data = body[FrameTypes.ShortFecDataHeaderSize..].ToArray();
                break;
            }
            case FrameTypes.ShortFecRepair:
            {
                if (!shortAllowed) { result.Kind = FrameKind.Unknown; break; }
                if (body.Length < FrameTypes.ShortFecRepairHeaderSize) return false;
                uint low16 = ((uint)body[1] << 8) | body[2];
                uint generation = PacketLayer.ReconstructLowBits(fecAnchor, low16, 16);
                int k = body[3] + 1;
                int which = body[4];
                if (body.Length - FrameTypes.ShortFecRepairHeaderSize <= 0) return false;
                result.Kind = FrameKind.FecRepair;
                result.IsShort = true;
                result.FecGeneration = generation;
                result.FecK = (ushort)k;
                result.FecIndex = which;
                result.FecSeed = Gf256.RepairSeed(generation, which);
                result.Coded = body[FrameTypes.ShortFecRepairHeaderSize..].ToArray();
                result.FecE = (ushort)result.Coded.Length;
                break;
            }
            default:
                result.Kind = FrameKind.Unknown;
                break;
        }
        frame = result;
        return true;
    }
}
