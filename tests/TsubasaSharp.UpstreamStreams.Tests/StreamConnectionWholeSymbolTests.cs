using System.Text;
using Xunit;

namespace TsubasaSharp.UpstreamStreams.Tests;

/// <summary>
/// Wire-level coverage for whole-packet repair symbols. These tests use explicit clocks and a
/// manually pumped loopback so repair framing, proactive tails, and receiver gating are observable
/// without timing-dependent sockets.
/// </summary>
public sealed class StreamConnectionWholeSymbolTests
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
            if (DropClientToServer is not null && DropClientToServer(copy))
            {
                Dropped++;
                return;
            }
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
            MaxPacketSize = maxPacket,
            NowMilliseconds = () => clock.Now,
        }, link.ClientPacket);
        StreamConnection server = new(new StreamConnectionOptions
        {
            IsClient = false,
            MaxPacketSize = maxPacket,
            NowMilliseconds = () => clock.Now,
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

    private static List<StreamFrame> Frames(IEnumerable<byte[]> packets)
    {
        List<StreamFrame> frames = new();
        foreach (byte[] packet in packets)
        {
            StreamPacket parsed = StreamPacket.Parse(packet);
            frames.AddRange(parsed.ReportFrames);
            frames.AddRange(parsed.Frames);
        }
        return frames;
    }

    private static async Task<(int Members, int Repairs, StreamConnection Client, StreamChannel Remote)> TransferWithOneMemberReceivedAsync()
    {
        var (client, server, link, _) = CreatePair(maxPacket: 256);
        var (local, remote) = await OpenAsync(client, server, link);
        ulong baseline = client.LastSentPacketNumber;
        byte[] payload = new byte[2500];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i * 13 + 5);
        link.DropClientToServer = packet =>
        {
            StreamPacket parsed = StreamPacket.Parse(packet);
            if (parsed.PacketNumber == baseline + 1) return false;
            return parsed.PacketNumber > baseline && parsed.Frames.Any(frame => frame is MemberFrame);
        };
        await local.WriteAsync(payload);
        local.CompleteWrites();
        link.Pump();
        Assert.True(link.Dropped > 1, "the test must lose several stripe members");

        List<StreamPacket> sentPackets = link.FromClient.Select(packet => StreamPacket.Parse(packet)).ToList();
        int members = sentPackets.Where(packet => packet.PacketNumber > baseline)
            .SelectMany(packet => packet.Frames.OfType<MemberFrame>()).Select(member => member.Index).Distinct().Count();
        Assert.True(members > 2);
        int repairs = Frames(link.FromClient).OfType<WholeRepairFrame>().Count();

        byte[] received = new byte[payload.Length];
        int offset = 0;
        while (offset < received.Length)
        {
            int n = await remote.ReadAsync(received.AsMemory(offset, Math.Min(311, received.Length - offset))).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(n > 0);
            offset += n;
        }
        Assert.Equal(payload, received);
        Assert.Equal(0, await remote.ReadAsync(new byte[3]).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        return (members, repairs, client, remote);
    }

    [Fact]
    public void WholeRepairFrameHasDedicatedWireTypeAndRoundTrips()
    {
        byte[] coded = { 9, 8, 7, 6, 5 };
        WholeRepairFrame whole = new(17, 29, 12, 0x10203040, coded);
        byte[] wholeBytes = whole.Encode();
        Assert.Equal((byte)StreamFrameType.WholeRepair, wholeBytes[0]);
        Assert.Equal((byte)0x14, wholeBytes[0]);
        // The latest stream wire has one repair representation; the removed half-symbol form is not decoded.
        Assert.Throws<StreamWireException>(() => StreamFrameCodec.Decode(new byte[] { 0x07, 1, 2, 3, 0, 0, 0, 4, 1, 9 }));

        WholeRepairFrame decoded = Assert.IsType<WholeRepairFrame>(StreamFrameCodec.Decode(wholeBytes));
        Assert.Equal(whole.First, decoded.First);
        Assert.Equal(whole.Span, decoded.Span);
        Assert.Equal(whole.K, decoded.K);
        Assert.Equal(whole.Seed, decoded.Seed);
        Assert.Equal(whole.Coded.ToArray(), decoded.Coded.ToArray());

        StreamPacket packet = StreamPacket.Parse(StreamPacket.Create(5, 0, new StreamFrame[] { whole }).Encode());
        WholeRepairFrame parsed = Assert.Single(packet.Frames.OfType<WholeRepairFrame>());
        Assert.Equal(whole.First, parsed.First);
        Assert.Equal(whole.Span, parsed.Span);
        Assert.Equal(whole.K, parsed.K);
        Assert.Equal(whole.Seed, parsed.Seed);
        Assert.Equal(coded, parsed.Coded.ToArray());
    }

    [Fact]
    public async Task WholeSymbolNeedsAboutOneRepairPerMissingMember()
    {
        var whole = await TransferWithOneMemberReceivedAsync();

        Assert.True(whole.Members > 2);
        Assert.True(whole.Repairs >= whole.Members - 1,
            $"whole symbols need at least one symbol per missing member: members={whole.Members}, repairs={whole.Repairs}");
        Assert.True(whole.Repairs <= whole.Members + 4,
            $"whole-symbol recovery should need about one repair per loss plus a bounded tail: members={whole.Members}, repairs={whole.Repairs}");
        Assert.True(whole.Repairs < 2 * (whole.Members - 1),
            $"whole-symbol overhead should stay below the two-half requirement: members={whole.Members}, repairs={whole.Repairs}");
    }

    [Fact]
    public async Task ClosedWholeSymbolStripeSendsTailRepairBeforeReportsOrTimeouts()
    {
        TestClock clock = new();
        List<byte[]> sent = new();
        StreamConnection connection = new(new StreamConnectionOptions
        {
            MaxPacketSize = 65535,
            NowMilliseconds = () => clock.Now,
        }, packet => sent.Add(packet.ToArray()));
        StreamChannel channel = connection.Open("echo");
        // Open is an independently closed urgent K=1 stripe. Each small write below produces its
        // own numbered bulk packet, filling one 256-member stripe without any report or timer.
        await channel.WriteAsync(new byte[] { 1 });
        for (int i = 1; i < StreamProtocol.StripeMax; i++) await channel.WriteAsync(new byte[] { (byte)i });
        Assert.Empty(Frames(sent).OfType<WholeRepairFrame>());

        await channel.WriteAsync(new byte[] { 0x55 });
        List<WholeRepairFrame> tails = Frames(sent).OfType<WholeRepairFrame>().ToList();
        WholeRepairFrame tail = Assert.Single(tails);
        Assert.Equal(2UL, tail.First);
        Assert.Equal((ulong)(StreamProtocol.StripeMax - 1), tail.Span);
        Assert.Equal((ulong)StreamProtocol.StripeMax, tail.K);
        Assert.Equal(0L, clock.Now);
        Assert.True(tail.Coded.Length > 0);
        // No report has been fed and no Tick has run, so the repair was scheduled by stripe closure.
        Assert.All(tails, repair => Assert.Equal((byte)0x14, repair.Encode()[0]));
    }

    [Fact]
    public void ReceiverReportsWholeRepairStripe()
    {
        static List<TallyFrame> Probe(List<byte[]> sent)
        {
            TestClock clock = new();
            StreamConnection receiver = new(new StreamConnectionOptions
            {
                IsClient = false,
                MaxPacketSize = 256,
                NowMilliseconds = () => clock.Now,
            }, packet => sent.Add(packet.ToArray()));
            receiver.ReceivePacket(StreamPacket.Create(1, 0, new StreamFrame[] { new WindowsFrame(1UL << 20, 2UL << 20) }).Encode());
            sent.Clear();
            receiver.ReceivePacket(StreamPacket.Create(100, 0, new StreamFrame[]
            {
                new WholeRepairFrame(100, 1, 1, 42, new byte[16]),
            }).Encode());
            return sent.Select(packet => StreamPacket.Parse(packet)).SelectMany(packet => packet.ReportFrames).OfType<TallyFrame>().ToList();
        }

        List<byte[]> output = new();
        List<TallyFrame> tallies = Probe(output);
        Assert.Contains(tallies, tally => tally.Stripes.Any(stripe => stripe.First == 100));
    }
}
