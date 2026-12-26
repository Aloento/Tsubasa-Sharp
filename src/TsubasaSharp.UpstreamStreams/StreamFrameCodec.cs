using System.Buffers.Binary;

namespace TsubasaSharp.UpstreamStreams;

/// <summary>Decoding of single stream-layer frames. Packet placement rules live in StreamPacket.</summary>
public static class StreamFrameCodec
{
    /// <summary>Decodes exactly one frame; reports must stand alone (TALLY/GONE/AGAIN/WAYS/COPY are valid here).</summary>
    public static StreamFrame Decode(ReadOnlySpan<byte> encoded)
    {
        if (encoded.IsEmpty) throw new StreamWireException("stream: frame truncated");
        bool reports = IsReportType(encoded[0]);
        WireReader reader = new(encoded);
        List<StreamFrame> frames = new(2);
        ParseFrames(ref reader, reports, frames);
        if (frames.Count != 1) throw new StreamWireException("stream: frame truncated");
        return frames[0];
    }

    internal static bool IsReportType(byte type) =>
        type == (byte)StreamFrameType.Tally || type == (byte)StreamFrameType.Gone ||
        type == (byte)StreamFrameType.Again || type == (byte)StreamFrameType.Ways ||
        type == (byte)StreamFrameType.Copy;

    internal static void ParseFrames(ref WireReader reader, bool reportsOnly, List<StreamFrame> frames, ulong packetNumber = 0)
    {
        while (reader.Remaining > 0)
            ReadOne(ref reader, reportsOnly, frames, packetNumber);
    }

    private static void ReadOne(ref WireReader reader, bool reportsOnly, List<StreamFrame> frames, ulong packetNumber)
    {
        byte type = reader.ReadByte();
        bool isReport = IsReportType(type);
        if (isReport != reportsOnly)
            throw new StreamWireException("stream: a frame in the wrong part of its packet");

        // LAST carries a STREAM frame with no length and ends with the member's index and
        // 16-bit stripe offset. The payload runs to three bytes before the end of the packet.
        if ((type & 0xFC) == (byte)StreamFrameType.Last)
        {
            bool fin = (type & 0x01) != 0;
            bool brief = (type & (byte)StreamFrameType.FlagBrief) != 0;
            ulong id = reader.ReadUvarint();
            ulong offset = reader.ReadUvarint();
            if (reader.Remaining < 3) throw WireReader.Truncated();
            int dataLength = reader.Remaining - 3;
            ReadOnlySpan<byte> data = reader.ReadBytes(dataLength);
            ReadOnlySpan<byte> tail = reader.ReadBytes(3);
            frames.Add(new StreamDataFrame(id, offset, data.ToArray(), fin));
            frames.Add(new MemberFrame(tail[0], BinaryPrimitives.ReadUInt16BigEndian(tail[1..])) { Brief = brief });
            return;
        }

        // LREPAIR is the compact Cap312 repair form: a three-byte backward distance from
        // the enclosing packet number, 16-bit span, 8-bit k-1, and a 16-bit repair ordinal.
        if ((type & 0xFC) == (byte)StreamFrameType.LastRepair)
        {
            bool uncut = (type & (byte)StreamFrameType.FlagUncut) != 0;
            bool brief = (type & (byte)StreamFrameType.FlagBrief) != 0;
            ReadOnlySpan<byte> head = reader.ReadBytes(8);
            ulong back = ((ulong)head[0] << 16) | ((ulong)head[1] << 8) | head[2];
            ulong span = BinaryPrimitives.ReadUInt16BigEndian(head[3..]);
            ulong k = (ulong)head[5] + 1;
            uint ordinal = BinaryPrimitives.ReadUInt16BigEndian(head[6..]);
            uint seed = StreamFec.RepairSeed(unchecked((int)ordinal));
            byte[] coded = reader.ReadBytes(reader.Remaining).ToArray();
            ulong first = packetNumber - Math.Min(back, packetNumber);
            if (uncut)
                frames.Add(new WholeRepairFrame(first, span, k, seed, coded) { Brief = brief });
            else
                frames.Add(new RepairFrame(first, span, k, seed, coded) { Brief = brief });
            return;
        }

        switch ((StreamFrameType)type)
        {
            case StreamFrameType.Stream:
            {
                byte flags = reader.ReadByte();
                bool fin = (flags & StreamProtocol.FlagFin) != 0;
                ulong id = reader.ReadUvarint();
                ulong offset = reader.ReadUvarint();
                ulong length = reader.ReadUvarint();
                if (length > (ulong)reader.Remaining) throw WireReader.Truncated();
                ReadOnlySpan<byte> data = reader.ReadBytes((int)length);
                frames.Add(new StreamDataFrame(id, offset, data.ToArray(), fin));
                return;
            }
            case StreamFrameType.MaxData:
            {
                ulong id = reader.ReadUvarint();
                ulong maximum = reader.ReadUvarint();
                frames.Add(new MaxDataFrame(id, maximum));
                return;
            }
            case StreamFrameType.Reset:
            {
                ulong id = reader.ReadUvarint();
                byte code = reader.ReadByte();
                frames.Add(new ResetFrame(id, code));
                return;
            }
            case StreamFrameType.Open:
            {
                ulong id = reader.ReadUvarint();
                byte length = reader.ReadByte();
                string address = reader.ReadUtf8(length);
                frames.Add(new OpenFrame(id, address));
                return;
            }
            case StreamFrameType.Ping:
                frames.Add(new PingFrame());
                return;
            case StreamFrameType.Repair:
            {
                ulong first = reader.ReadUvarint();
                ulong span = reader.ReadUvarint();
                ulong k = reader.ReadUvarint();
                uint seed = reader.ReadUInt32BigEndian();
                byte[] coded = ReadCoded(ref reader);
                frames.Add(new RepairFrame(first, span, k, seed, coded));
                return;
            }
            case StreamFrameType.BriefRepair:
            {
                ulong first = reader.ReadUvarint();
                ulong span = reader.ReadUvarint();
                ulong encodedK = reader.ReadUvarint();
                bool uncut = (encodedK & 1UL) != 0;
                ulong k = encodedK >> 1;
                uint seed = reader.ReadUInt32BigEndian();
                byte[] coded = ReadCoded(ref reader);
                StreamFrame repaired = uncut
                    ? new WholeRepairFrame(first, span, k, seed, coded) { Brief = true }
                    : new RepairFrame(first, span, k, seed, coded) { Brief = true };
                frames.Add(repaired);
                return;
            }
            case StreamFrameType.WholeRepair:
            {
                ulong first = reader.ReadUvarint();
                ulong span = reader.ReadUvarint();
                ulong k = reader.ReadUvarint();
                uint seed = reader.ReadUInt32BigEndian();
                byte[] coded = ReadCoded(ref reader);
                frames.Add(new WholeRepairFrame(first, span, k, seed, coded));
                return;
            }
            case StreamFrameType.AckFrequency:
            {
                ulong sequence = reader.ReadUvarint();
                ulong every = reader.ReadUvarint();
                ulong delay = reader.ReadUvarint();
                frames.Add(new AckFrequencyFrame(sequence, every, delay));
                return;
            }
            case StreamFrameType.Datagram:
            {
                ulong id = reader.ReadUvarint();
                ulong length = reader.ReadUvarint();
                if (length > (ulong)reader.Remaining) throw WireReader.Truncated();
                ReadOnlySpan<byte> data = reader.ReadBytes((int)length);
                frames.Add(new DatagramFrame(id, data.ToArray()));
                return;
            }
            case StreamFrameType.Member:
            {
                ulong index = reader.ReadUvarint();
                ulong offset = reader.ReadUvarint();
                frames.Add(new MemberFrame(index, offset));
                return;
            }
            case StreamFrameType.BriefMember:
            {
                ulong index = reader.ReadUvarint();
                ulong offset = reader.ReadUvarint();
                frames.Add(new MemberFrame(index, offset) { Brief = true });
                return;
            }
            case StreamFrameType.Tally:
                frames.Add(TallyFrame.Decode(ref reader));
                return;
            case StreamFrameType.Windows:
            {
                ulong streamWindow = reader.ReadUvarint();
                ulong connectionWindow = reader.ReadUvarint();
                frames.Add(new WindowsFrame(streamWindow, connectionWindow));
                return;
            }
            case StreamFrameType.Gone:
                frames.Add(new GoneFrame());
                return;
            case StreamFrameType.Again:
                frames.Add(new AgainFrame(reader.ReadUvarint()));
                return;
            case StreamFrameType.Ways:
            {
                ulong count = reader.ReadUvarint();
                if (count > (ulong)(reader.Remaining / 2)) throw WireReader.Truncated();
                WaysProgress[] progress = new WaysProgress[(int)count];
                for (int i = 0; i < progress.Length; i++)
                {
                    byte path = reader.ReadByte();
                    progress[i] = new WaysProgress(path, reader.ReadUvarint());
                }
                frames.Add(new WaysFrame(progress));
                return;
            }
            case StreamFrameType.Copy:
                frames.Add(new CopyFrame());
                return;
            default:
                throw new StreamWireException("stream: unknown frame type");
        }
    }

    private static byte[] ReadCoded(ref WireReader reader)
    {
        ulong declared = reader.ReadUvarint();
        int take = (int)Math.Min(declared, 1UL << 16);
        if (take > reader.Remaining) throw WireReader.Truncated();
        return reader.ReadBytes(take).ToArray();
    }
}
