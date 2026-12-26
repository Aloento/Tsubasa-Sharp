using System.Buffers.Binary;

namespace TsubasaSharp.Protocol;

/// <summary>Builds and parses the encrypted tunnel plaintext: frame, zero padding, optional fields trailer.</summary>
public static class TunnelFrameCodec
{
    public const byte FlagFields = 0x80;
    public const byte FlagWant = 0x40;
    public const byte TypeBits = 0x3F;
    public const int DataHeaderSize = 7;
    public const int FragHeaderSize = 13;
    public const int FragExtendedHeaderSize = 17;
    public const int FecDataHeaderSize = 7;
    public const int FecRepairHeaderSize = 13;
    public const int KemHeaderSize = 9;
    public const int MaxKemDataLength = byte.MaxValue;
    public const int NackHeaderSize = 2;
    public const int NackEntrySize = 7;
    public const int MaxNackEntries = byte.MaxValue;

    public static byte[] BuildData(
        ReadOnlySpan<byte> data,
        uint seq,
        int padTo = 0,
        ReadOnlySpan<byte> fields = default,
        bool wantReport = false)
    {
        if (data.Length > ushort.MaxValue) throw new ArgumentException("DATA payload exceeds 65535 bytes", nameof(data));
        int need = DataHeaderSize + data.Length;
        int length = Math.Max(need, padTo);
        var body = new byte[length];
        WriteDataBody(body, data, seq);
        return JoinFields(body, fields, wantReport);
    }

    /// <summary>Writes one unpadded DATA frame into caller memory and returns its length.</summary>
    public static int BuildDataInto(Span<byte> destination, ReadOnlySpan<byte> data, uint seq)
    {
        if (data.Length > ushort.MaxValue) throw new ArgumentException("DATA payload exceeds 65535 bytes", nameof(data));
        int need = DataHeaderSize + data.Length;
        if (destination.Length < need) throw new ArgumentException($"destination must hold at least {need} bytes", nameof(destination));
        WriteDataBody(destination[..need], data, seq);
        return need;
    }

    private static void WriteDataBody(Span<byte> body, ReadOnlySpan<byte> data, uint seq)
    {
        body[0] = (byte)TunnelFrameType.Data;
        BinaryPrimitives.WriteUInt16BigEndian(body[1..], (ushort)data.Length);
        BinaryPrimitives.WriteUInt32BigEndian(body[3..], seq);
        data.CopyTo(body[DataHeaderSize..]);
    }

    /// <summary>Writes one unpadded FRAG frame into caller memory and returns its length.</summary>
    public static int BuildFragInto(Span<byte> destination, ushort messageId, uint seq, ushort offset, ushort total, ReadOnlySpan<byte> data)
    {
        if (data.Length > ushort.MaxValue) throw new ArgumentException("FRAG payload exceeds 65535 bytes", nameof(data));
        if ((int)offset + data.Length > total) throw new ArgumentException("fragment extends past its total length", nameof(data));
        int need = FragHeaderSize + data.Length;
        if (destination.Length < need) throw new ArgumentException($"destination must hold at least {need} bytes", nameof(destination));
        Span<byte> body = destination[..need];
        body[0] = (byte)TunnelFrameType.Frag;
        BinaryPrimitives.WriteUInt16BigEndian(body[1..], messageId);
        BinaryPrimitives.WriteUInt32BigEndian(body[3..], seq);
        BinaryPrimitives.WriteUInt16BigEndian(body[7..], offset);
        BinaryPrimitives.WriteUInt16BigEndian(body[9..], total);
        BinaryPrimitives.WriteUInt16BigEndian(body[11..], (ushort)data.Length);
        data.CopyTo(body[FragHeaderSize..]);
        return need;
    }

    public static byte[] BuildFrag(
        ushort messageId,
        uint seq,
        ushort offset,
        ushort total,
        ReadOnlySpan<byte> data,
        int padTo = 0,
        ReadOnlySpan<byte> fields = default,
        bool wantReport = false)
    {
        if (data.Length > ushort.MaxValue) throw new ArgumentException("FRAG payload exceeds 65535 bytes", nameof(data));
        if ((int)offset + data.Length > total) throw new ArgumentException("fragment extends past its total length", nameof(data));
        int need = FragHeaderSize + data.Length;
        int length = Math.Max(need, padTo);
        var body = new byte[length];
        body[0] = (byte)TunnelFrameType.Frag;
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(1), messageId);
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(3), seq);
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(7), offset);
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(9), total);
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(11), (ushort)data.Length);
        data.CopyTo(body.AsSpan(FragHeaderSize));
        return JoinFields(body, fields, wantReport);
    }

    /// <summary>Writes one unpadded extended FRAG frame with 32-bit offset and total into caller memory and returns its length.</summary>
    public static int BuildFragExtendedInto(Span<byte> destination, ushort messageId, uint seq, uint offset, uint total, ReadOnlySpan<byte> data)
    {
        if (data.Length > ushort.MaxValue) throw new ArgumentException("FRAG payload exceeds 65535 bytes", nameof(data));
        if (total == 0) throw new ArgumentException("extended FRAG total must be non-zero", nameof(total));
        if ((ulong)offset + (ulong)data.Length > total) throw new ArgumentException("fragment extends past its total length", nameof(data));
        int need = FragExtendedHeaderSize + data.Length;
        if (destination.Length < need) throw new ArgumentException($"destination must hold at least {need} bytes", nameof(destination));
        Span<byte> body = destination[..need];
        body[0] = (byte)TunnelFrameType.FragExtended;
        BinaryPrimitives.WriteUInt16BigEndian(body[1..], messageId);
        BinaryPrimitives.WriteUInt32BigEndian(body[3..], seq);
        BinaryPrimitives.WriteUInt32BigEndian(body[7..], offset);
        BinaryPrimitives.WriteUInt32BigEndian(body[11..], total);
        BinaryPrimitives.WriteUInt16BigEndian(body[15..], (ushort)data.Length);
        data.CopyTo(body[FragExtendedHeaderSize..]);
        return need;
    }

    /// <summary>Builds an extended FRAG frame carrying a whole message above 65535 bytes (up to 65575).</summary>
    public static byte[] BuildFragExtended(
        ushort messageId,
        uint seq,
        uint offset,
        uint total,
        ReadOnlySpan<byte> data,
        int padTo = 0,
        ReadOnlySpan<byte> fields = default,
        bool wantReport = false)
    {
        if (data.Length > ushort.MaxValue) throw new ArgumentException("FRAG payload exceeds 65535 bytes", nameof(data));
        if (total == 0) throw new ArgumentException("extended FRAG total must be non-zero", nameof(total));
        if ((ulong)offset + (ulong)data.Length > total) throw new ArgumentException("fragment extends past its total length", nameof(data));
        int need = FragExtendedHeaderSize + data.Length;
        int length = Math.Max(need, padTo);
        var body = new byte[length];
        body[0] = (byte)TunnelFrameType.FragExtended;
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(1), messageId);
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(3), seq);
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(7), offset);
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(11), total);
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(15), (ushort)data.Length);
        data.CopyTo(body.AsSpan(FragExtendedHeaderSize));
        return JoinFields(body, fields, wantReport);
    }

    /// <summary>Wraps an already-sized inner frame as a FECDATA source frame without adding padding.</summary>
    public static byte[] BuildFecData(
        uint gen,
        ushort idx,
        ReadOnlySpan<byte> inner,
        ReadOnlySpan<byte> fields = default,
        bool wantReport = false)
    {
        var body = new byte[FecDataHeaderSize + inner.Length];
        body[0] = (byte)TunnelFrameType.FecData;
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(1), gen);
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(5), idx);
        inner.CopyTo(body.AsSpan(FecDataHeaderSize));
        return JoinFields(body, fields, wantReport);
    }

    /// <summary>Builds a FECREPAIR frame, zero-padding to at least padTo bytes.</summary>
    public static byte[] BuildFecRepair(
        uint gen,
        ushort k,
        ushort e,
        uint seed,
        ReadOnlySpan<byte> coded,
        int padTo = 0,
        ReadOnlySpan<byte> fields = default,
        bool wantReport = false)
    {
        int need = FecRepairHeaderSize + coded.Length;
        int length = Math.Max(need, padTo);
        var body = new byte[length];
        body[0] = (byte)TunnelFrameType.FecRepair;
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(1), gen);
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(5), k);
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(7), e);
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(9), seed);
        coded.CopyTo(body.AsSpan(FecRepairHeaderSize));
        return JoinFields(body, fields, wantReport);
    }

    /// <summary>
    /// Builds a KEM frame: type, kind, n, idx, seed (u32 BE), data length and data,
    /// zero-padded to at least padTo bytes. The data field holds at most 255 bytes.
    /// </summary>
    public static byte[] BuildKem(
        byte kind,
        byte n,
        byte idx,
        uint seed,
        ReadOnlySpan<byte> data,
        int padTo = 0,
        ReadOnlySpan<byte> fields = default,
        bool wantReport = false)
    {
        if (data.Length > MaxKemDataLength) throw new ArgumentException("KEM data exceeds 255 bytes", nameof(data));
        int need = KemHeaderSize + data.Length;
        int length = Math.Max(need, padTo);
        var body = new byte[length];
        body[0] = (byte)TunnelFrameType.Kem;
        body[1] = kind;
        body[2] = n;
        body[3] = idx;
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(4), seed);
        body[8] = (byte)data.Length;
        data.CopyTo(body.AsSpan(KemHeaderSize));
        return JoinFields(body, fields, wantReport);
    }

    /// <summary>Builds a NACK frame with at most 255 generations, zero-padding to at least padTo bytes.</summary>
    public static byte[] BuildNack(
        ReadOnlySpan<NackEntry> entries,
        int padTo = 0,
        ReadOnlySpan<byte> fields = default,
        bool wantReport = false)
    {
        if (entries.Length > MaxNackEntries) throw new ArgumentException("NACK carries at most 255 entries", nameof(entries));
        int need = NackHeaderSize + NackEntrySize * entries.Length;
        int length = Math.Max(need, padTo);
        var body = new byte[length];
        body[0] = (byte)TunnelFrameType.Nack;
        body[1] = (byte)entries.Length;
        int offset = NackHeaderSize;
        foreach (var entry in entries)
        {
            BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(offset), entry.Gen);
            BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(offset + 4), entry.Have);
            body[offset + 6] = entry.Try;
            offset += NackEntrySize;
        }
        return JoinFields(body, fields, wantReport);
    }

    public static byte[] BuildKeepalive(int padTo = 0, ReadOnlySpan<byte> fields = default, bool wantReport = false)
    {
        var body = new byte[Math.Max(1, padTo)];
        body[0] = (byte)TunnelFrameType.Keepalive;
        return JoinFields(body, fields, wantReport);
    }

    public static byte[] BuildKeepMoved(uint sessionId, ReadOnlySpan<byte> fields = default, bool wantReport = false)
    {
        var body = new byte[6];
        body[0] = (byte)TunnelFrameType.Keepalive;
        body[1] = 1;
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(2), sessionId);
        return JoinFields(body, fields, wantReport);
    }

    public static byte[] BuildNone(int padTo = 0, ReadOnlySpan<byte> fields = default, bool wantReport = false)
    {
        var body = new byte[Math.Max(1, padTo)];
        body[0] = (byte)TunnelFrameType.None;
        return JoinFields(body, fields, wantReport);
    }

    /// <summary>Appends fields behind a framed/padded body, setting bit7 for fields and optionally bit6 (want report).</summary>
    public static byte[] JoinFields(ReadOnlySpan<byte> body, ReadOnlySpan<byte> fields, bool wantReport = false)
    {
        if (body.Length == 0) throw new ArgumentException("a tunnel body must contain at least the type byte", nameof(body));
        if (fields.Length > ushort.MaxValue) throw new ArgumentException("fields trailer exceeds 65535 bytes", nameof(fields));
        int extra = fields.Length == 0 ? 0 : fields.Length + 2;
        var output = new byte[body.Length + extra];
        body.CopyTo(output);
        byte flags = (byte)(wantReport ? FlagWant : 0);
        if (fields.Length != 0)
        {
            flags |= FlagFields;
            fields.CopyTo(output.AsSpan(body.Length));
            BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(body.Length + fields.Length), (ushort)fields.Length);
        }
        output[0] = (byte)((output[0] & TypeBits) | flags);
        return output;
    }

    public static FrameParseError TrySplitPlaintext(ReadOnlySpan<byte> plaintext, out PlaintextSplit? split)
    {
        split = null;
        if (plaintext.Length == 0) return FrameParseError.Empty;
        byte first = plaintext[0];
        ReadOnlySpan<byte> body = plaintext;
        ReadOnlySpan<byte> fields = ReadOnlySpan<byte>.Empty;
        if ((first & FlagFields) != 0)
        {
            if (plaintext.Length < 3) return FrameParseError.FieldsOutOfBounds;
            int fieldLength = BinaryPrimitives.ReadUInt16BigEndian(plaintext[^2..]);
            if (fieldLength > plaintext.Length - 3) return FrameParseError.FieldsOutOfBounds;
            fields = plaintext.Slice(plaintext.Length - 2 - fieldLength, fieldLength);
            body = plaintext[..(plaintext.Length - 2 - fieldLength)];
        }
        var frameBytes = body.ToArray();
        frameBytes[0] = (byte)(first & TypeBits);
        split = new PlaintextSplit
        {
            FirstByte = first,
            FrameBytes = frameBytes,
            FieldsBytes = fields.ToArray(),
        };
        return FrameParseError.None;
    }

    /// <summary>
    /// Zero-copy DATA view for the common unfragmented tunnel packet. Strips the
    /// optional fields trailer and returns the unpadded payload span in place.
    /// Returns false for any other type, invalid bounds, or malformed trailer.
    /// </summary>
    public static bool TryParseDataView(ReadOnlySpan<byte> plaintext, out uint sequence, out ReadOnlySpan<byte> payload)
    {
        sequence = 0;
        payload = default;
        if (plaintext.IsEmpty) return false;
        byte first = plaintext[0];
        int bodyLength = plaintext.Length;
        if ((first & FlagFields) != 0)
        {
            if (plaintext.Length < 3) return false;
            int fieldLength = BinaryPrimitives.ReadUInt16BigEndian(plaintext[^2..]);
            if (fieldLength > plaintext.Length - 3) return false;
            bodyLength = plaintext.Length - 2 - fieldLength;
            if (bodyLength == 0) return false;
        }
        if ((first & TypeBits) != (byte)TunnelFrameType.Data || bodyLength < DataHeaderSize) return false;
        ReadOnlySpan<byte> body = plaintext[..bodyLength];
        int dataLength = BinaryPrimitives.ReadUInt16BigEndian(body[1..3]);
        if (DataHeaderSize + dataLength > bodyLength) return false;
        sequence = BinaryPrimitives.ReadUInt32BigEndian(body[3..7]);
        payload = body.Slice(DataHeaderSize, dataLength);
        return true;
    }

    public static FrameParseError TryParseFrame(ReadOnlySpan<byte> body, bool wantsReport, out TunnelFrame? frame)
    {
        frame = null;
        if (body.Length == 0) return FrameParseError.Empty;
        byte type = (byte)(body[0] & TypeBits);
        switch ((TunnelFrameType)type)
        {
            case TunnelFrameType.None:
                frame = new TunnelFrame { Type = type, IsKnownType = true, WantsReport = wantsReport };
                return FrameParseError.None;
            case TunnelFrameType.AdaptiveFecSignal:
                frame = new TunnelFrame { Type = type, IsKnownType = true, WantsReport = wantsReport };
                return FrameParseError.None;
            case TunnelFrameType.Data:
            {
                if (body.Length < DataHeaderSize) return FrameParseError.TooShort;
                int n = BinaryPrimitives.ReadUInt16BigEndian(body[1..3]);
                if (DataHeaderSize + n > body.Length) return FrameParseError.Bounds;
                frame = new TunnelFrame
                {
                    Type = type,
                    IsKnownType = true,
                    WantsReport = wantsReport,
                    Seq = BinaryPrimitives.ReadUInt32BigEndian(body[3..7]),
                    Data = body.Slice(DataHeaderSize, n).ToArray(),
                };
                return FrameParseError.None;
            }
            case TunnelFrameType.Frag:
            {
                if (body.Length < FragHeaderSize) return FrameParseError.TooShort;
                ushort msgId = BinaryPrimitives.ReadUInt16BigEndian(body[1..3]);
                uint seq = BinaryPrimitives.ReadUInt32BigEndian(body[3..7]);
                ushort offset = BinaryPrimitives.ReadUInt16BigEndian(body[7..9]);
                ushort total = BinaryPrimitives.ReadUInt16BigEndian(body[9..11]);
                int n = BinaryPrimitives.ReadUInt16BigEndian(body[11..13]);
                if (FragHeaderSize + n > body.Length || (int)offset + n > total) return FrameParseError.Bounds;
                frame = new TunnelFrame
                {
                    Type = type,
                    IsKnownType = true,
                    WantsReport = wantsReport,
                    MessageId = msgId,
                    Seq = seq,
                    Offset = offset,
                    Total = total,
                    Data = body.Slice(FragHeaderSize, n).ToArray(),
                };
                return FrameParseError.None;
            }
            case TunnelFrameType.FragExtended:
            {
                if (body.Length < FragExtendedHeaderSize) return FrameParseError.TooShort;
                ushort msgId = BinaryPrimitives.ReadUInt16BigEndian(body[1..3]);
                uint seq = BinaryPrimitives.ReadUInt32BigEndian(body[3..7]);
                uint offset = BinaryPrimitives.ReadUInt32BigEndian(body[7..11]);
                uint total = BinaryPrimitives.ReadUInt32BigEndian(body[11..15]);
                int n = BinaryPrimitives.ReadUInt16BigEndian(body[15..17]);
                if (FragExtendedHeaderSize + n > body.Length || (ulong)offset + (ulong)n > total) return FrameParseError.Bounds;
                frame = new TunnelFrame
                {
                    Type = type,
                    IsKnownType = true,
                    WantsReport = wantsReport,
                    MessageId = msgId,
                    Seq = seq,
                    Offset32 = offset,
                    Total32 = total,
                    Data = body.Slice(FragExtendedHeaderSize, n).ToArray(),
                };
                return FrameParseError.None;
            }
            case TunnelFrameType.FecData:
            {
                if (body.Length < FecDataHeaderSize) return FrameParseError.TooShort;
                frame = new TunnelFrame
                {
                    Type = type,
                    IsKnownType = true,
                    WantsReport = wantsReport,
                    FecGen = BinaryPrimitives.ReadUInt32BigEndian(body[1..5]),
                    FecIdx = BinaryPrimitives.ReadUInt16BigEndian(body[5..7]),
                    // Upstream preserves the complete inner frame, including its own zero padding.
                    Data = body[FecDataHeaderSize..].ToArray(),
                };
                return FrameParseError.None;
            }
            case TunnelFrameType.FecRepair:
            {
                if (body.Length < FecRepairHeaderSize) return FrameParseError.TooShort;
                int e = BinaryPrimitives.ReadUInt16BigEndian(body[7..9]);
                if (FecRepairHeaderSize + e > body.Length) return FrameParseError.Bounds;
                frame = new TunnelFrame
                {
                    Type = type,
                    IsKnownType = true,
                    WantsReport = wantsReport,
                    FecGen = BinaryPrimitives.ReadUInt32BigEndian(body[1..5]),
                    FecK = BinaryPrimitives.ReadUInt16BigEndian(body[5..7]),
                    FecE = (ushort)e,
                    FecSeed = BinaryPrimitives.ReadUInt32BigEndian(body[9..13]),
                    Data = body.Slice(FecRepairHeaderSize, e).ToArray(),
                };
                return FrameParseError.None;
            }
            case TunnelFrameType.Kem:
            {
                if (body.Length < KemHeaderSize) return FrameParseError.TooShort;
                int n = body[8];
                if (KemHeaderSize + n > body.Length) return FrameParseError.Bounds;
                frame = new TunnelFrame
                {
                    Type = type,
                    IsKnownType = true,
                    WantsReport = wantsReport,
                    KemKind = body[1],
                    KemN = body[2],
                    KemIdx = body[3],
                    KemSeed = BinaryPrimitives.ReadUInt32BigEndian(body[4..8]),
                    Data = body.Slice(KemHeaderSize, n).ToArray(),
                };
                return FrameParseError.None;
            }
            case TunnelFrameType.Nack:
            {
                if (body.Length < NackHeaderSize) return FrameParseError.TooShort;
                int count = body[1];
                if (NackHeaderSize + NackEntrySize * count > body.Length) return FrameParseError.Bounds;
                var nacks = new NackEntry[count];
                for (int i = 0; i < count; i++)
                {
                    int offset = NackHeaderSize + NackEntrySize * i;
                    nacks[i] = new NackEntry(
                        BinaryPrimitives.ReadUInt32BigEndian(body[offset..(offset + 4)]),
                        BinaryPrimitives.ReadUInt16BigEndian(body[(offset + 4)..(offset + 6)]),
                        body[offset + 6]);
                }
                frame = new TunnelFrame
                {
                    Type = type,
                    IsKnownType = true,
                    WantsReport = wantsReport,
                    Nacks = nacks,
                };
                return FrameParseError.None;
            }
            case TunnelFrameType.Keepalive:
            {
                bool moved = body.Length >= 6 && body[1] == 1;
                frame = new TunnelFrame
                {
                    Type = type,
                    IsKnownType = true,
                    WantsReport = wantsReport,
                    IsKeepMoved = moved,
                    KeepaliveSessionId = moved ? BinaryPrimitives.ReadUInt32BigEndian(body[2..6]) : 0,
                };
                return FrameParseError.None;
            }
            default:
            {
                var copy = body.ToArray();
                copy[0] = (byte)(copy[0] & TypeBits);
                frame = new TunnelFrame { Type = type, IsKnownType = false, WantsReport = wantsReport, Body = copy };
                return FrameParseError.None;
            }
        }
    }

    /// <summary>
    /// Splits fields first (unknown frame types still preserve the fields) and then parses the frame.
    /// Short frame forms 0x13–0x16 are treated as unknown types here for callers that have no
    /// Cap312 context; never throws.
    /// </summary>
    public static ParsedPlaintext ParsePlaintext(ReadOnlySpan<byte> plaintext) => ParsePlaintext(plaintext, null);

    /// <summary>
    /// Splits fields and parses a frame. When <paramref name="shortContext"/> is supplied, short
    /// forms 0x13–0x16 are dispatched to <see cref="ShortFrameCodec.TryParseFrame"/>; without a
    /// context they keep the old unknown-frame behavior of <see cref="ParsePlaintext(ReadOnlySpan{byte})"/>.
    /// </summary>
    public static ParsedPlaintext ParsePlaintext(ReadOnlySpan<byte> plaintext, ShortFrameParseContext? shortContext)
    {
        var splitError = TrySplitPlaintext(plaintext, out var split);
        if (splitError != FrameParseError.None) return new ParsedPlaintext { Error = splitError };
        FrameParseError frameError;
        TunnelFrame? frame;
        if (shortContext != null && ShortFrameCodec.IsShortFormType(split!.Type))
            frameError = ShortFrameCodec.TryParseFrame(split.FrameBytes, split.WantsReport, shortContext, out frame);
        else
            frameError = TryParseFrame(split!.FrameBytes, split.WantsReport, out frame);
        return new ParsedPlaintext { Error = frameError, Split = split, Frame = frame };
    }
}
