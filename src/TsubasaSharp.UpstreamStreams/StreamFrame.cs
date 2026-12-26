using System.Text;

namespace TsubasaSharp.UpstreamStreams;

/// <summary>One frame of the upstream stream layer. Instances are immutable records.</summary>
public abstract record StreamFrame
{
    public abstract StreamFrameType Type { get; }

    /// <summary>True for the frames that can appear in the report part of a packet.</summary>
    public bool IsReport => Type is StreamFrameType.Tally or StreamFrameType.Gone
        or StreamFrameType.Again or StreamFrameType.Ways or StreamFrameType.Copy;

    /// <summary>Encodes exactly this frame (no packet header).</summary>
    public byte[] Encode()
    {
        WireWriter writer = new();
        EncodeTo(writer);
        return writer.ToArray();
    }

    internal abstract void EncodeTo(WireWriter writer);
}

/// <summary>STREAM = 0x01 | flags u8 (bit 0 FIN) | id uv | off uv | len uv | data.</summary>
public sealed record StreamDataFrame(ulong StreamId, ulong Offset, ReadOnlyMemory<byte> Data, bool Fin = false) : StreamFrame
{
    public override StreamFrameType Type => StreamFrameType.Stream;
    public int DataLength => Data.Length;

    internal override void EncodeTo(WireWriter writer)
    {
        writer.WriteByte((byte)StreamFrameType.Stream);
        writer.WriteByte(Fin ? StreamProtocol.FlagFin : (byte)0);
        writer.WriteUvarint(StreamId);
        writer.WriteUvarint(Offset);
        writer.WriteUvarint((ulong)Data.Length);
        writer.WriteBytes(Data.Span);
    }
}

/// <summary>MAXDATA = 0x03 | id uv (0 means the whole connection) | max uv.</summary>
public sealed record MaxDataFrame(ulong StreamId, ulong Maximum) : StreamFrame
{
    public override StreamFrameType Type => StreamFrameType.MaxData;

    internal override void EncodeTo(WireWriter writer)
    {
        writer.WriteByte((byte)StreamFrameType.MaxData);
        writer.WriteUvarint(StreamId);
        writer.WriteUvarint(Maximum);
    }
}

/// <summary>RESET = 0x04 | id uv | code u8.</summary>
public sealed record ResetFrame(ulong StreamId, byte Code) : StreamFrame
{
    public override StreamFrameType Type => StreamFrameType.Reset;

    internal override void EncodeTo(WireWriter writer)
    {
        writer.WriteByte((byte)StreamFrameType.Reset);
        writer.WriteUvarint(StreamId);
        writer.WriteByte(Code);
    }
}

/// <summary>OPEN = 0x05 | id uv | alen u8 | addr[alen]; addr is UTF-8 on the wire.</summary>
public sealed record OpenFrame(ulong StreamId, string Address) : StreamFrame
{
    public override StreamFrameType Type => StreamFrameType.Open;

    internal override void EncodeTo(WireWriter writer)
    {
        byte[] address = Encoding.UTF8.GetBytes(Address);
        if (address.Length > StreamProtocol.MaxOpenAddressBytes)
            throw new ArgumentOutOfRangeException(nameof(Address), "an OPEN address may hold at most 255 UTF-8 bytes");
        writer.WriteByte((byte)StreamFrameType.Open);
        writer.WriteUvarint(StreamId);
        writer.WriteByte((byte)address.Length);
        writer.WriteBytes(address);
    }
}

public sealed record PingFrame : StreamFrame
{
    public override StreamFrameType Type => StreamFrameType.Ping;
    internal override void EncodeTo(WireWriter writer) => writer.WriteByte((byte)StreamFrameType.Ping);
}

/// <summary>
/// WREPAIR = 0x14 | first uv | span uv | k uv | seed u32 BE | len uv | coded[len].
/// Each source symbol is one complete numbered packet rather than one half of a packet.
/// A brief whole-coded repair uses the shared 0x11 form with an odd source count.
/// </summary>
public sealed record WholeRepairFrame(ulong First, ulong Span, ulong K, uint Seed, ReadOnlyMemory<byte> Coded) : StreamFrame
{
    /// <summary>True when part of a datagram/brief stripe rather than a bulk data stripe.</summary>
    public bool Brief { get; init; }

    public override StreamFrameType Type => StreamFrameType.WholeRepair;

    internal override void EncodeTo(WireWriter writer)
    {
        writer.WriteByte(Brief ? (byte)StreamFrameType.BriefRepair : (byte)StreamFrameType.WholeRepair);
        writer.WriteUvarint(First);
        writer.WriteUvarint(Span);
        writer.WriteUvarint(Brief ? (K << 1) | 1UL : K);
        writer.WriteUInt32BigEndian(Seed);
        writer.WriteUvarint((ulong)Coded.Length);
        writer.WriteBytes(Coded.Span);
    }
}

/// <summary>
/// REPAIR = 0x07 | first uv | span uv | k uv | seed u32 BE | len uv | coded[len].
/// Sources are two halves per numbered packet; a brief half-coded repair uses 0x11 with an
/// even doubled source count. These are wire forms a latest receiver can be sent at any time.
/// </summary>
public sealed record RepairFrame(ulong First, ulong Span, ulong K, uint Seed, ReadOnlyMemory<byte> Coded) : StreamFrame
{
    public bool Brief { get; init; }
    public override StreamFrameType Type => StreamFrameType.Repair;

    internal override void EncodeTo(WireWriter writer)
    {
        writer.WriteByte(Brief ? (byte)StreamFrameType.BriefRepair : (byte)StreamFrameType.Repair);
        writer.WriteUvarint(First);
        writer.WriteUvarint(Span);
        writer.WriteUvarint(Brief ? K << 1 : K);
        writer.WriteUInt32BigEndian(Seed);
        writer.WriteUvarint((ulong)Coded.Length);
        writer.WriteBytes(Coded.Span);
    }
}

/// <summary>ACKFREQ = 0x09 | seq uv | every uv | delay-us uv (upstream frame fields id/max/off).</summary>
public sealed record AckFrequencyFrame(ulong Sequence, ulong Every, ulong DelayMicroseconds) : StreamFrame
{
    public override StreamFrameType Type => StreamFrameType.AckFrequency;

    internal override void EncodeTo(WireWriter writer)
    {
        writer.WriteByte((byte)StreamFrameType.AckFrequency);
        writer.WriteUvarint(Sequence);
        writer.WriteUvarint(Every);
        writer.WriteUvarint(DelayMicroseconds);
    }
}

/// <summary>DATAGRAM = 0x0A | stream uv | len uv | data[len], sent once.</summary>
public sealed record DatagramFrame(ulong StreamId, ReadOnlyMemory<byte> Data) : StreamFrame
{
    public override StreamFrameType Type => StreamFrameType.Datagram;

    internal override void EncodeTo(WireWriter writer)
    {
        writer.WriteByte((byte)StreamFrameType.Datagram);
        writer.WriteUvarint(StreamId);
        writer.WriteUvarint((ulong)Data.Length);
        writer.WriteBytes(Data.Span);
    }
}

/// <summary>MEMBER = 0x0B | index uv | off uv; the brief form 0x10 has the same fields.</summary>
public sealed record MemberFrame(ulong Index, ulong Offset) : StreamFrame
{
    public bool Brief { get; init; }
    public override StreamFrameType Type => StreamFrameType.Member;

    internal override void EncodeTo(WireWriter writer)
    {
        writer.WriteByte(Brief ? (byte)StreamFrameType.BriefMember : (byte)StreamFrameType.Member);
        writer.WriteUvarint(Index);
        writer.WriteUvarint(Offset);
    }
}

/// <summary>WINDOWS = 0x0E | stream uv | conn uv: per-stream window, then connection-wide window.</summary>
public sealed record WindowsFrame(ulong StreamWindow, ulong ConnectionWindow) : StreamFrame
{
    public override StreamFrameType Type => StreamFrameType.Windows;

    internal override void EncodeTo(WireWriter writer)
    {
        writer.WriteByte((byte)StreamFrameType.Windows);
        writer.WriteUvarint(StreamWindow);
        writer.WriteUvarint(ConnectionWindow);
    }
}

public sealed record GoneFrame : StreamFrame
{
    public override StreamFrameType Type => StreamFrameType.Gone;
    internal override void EncodeTo(WireWriter writer) => writer.WriteByte((byte)StreamFrameType.Gone);
}

/// <summary>AGAIN = 0x12 | thousandths uv; a report-part estimate of repeated loss.</summary>
public sealed record AgainFrame(ulong Permille) : StreamFrame
{
    public override StreamFrameType Type => StreamFrameType.Again;
    internal override void EncodeTo(WireWriter writer)
    {
        writer.WriteByte((byte)StreamFrameType.Again);
        writer.WriteUvarint(Permille);
    }
}

/// <summary>One path's progress entry in a WAYS report.</summary>
public readonly record struct WaysProgress(byte PathId, ulong OldestOutstanding);

/// <summary>WAYS = 0x13 | count uv | (path u8 | oldest uv)*; a report-part path arrival snapshot.</summary>
public sealed record WaysFrame(IReadOnlyList<WaysProgress> Paths) : StreamFrame
{
    public override StreamFrameType Type => StreamFrameType.Ways;
    internal override void EncodeTo(WireWriter writer)
    {
        writer.WriteByte((byte)StreamFrameType.Ways);
        writer.WriteUvarint((ulong)Paths.Count);
        for (int i = 0; i < Paths.Count; i++)
        {
            writer.WriteByte(Paths[i].PathId);
            writer.WriteUvarint(Paths[i].OldestOutstanding);
        }
    }
}

/// <summary>COPY = 0x15; a report-part marker that a packet also went by its stripe's path.</summary>
public sealed record CopyFrame : StreamFrame
{
    public override StreamFrameType Type => StreamFrameType.Copy;
    internal override void EncodeTo(WireWriter writer) => writer.WriteByte((byte)StreamFrameType.Copy);
}

/// <summary>Gap-relative stripe entry in a TALLY report. Whole entries carry no counts.</summary>
public readonly record struct TallyStripe(ulong First, bool Whole, int Packets, int Repairs)
{
    public static TallyStripe WholeStripe(ulong first) => new(first, true, 0, 0);
}

/// <summary>
/// TALLY = 0x0D | largest uv | largest+1-settled uv | largest+1-next uv | (n<<1|more) uv | stripes.
/// Each stripe is gap uv then either 0 (whole) or packets+1 uv and repairs uv. The report is a
/// complete snapshot, never numbered, and only legal in the report part of a packet.
/// </summary>
public sealed record TallyFrame(ulong Largest, ulong Settled, ulong Next, IReadOnlyList<TallyStripe> Stripes, bool More = false) : StreamFrame
{
    public override StreamFrameType Type => StreamFrameType.Tally;

    internal static TallyFrame Decode(ref WireReader reader)
    {
        ulong largest = reader.ReadUvarint();
        ulong settledFromTop = reader.ReadUvarint();
        ulong nextFromTop = reader.ReadUvarint();
        ulong nAndMore = reader.ReadUvarint();
        ulong top = unchecked(largest + 1);
        if (settledFromTop > top || nextFromTop > top || (nAndMore >> 1) > (ulong)StreamProtocol.MaxTallyStripesNamed)
            throw WireReader.Truncated();
        int n = (int)(nAndMore >> 1);
        bool more = (nAndMore & 1) != 0;
        TallyStripe[] stripes = new TallyStripe[n];
        ulong prev = largest;
        for (int i = 0; i < n; i++)
        {
            ulong gap = reader.ReadUvarint();
            ulong first;
            if (i == 0 && gap <= prev)
                first = prev - gap;
            else if (i > 0 && gap > 0 && gap <= largest - prev)
                first = prev + gap;
            else
                throw WireReader.Truncated();
            prev = first;
            ulong status = reader.ReadUvarint();
            bool whole;
            int packets = 0;
            int repairs = 0;
            if (status == 0)
            {
                whole = true;
            }
            else
            {
                whole = false;
                ulong repairCount = reader.ReadUvarint();
                if (status - 1 > (ulong)StreamProtocol.StripeMax || repairCount > (ulong)StreamProtocol.StripeRepairsMax)
                    throw WireReader.Truncated();
                packets = (int)(status - 1);
                repairs = (int)repairCount;
            }
            if (first == 0) throw WireReader.Truncated();
            stripes[i] = new TallyStripe(first, whole, packets, repairs);
        }
        return new TallyFrame(largest, unchecked(top - settledFromTop), unchecked(top - nextFromTop), stripes, more);
    }

    internal override void EncodeTo(WireWriter writer)
    {
        ValidateForEncode();
        writer.WriteByte((byte)StreamFrameType.Tally);
        writer.WriteUvarint(Largest);
        writer.WriteUvarint(unchecked(Largest + 1 - Settled));
        writer.WriteUvarint(unchecked(Largest + 1 - Next));
        writer.WriteUvarint(((ulong)Stripes.Count << 1) | (More ? 1UL : 0UL));
        ulong prev = Largest;
        for (int i = 0; i < Stripes.Count; i++)
        {
            TallyStripe stripe = Stripes[i];
            writer.WriteUvarint(i == 0 ? prev - stripe.First : stripe.First - prev);
            prev = stripe.First;
            if (stripe.Whole)
            {
                writer.WriteByte(0);
            }
            else
            {
                writer.WriteUvarint((ulong)stripe.Packets + 1);
                writer.WriteUvarint((ulong)stripe.Repairs);
            }
        }
    }

    private void ValidateForEncode()
    {
        ulong top = unchecked(Largest + 1);
        if (unchecked(top - Settled) > top || unchecked(top - Next) > top)
            throw new ArgumentOutOfRangeException(nameof(Settled), "settled and next must be at or below largest+1");
        if (Stripes.Count > StreamProtocol.MaxTallyStripesNamed)
            throw new ArgumentOutOfRangeException(nameof(Stripes), "a TALLY names at most 32 stripes");
        ulong prev = Largest;
        for (int i = 0; i < Stripes.Count; i++)
        {
            TallyStripe stripe = Stripes[i];
            if (stripe.First == 0 || stripe.First > Largest)
                throw new ArgumentOutOfRangeException(nameof(Stripes), "stripe first packet must be in 1..largest");
            if (i == 0)
            {
                if (stripe.First > prev) throw new ArgumentOutOfRangeException(nameof(Stripes));
            }
            else if (stripe.First <= prev)
            {
                throw new ArgumentOutOfRangeException(nameof(Stripes), "stripe first packets must strictly increase");
            }
            prev = stripe.First;
            if (stripe.Whole)
            {
                if (stripe.Packets != 0 || stripe.Repairs != 0)
                    throw new ArgumentOutOfRangeException(nameof(Stripes), "a whole stripe carries no counts");
            }
            else if (stripe.Packets < 0 || stripe.Packets > StreamProtocol.StripeMax || stripe.Repairs < 0 || stripe.Repairs > StreamProtocol.StripeRepairsMax)
            {
                throw new ArgumentOutOfRangeException(nameof(Stripes), "stripe counts exceed the upstream bounds");
            }
        }
    }
}
