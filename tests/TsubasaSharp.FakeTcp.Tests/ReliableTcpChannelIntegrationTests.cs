using System.Text;
using TsubasaSharp.FakeTcp;
using Xunit;

namespace TsubasaSharp.FakeTcp.Tests;

/// <summary>
/// Deterministic, raw-socket-free integration tests for the production reliable channel.
/// Every packet crosses an in-memory link; a manual clock drives retransmission timers.
/// </summary>
public sealed class ReliableTcpChannelIntegrationTests
{
    private sealed class ManualClock
    {
        public TimeSpan Now { get; private set; }
        public TimeSpan Read() => Now;
        public void Advance(TimeSpan delta) => Now += delta;
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => 0;
        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private readonly record struct InFlight(bool ToServer, byte[] Packet);

    private sealed class InMemoryLink
    {
        private readonly List<InFlight> _inFlight = new();

        public ManualClock Clock { get; } = new();
        public ReliableTcpChannel Client { get; }
        public ReliableTcpChannel Server { get; }

        public InMemoryLink(ReliableTcpOptions options, ushort clientPort = 40000)
        {
            Client = new ReliableTcpChannel(
                TestHelpers.ClientIp, clientPort, TestHelpers.ServerIp, 443,
                1000, isServer: false, options, Clock.Read,
                (packet, _) => Enqueue(new InFlight(ToServer: true, packet)));
            Server = new ReliableTcpChannel(
                TestHelpers.ServerIp, 443, TestHelpers.ClientIp, clientPort,
                5000, isServer: true, options, Clock.Read,
                (packet, _) => Enqueue(new InFlight(ToServer: false, packet)));
        }

        public int InFlightCount
        {
            get { lock (_inFlight) return _inFlight.Count; }
        }

        public int Count(bool toServer)
        {
            lock (_inFlight)
                return _inFlight.Count(x => x.ToServer == toServer);
        }

        private void Enqueue(InFlight item)
        {
            lock (_inFlight)
                _inFlight.Add(item);
        }

        public InFlight Dequeue(bool toServer)
        {
            lock (_inFlight)
            {
                int index = _inFlight.FindIndex(x => x.ToServer == toServer);
                if (index < 0)
                    throw new InvalidOperationException("no in-flight packet in the requested direction");
                InFlight item = _inFlight[index];
                _inFlight.RemoveAt(index);
                return item;
            }
        }

        public void Deliver(InFlight item)
        {
            if (item.ToServer)
                Server.OnPacket(item.Packet);
            else
                Client.OnPacket(item.Packet);
        }

        /// <summary>Delivers every currently in-flight packet until the link is quiet.</summary>
        public void PumpAll()
        {
            int guard = 0;
            while (true)
            {
                InFlight item;
                lock (_inFlight)
                {
                    if (_inFlight.Count == 0)
                        break;
                    item = _inFlight[0];
                    _inFlight.RemoveAt(0);
                }
                if (++guard > 10_000)
                    throw new InvalidOperationException("in-memory network did not quiesce");
                Deliver(item);
            }
        }

        public void Handshake()
        {
            Assert.NotNull(Client.Open());
            PumpAll();
            Assert.True(Client.Established);
            Assert.True(Server.Established);
            Assert.Equal(0, InFlightCount);
        }
    }

    private static ReliableTcpOptions StandardOptions() => new()
    {
        MaxSegmentPayload = 16,
        MaxSendBufferedBytes = 64,
        MaxSendBufferedSegments = 4,
        MaxReceiveBufferedBytes = 64,
        MaxReceiveBufferedSegments = 4,
        MaxDeliveredDatagrams = 8,
        MaxOutgoingPackets = 64,
        InitialRto = TimeSpan.FromMilliseconds(50),
        MaxRto = TimeSpan.FromMilliseconds(400),
    };

    private static ParsedTcpPacket Parse(byte[] raw)
    {
        Assert.True(Ipv4Tcp.TryParse(raw, out ParsedTcpPacket parsed, out FakeTcpParseError error), error.ToString());
        return parsed;
    }

    [Fact]
    public void LostData_IsRetransmittedOnRto_AndDeliveredExactlyOnce()
    {
        InMemoryLink link = new(StandardOptions());
        link.Handshake();
        link.Client.Send("lost-then-found"u8);
        Assert.Equal(1, link.Count(toServer: true));
        _ = link.Dequeue(toServer: true); // drop the original data segment
        Assert.Equal(1, link.Client.PendingSendSegments);
        Assert.Equal(15, link.Client.PendingSendBytes);

        link.Clock.Advance(TimeSpan.FromMilliseconds(49));
        Assert.Equal(0, link.Client.Tick());
        Assert.Equal(0, link.Count(toServer: true));
        link.Clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, link.Client.Tick());
        Assert.Equal(1, link.Count(toServer: true));
        Assert.Equal(1, link.Client.Statistics.Retransmissions);

        link.PumpAll();
        Assert.True(link.Server.TryReceive(out byte[]? received));
        Assert.Equal("lost-then-found"u8.ToArray(), received);
        Assert.False(link.Server.TryReceive(out _));
        Assert.Equal(0, link.Client.PendingSendBytes);
        Assert.Equal(0, link.Client.PendingSendSegments);
        Assert.True(link.Client.Established);
        Assert.True(link.Server.Established);
    }

    [Fact]
    public void OutOfOrder_IsReassembledAndDeliveredInOrder_AfterTheGapFills()
    {
        InMemoryLink link = new(StandardOptions());
        link.Handshake();
        link.Client.Send("first"u8);
        link.Client.Send("second"u8);
        link.Client.Send("third"u8);
        InFlight first = link.Dequeue(toServer: true);
        InFlight second = link.Dequeue(toServer: true);
        InFlight third = link.Dequeue(toServer: true);
        Assert.Equal(0, link.Count(toServer: true));
        Assert.Equal(3, link.Client.PendingSendSegments);

        // Deliver the third segment first: it is buffered, but nothing is delivered.
        link.Deliver(third);
        link.PumpAll();
        Assert.Equal(1, link.Server.ReceiveBufferedSegments);
        Assert.False(link.Server.TryReceive(out _));
        Assert.True(link.Client.PendingSendSegments >= 2);

        // Deliver the first segment: the second is still missing, so only it is ACKed.
        link.Deliver(first);
        link.PumpAll();
        // The first segment is now contiguous and becomes deliverable; the third
        // remains held in the reorder buffer until the middle segment arrives.
        Assert.Equal(1, link.Server.ReceiveBufferedSegments);
        Assert.True(link.Server.TryReceive(out byte[]? firstOut));
        Assert.Equal("first"u8.ToArray(), firstOut);
        Assert.False(link.Server.TryReceive(out _));
        Assert.Equal(2, link.Client.PendingSendSegments);

        // Delivering the middle segment fills the hole and flushes the remaining two in order.
        link.Deliver(second);
        link.PumpAll();
        Assert.True(link.Server.TryReceive(out byte[]? d2));
        Assert.True(link.Server.TryReceive(out byte[]? d3));
        Assert.Equal("second"u8.ToArray(), d2);
        Assert.Equal("third"u8.ToArray(), d3);
        Assert.False(link.Server.TryReceive(out _));
        Assert.True(link.Server.Statistics.OutOfOrderSegments >= 1);
        Assert.Equal(0, link.Server.ReceiveBufferedSegments);
        Assert.Equal(0, link.Server.ReceiveBufferedBytes);
        Assert.Equal(0, link.Client.PendingSendBytes);
        Assert.Equal(0, link.Client.PendingSendSegments);
    }

    [Fact]
    public void DuplicatePacket_IsDeliveredOnce_AndReacknowledged()
    {
        InMemoryLink link = new(StandardOptions());
        link.Handshake();
        link.Client.Send("dup"u8);
        InFlight packet = link.Dequeue(toServer: true);
        link.Deliver(packet);
        link.Deliver(packet);
        link.PumpAll();
        Assert.True(link.Server.TryReceive(out byte[]? received));
        Assert.Equal("dup"u8.ToArray(), received);
        Assert.False(link.Server.TryReceive(out _));
        Assert.Equal(1, link.Server.Statistics.DataSegmentsReceived);
        Assert.Equal(1, link.Server.Statistics.DuplicateSegments);
        Assert.True(link.Server.Statistics.AcksSent >= 2);
        Assert.Equal(0, link.Client.PendingSendBytes);
        Assert.Equal(0, link.Client.PendingSendSegments);
    }

    [Fact]
    public async Task LostFin_IsRetransmitted_HalfCloseAllowsTrailingData_AndReachesClosed()
    {
        InMemoryLink link = new(StandardOptions());
        link.Handshake();
        link.Client.Send("last"u8);
        Assert.NotNull(link.Client.Close());
        Assert.Equal(ReliableTcpState.FinWait1, link.Client.State);

        InFlight data = link.Dequeue(toServer: true);
        _ = link.Dequeue(toServer: true); // drop the FIN behind the data
        link.Deliver(data);
        link.PumpAll();
        Assert.True(link.Server.TryReceive(out byte[]? received));
        Assert.Equal("last"u8.ToArray(), received);
        Assert.Equal(ReliableTcpState.FinWait1, link.Client.State);
        Assert.Equal(1, link.Client.PendingSendSegments);

        link.Clock.Advance(TimeSpan.FromMilliseconds(50));
        Assert.Equal(1, link.Client.Tick());
        link.PumpAll();
        Assert.Equal(ReliableTcpState.FinWait2, link.Client.State);
        Assert.Equal(ReliableTcpState.CloseWait, link.Server.State);
        Assert.True(link.Server.RemoteClosed);
        Assert.Equal(1, link.Client.Statistics.Retransmissions);
        Assert.Equal(0, link.Client.PendingSendSegments);

        // The side that received FIN may still send in CloseWait; the half-closed
        // peer in FinWait2 must still receive and acknowledge it.
        link.Server.Send("after-fin"u8);
        link.PumpAll();
        Assert.True(link.Client.TryReceive(out byte[]? trailing));
        Assert.Equal("after-fin"u8.ToArray(), trailing);
        Assert.Equal(ReliableTcpState.FinWait2, link.Client.State);
        Assert.Equal(0, link.Server.PendingSendSegments);

        Assert.NotNull(link.Server.Close());
        link.PumpAll();
        Assert.Equal(ReliableTcpState.Closed, link.Client.State);
        Assert.Equal(ReliableTcpState.Closed, link.Server.State);
        Assert.False(link.Client.ClosedByReset);
        Assert.False(link.Server.ClosedByReset);
        Assert.False(link.Client.TrySend("x"u8));
        Assert.False(link.Server.TrySend("x"u8));
        await Assert.ThrowsAsync<IOException>(() => link.Client.ReceiveAsync().AsTask());
        await Assert.ThrowsAsync<IOException>(() => link.Server.ReceiveAsync().AsTask());
    }

    [Fact]
    public async Task Reset_ClosesPeerClearsPendingState_AndReturnsRstToTheOtherSide()
    {
        InMemoryLink link = new(StandardOptions());
        link.Handshake();
        // Capture the server-to-client RST before the server sends data, so its
        // sequence number still addresses the client's expected receive byte.
        byte[] reply = link.Server.Reset();
        link.Server.Send("unacked"u8);
        _ = link.Dequeue(toServer: false); // drop the server's data so it stays pending
        Assert.Equal(1, link.Server.PendingSendSegments);

        byte[] rst = link.Client.Reset();
        Assert.Equal(ReliableTcpState.Established, link.Client.State); // Reset only builds the packet
        link.Deliver(new InFlight(ToServer: true, rst));
        Assert.Equal(ReliableTcpState.Closed, link.Server.State);
        Assert.True(link.Server.ClosedByReset);
        Assert.Equal(0, link.Server.PendingSendBytes);
        Assert.Equal(0, link.Server.PendingSendSegments);
        Assert.False(link.Server.TrySend("x"u8));

        link.Deliver(new InFlight(ToServer: false, reply));
        Assert.Equal(ReliableTcpState.Closed, link.Client.State);
        Assert.True(link.Client.ClosedByReset);
        Assert.Equal(0, link.Client.PendingSendBytes);
        Assert.False(link.Client.TrySend("x"u8));
        await Assert.ThrowsAsync<IOException>(() => link.Client.ReceiveAsync().AsTask());
        await Assert.ThrowsAsync<IOException>(() => link.Server.ReceiveAsync().AsTask());
    }

    [Fact]
    public async Task Rst_WakesASenderBlockedOnBackpressure()
    {
        ReliableTcpOptions options = StandardOptions() with
        {
            MaxSegmentPayload = 4,
            MaxSendBufferedBytes = 4,
            MaxSendBufferedSegments = 1,
        };
        InMemoryLink link = new(options);
        link.Handshake();
        link.Client.Send("aaaa"u8);
        Assert.Equal(1, link.Client.PendingSendSegments);
        Task blocked = link.Client.SendAsync("bbbb"u8.ToArray()).AsTask();
        Assert.False(blocked.IsCompleted);

        byte[] rst = link.Server.Reset();
        link.Deliver(new InFlight(ToServer: false, rst));
        Assert.Equal(ReliableTcpState.Closed, link.Client.State);
        Assert.True(link.Client.ClosedByReset);
        await Assert.ThrowsAsync<InvalidOperationException>(() => blocked.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, link.Client.PendingSendBytes);
        Assert.Equal(0, link.Client.PendingSendSegments);
    }

    [Fact]
    public async Task SendBackpressure_IsBounded_ResumesAfterAck_AndCancellationDoesNotEnqueue()
    {
        ReliableTcpOptions options = StandardOptions() with
        {
            MaxSegmentPayload = 8,
            MaxSendBufferedBytes = 16,
            MaxSendBufferedSegments = 2,
        };
        InMemoryLink link = new(options);
        link.Handshake();
        link.Client.Send("12345678"u8);
        link.Client.Send("abcdefgh"u8);
        Assert.Equal(16, link.Client.PendingSendBytes);
        Assert.Equal(2, link.Client.PendingSendSegments);
        Assert.Equal(2, link.Count(toServer: true));
        Assert.False(link.Client.TrySend("x"u8));
        Assert.True(link.Client.Statistics.SendRejections >= 1);

        using CancellationTokenSource cts = new();
        Task cancelled = link.Client.SendAsync("z"u8.ToArray(), cts.Token).AsTask();
        Assert.False(cancelled.IsCompleted);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.Equal(16, link.Client.PendingSendBytes);
        Assert.Equal(2, link.Client.PendingSendSegments);

        Task resumed = link.Client.SendAsync("x"u8.ToArray()).AsTask();
        Assert.False(resumed.IsCompleted);

        // Deliver only the first data packet and route its ACK back without
        // delivering the second data packet; one slot must wake the waiter.
        InFlight firstData = link.Dequeue(toServer: true);
        link.Deliver(firstData);
        InFlight firstAck = link.Dequeue(toServer: false);
        link.Deliver(firstAck);
        await resumed.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(9, link.Client.PendingSendBytes);
        Assert.Equal(2, link.Client.PendingSendSegments);

        Assert.True(link.Server.TryReceive(out byte[]? first));
        Assert.Equal("12345678"u8.ToArray(), first);
        Assert.False(link.Server.TryReceive(out _));
        link.PumpAll();
        Assert.True(link.Server.TryReceive(out byte[]? second));
        Assert.True(link.Server.TryReceive(out byte[]? third));
        Assert.Equal("abcdefgh"u8.ToArray(), second);
        Assert.Equal("x"u8.ToArray(), third);
        Assert.False(link.Server.TryReceive(out _));
        Assert.Equal(0, link.Client.PendingSendBytes);
        Assert.Equal(0, link.Client.PendingSendSegments);
    }

    [Fact]
    public async Task ConcurrentConnections_AreIsolated_AndReliableThroughProductionChannels()
    {
        const int FlowCount = 8;
        Task[] tasks = new Task[FlowCount];
        for (int i = 0; i < FlowCount; i++)
        {
            int flow = i;
            tasks[i] = Task.Run(() => RunConcurrentFlow(flow));
        }
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(30));
    }

    private static void RunConcurrentFlow(int flow)
    {
        InMemoryLink link = new(StandardOptions(), (ushort)(41000 + flow));
        link.Handshake();
        for (int i = 0; i < 8; i++)
        {
            byte[] payload = Encoding.UTF8.GetBytes($"flow-{flow}-msg-{i}");
            link.Client.Send(payload);
            if (i % 3 == 0)
            {
                // Drop every third flow's first attempt and recover via the RTO clock.
                _ = link.Dequeue(toServer: true);
                link.Clock.Advance(TimeSpan.FromMilliseconds(50));
                Assert.Equal(1, link.Client.Tick());
            }
            link.PumpAll();
            Assert.True(link.Server.TryReceive(out byte[]? received));
            Assert.Equal(payload, received);
            Assert.False(link.Server.TryReceive(out _));
            Assert.Equal(0, link.Client.PendingSendSegments);

            byte[] reply = Encoding.UTF8.GetBytes($"reply-{flow}-{i}");
            link.Server.Send(reply);
            link.PumpAll();
            Assert.True(link.Client.TryReceive(out byte[]? gotReply));
            Assert.Equal(reply, gotReply);
            Assert.False(link.Client.TryReceive(out _));
            Assert.Equal(0, link.Server.PendingSendSegments);
        }
        Assert.True(link.Client.Statistics.Retransmissions >= 3);
        Assert.NotNull(link.Client.Close());
        link.PumpAll();
        Assert.True(link.Server.RemoteClosed);
        Assert.NotNull(link.Server.Close());
        link.PumpAll();
        Assert.Equal(ReliableTcpState.Closed, link.Client.State);
        Assert.Equal(ReliableTcpState.Closed, link.Server.State);
        Assert.False(link.Client.ClosedByReset);
        Assert.False(link.Server.ClosedByReset);
        Assert.Equal(0, link.Client.PendingSendBytes);
        Assert.Equal(0, link.Server.PendingSendBytes);
    }

    [Fact]
    public async Task PeerTable_ReusesAndReplacesChannels_AndClearAbortsBlockedReceives()
    {
        ManualTimeProvider time = new();
        ManualClock clock = new();
        List<byte[]> sent = new();
        PeerTable table = new(
            0x2000, maxPeers: 4, peerTtl: TimeSpan.FromMinutes(5), sweepInterval: TimeSpan.FromSeconds(30),
            time, StandardOptions(), clock.Read, (packet, _) => sent.Add(packet));

        byte[] syn1 = TestHelpers.BuildPacket(TcpFlags.Syn, 1000, 0, srcPort: 40000, dstPort: 443, fromClient: true);
        ReliableTcpChannel? first = table.GetOrCreate(Parse(syn1));
        Assert.NotNull(first);
        first!.OnPacket(syn1);
        Assert.Single(sent);
        Assert.Equal(ReliableTcpState.SynRcvd, first.State);

        byte[] rst = TestHelpers.BuildPacket(TcpFlags.Rst, 1001, 0, srcPort: 40000, dstPort: 443, fromClient: true);
        first.OnPacket(rst);
        Assert.Equal(ReliableTcpState.Closed, first.State);
        Assert.True(first.ClosedByReset);

        // A fresh SYN without ACK after the prior flow closed starts a new
        // reliable channel (with a fresh ISN) for the same 4-tuple.
        byte[] syn2 = TestHelpers.BuildPacket(TcpFlags.Syn, 7000, 0, srcPort: 40000, dstPort: 443, fromClient: true);
        ReliableTcpChannel? second = table.GetOrCreate(Parse(syn2));
        Assert.NotNull(second);
        Assert.NotSame(first, second);
        Assert.Equal(unchecked(first.InitialSequenceNumber + 0x01000000u), second!.InitialSequenceNumber);
        Assert.Equal(1, table.Count);
        Assert.True(table.TryGet(new Ipv4EndPoint(TestHelpers.ClientIp, 40000), out ReliableTcpChannel? lookedUp));
        Assert.Same(second, lookedUp);
        int before = sent.Count;
        second.OnPacket(syn2);
        Assert.Equal(before + 1, sent.Count);
        Assert.Equal(ReliableTcpState.SynRcvd, second.State);

        Task<byte[]> waiter = second.ReceiveAsync().AsTask();
        Assert.False(waiter.IsCompleted);
        table.Clear();
        Assert.Equal(0, table.Count);
        Assert.True(second.IsTerminated);
        await Assert.ThrowsAsync<IOException>(() => waiter.WaitAsync(TimeSpan.FromSeconds(5)));
    }
}
