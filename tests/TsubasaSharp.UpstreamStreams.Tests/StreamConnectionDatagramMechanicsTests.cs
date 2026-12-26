using Xunit;

namespace TsubasaSharp.UpstreamStreams.Tests;

public sealed class StreamConnectionDatagramMechanicsTests
{
    private sealed class TestClock { public long Now; }

    private sealed class GatedScheduler : IStreamSendScheduler
    {
        private readonly PriorityLatencyScheduler _inner = new(new StreamSendSchedulerOptions { MaxUrgentInFlightPackets = 128 });
        public bool Blocked { get; set; }

        public StreamSendDecision Choose(StreamSendDemand demand, IReadOnlyList<StreamPathView> paths)
        {
            return Blocked ? new StreamSendDecision(StreamSendClass.None, -1, false, 0) : _inner.Choose(demand, paths);
        }

        public void OnSent(StreamPathView path, StreamSendClass trafficClass, long wireBytes)
        {
            _inner.OnSent(path, trafficClass, wireBytes);
        }
    }

    private sealed class Link
    {
        public Queue<byte[]> ToServer { get; } = new();
        public Queue<byte[]> ToClient { get; } = new();
        public StreamConnection Client { get; set; } = null!;
        public StreamConnection Server { get; set; } = null!;

        public void FromClientToServer(ReadOnlyMemory<byte> packet) => ToServer.Enqueue(packet.ToArray());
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

    private static void Report(StreamConnection connection, ulong largest, ulong settled, ulong next) =>
        connection.ReceivePacket(StreamPacket.ReportOnly(
            new TallyFrame(largest, settled, next, Array.Empty<TallyStripe>())).Encode());

    [Fact]
    public async Task TinyDatagramsBlockedByUrgentCapCoalesceWhenASlotOpens()
    {
        TestClock clock = new();
        List<byte[]> sent = new();
        StreamConnection connection = new(new StreamConnectionOptions
        {
            Reads312 = true, NowMilliseconds = () => clock.Now,
        }, packet => sent.Add(packet.ToArray()));
        StreamChannel channel = connection.Open("udp");
        ulong open = connection.LastSentPacketNumber;
        Assert.Equal(1UL, open);
        Report(connection, open, open + 1, open + 1);
        sent.Clear();

        for (byte payload = 0; payload < 4; payload++) channel.SendDatagram(new[] { payload });
        Assert.Equal(4, sent.Count);
        Assert.Equal(4, connection.DatagramsSent);
        for (byte payload = 4; payload < 6; payload++) channel.SendDatagram(new[] { payload });
        Assert.Equal(4, sent.Count); // the four unacknowledged urgent packets fill the in-flight cap

        // Acknowledge only the first isolated datagram stripe. Two queued small datagrams
        // now both fit in the single admitted urgent packet and share its brief member.
        Report(connection, open + 1, open + 2, open + 2);
        Assert.Equal(5, sent.Count);
        Assert.Equal(6, connection.DatagramsSent);
        Assert.Equal(0, connection.DatagramsDropped);
        StreamPacket packed = StreamPacket.Parse(sent[^1]);
        Assert.Equal(2, packed.Frames.OfType<DatagramFrame>().Count());
        Assert.Equal(new byte[] { 4 }, packed.Frames.OfType<DatagramFrame>().First().Data.ToArray());
        Assert.Equal(new byte[] { 5 }, packed.Frames.OfType<DatagramFrame>().Last().Data.ToArray());
        MemberFrame member = Assert.Single(packed.Frames.OfType<MemberFrame>());
        Assert.True(member.Brief);
        Assert.Equal(3UL, member.Index);
    }

    [Fact]
    public void BlockedSendQueueDropsOldestAtCapacityAndExpiresStaleDatagrams()
    {
        TestClock clock = new();
        List<byte[]> sent = new();
        GatedScheduler scheduler = new() { Blocked = true };
        StreamConnection connection = new(new StreamConnectionOptions
        {
            Reads312 = true, NowMilliseconds = () => clock.Now, SendScheduler = scheduler,
        }, packet => sent.Add(packet.ToArray()));
        StreamChannel channel = connection.Open("udp");

        for (int i = 0; i < 65; i++) channel.SendDatagram(BitConverter.GetBytes(i));
        Assert.Empty(sent);
        Assert.Equal(0, connection.DatagramsSent);
        Assert.Equal(1, connection.DatagramsDropped);
        Assert.Equal(0, connection.DatagramCrowdedEventCount);

        clock.Now = 51;
        scheduler.Blocked = false;
        connection.Tick();
        Assert.Equal(0, connection.DatagramsSent);
        Assert.Equal(65, connection.DatagramsDropped); // one displaced on enqueue, sixty-four expired
        Assert.True(connection.DatagramCrowdedEventCount >= 1);
        Assert.NotNull(channel);
    }

    [Fact]
    public async Task InboundInboxDropsOldestAndReportsAgeWithoutExpiring()
    {
        TestClock clock = new() { Now = 100 };
        Link link = new();
        GatedScheduler scheduler = new();
        link.Client = new StreamConnection(new StreamConnectionOptions
        {
            Reads312 = true, NowMilliseconds = () => clock.Now, SendScheduler = scheduler,
        }, link.FromClientToServer);
        link.Server = new StreamConnection(new StreamConnectionOptions
        {
            IsClient = false, Reads312 = true, NowMilliseconds = () => clock.Now,
        }, link.FromServerToClient);

        StreamChannel local = link.Client.Open("udp:inbound");
        ValueTask<StreamChannel> accepting = link.Server.AcceptAsync();
        link.Pump();
        StreamChannel remote = await accepting.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, remote.OldestInboundDatagramAgeMilliseconds);

        for (int i = 0; i < 65; i++) local.SendDatagram(BitConverter.GetBytes(i));
        link.Pump();
        Assert.Equal(65, link.Server.DatagramsReceived);
        Assert.Equal(1, link.Server.DatagramsOverrun);
        Assert.Equal(64, remote.QueuedDatagramCount);
        Assert.Equal(65, link.Client.DatagramsSent);
        Assert.Equal(0, link.Client.DatagramsDropped);

        clock.Now = 150;
        Assert.Equal(50, remote.OldestInboundDatagramAgeMilliseconds);
        byte[]? first = await remote.ReadDatagramAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(first);
        Assert.Equal(1, BitConverter.ToInt32(first!)); // the oldest (0) was dropped on overrun
        Assert.Equal(50, remote.OldestInboundDatagramAgeMilliseconds);

        clock.Now = 1000;
        Assert.Equal(63, remote.QueuedDatagramCount); // age is diagnostic only; inbound items do not expire
        Assert.Equal(900, remote.OldestInboundDatagramAgeMilliseconds);
    }

    [Fact]
    public async Task BriefRepairRidesInAFullDataMemberPacketWhenWindowAndTokensAllow()
    {
        TestClock clock = new();
        List<byte[]> sent = new();
        GatedScheduler scheduler = new();
        StreamConnection connection = new(new StreamConnectionOptions
        {
            Reads312 = true, NowMilliseconds = () => clock.Now, SendScheduler = scheduler,
        }, packet => sent.Add(packet.ToArray()));
        StreamChannel channel = connection.Open("bulk");

        channel.SendDatagram(new byte[] { 7, 8, 9 });
        ulong datagramPn = connection.LastSentPacketNumber;
        Assert.Equal(2UL, datagramPn);
        StreamPacket datagramPacket = StreamPacket.Parse(sent[^1]);
        Assert.True(Assert.Single(datagramPacket.Frames.OfType<MemberFrame>()).Brief);

        // Hold the bulk writer so the loss report can both queue the brief repair and find
        // fresh data to carry in the same numbered packet.
        scheduler.Blocked = true;
        await channel.WriteAsync(new byte[200]);
        Assert.Equal(datagramPn, connection.LastSentPacketNumber);
        scheduler.Blocked = false;
        sent.Clear();

        // No RTT sample exists yet, so pacing is not primed. The datagram is outside the
        // contiguous watermark and settles as lost while its brief stripe is still inside
        // the 8 ms ride window with congestion-window room free.
        Report(connection, datagramPn, datagramPn + 1, 2);
        Assert.Single(sent);
        StreamPacket carried = StreamPacket.Parse(sent[0]);
        Assert.Equal(datagramPn + 1, carried.PacketNumber);
        Assert.Collection(carried.Frames,
            frame =>
            {
                WholeRepairFrame repair = Assert.IsType<WholeRepairFrame>(frame);
                Assert.True(repair.Brief);
                Assert.Equal(datagramPn, repair.First);
                Assert.Equal(1UL, repair.K);
            },
            frame =>
            {
                StreamDataFrame data = Assert.IsType<StreamDataFrame>(frame);
                Assert.Equal(channel.Id, data.StreamId);
                Assert.Equal(200, data.Data.Length);
            },
            frame =>
            {
                MemberFrame member = Assert.IsType<MemberFrame>(frame);
                Assert.False(member.Brief);
                Assert.Equal(0UL, member.Index);
            });
        Assert.Equal((byte)0x11, carried.Frames[0].Encode()[0]); // length-delimited non-last brief repair when riding
        Assert.Equal(datagramPn, connection.LastSentPacketNumber - 1); // no separate repair packet was sent
    }
}
