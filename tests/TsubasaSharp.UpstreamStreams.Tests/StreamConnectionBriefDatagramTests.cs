using Xunit;

namespace TsubasaSharp.UpstreamStreams.Tests;

public sealed class StreamConnectionBriefDatagramTests
{
    private sealed class TestClock { public long Now; }

    private sealed class Link
    {
        public Queue<byte[]> ToServer { get; } = new();
        public Queue<byte[]> ToClient { get; } = new();
        public List<byte[]> FromClient { get; } = new();
        public Func<byte[], bool>? DropClientToServer { get; set; }
        public StreamConnection Client { get; set; } = null!;
        public StreamConnection Server { get; set; } = null!;

        public void FromClientToServer(ReadOnlyMemory<byte> packet)
        {
            byte[] copy = packet.ToArray();
            FromClient.Add(copy);
            if (DropClientToServer?.Invoke(copy) != true) ToServer.Enqueue(copy);
        }

        public void FromServerToClient(ReadOnlyMemory<byte> packet) => ToClient.Enqueue(packet.ToArray());

        public void Pump()
        {
            int guard = 0;
            while (ToServer.Count > 0 || ToClient.Count > 0)
            {
                if (++guard > 10000) throw new InvalidOperationException("loopback did not settle");
                if (ToServer.Count > 0) Server.ReceivePacket(ToServer.Dequeue());
                else Client.ReceivePacket(ToClient.Dequeue());
            }
        }
    }

    private static StreamConnection Create(TestClock clock, List<byte[]> sent) =>
        new(new StreamConnectionOptions { Reads312 = true, NowMilliseconds = () => clock.Now },
            packet => sent.Add(packet.ToArray()));

    private static void Report(StreamConnection connection, ulong largest, ulong settled, ulong next) =>
        connection.ReceivePacket(StreamPacket.ReportOnly(
            new TallyFrame(largest, settled, next, Array.Empty<TallyStripe>())).Encode());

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

    [Fact]
    public async Task DatagramBurstCoalescesIntoBriefStripeWithOnlyDatagramAndBriefMembers()
    {
        TestClock clock = new();
        List<byte[]> sent = new();
        StreamConnection connection = Create(clock, sent);
        StreamChannel channel = connection.Open("echo");
        ulong open = connection.LastSentPacketNumber;
        Assert.True(open >= 1);
        Report(connection, open, open + 1, open + 1); // settle OPEN and release the urgent slot
        sent.Clear();

        for (byte payload = 1; payload <= 4; payload++) channel.SendDatagram(new[] { payload });
        Assert.Equal(4, sent.Count);

        var parsed = sent.Select(packet => StreamPacket.Parse(packet)).ToArray();
        Assert.Equal(new[] { (ulong)(open + 1), open + 2, open + 3, open + 4 }, parsed.Select(p => p.PacketNumber).ToArray());
        Assert.Equal(new ulong[] { 0, 0, 1, 2 }, parsed.Select(p => Assert.IsType<MemberFrame>(p.Frames[1]).Offset).ToArray());
        Assert.Equal(new ulong[] { 0, 0, 1, 2 }, parsed.Select(p => Assert.IsType<MemberFrame>(p.Frames[1]).Index).ToArray());
        for (int i = 0; i < parsed.Length; i++)
        {
            Assert.Equal(2, parsed[i].Frames.Count);
            DatagramFrame datagram = Assert.IsType<DatagramFrame>(parsed[i].Frames[0]);
            Assert.Equal(channel.Id, datagram.StreamId);
            Assert.Equal(new[] { (byte)(i + 1) }, datagram.Data.ToArray());
            MemberFrame member = Assert.IsType<MemberFrame>(parsed[i].Frames[1]);
            Assert.True(member.Brief);
            Assert.Equal((byte)0x10, member.Encode()[0]);
            Assert.DoesNotContain(parsed[i].Frames, frame => frame is StreamDataFrame or WindowsFrame or AckFrequencyFrame);
            Assert.Equal((byte)0x0A, FirstFrameType(sent[i]));
        }
        // The first isolated datagram closed immediately. The next three share one open brief
        // stripe: the second starts it, and the third/fourth carry offsets one and two.
        Assert.Equal(0UL, parsed[0].Frames.OfType<MemberFrame>().Single().Offset);
        Assert.Equal(open + 2, parsed[1].PacketNumber);
        Assert.Equal(open + 3, parsed[2].PacketNumber);
        Assert.Equal(open + 4, parsed[3].PacketNumber);
    }

    [Fact]
    public async Task BriefTailRepairBypassesFilledWindowAndIsNeverRetransmitted()
    {
        TestClock clock = new();
        List<byte[]> sent = new();
        StreamConnection connection = Create(clock, sent);
        StreamChannel channel = connection.Open("bulk");
        ulong open = connection.LastSentPacketNumber;
        Assert.Equal(1UL, open);

        // A one-packet lost report teaches the estimator a nonzero loss rate without entering
        // recovery. Acknowledge the resulting OPEN-stripe repair so no urgent work remains.
        Report(connection, open, open + 1, 0);
        ulong repair = connection.LastSentPacketNumber;
        Assert.True(repair > open, "the lossy OPEN stripe should ask for one whole repair");
        Report(connection, repair, repair + 1, repair + 1);
        sent.Clear();

        await channel.WriteAsync(new byte[64 * 1024]);
        int bulkPackets = sent.Count;
        Assert.True(bulkPackets >= 2);
        Assert.True(bulkPackets * 1228L > connection.CongestionWindow,
            "the bulk burst should fill the learned/initial congestion window");
        ulong beforeDatagram = connection.LastSentPacketNumber;

        channel.SendDatagram(new byte[] { 7, 8, 9 });
        Assert.Equal(bulkPackets + 2, sent.Count);
        StreamPacket datagramPacket = StreamPacket.Parse(sent[bulkPackets]);
        StreamPacket repairPacket = StreamPacket.Parse(sent[bulkPackets + 1]);
        Assert.Equal(beforeDatagram + 1, datagramPacket.PacketNumber);
        Assert.Equal(beforeDatagram + 2, repairPacket.PacketNumber);

        DatagramFrame datagram = Assert.Single(datagramPacket.Frames.OfType<DatagramFrame>());
        Assert.Equal(new byte[] { 7, 8, 9 }, datagram.Data.ToArray());
        MemberFrame member = Assert.Single(datagramPacket.Frames.OfType<MemberFrame>());
        Assert.True(member.Brief);
        Assert.Equal(0UL, member.Offset);
        Assert.DoesNotContain(datagramPacket.Frames, frame => frame is StreamDataFrame or WindowsFrame);
        Assert.Equal((byte)0x0A, FirstFrameType(sent[bulkPackets]));

        WholeRepairFrame briefRepair = Assert.Single(repairPacket.Frames.OfType<WholeRepairFrame>());
        Assert.True(briefRepair.Brief);
        Assert.Equal(beforeDatagram + 1, briefRepair.First);
        Assert.Equal(0UL, briefRepair.Span);
        Assert.Equal(1UL, briefRepair.K);
        Assert.NotEmpty(briefRepair.Coded.ToArray());
        Assert.Equal((byte)0x1F, FirstFrameType(sent[bulkPackets + 1])); // LREPAIR | UNCUT | BRIEF
        Assert.Empty(repairPacket.Frames.OfType<DatagramFrame>());

        // The datagram is never retransmitted as a packet, even well past the retransmit
        // threshold. Its brief repair is likewise not retransmitted after expiry.
        clock.Now = 500;
        connection.Tick();
        clock.Now = 1200;
        connection.Tick();
        ulong[] laterPacketNumbers = sent.Skip(bulkPackets + 2)
            .Select(packet => StreamPacket.Parse(packet).PacketNumber).ToArray();
        Assert.DoesNotContain(datagramPacket.PacketNumber, laterPacketNumbers);
        Assert.DoesNotContain(repairPacket.PacketNumber, laterPacketNumbers);
    }

    [Fact]
    public async Task OpenBriefStripeWaitsForAdaptiveDeadlineBeforeIssuingRepairs()
    {
        TestClock clock = new();
        List<byte[]> sent = new();
        StreamConnection connection = Create(clock, sent);
        StreamChannel channel = connection.Open("udp");
        ulong open = connection.LastSentPacketNumber;
        Report(connection, open, open + 1, 0);
        ulong repair = connection.LastSentPacketNumber;
        Assert.True(repair > open);
        Report(connection, repair, repair + 1, repair + 1);
        sent.Clear();

        // First isolated datagram closes immediately and queues its loss-derived repair.
        channel.SendDatagram(new byte[] { 1 });
        Assert.Equal(2, sent.Count);
        StreamPacket firstDatagram = StreamPacket.Parse(sent[0]);
        Assert.IsType<DatagramFrame>(firstDatagram.Frames[0]);
        Assert.True(Assert.IsType<MemberFrame>(firstDatagram.Frames[1]).Brief);
        Assert.True(Assert.IsType<WholeRepairFrame>(StreamPacket.Parse(sent[1]).Frames[0]).Brief);

        // The next datagram opens a fresh brief stripe that stays open awaiting its deadline.
        channel.SendDatagram(new byte[] { 2 });
        int beforeDeadline = sent.Count;
        Assert.Equal(3, beforeDeadline);
        StreamPacket secondDatagram = StreamPacket.Parse(sent[2]);
        Assert.Equal(0UL, Assert.IsType<MemberFrame>(secondDatagram.Frames[1]).Offset);
        Assert.Equal(firstDatagram.PacketNumber + 2, secondDatagram.PacketNumber);

        clock.Now = 7;
        connection.Tick();
        Assert.Equal(beforeDeadline, sent.Count); // adaptive deadline has not been reached

        clock.Now = 8;
        connection.Tick();
        Assert.Equal(beforeDeadline + 1, sent.Count);
        StreamPacket tail = StreamPacket.Parse(sent[^1]);
        WholeRepairFrame tailRepair = Assert.Single(tail.Frames.OfType<WholeRepairFrame>());
        Assert.True(tailRepair.Brief);
        Assert.Equal(secondDatagram.PacketNumber, tailRepair.First);
        Assert.Equal(0UL, tailRepair.Span);
        Assert.Equal(1UL, tailRepair.K);
        Assert.Equal((byte)0x1F, FirstFrameType(sent[^1]));
    }

    [Fact]
    public async Task DroppedDatagramIsRebuiltFromBriefWholeSymbolRepairAndDelivered()
    {
        TestClock clock = new();
        Link link = new();
        link.Client = new StreamConnection(new StreamConnectionOptions
        {
            Reads312 = true, NowMilliseconds = () => clock.Now,
        }, link.FromClientToServer);
        link.Server = new StreamConnection(new StreamConnectionOptions
        {
            IsClient = false, Reads312 = true, NowMilliseconds = () => clock.Now,
        }, link.FromServerToClient);

        StreamChannel local = link.Client.Open("udp:example");
        ValueTask<StreamChannel> accepting = link.Server.AcceptAsync();
        link.Pump();
        StreamChannel remote = await accepting.AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        // Prime the adaptive brief-gap estimate and confirm ordinary datagram delivery.
        local.SendDatagram(new byte[] { 0 });
        link.Pump();
        Assert.Equal(new byte[] { 0 }, await remote.ReadDatagramAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));

        link.DropClientToServer = packet =>
        {
            StreamPacket parsed = StreamPacket.Parse(packet);
            return parsed.Frames.OfType<DatagramFrame>().Any(d => d.Data.Span.SequenceEqual(new byte[] { 2 }));
        };
        local.SendDatagram(new byte[] { 1 });
        link.Pump(); // server has member 0 and reports it; the stripe is later extended by member 1
        local.SendDatagram(new byte[] { 2 }); // same open brief stripe, dropped by the path
        link.Pump();

        clock.Now = 8;
        link.Client.Tick(); // closes the brief stripe and emits a brief whole-symbol repair
        link.Pump();

        Assert.Contains(link.FromClient, packet =>
        {
            StreamPacket parsed = StreamPacket.Parse(packet);
            return parsed.Frames.OfType<WholeRepairFrame>().Any(r => r.Brief && r.K == 2 && r.Span == 1);
        });
        Assert.Equal(new byte[] { 1 }, await remote.ReadDatagramAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(new byte[] { 2 }, await remote.ReadDatagramAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
    }
}
