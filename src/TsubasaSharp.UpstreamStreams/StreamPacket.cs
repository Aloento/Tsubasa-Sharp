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

    private StreamPacket(IReadOnlyList<StreamFrame> reportFrames, ulong packetNumber, ulong below, IReadOnlyList<StreamFrame> frames)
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
        OwnPart = packetNumber == 0 ? encoded : encoded[ReportPartLength(encoded)..];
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
        ulong packetNumber = reader.ReadUvarint();
        ulong below = reader.ReadUvarint();
        if (packetNumber == 0) throw WireReader.Truncated();
        List<StreamFrame> frames = new();
        StreamFrameCodec.ParseFrames(ref reader, false, frames);
        return new StreamPacket(reports, packetNumber, below, frames);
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
