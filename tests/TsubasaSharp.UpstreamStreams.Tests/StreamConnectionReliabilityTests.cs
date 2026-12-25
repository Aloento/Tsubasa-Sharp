using System.Text;
using Xunit;

namespace TsubasaSharp.UpstreamStreams.Tests;

public sealed class StreamConnectionReliabilityTests
{
    private static byte[] Utf8(string value) => Encoding.UTF8.GetBytes(value);

    private sealed class LoopClock { public long Now; }

    private sealed class WireTap
    {
        public Queue<byte[]> ClientToServer { get; } = new();
        public Queue<byte[]> ServerToClient { get; } = new();
        public List<byte[]> FromClient { get; } = new();
        public List<byte[]> FromServer { get; } = new();
        public Func<byte[], bool>? DropClientToServer { get; set; }
        public int DroppedFromClient { get; set; }
        public StreamConnection Client { get; set; } = null!;
        public StreamConnection Server { get; set; } = null!;

        public void SendFromClient(ReadOnlyMemory<byte> packet)
        {
            byte[] copy = packet.ToArray();
            FromClient.Add(copy);
            if (DropClientToServer is not null && DropClientToServer(copy))
            {
                DroppedFromClient++;
                return;
            }
            ClientToServer.Enqueue(copy);
        }

        public void SendFromServer(ReadOnlyMemory<byte> packet)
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
                if (++guard > 100000) throw new InvalidOperationException("loopback pump did not settle");
                if (ClientToServer.Count > 0) Server.ReceivePacket(ClientToServer.Dequeue());
                else Client.ReceivePacket(ServerToClient.Dequeue());
            }
        }
    }

    private sealed record TestPair(StreamConnection Client, StreamConnection Server, WireTap Tap, LoopClock Clock);

    private static TestPair CreatePair(
        Func<LoopClock, StreamConnectionOptions>? clientOptions = null,
        Func<LoopClock, StreamConnectionOptions>? serverOptions = null)
    {
        LoopClock clock = new();
        StreamConnectionOptions client = clientOptions?.Invoke(clock) ?? new StreamConnectionOptions { NowMilliseconds = () => clock.Now };
        StreamConnectionOptions server = serverOptions?.Invoke(clock) ?? new StreamConnectionOptions { IsClient = false, NowMilliseconds = () => clock.Now };
        WireTap tap = new();
        StreamConnection clientConnection = new(client, tap.SendFromClient);
        StreamConnection serverConnection = new(server, tap.SendFromServer);
        tap.Client = clientConnection;
        tap.Server = serverConnection;
        return new TestPair(clientConnection, serverConnection, tap, clock);
    }

    private static async Task<(StreamChannel Local, StreamChannel Remote)> OpenAndAcceptAsync(TestPair pair, string address = "echo")
    {
        StreamChannel local = pair.Client.Open(address);
        ValueTask<StreamChannel> pending = pair.Server.AcceptAsync();
        pair.Tap.Pump();
        StreamChannel remote = await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        return (local, remote);
    }

    private static List<StreamFrame> AllFrames(IEnumerable<byte[]> packets)
    {
        List<StreamFrame> frames = new();
        foreach (byte[] bytes in packets)
        {
            StreamPacket parsed = StreamPacket.Parse(bytes);
            frames.AddRange(parsed.ReportFrames);
            frames.AddRange(parsed.Frames);
        }
        return frames;
    }

    [Fact]
    public async Task RepairFramesRecoverStripeWithOnlyOneMemberReceived()
    {
        TestPair pair = CreatePair(clientOptions: c => new StreamConnectionOptions { MaxPacketSize = 256, NowMilliseconds = () => c.Now });
        var (local, remote) = await OpenAndAcceptAsync(pair);
        ulong baseline = pair.Client.LastSentPacketNumber;
        byte[] payload = new byte[2500];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i * 7 + 3);

        pair.Tap.DropClientToServer = packet =>
        {
            StreamPacket parsed = StreamPacket.Parse(packet);
            if (parsed.PacketNumber == baseline + 1) return false;
            return parsed.PacketNumber > baseline && parsed.Frames.Any(f => f is MemberFrame);
        };

        await local.WriteAsync(payload);
        local.CompleteWrites();
        pair.Tap.Pump();
        Assert.True(pair.Tap.DroppedFromClient > 1);

        List<StreamPacket> clientPackets = pair.Tap.FromClient.Select(b => StreamPacket.Parse(b)).ToList();
        List<MemberFrame> members = clientPackets.Where(p => p.PacketNumber > baseline)
            .SelectMany(p => p.Frames.OfType<MemberFrame>()).ToList();
        int k = members.Select(m => m.Index).Distinct().Count();
        Assert.True(k > 2);
        ulong maxOffset = members.Max(m => m.Offset);

        List<RepairFrame> repairs = AllFrames(pair.Tap.FromClient).OfType<RepairFrame>().ToList();
        int needed = 2 * (k - 1);
        Assert.True(repairs.Count >= needed);
        Assert.All(repairs, r =>
        {
            Assert.Equal((ulong)k, r.K);
            Assert.Equal(maxOffset, r.Span);
            Assert.Equal(repairs[0].Coded.Length, r.Coded.Length);
            Assert.Equal(baseline + 1, r.First);
        });
        for (int i = 0; i < needed; i++) Assert.Equal(StreamFec.RepairSeed(i), repairs[i].Seed);
        for (int i = needed; i < repairs.Count; i++)
            Assert.Contains(repairs.Take(needed), r => r.Seed == repairs[i].Seed);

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
        Assert.Equal(0, pair.Client.UnacknowledgedPacketCount);
    }

    [Fact]
    public async Task DatagramsAreDeliveredOnTheStreamWithoutByteOrdering()
    {
        TestPair pair = CreatePair();
        var (local, remote) = await OpenAndAcceptAsync(pair);
        local.SendDatagram(Utf8("one"));
        await local.WriteAsync(Utf8("abc"));
        local.SendDatagram(Utf8("two"));
        pair.Tap.Pump();

        Assert.Equal("one", Encoding.UTF8.GetString((await remote.ReadDatagramAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)))!));
        byte[] buffer = new byte[8];
        int n = await remote.ReadAsync(buffer);
        Assert.Equal(3, n);
        Assert.Equal("abc", Encoding.UTF8.GetString(buffer, 0, n));
        Assert.Equal("two", Encoding.UTF8.GetString((await remote.ReadDatagramAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)))!));

        Assert.Throws<ArgumentOutOfRangeException>(() => local.SendDatagram(new byte[pair.Client.MaxDatagramSize + 1]));
        local.CompleteWrites();
        Assert.Throws<InvalidOperationException>(() => local.SendDatagram(new byte[1]));
        pair.Tap.Pump();
        Assert.Equal(0, await remote.ReadAsync(buffer));
        Assert.Null(await remote.ReadDatagramAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains(pair.Tap.FromClient, p => StreamPacket.Parse(p).Frames.Any(f => f is DatagramFrame d && d.StreamId == 1 && d.Data.Span.SequenceEqual(Utf8("one"))));
    }

    [Fact]
    public async Task DatagramQueueIsBoundedAndDropsOldest()
    {
        TestPair pair = CreatePair();
        var (local, remote) = await OpenAndAcceptAsync(pair);
        for (int i = 0; i < 70; i++) local.SendDatagram(Utf8(i.ToString()));
        pair.Tap.Pump();

        List<string> delivered = new();
        while (true)
        {
            ValueTask<byte[]?> pending = remote.ReadDatagramAsync();
            if (!pending.IsCompleted) break;
            byte[]? data = await pending;
            if (data is null) break;
            delivered.Add(Encoding.UTF8.GetString(data));
        }
        Assert.Equal(64, delivered.Count);
        Assert.Equal("6", delivered[0]);
        Assert.Equal("69", delivered[^1]);
    }

    [Fact]
    public async Task RoundTripSampleTriggersAckFrequencyNegotiation()
    {
        TestPair pair = CreatePair();
        StreamChannel local = pair.Client.Open("echo");
        ValueTask<StreamChannel> pending = pair.Server.AcceptAsync();
        pair.Clock.Now = 50;
        pair.Tap.Pump();
        StreamChannel remote = await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(50d, pair.Client.SmoothedRoundTripMilliseconds, 3);
        Assert.Equal(0d, pair.Server.SmoothedRoundTripMilliseconds, 3);
        AckFrequencyFrame frequency = Assert.Single(AllFrames(pair.Tap.FromClient).OfType<AckFrequencyFrame>());
        Assert.Equal(1UL, frequency.Sequence);
        Assert.Equal(4UL, frequency.Every);
        Assert.Equal(5000UL, frequency.DelayMicroseconds);
        Assert.Equal(4, pair.Server.PeerAckEvery);
        Assert.Equal(5000, pair.Server.PeerAckDelayMicroseconds);
        Assert.Equal(8, pair.Client.PeerAckEvery);
        Assert.Equal(5000, pair.Client.PeerAckDelayMicroseconds);
        Assert.False(local.IsReset);
        Assert.Equal(0, pair.Client.UnacknowledgedPacketCount);
    }

    [Fact]
    public async Task CongestionWindowHalvesOnReportedLossAndGrowsOnDelivery()
    {
        List<byte[]> sent = new();
        long now = 0;
        StreamConnection connection = new(new StreamConnectionOptions { NowMilliseconds = () => now }, p => sent.Add(p.ToArray()));
        StreamChannel channel = connection.Open("a");
        await channel.WriteAsync(Utf8("hello"));
        long initial = connection.CongestionWindow;
        Assert.Equal(16L * StreamProtocol.DefaultMaxPacketSize, initial);
        Assert.Equal(2, connection.UnacknowledgedPacketCount);

        connection.ReceivePacket(StreamPacket.ReportOnly(new TallyFrame(1, 2, 1, Array.Empty<TallyStripe>())).Encode());
        long afterLoss = Math.Max(2L * StreamProtocol.DefaultMaxPacketSize, initial / 2);
        Assert.Equal(afterLoss, connection.CongestionWindow);
        Assert.True(connection.UnacknowledgedPacketCount > 2);
        Assert.Contains(AllFrames(sent), f => f is RepairFrame);

        connection.ReceivePacket(StreamPacket.ReportOnly(new TallyFrame(2, 3, 3, Array.Empty<TallyStripe>())).Encode());
        Assert.Equal(afterLoss + StreamProtocol.DefaultMaxPacketSize, connection.CongestionWindow);
        connection.ReceivePacket(StreamPacket.ReportOnly(new TallyFrame(2, 0, 1, Array.Empty<TallyStripe>())).Encode());
        Assert.Equal(afterLoss + StreamProtocol.DefaultMaxPacketSize, connection.CongestionWindow);
        Assert.False(connection.IsClosed);
    }

    [Fact]
    public async Task PacingLimitsBurstsUntilTimeAdvances()
    {
        TestPair pair = CreatePair(clientOptions: c => new StreamConnectionOptions { MaxPacketSize = 300, SendBuffer = 1 << 20, NowMilliseconds = () => c.Now });
        StreamChannel local = pair.Client.Open("echo");
        ValueTask<StreamChannel> pending = pair.Server.AcceptAsync();
        pair.Clock.Now = 40;
        pair.Tap.Pump();
        StreamChannel remote = await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(40d, pair.Client.SmoothedRoundTripMilliseconds, 3);
        pair.Clock.Now += 5;
        pair.Client.Tick();
        pair.Tap.Pump();

        byte[] payload = new byte[3000];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i * 13 + 5);
        await local.WriteAsync(payload);
        local.CompleteWrites();
        pair.Tap.Pump();

        byte[] received = new byte[payload.Length];
        int offset = 0;
        int guard = 0;
        while (offset < received.Length)
        {
            int n = await remote.ReadAsync(received.AsMemory(offset)).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            if (n > 0) offset += n;
            if (offset >= received.Length) break;
            if (guard++ > 80) throw new TimeoutException("paced transfer did not complete");
            pair.Clock.Now += 50;
            pair.Client.Tick();
            pair.Tap.Pump();
        }
        Assert.True(guard > 0, "the whole transfer fit in the initial pacing burst");
        Assert.Equal(payload, received);
        Assert.Equal(0, await remote.ReadAsync(new byte[1]));
        Assert.Equal(0, pair.Client.UnacknowledgedPacketCount);
    }
}
