namespace TsubasaSharp.UpstreamStreams;

/// <summary>
/// One upstream stream-layer packet: an optional report part followed by an optional numbered own part.
/// Report-only packets have PacketNumber 0 and no Below. Reports are TALLY or GONE only; the own part
/// never carries either. Parsing enforces exactly the checks of upstream parsePacketInto.
/// </summary>
public sealed class StreamPacket
{
    public ulong PacketNumber { get; }
    public ulong Below { get; }
    public IReadOnlyList<StreamFrame> ReportFrames { get; }
    public IReadOnlyList<StreamFrame> Frames { get; }
    public bool IsReportOnly => PacketNumber == 0;
    public byte[] OwnPart { get; }

    private StreamPacket(IReadOnlyList<StreamFrame> reportFrames, ulong packetNumber, ulong below, IReadOnlyList<StreamFrame> frames,
        ReadOnlyMemory<byte>? originalOwnPart = null)
    {
        if (packetNumber == 0 && frames.Count != 0)
            throw new ArgumentException("a report-only packet cannot carry own frames", nameof(frames));
        foreach (StreamFrame report in reportFrames)
        {
            if (!report.IsReport) throw new ArgumentException("the report part only carries TALLY or GONE", nameof(reportFrames));
        }
        foreach (StreamFrame frame in frames)
        {
            if (frame.IsReport) throw new ArgumentException("the own part cannot carry a report", nameof(frames));
        }
        ReportFrames = reportFrames;
        PacketNumber = packetNumber;
        Below = below;
        Frames = frames;
        byte[] encoded = Encode();
        // A compact LAST packet decodes to ordinary STREAM/MEMBER frames. Its original bytes are
        // the FEC source symbol on the wire, so re-encoding those frames would not match the
        // sender's repair equations. Preserve the numbered slice exactly as it arrived.
        OwnPart = packetNumber == 0 ? encoded : originalOwnPart?.ToArray() ?? encoded[ReportPartLength(encoded)..];
    }

    public static StreamPacket Create(ulong packetNumber, ulong below, IReadOnlyList<StreamFrame> frames)
        => new(Array.Empty<StreamFrame>(), packetNumber, below, frames);

    public static StreamPacket CreateReport(IReadOnlyList<StreamFrame> reportFrames)
        => new(reportFrames, 0, 0, Array.Empty<StreamFrame>());

    public static StreamPacket ReportOnly(params StreamFrame[] reportFrames)
        => new(reportFrames, 0, 0, Array.Empty<StreamFrame>());

    /// <summary>Encodes the packet as upstream append helpers lay it out (report part first).</summary>
    public byte[] Encode()
    {
        WireWriter writer = new();
        if (ReportFrames.Count > 0 || PacketNumber == 0)
        {
            WireWriter reports = new();
            foreach (StreamFrame frame in ReportFrames) frame.EncodeTo(reports);
            writer.WriteByte(0);
            writer.WriteUvarint((ulong)reports.Length);
            writer.WriteBytes(reports.WrittenSpan);
        }
        if (PacketNumber != 0)
        {
            writer.WriteUvarint(PacketNumber);
            writer.WriteUvarint(Below);
            foreach (StreamFrame frame in Frames) frame.EncodeTo(writer);
        }
        return writer.ToArray();
    }

    /// <summary>Parses one packet with the exact structural rules of upstream parsePacketInto.</summary>
    public static StreamPacket Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) throw WireReader.Truncated();
        WireReader reader = new(bytes);
        List<StreamFrame> reports = new();
        if (bytes[0] == 0)
        {
            reader.ReadByte();
            ulong reportLength = reader.ReadUvarint();
            if (reportLength > (ulong)reader.Remaining) throw WireReader.Truncated();
            WireReader reportReader = reader.Slice((int)reportLength);
            StreamFrameCodec.ParseFrames(ref reportReader, true, reports);
            if (reader.Remaining == 0) return new StreamPacket(reports, 0, 0, Array.Empty<StreamFrame>());
        }
        int numberedStart = bytes.Length - reader.Remaining;
        ulong packetNumber = reader.ReadUvarint();
        ulong below = reader.ReadUvarint();
        if (packetNumber == 0) throw WireReader.Truncated();
        List<StreamFrame> frames = new();
        StreamFrameCodec.ParseFrames(ref reader, false, frames, packetNumber);
        return new StreamPacket(reports, packetNumber, below, frames, bytes[numberedStart..].ToArray());
    }

    /// <summary>
    /// Rewrites a body whose last frame is a STREAM into the compact LAST form with the
    /// member index and 16-bit stripe offset appended. Returns false when the body does not
    /// end in one STREAM frame or the member position does not fit; callers then retain the
    /// explicit STREAM and MEMBER frames. The caller controls capability gating.
    /// </summary>
    internal static bool TryEncodeLastMember(
        ReadOnlySpan<byte> framesBody,
        byte memberIndex,
        ushort memberOffset,
        bool brief,
        out byte[] encoded)
    {
        encoded = Array.Empty<byte>();
        try
        {
            WireReader reader = new(framesBody);
            List<StreamFrame> frames = new();
            StreamFrameCodec.ParseFrames(ref reader, false, frames);
            if (frames.Count == 0 || frames[^1] is not StreamDataFrame data) return false;
            WireWriter writer = new();
            for (int i = 0; i < frames.Count - 1; i++) frames[i].EncodeTo(writer);
            byte type = (byte)((byte)StreamFrameType.Last | (data.Fin ? 0x01 : 0x00)
                | (brief ? (byte)StreamFrameType.FlagBrief : 0));
            writer.WriteByte(type);
            writer.WriteUvarint(data.StreamId);
            writer.WriteUvarint(data.Offset);
            writer.WriteBytes(data.Data.Span);
            writer.WriteByte(memberIndex);
            writer.WriteByte((byte)(memberOffset >> 8));
            writer.WriteByte((byte)memberOffset);
            encoded = writer.ToArray();
            return true;
        }
        catch (StreamWireException)
        {
            return false;
        }
    }

    private static int ReportPartLength(ReadOnlySpan<byte> encoded)
    {
        if (encoded.IsEmpty || encoded[0] != 0) return 0;
        WireReader reader = new(encoded);
        reader.ReadByte();
        ulong length = reader.ReadUvarint();
        return checked(1 + Uvarint.EncodedLength(length) + (int)length);
    }
}
