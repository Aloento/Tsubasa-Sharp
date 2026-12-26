using System.Text;
using Xunit;

namespace TsubasaSharp.UpstreamStreams.Tests;

/// <summary>Wire-layout and deterministic loopback coverage for the Cap312 stream forms.</summary>
public sealed class StreamConnectionCap312WireTests
{
    private sealed class TestClock { public long Now = 0; }

    private sealed class Loopback
    {
        public Queue<byte[]> ClientToServer { get; } = new();
        public Queue<byte[]> ServerToClient { get; } = new();
        public List<byte[]> FromClient { get; } = new();
        public List<byte[]> FromServer { get; } = new();
        public Func<byte[], bool>? DropClientToServer { get; set; }
        public int Dropped { get; set; }
        public StreamConnection Client { get; set; } = null!;
        public StreamConnection Server { get; set; } = null!;

        public void ClientPacket(ReadOnlyMemory<byte> packet)
        {
            byte[] copy = packet.ToArray();
            FromClient.Add(copy);
            if (DropClientToServer is not null && DropClientToServer(copy)) { Dropped++; return; }
            ClientToServer.Enqueue(copy);
        }

        public void ServerPacket(ReadOnlyMemory<byte> packet)
        {
            byte[] copy = packet.ToArray();
            FromServer.Add(copy);
            ServerToClient.Enqueue(copy);
        }

        public void Pump()
        {
            int guard = 0;
            while (ClientToServer.Count > 0 || ServerToClient.Count > 0)
            {
                if (++guard > 100000) throw new InvalidOperationException("loopback did not settle");
                if (ClientToServer.Count > 0) Server.ReceivePacket(ClientToServer.Dequeue());
                else Client.ReceivePacket(ServerToClient.Dequeue());
            }
        }
    }

    private static (StreamConnection Client, StreamConnection Server, Loopback Link, TestClock Clock) CreatePair(int maxPacket = 1200)
    {
        TestClock clock = new();
        Loopback link = new();
        StreamConnection client = new(new StreamConnectionOptions
        {
            MaxPacketSize = maxPacket, Reads312 = true, Reads310 = true, NowMilliseconds = () => clock.Now,
        }, link.ClientPacket);
        StreamConnection server = new(new StreamConnectionOptions
        {
            IsClient = false, MaxPacketSize = maxPacket, Reads312 = true, Reads310 = true, NowMilliseconds = () => clock.Now,
        }, link.ServerPacket);
        link.Client = client;
        link.Server = server;
        return (client, server, link, clock);
    }

    private static async Task<(StreamChannel Local, StreamChannel Remote)> OpenAsync(StreamConnection client, StreamConnection server, Loopback link)
    {
        StreamChannel local = client.Open("echo");
        ValueTask<StreamChannel> accepted = server.AcceptAsync();
        link.Pump();
        StreamChannel remote = await accepted.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        return (local, remote);
    }

    private static async Task<byte[]> ReadExactlyAsync(StreamChannel channel, int length)
    {
        byte[] bytes = new byte[length];
        int offset = 0;
        while (offset < bytes.Length)
        {
            int n = await channel.ReadAsync(bytes.AsMemory(offset, Math.Min(4096, bytes.Length - offset)));
            if (n == 0) throw new EndOfStreamException();
            offset += n;
        }
        return bytes;
    }

    private static async Task<byte[]> PumpTransferAsync(StreamConnection client, StreamConnection server, Loopback link, TestClock clock, StreamChannel local, StreamChannel remote, byte[] payload)
    {
        await local.WriteAsync(payload);
        local.CompleteWrites();
        Task<byte[]> reading = ReadExactlyAsync(remote, payload.Length);
        for (int guard = 0; guard < 50000 && !reading.IsCompleted; guard++)
        {
            link.Pump();
            if (reading.IsCompleted) break;
            clock.Now += 1;
            client.Tick();
            server.Tick();
            await Task.Yield();
        }
        return await reading.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static byte FirstFrameType(byte[] packet)
    {
        int at = 0;
        for (int field = 0; field < 2; field++)
        {
            while ((packet[at] & 0x80) != 0) at++;
            at++;
        }
        return packet[at];
    }

    private static byte[] Uv(ulong value)
    {
        List<byte> bytes = new();
        while (value >= 0x80) { bytes.Add((byte)(value | 0x80)); value >>= 7; }
        bytes.Add((byte)value);
        return bytes.ToArray();
    }

    [Fact]
    public void CompactFrameLayouts_DecodeFromIndependentBytes()
    {
        // pn=5, below=0, then LAST|FIN id=1 off=3 data=abc member index=2 offset=0x0102.
        byte[] last = { 5, 0, 0x19, 0x01, 0x03, (byte)'a', (byte)'b', (byte)'c', 0x02, 0x01, 0x02 };
        StreamPacket lastPacket = StreamPacket.Parse(last);
        StreamDataFrame data = Assert.IsType<StreamDataFrame>(lastPacket.Frames[0]);
        MemberFrame lastMember = Assert.IsType<MemberFrame>(lastPacket.Frames[1]);
        Assert.True(data.Fin);
        Assert.Equal(1UL, data.StreamId);
        Assert.Equal(3UL, data.Offset);
        Assert.Equal("abc", Encoding.ASCII.GetString(data.Data.Span));
        Assert.Equal(2UL, lastMember.Index);
        Assert.Equal(0x0102UL, lastMember.Offset);
        Assert.False(lastMember.Brief);

        // pn=100, LREPAIR|UNCUT with back=5 (first=95), span=16, k=3, ordinal=0x1234.
        byte[] whole = { 100, 0, 0x1D, 0, 0, 5, 0, 16, 2, 0x12, 0x34, 9, 8, 7 };
        WholeRepairFrame wholeRepair = Assert.IsType<WholeRepairFrame>(Assert.Single(StreamPacket.Parse(whole).Frames));
        Assert.Equal(95UL, wholeRepair.First);
        Assert.Equal(16UL, wholeRepair.Span);
        Assert.Equal(3UL, wholeRepair.K);
        Assert.Equal(StreamFec.RepairSeed(0x1234), wholeRepair.Seed);
        Assert.Equal(new byte[] { 9, 8, 7 }, wholeRepair.Coded.ToArray());
        Assert.False(wholeRepair.Brief);

        // Same head with type 0x1C is the two-halves coding; 0x1F is its brief variant.
        byte[] half = (byte[])whole.Clone();
        half[2] = 0x1C;
        RepairFrame halfRepair = Assert.IsType<RepairFrame>(Assert.Single(StreamPacket.Parse(half).Frames));
        Assert.Equal(95UL, halfRepair.First);
        Assert.Equal(3UL, halfRepair.K);
        half[2] = 0x1F;
        WholeRepairFrame briefWhole = Assert.IsType<WholeRepairFrame>(Assert.Single(StreamPacket.Parse(half).Frames));
        Assert.True(briefWhole.Brief);

        // BRIEFREPAIR 0x11: n odd means uncut (k=2), n even means half-coded (k=2).
        byte[] briefOdd = { 9, 0, 0x11, 7, 2, 5, 1, 2, 3, 4, 2, 0xAA, 0xBB };
        WholeRepairFrame briefWholeRepair = Assert.IsType<WholeRepairFrame>(Assert.Single(StreamPacket.Parse(briefOdd).Frames));
        Assert.Equal(7UL, briefWholeRepair.First);
        Assert.Equal(2UL, briefWholeRepair.K);
        Assert.Equal(0x01020304u, briefWholeRepair.Seed);
        Assert.True(briefWholeRepair.Brief);
        briefOdd[5] = 4;
        RepairFrame briefHalfRepair = Assert.IsType<RepairFrame>(Assert.Single(StreamPacket.Parse(briefOdd).Frames));
        Assert.Equal(2UL, briefHalfRepair.K);
        Assert.True(briefHalfRepair.Brief);

        // BRIEFMEMBER 0x10 shares MEMBER's fields; index and offset are uvarints.
        MemberFrame briefMember = Assert.IsType<MemberFrame>(Assert.Single(StreamPacket.Parse(new byte[] { 9, 0, 0x10, 3, 4 }).Frames));
        Assert.True(briefMember.Brief);
        Assert.Equal(3UL, briefMember.Index);
        Assert.Equal(4UL, briefMember.Offset);

        AgainFrame again = Assert.IsType<AgainFrame>(StreamFrameCodec.Decode(new byte[] { 0x12, 0xDC, 0x0B }));
        Assert.Equal(1500UL, again.Permille);
        byte[] waysWire = { 0x13, 2, 0, 5, 2, 0xAC, 0x02 };
        WaysFrame ways = Assert.IsType<WaysFrame>(StreamFrameCodec.Decode(waysWire));
        Assert.Collection(ways.Paths,
            p => { Assert.Equal(0, p.PathId); Assert.Equal(5UL, p.OldestOutstanding); },
            p => { Assert.Equal(2, p.PathId); Assert.Equal(300UL, p.OldestOutstanding); });
        Assert.IsType<CopyFrame>(StreamFrameCodec.Decode(new byte[] { 0x15 }));
    }

    [Fact]
    public void ReportPacket_CarriesAgainAndWaysAfterTally()
    {
        byte[] tally = new TallyFrame(10, 10, 10, Array.Empty<TallyStripe>()).Encode();
        List<byte> report = new(tally);
        report.AddRange(new byte[] { 0x12, 0xDC, 0x0B });
        report.AddRange(new byte[] { 0x13, 2, 0, 5, 2, 0xAC, 0x02 });
        byte[] packet = new byte[2 + report.Count];
        packet[0] = 0;
        packet[1] = (byte)report.Count;
        report.CopyTo(packet, 2);
        StreamPacket parsed = StreamPacket.Parse(packet);
        Assert.Equal(0UL, parsed.PacketNumber);
        Assert.Empty(parsed.Frames);
        Assert.Collection(parsed.ReportFrames,
            f => Assert.IsType<TallyFrame>(f),
            f => Assert.Equal(1500UL, Assert.IsType<AgainFrame>(f).Permille),
            f => Assert.Equal(2, Assert.IsType<WaysFrame>(f).Paths.Count));
    }

    [Fact]
    public async Task HalfRepairStripe_ReconstructsDroppedMembers()
    {
        List<byte[]> sent = new();
        TestClock clock = new();
        StreamConnection receiver = new(new StreamConnectionOptions
        {
            IsClient = false, MaxPacketSize = 1200, Reads312 = true, Reads310 = true, NowMilliseconds = () => clock.Now,
        }, packet => sent.Add(packet.ToArray()));
        ValueTask<StreamChannel> accepted = receiver.AcceptAsync();
        List<byte[]> members = new();
        members.Add(StreamPacket.Create(1, 0, new StreamFrame[] { new OpenFrame(1, "echo"), new MemberFrame(0, 0) }).Encode());
        byte[] payload = new byte[1200];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i * 7 + 3);
        for (int i = 0; i < 6; i++)
        {
            ulong packetNumber = (ulong)(2 + i);
            members.Add(StreamPacket.Create(packetNumber, packetNumber - 1, new StreamFrame[]
            {
                new StreamDataFrame(1, (ulong)(i * 200), payload.AsMemory(i * 200, 200)),
                new MemberFrame((ulong)(i + 1), (ulong)(i + 1)),
            }).Encode());
        }

        // Deliver members 0,1,3,5 (packets 1,2,4,6); lose indices 2,4,6.
        receiver.ReceivePacket(members[0]);
        StreamChannel remote = await accepted.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        receiver.ReceivePacket(members[1]);
        receiver.ReceivePacket(members[3]);
        receiver.ReceivePacket(members[5]);
        Assert.Equal(0L, receiver.MalformedPacketCount);

        // The sender splits every whole packet into two source halves: 14 sources for K=7.
        ReadOnlyMemory<byte>[] halves = new ReadOnlyMemory<byte>[14];
        for (int i = 0; i < members.Count; i++)
        {
            byte[] whole = members[i];
            int split = (whole.Length + 1) / 2;
            halves[2 * i] = whole.AsMemory(0, split);
            halves[2 * i + 1] = whole.AsMemory(split);
        }
        int symbolLength = StreamFec.SymbolLength(halves);
        StreamFecRepair[] repairs = StreamFec.EncodeRepairs(halves, symbolLength, 100, 6);
        for (int i = 0; i < repairs.Length; i++)
        {
            StreamFrame repair = i < 3
                ? new RepairFrame(1, 6, 7, repairs[i].Seed, repairs[i].Coded)
                : new RepairFrame(1, 6, 7, repairs[i].Seed, repairs[i].Coded) { Brief = true };
            ulong repairNumber = (ulong)(8 + i);
            receiver.ReceivePacket(StreamPacket.Create(repairNumber, repairNumber - 1, new StreamFrame[] { repair }).Encode());
        }

        bool[] present = { true, true, false, true, false, true, false };
        ReadOnlyMemory<byte>?[] check = new ReadOnlyMemory<byte>?[14];
        for (int i = 0; i < check.Length; i++)
            if (present[i / 2]) check[i] = halves[i];
        Assert.True(StreamFec.TryRebuild(check, repairs, symbolLength, out _));
        TallyFrame after = sent.Select(raw => StreamPacket.Parse(raw)).SelectMany(p => p.ReportFrames).OfType<TallyFrame>().Last();
        Assert.Contains(after.Stripes, s => s.First == 1 && s.Whole);

        byte[] got = await ReadExactlyAsync(remote, payload.Length).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(payload, got);
        Assert.Equal(0L, receiver.MalformedPacketCount);
        // Receiver reports include the rebuilt stripe coverage.
        Assert.Contains(sent.Select(raw => StreamPacket.Parse(raw)).SelectMany(p => p.ReportFrames).OfType<TallyFrame>(),
            t => t.Stripes.Any(s => s.First == 1 && s.Whole));
    }

    [Fact]
    public async Task CompactLoopback_Echoes131072Bytes()
    {
        var (client, server, link, clock) = CreatePair(maxPacket: 1200);
        var (local, remote) = await OpenAsync(client, server, link);
        byte[] payload = new byte[131072];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i * 29 + (i >> 8) * 7 + 11);
        byte[] received = await PumpTransferAsync(client, server, link, clock, local, remote, payload);
        Assert.Equal(payload, received);
        Assert.Equal(0L, client.MalformedPacketCount);
        Assert.Equal(0L, server.MalformedPacketCount);
        // Bulk members use the compact terminal LAST form rather than STREAM+MEMBER.
        Assert.Contains(link.FromClient, raw => FirstFrameType(raw) is 0x18 or 0x19);
        foreach (byte[] raw in link.FromClient.Concat(link.FromServer)) StreamPacket.Parse(raw);
    }

    [Fact]
    public async Task CompactWholeRepair_UsesShortHeadAndRecoversDroppedMember()
    {
        var (client, server, link, clock) = CreatePair(maxPacket: 256);
        var (local, remote) = await OpenAsync(client, server, link);
        ulong baseline = client.LastSentPacketNumber;
        bool dropped = false;
        link.DropClientToServer = packet =>
        {
            StreamPacket parsed = StreamPacket.Parse(packet);
            if (!dropped && parsed.PacketNumber > baseline && parsed.Frames.Any(f => f is StreamDataFrame))
            {
                dropped = true;
                return true;
            }
            return false;
        };
        byte[] payload = new byte[2500];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i * 13 + 5);
        byte[] received = await PumpTransferAsync(client, server, link, clock, local, remote, payload);
        Assert.True(dropped);
        Assert.Equal(payload, received);
        Assert.Contains(link.FromClient, raw =>
        {
            if (FirstFrameType(raw) != 0x1D) return false;
            StreamPacket parsed = StreamPacket.Parse(raw);
            return parsed.Frames.Any(f => f is WholeRepairFrame);
        });
        Assert.Equal(0L, server.MalformedPacketCount);
    }

    [Fact]
    public void MalformedWire_IsCountedAndDescribed()
    {
        StreamConnection receiver = new(new StreamConnectionOptions { IsClient = false, MaxPacketSize = 256 }, _ => { });
        Assert.Equal(0L, receiver.MalformedPacketCount);
        receiver.ReceivePacket(new byte[] { 0, 1 });
        Assert.Equal(1L, receiver.MalformedPacketCount);
        Assert.False(string.IsNullOrEmpty(receiver.LastWireError));
        receiver.ReceivePacket(StreamPacket.ReportOnly(new AgainFrame(500)).Encode());
        Assert.Equal(1L, receiver.MalformedPacketCount);
    }
}
