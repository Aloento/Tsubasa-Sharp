namespace TsubasaSharp.UpstreamStreams;

/// <summary>Decoding of single stream-layer frames. Packet placement rules live in StreamPacket.</summary>
public static class StreamFrameCodec
{
    /// <summary>Decodes exactly one frame; reports must stand alone (TALLY/GONE are valid here).</summary>
    public static StreamFrame Decode(ReadOnlySpan<byte> encoded)
    {
        if (encoded.IsEmpty) throw new StreamWireException("stream: frame truncated");
        bool reports = encoded[0] == (byte)StreamFrameType.Tally || encoded[0] == (byte)StreamFrameType.Gone;
        WireReader reader = new(encoded);
        List<StreamFrame> frames = new(1);
        ParseFrames(ref reader, reports, frames);
        if (frames.Count != 1) throw new StreamWireException("stream: frame truncated");
        return frames[0];
    }

    internal static void ParseFrames(ref WireReader reader, bool reportsOnly, List<StreamFrame> frames)
    {
        while (reader.Remaining > 0)
            frames.Add(ReadOne(ref reader, reportsOnly));
    }

    private static StreamFrame ReadOne(ref WireReader reader, bool reportsOnly)
    {
        byte type = reader.ReadByte();
        bool isReport = type == (byte)StreamFrameType.Tally || type == (byte)StreamFrameType.Gone;
        if (isReport != reportsOnly)
            throw new StreamWireException("stream: a frame in the wrong part of its packet");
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
                return new StreamDataFrame(id, offset, data.ToArray(), fin);
            }
            case StreamFrameType.MaxData:
            {
                ulong id = reader.ReadUvarint();
                ulong maximum = reader.ReadUvarint();
                return new MaxDataFrame(id, maximum);
            }
            case StreamFrameType.Reset:
            {
                ulong id = reader.ReadUvarint();
                byte code = reader.ReadByte();
                return new ResetFrame(id, code);
            }
            case StreamFrameType.Open:
            {
                ulong id = reader.ReadUvarint();
                byte length = reader.ReadByte();
                string address = reader.ReadUtf8(length);
                return new OpenFrame(id, address);
            }
            case StreamFrameType.Ping:
                return new PingFrame();
            case StreamFrameType.WholeRepair:
            {
                ulong first = reader.ReadUvarint();
                ulong span = reader.ReadUvarint();
                ulong k = reader.ReadUvarint();
                uint seed = reader.ReadUInt32BigEndian();
                ulong length = reader.ReadUvarint();
                int take = (int)Math.Min(length, 1UL << 16);
                if (take > reader.Remaining) throw WireReader.Truncated();
                ReadOnlySpan<byte> coded = reader.ReadBytes((int)take);
                return new WholeRepairFrame(first, span, k, seed, coded.ToArray());
            }
            case StreamFrameType.AckFrequency:
            {
                ulong sequence = reader.ReadUvarint();
                ulong every = reader.ReadUvarint();
                ulong delay = reader.ReadUvarint();
                return new AckFrequencyFrame(sequence, every, delay);
            }
            case StreamFrameType.Datagram:
            {
                ulong id = reader.ReadUvarint();
                ulong length = reader.ReadUvarint();
                if (length > (ulong)reader.Remaining) throw WireReader.Truncated();
                ReadOnlySpan<byte> data = reader.ReadBytes((int)length);
                return new DatagramFrame(id, data.ToArray());
            }
            case StreamFrameType.Member:
            {
                ulong index = reader.ReadUvarint();
                ulong offset = reader.ReadUvarint();
                return new MemberFrame(index, offset);
            }
            case StreamFrameType.Tally:
                return TallyFrame.Decode(ref reader);
            case StreamFrameType.Windows:
            {
                ulong streamWindow = reader.ReadUvarint();
                ulong connectionWindow = reader.ReadUvarint();
                return new WindowsFrame(streamWindow, connectionWindow);
            }
            case StreamFrameType.Gone:
                return new GoneFrame();
            default:
                throw new StreamWireException("stream: unknown frame type");
        }
    }
}
