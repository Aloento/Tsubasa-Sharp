using System.Text;
using Xunit;

namespace TsubasaSharp.UpstreamStreams.Tests;

public sealed class StreamConnectionTests
{
    private static byte[] Utf8(string value) => Encoding.UTF8.GetBytes(value);

    private static byte[] Pattern(int length)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < length; i++) data[i] = (byte)((i * 31 + 7) & 0xFF);
        return data;
    }

    private sealed class LoopClock
    {
        public long Now;
    }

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
                if (ClientToServer.Count > 0)
                {
                    byte[] packet = ClientToServer.Dequeue();
                    Server.ReceivePacket(packet);
                }
                else
                {
                    byte[] packet = ServerToClient.Dequeue();
                    Client.ReceivePacket(packet);
                }
            }
        }
    }

    private sealed record TestPair(StreamConnection Client, StreamConnection Server, WireTap Tap, LoopClock Clock);

    private static TestPair CreatePair(
        Func<LoopClock, StreamConnectionOptions>? clientOptions = null,
        Func<LoopClock, StreamConnectionOptions>? serverOptions = null)
    {
        LoopClock clock = new();
        StreamConnectionOptions client = clientOptions?.Invoke(clock)
            ?? new StreamConnectionOptions { NowMilliseconds = () => clock.Now };
        StreamConnectionOptions server = serverOptions?.Invoke(clock)
            ?? new StreamConnectionOptions { IsClient = false, NowMilliseconds = () => clock.Now };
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

    [Fact]
    public async Task OpenAcceptBidirectionalDataAndFin()
    {
        TestPair pair = CreatePair();
        var (local, remote) = await OpenAndAcceptAsync(pair);
        Assert.Equal(1UL, local.Id);
        Assert.True(local.IsLocal);
        Assert.True(local.Accepted);
        Assert.Equal(1UL, remote.Id);
        Assert.False(remote.IsLocal);
        Assert.True(remote.Accepted);
        Assert.Equal("echo", remote.Address);

        StreamPacket first = StreamPacket.Parse(pair.Tap.FromClient[0]);
        Assert.Equal(1UL, first.PacketNumber);
        Assert.Equal(0UL, first.Below);
        Assert.Equal(new OpenFrame(1UL, "echo"), first.Frames[0]);
        Assert.Equal(new MemberFrame(0, 0), first.Frames[1]);
        Assert.Empty(first.ReportFrames);

        await remote.WriteAsync(Utf8("hello"));
        remote.CompleteWrites();
        pair.Tap.Pump();
        byte[] buffer = new byte[16];
        int n = await local.ReadAsync(buffer);
        Assert.Equal(5, n);
        Assert.Equal("hello", Encoding.UTF8.GetString(buffer, 0, n));
        Assert.Equal(0, await local.ReadAsync(buffer));
        await Assert.ThrowsAsync<InvalidOperationException>(() => remote.WriteAsync(Utf8("x")).AsTask());
        remote.CompleteWrites();

        await local.WriteAsync(Utf8("world"));
        local.CompleteWrites();
        pair.Tap.Pump();
        byte[] other = new byte[16];
        int m = await remote.ReadAsync(other);
        Assert.Equal(5, m);
        Assert.Equal("world", Encoding.UTF8.GetString(other, 0, m));
        Assert.Equal(0, await remote.ReadAsync(other));

        Assert.True(local.WritesCompleted);
        Assert.True(remote.WritesCompleted);
        Assert.Equal(0, pair.Client.UnacknowledgedPacketCount);
        Assert.Equal(0, pair.Server.UnacknowledgedPacketCount);
    }

    [Fact]
    public async Task LargePayloadIsSegmentedAndReassembledInSmallReads()
    {
        TestPair pair = CreatePair(clientOptions: c => new StreamConnectionOptions { MaxPacketSize = 128, NowMilliseconds = () => c.Now });
        var (local, remote) = await OpenAndAcceptAsync(pair);
        byte[] payload = Pattern(5000);
        await local.WriteAsync(payload);
        local.CompleteWrites();
        pair.Tap.Pump();

        int dataFrames = 0;
        int maxPacket = 0;
        foreach (byte[] packetBytes in pair.Tap.FromClient)
        {
            maxPacket = Math.Max(maxPacket, packetBytes.Length);
            foreach (StreamFrame frame in StreamPacket.Parse(packetBytes).Frames)
                if (frame is StreamDataFrame) dataFrames++;
        }
        Assert.True(maxPacket <= 128);
        Assert.True(dataFrames >= 40);

        byte[] received = new byte[payload.Length];
        int offset = 0;
        while (offset < received.Length)
        {
            int n = await remote.ReadAsync(received.AsMemory(offset, Math.Min(37, received.Length - offset)));
            Assert.True(n > 0);
            offset += n;
        }
        Assert.Equal(0, await remote.ReadAsync(new byte[8]));
        Assert.Equal(payload, received);
        Assert.Equal(0, pair.Client.UnacknowledgedPacketCount);
    }

    [Fact]
    public async Task DroppedDataPacketIsRecoveredByRepairBeforeTick()
    {
        TestPair pair = CreatePair();
        var (local, remote) = await OpenAndAcceptAsync(pair);
        bool dropped = false;
        pair.Tap.DropClientToServer = packet =>
        {
            if (dropped) return false;
            StreamPacket parsed = StreamPacket.Parse(packet);
            if (parsed.Frames.Any(f => f is StreamDataFrame d && d.Data.Length > 0))
            {
                dropped = true;
                return true;
            }
            return false;
        };

        await local.WriteAsync(Utf8("hello"));
        local.CompleteWrites();
        pair.Tap.Pump();
        Assert.True(dropped);
        Assert.Equal(1, pair.Tap.DroppedFromClient);
        Assert.Contains(pair.Tap.FromClient, p => StreamPacket.Parse(p).Frames.Any(f => f is RepairFrame));

        byte[] received = new byte[16];
        int n = await remote.ReadAsync(received).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(5, n);
        Assert.Equal("hello", Encoding.UTF8.GetString(received, 0, n));
        Assert.Equal(0, await remote.ReadAsync(new byte[4]));
        Assert.Equal(0, pair.Client.UnacknowledgedPacketCount);
    }

    [Fact]
    public async Task StalledStripeFallsBackToRetransmissionOnTick()
    {
        TestPair pair = CreatePair();
        var (local, remote) = await OpenAndAcceptAsync(pair);
        bool dropping = true;
        pair.Tap.DropClientToServer = packet =>
        {
            if (!dropping) return false;
            StreamPacket parsed = StreamPacket.Parse(packet);
            foreach (StreamFrame frame in parsed.Frames)
            {
                if (frame is RepairFrame) return true;
                if (frame is StreamDataFrame d && d.Data.Length > 0) return true;
            }
            return false;
        };

        await local.WriteAsync(Utf8("hello"));
        local.CompleteWrites();
        pair.Tap.Pump();
        Assert.True(pair.Tap.DroppedFromClient >= 2);

        byte[] received = new byte[16];
        ValueTask<int> readValue = remote.ReadAsync(received);
        Assert.False(readValue.IsCompleted);
        dropping = false;
        pair.Clock.Now += 1000; // default RetransmitMilliseconds is 200
        pair.Client.Tick();
        pair.Tap.Pump();
        int n = await readValue.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(5, n);
        Assert.Equal("hello", Encoding.UTF8.GetString(received, 0, n));
        Assert.Equal(0, await remote.ReadAsync(new byte[4]));
        Assert.Equal(0, pair.Client.UnacknowledgedPacketCount);
    }

    [Fact]
    public void TallyRetiresOnlyPacketsBelowItsSettledWatermark()
    {
        List<byte[]> sent = new();
        long now = 0;
        StreamConnection connection = new(new StreamConnectionOptions { NowMilliseconds = () => now }, p => sent.Add(p.ToArray()));
        StreamChannel channel = connection.Open("x");
        Assert.Equal(1UL, channel.Id);
        Assert.Single(sent);
        Assert.Equal(1, connection.UnacknowledgedPacketCount);

        connection.ReceivePacket(StreamPacket.ReportOnly(new TallyFrame(1, 1, 1, Array.Empty<TallyStripe>())).Encode());
        Assert.Equal(1, connection.UnacknowledgedPacketCount);
        connection.ReceivePacket(StreamPacket.ReportOnly(new TallyFrame(1, 2, 2, Array.Empty<TallyStripe>())).Encode());
        Assert.Equal(0, connection.UnacknowledgedPacketCount);
        connection.ReceivePacket(StreamPacket.ReportOnly(new TallyFrame(1, 0, 1, Array.Empty<TallyStripe>())).Encode());
        Assert.Equal(0, connection.UnacknowledgedPacketCount);
        Assert.Single(sent);
        Assert.False(connection.IsClosed);
    }

    [Fact]
    public async Task SmallReceiveWindowDrivesMaxDataAndConnectionWindowUpdates()
    {
        TestPair pair = CreatePair(serverOptions: c => new StreamConnectionOptions
        {
            IsClient = false,
            StreamWindow = 256,
            ConnectionWindow = 1024,
            NowMilliseconds = () => c.Now,
        });
        var (local, remote) = await OpenAndAcceptAsync(pair);
        byte[] payload = Pattern(2000);
        await local.WriteAsync(payload);
        local.CompleteWrites();
        pair.Tap.Pump();

        byte[] received = new byte[payload.Length];
        int offset = 0;
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
        while (offset < payload.Length)
        {
            int want = Math.Min(64, payload.Length - offset);
            int n = await remote.ReadAsync(received.AsMemory(offset, want)).AsTask().WaitAsync(cts.Token);
            Assert.True(n > 0);
            offset += n;
            pair.Tap.Pump();
        }
        Assert.Equal(0, await remote.ReadAsync(new byte[1]).AsTask().WaitAsync(cts.Token));
        pair.Tap.Pump();
        Assert.Equal(payload, received);

        List<StreamFrame> serverFrames = new();
        foreach (byte[] packetBytes in pair.Tap.FromServer)
        {
            StreamPacket parsed = StreamPacket.Parse(packetBytes);
            serverFrames.AddRange(parsed.ReportFrames);
            serverFrames.AddRange(parsed.Frames);
        }
        Assert.Contains(serverFrames, f => f is WindowsFrame w && w.StreamWindow == 256 && w.ConnectionWindow == 1024);
        Assert.Contains(serverFrames, f => f is MaxDataFrame md && md.StreamId == 1 && md.Maximum > 256);
        Assert.Contains(serverFrames, f => f is MaxDataFrame md && md.StreamId == 0 && md.Maximum > 1024);
        Assert.Equal(0, pair.Client.UnacknowledgedPacketCount);
    }

    [Fact]
    public async Task StreamDataBeyondReceiveWindowResetsWithFlowControlViolation()
    {
        TestPair pair = CreatePair();
        var (local, remote) = await OpenAndAcceptAsync(pair);
        bool dropped = false;
        pair.Tap.DropClientToServer = packet =>
        {
            if (dropped) return false;
            StreamPacket parsed = StreamPacket.Parse(packet);
            if (parsed.Frames.Any(f => f is StreamDataFrame d && d.Data.Length > 0))
            {
                dropped = true;
                return true;
            }
            return false;
        };
        await local.WriteAsync(Utf8("x"));
        pair.Tap.Pump();
        Assert.True(dropped);

        StreamDataFrame violation = new(1UL, StreamProtocol.DefaultStreamWindow + 5, ReadOnlyMemory<byte>.Empty, false);
        byte[] rawPacket = StreamPacket.Create(2, 0, new StreamFrame[] { violation }).Encode();
        pair.Server.ReceivePacket(rawPacket);
        pair.Tap.Pump();

        StreamResetException readError = await Assert.ThrowsAsync<StreamResetException>(() => local.ReadAsync(new byte[1]).AsTask());
        Assert.Equal(StreamResetCodes.FlowControlViolation, readError.Code);
        StreamResetException writeError = await Assert.ThrowsAsync<StreamResetException>(() => remote.WriteAsync(new byte[1]).AsTask());
        Assert.Equal(StreamResetCodes.FlowControlViolation, writeError.Code);
        Assert.True(local.IsReset);
        Assert.True(remote.IsReset);
        Assert.Contains(pair.Tap.FromServer, p => StreamPacket.Parse(p).Frames.Any(f => f is ResetFrame r && r.StreamId == 1 && r.Code == 2));
    }

    [Fact]
    public async Task PeerResetFailsBlockedWriterAndBlockedReaderWithItsCode()
    {
        TestPair pair = CreatePair(
            clientOptions: c => new StreamConnectionOptions { SendBuffer = 64, StreamWindow = 32, ConnectionWindow = 128, NowMilliseconds = () => c.Now },
            serverOptions: c => new StreamConnectionOptions { IsClient = false, SendBuffer = 64, NowMilliseconds = () => c.Now });

        var (clientA, serverA) = await OpenAndAcceptAsync(pair, "a");
        Task writeTask = serverA.WriteAsync(new byte[200]).AsTask();
        pair.Tap.Pump();
        Assert.False(writeTask.IsCompleted);
        clientA.Reset(StreamResetCodes.Stopped);
        pair.Tap.Pump();
        StreamResetException writeError = await Assert.ThrowsAsync<StreamResetException>(() => writeTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(StreamResetCodes.Stopped, writeError.Code);
        StreamResetException localReadError = await Assert.ThrowsAsync<StreamResetException>(() => clientA.ReadAsync(new byte[1]).AsTask());
        Assert.Equal(StreamResetCodes.Stopped, localReadError.Code);

        StreamChannel clientB = pair.Client.Open("b");
        ValueTask<StreamChannel> pending = pair.Server.AcceptAsync();
        pair.Tap.Pump();
        StreamChannel serverB = await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3UL, clientB.Id);
        Assert.Equal(3UL, serverB.Id);
        Task<int> blockedRead = clientB.ReadAsync(new byte[8]).AsTask();
        Assert.False(blockedRead.IsCompleted);
        serverB.Reset(StreamResetCodes.Stopped);
        pair.Tap.Pump();
        StreamResetException readError = await Assert.ThrowsAsync<StreamResetException>(() => blockedRead.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(StreamResetCodes.Stopped, readError.Code);
        Assert.True(clientB.IsReset);
        Assert.True(serverB.IsReset);
        Assert.False(clientB.WritesCompleted);
    }

    [Fact]
    public async Task ServerCanOpenEvenStreamsAndClientAccepts()
    {
        TestPair pair = CreatePair();
        StreamChannel serverLocal = pair.Server.Open("reverse");
        ValueTask<StreamChannel> pending = pair.Client.AcceptAsync();
        pair.Tap.Pump();
        StreamChannel clientRemote = await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2UL, serverLocal.Id);
        Assert.True(serverLocal.IsLocal);
        Assert.Equal(2UL, clientRemote.Id);
        Assert.False(clientRemote.IsLocal);
        Assert.Equal("reverse", clientRemote.Address);

        await serverLocal.WriteAsync(Utf8("down"));
        serverLocal.CompleteWrites();
        pair.Tap.Pump();
        byte[] buffer = new byte[8];
        int n = await clientRemote.ReadAsync(buffer);
        Assert.Equal(4, n);
        Assert.Equal("down", Encoding.UTF8.GetString(buffer, 0, n));
        Assert.Equal(0, await clientRemote.ReadAsync(buffer));
    }

    [Fact]
    public async Task TallyBeyondSentPacketsSendsGoneAndClosesEverything()
    {
        List<byte[]> sent = new();
        StreamConnection connection = new(new StreamConnectionOptions(), p => sent.Add(p.ToArray()));
        StreamChannel channel = connection.Open("x");
        Assert.Single(sent);
        connection.ReceivePacket(StreamPacket.ReportOnly(new TallyFrame(5, 5, 5, Array.Empty<TallyStripe>())).Encode());
        Assert.True(connection.IsClosed);
        Assert.Equal(2, sent.Count);
        StreamPacket gone = StreamPacket.Parse(sent[^1]);
        Assert.True(gone.IsReportOnly);
        Assert.IsType<GoneFrame>(Assert.Single(gone.ReportFrames));
        await Assert.ThrowsAsync<StreamConnectionClosedException>(() => connection.AcceptAsync().AsTask());
        await Assert.ThrowsAsync<StreamConnectionClosedException>(() => channel.ReadAsync(new byte[1]).AsTask());
        await Assert.ThrowsAsync<StreamConnectionClosedException>(() => channel.WriteAsync(new byte[1]).AsTask());
        Assert.Throws<StreamConnectionClosedException>(() => channel.CompleteWrites());
        Assert.Throws<StreamConnectionClosedException>(() => connection.Open("y"));
    }

    [Fact]
    public void InvalidPacketsAreDroppedAndDuplicatesAreStillTallied()
    {
        List<byte[]> sent = new();
        StreamConnection connection = new(new StreamConnectionOptions(), p => sent.Add(p.ToArray()));
        connection.ReceivePacket(new byte[] { 0xFF });
        Assert.False(connection.IsClosed);
        Assert.Empty(sent);
        connection.ReceivePacket(new byte[] { 0x01, 0x02, 0x06 });
        Assert.Empty(sent);

        connection.ReceivePacket(StreamPacket.Create(1, 0, new StreamFrame[] { new PingFrame() }).Encode());
        StreamPacket reply = StreamPacket.Parse(Assert.Single(sent));
        Assert.True(reply.IsReportOnly);
        TallyFrame tally = Assert.IsType<TallyFrame>(Assert.Single(reply.ReportFrames));
        Assert.Equal(1UL, tally.Largest);
        Assert.Equal(2UL, tally.Next);
        Assert.Equal(2UL, tally.Settled);
        Assert.Empty(tally.Stripes);

        byte[] emptyOwn = StreamPacket.Create(2, 0, Array.Empty<StreamFrame>()).Encode();
        connection.ReceivePacket(emptyOwn);
        connection.ReceivePacket(emptyOwn);
        Assert.Equal(3, sent.Count);
        TallyFrame second = Assert.IsType<TallyFrame>(Assert.Single(StreamPacket.Parse(sent[1]).ReportFrames));
        Assert.Equal(2UL, second.Largest);
        Assert.Equal(3UL, second.Next);
        TallyFrame third = Assert.IsType<TallyFrame>(Assert.Single(StreamPacket.Parse(sent[2]).ReportFrames));
        Assert.Equal(2UL, third.Largest);
        Assert.Equal(3UL, third.Next);
    }

    [Fact]
    public async Task DuplicateDataPacketIsNotDeliveredTwiceButIsAcknowledgedAggressively()
    {
        TestPair pair = CreatePair();
        var (local, remote) = await OpenAndAcceptAsync(pair);
        await local.WriteAsync(Utf8("abc"));
        pair.Tap.Pump();
        byte[] buffer = new byte[8];
        int n = await remote.ReadAsync(buffer);
        Assert.Equal(3, n);
        Assert.Equal("abc", Encoding.UTF8.GetString(buffer, 0, n));

        byte[] dataPacket = pair.Tap.FromClient.First(p => StreamPacket.Parse(p).Frames.Any(f => f is StreamDataFrame d && d.Data.Length > 0));
        int serverSentBefore = pair.Tap.FromServer.Count;
        pair.Server.ReceivePacket(dataPacket);
        Assert.Equal(serverSentBefore + 1, pair.Tap.FromServer.Count);
        StreamPacket reply = StreamPacket.Parse(pair.Tap.FromServer[^1]);
        Assert.True(reply.IsReportOnly);
        Assert.IsType<TallyFrame>(Assert.Single(reply.ReportFrames));

        using CancellationTokenSource cts = new();
        ValueTask<int> blocked = remote.ReadAsync(buffer, cts.Token);
        Assert.False(blocked.IsCompleted);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocked.AsTask());
    }

    [Fact]
    public void OpenRespectsStreamLimitAndAddressLength()
    {
        TestPair pair = CreatePair(clientOptions: c => new StreamConnectionOptions { MaxStreams = 1, NowMilliseconds = () => c.Now });
        StreamChannel first = pair.Client.Open("a");
        Assert.Equal(1UL, first.Id);
        Assert.Throws<InvalidOperationException>(() => pair.Client.Open("b"));
        Assert.Throws<ArgumentOutOfRangeException>(() => pair.Client.Open(new string('a', 256)));
    }
}
