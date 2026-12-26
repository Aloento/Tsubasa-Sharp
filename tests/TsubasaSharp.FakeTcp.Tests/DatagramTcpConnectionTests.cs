using TsubasaSharp.FakeTcp;
using Xunit;

namespace TsubasaSharp.FakeTcp.Tests;

public sealed class DatagramTcpConnectionTests
{
    private const ushort ClientPort = DatagramTcpTestKit.ClientPort;
    private const ushort ServerPort = DatagramTcpTestKit.ServerPort;
    private const uint ClientIsn = DatagramTcpTestKit.ClientIsn;
    private const uint ServerIsn = DatagramTcpTestKit.ServerIsn;

    private sealed class InMemoryLink
    {
        public readonly DatagramTcpEndpoint Server;
        public readonly DatagramTcpConnection Connection;
        public readonly PacketRecorder FromClient = new();
        public readonly PacketRecorder FromServer = new();
        public readonly List<byte[]> DeliveredToServer = new();
        public TimeSpan Now;
        public Func<byte[], bool>? DropClientToServer { get; set; }
        public Func<byte[], bool>? DropServerToClient { get; set; }

        public InMemoryLink(
            uint clientIsn = ClientIsn,
            uint serverIsn = ServerIsn,
            ushort clientPort = ClientPort,
            int capacity = 256,
            TimeSpan? retry = null)
        {
            Server = new DatagramTcpEndpoint(TestHelpers.ServerIp, ServerPort, TestHelpers.ClientIp, clientPort, serverIsn, isServer: true);
            Connection = new DatagramTcpConnection(
                TestHelpers.ClientIp,
                clientPort,
                TestHelpers.ServerIp,
                ServerPort,
                clientIsn,
                OnClientSend,
                () => Now,
                capacity,
                retry);
        }

        private void OnClientSend(ReadOnlySpan<byte> packet, Ipv4Address destination)
        {
            _ = destination;
            byte[] copy = packet.ToArray();
            FromClient.Record(copy);
            if (DropClientToServer?.Invoke(copy) == true)
                return;
            Server.OnPacket(copy, out byte[]? reply, out byte[]? datagram);
            if (datagram is not null)
                DeliveredToServer.Add(datagram);
            if (reply is not null)
                DeliverServerPacket(reply);
        }

        public void DeliverFromServer(ReadOnlySpan<byte> packet) => DeliverServerPacket(packet.ToArray());

        private void DeliverServerPacket(byte[] packet)
        {
            FromServer.Record(packet);
            if (DropServerToClient?.Invoke(packet) == true)
                return;
            Connection.OnPacket(packet);
        }

        public byte[] SendFromServer(ReadOnlySpan<byte> payload)
        {
            Assert.True(Server.TrySend(payload, out byte[]? packet));
            DeliverServerPacket(packet!);
            return packet!;
        }

        public void Handshake()
        {
            Assert.NotNull(Connection.Open());
            Assert.True(Connection.IsEstablished);
            Assert.True(Server.Established);
        }
    }

    [Fact]
    public void Handshake_ThenDatagramsFlowAndCloseSendsReset()
    {
        InMemoryLink link = new();
        Assert.Equal(new Ipv4EndPoint(TestHelpers.ClientIp, ClientPort), link.Connection.LocalEndPoint);
        Assert.Equal(new Ipv4EndPoint(TestHelpers.ServerIp, ServerPort), link.Connection.RemoteEndPoint);
        Assert.Equal(ClientIsn, link.Connection.InitialSequenceNumber);

        link.Handshake();
        Assert.True(link.Connection.IsEstablished);
        Assert.False(link.Connection.IsClosed);
        Assert.False(link.Connection.ClosedByPeer);
        Assert.Equal(2, link.FromClient.Count); // SYN + third ACK
        Assert.Equal(1, link.FromServer.Count); // SYN-ACK
        Assert.Equal(TcpFlags.Syn, DatagramTcpTestKit.Parse(link.FromClient[0]).Flags);
        Assert.Equal(TcpFlags.Ack, DatagramTcpTestKit.Parse(link.FromClient[1]).Flags);
        Assert.Equal(TcpFlags.Syn | TcpFlags.Ack, DatagramTcpTestKit.Parse(link.FromServer[0]).Flags);

        byte[] payload = TestHelpers.Pattern(37, 1);
        Assert.Equal(37, link.Connection.Send(payload));
        Assert.Single(link.DeliveredToServer);
        Assert.Equal(payload, link.DeliveredToServer[0]);
        Assert.Equal(3, link.FromClient.Count);
        ParsedTcpPacket dataPacket = DatagramTcpTestKit.Parse(link.FromClient[2]);
        Assert.Equal(TcpFlags.Psh | TcpFlags.Ack, dataPacket.Flags);
        Assert.Equal(unchecked(ClientIsn + 1), dataPacket.SequenceNumber);
        Assert.Equal(unchecked(ServerIsn + 1), dataPacket.AcknowledgmentNumber);
        Assert.Equal(payload, dataPacket.Payload.ToArray());

        byte[] serverPayload = TestHelpers.Pattern(85, 2);
        link.SendFromServer(serverPayload);
        Assert.True(link.Connection.TryReceive(out byte[]? received));
        Assert.Equal(serverPayload, received);
        Assert.False(link.Connection.TryReceive(out _));

        DatagramTcpStatistics stats = link.Connection.Statistics;
        Assert.Equal(3, stats.PacketsSent);
        Assert.Equal(2, stats.PacketsReceived);
        Assert.Equal(1, stats.DatagramsSent);
        Assert.Equal(1, stats.DatagramsReceived);
        Assert.Equal(37, stats.BytesSent);
        Assert.Equal(85, stats.BytesReceived);
        Assert.Equal(0, stats.HandshakeRetransmissions);
        Assert.Equal(0, stats.ReceiveDrops);

        link.Connection.Close();
        Assert.True(link.Connection.IsClosed);
        Assert.False(link.Connection.ClosedByPeer);
        Assert.Equal(4, link.FromClient.Count);
        ParsedTcpPacket reset = DatagramTcpTestKit.Parse(link.FromClient[3]);
        Assert.Equal(TcpFlags.Rst | TcpFlags.Ack, reset.Flags);
        Assert.Equal(unchecked(ClientIsn + 1 + 37), reset.SequenceNumber);
        Assert.Equal(unchecked(ServerIsn + 1 + 85), reset.AcknowledgmentNumber);
        Assert.Equal(DatagramTcpState.Closed, link.Server.State);
        Assert.True(link.Server.ClosedByReset);

        Assert.Throws<IOException>(() => link.Connection.Send(new byte[] { 1 }));
        Assert.False(link.Connection.TryReceive(out _));
        Assert.Throws<IOException>(() => link.Connection.ReceiveAsync().AsTask().GetAwaiter().GetResult());
        link.Connection.Close(); // idempotent: no second RST
        Assert.Equal(4, link.FromClient.Count);
    }

    [Fact]
    public async Task ReceiveAsync_WakesOnArrivalAndHonoursCancellation()
    {
        InMemoryLink link = new();
        link.Handshake();
        using CancellationTokenSource cts = new();
        ValueTask<byte[]> canceledReceive = link.Connection.ReceiveAsync(cts.Token);
        Assert.False(canceledReceive.IsCompleted);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await canceledReceive);

        ValueTask<byte[]> waiting = link.Connection.ReceiveAsync();
        Assert.False(waiting.IsCompleted);
        byte[] payload = TestHelpers.Pattern(5, 3);
        link.SendFromServer(payload);
        Assert.Equal(payload, await waiting.AsTask().WaitAsync(TimeSpan.FromSeconds(5)));

        link.Connection.Close();
        await Assert.ThrowsAsync<IOException>(async () => await link.Connection.ReceiveAsync());
    }

    [Fact]
    public void Tick_RetriesSynOnlyWhileSynSent_AndNeverRetransmitsData()
    {
        InMemoryLink link = new(retry: TimeSpan.FromMilliseconds(300));
        // Drop SYN-ACKs until we decide to let the handshake finish.
        link.DropServerToClient = _ => true;
        Assert.NotNull(link.Connection.Open());
        Assert.Equal(1, link.FromClient.Count);
        Assert.Equal(DatagramTcpState.SynSent, link.Connection.State);

        Assert.Equal(0, link.Connection.Tick());
        link.Now += TimeSpan.FromMilliseconds(299);
        Assert.Equal(0, link.Connection.Tick());
        Assert.Equal(1, link.FromClient.Count);

        link.Now += TimeSpan.FromMilliseconds(1);
        Assert.Equal(1, link.Connection.Tick());
        Assert.Equal(2, link.FromClient.Count);
        ParsedTcpPacket firstSyn = DatagramTcpTestKit.Parse(link.FromClient[0]);
        ParsedTcpPacket secondSyn = DatagramTcpTestKit.Parse(link.FromClient[1]);
        Assert.Equal(TcpFlags.Syn, firstSyn.Flags);
        Assert.Equal(TcpFlags.Syn, secondSyn.Flags);
        Assert.Equal(firstSyn.SequenceNumber, secondSyn.SequenceNumber);
        Assert.Equal("020405b40103030801010402", TestHelpers.ToHex(secondSyn.Options));
        Assert.NotEqual(firstSyn.Identification, secondSyn.Identification); // upstream increments the IP id per SYN

        link.Now += TimeSpan.FromMilliseconds(299);
        Assert.Equal(0, link.Connection.Tick());
        link.Now += TimeSpan.FromMilliseconds(1);
        Assert.Equal(1, link.Connection.Tick());
        Assert.Equal(3, link.FromClient.Count);
        Assert.Equal(DatagramTcpState.SynSent, link.Connection.State);

        // Let the next retry succeed: server is in SynRcvd and resends the SYN-ACK.
        link.DropServerToClient = null;
        link.Now += TimeSpan.FromMilliseconds(300);
        Assert.Equal(1, link.Connection.Tick());
        Assert.True(link.Connection.IsEstablished);
        Assert.True(link.Server.Established);
        Assert.Equal(unchecked(ClientIsn + 1), link.Connection.SendSequence);
        Assert.Equal(5, link.FromClient.Count); // SYN, SYN, SYN, SYN (successful retry), ACK
        Assert.Equal(3, link.Connection.Statistics.HandshakeRetransmissions);

        // Data dropped: advancing the clock and ticking arbitrarily many times never resends it.
        link.DropClientToServer = _ => true;
        byte[] dropped = TestHelpers.Pattern(64, 4);
        Assert.Equal(64, link.Connection.Send(dropped));
        Assert.Equal(6, link.FromClient.Count);
        Assert.Empty(link.DeliveredToServer);
        for (int i = 0; i < 100; i++)
        {
            link.Now += TimeSpan.FromMilliseconds(300);
            Assert.Equal(0, link.Connection.Tick());
        }
        Assert.Equal(6, link.FromClient.Count);
        Assert.Empty(link.DeliveredToServer);
        Assert.Equal(unchecked(ClientIsn + 1 + 64), link.Connection.SendSequence);

        // A later datagram is sent once as well; nothing is coalesced or queued behind the lost one.
        link.DropClientToServer = null;
        byte[] delivered = TestHelpers.Pattern(64, 5);
        Assert.Equal(64, link.Connection.Send(delivered));
        Assert.Equal(7, link.FromClient.Count);
        Assert.Single(link.DeliveredToServer);
        Assert.Equal(delivered, link.DeliveredToServer[0]);
    }

    [Fact]
    public void Send_ManyPacketsWithoutAcksOrWindowStall_ThenDeliver()
    {
        InMemoryLink link = new();
        link.Handshake();
        link.DropClientToServer = _ => true;
        const int count = 1500;
        const int length = 1200;
        byte[] payload = TestHelpers.Pattern(length, 6);
        for (int i = 0; i < count; i++)
            Assert.Equal(length, link.Connection.Send(payload));

        Assert.Equal(2 + count, link.FromClient.Count); // handshake SYN+ACK, then only data
        Assert.Empty(link.DeliveredToServer);
        Assert.Equal((long)count * length, link.Connection.Statistics.BytesSent);
        Assert.Equal(count, link.Connection.Statistics.DatagramsSent);
        Assert.Equal(2 + count, link.Connection.Statistics.PacketsSent);
        Assert.Equal(unchecked(ClientIsn + 1 + (uint)(count * length)), link.Connection.SendSequence);

        for (int i = 0; i < count; i++)
        {
            ParsedTcpPacket parsed = DatagramTcpTestKit.Parse(link.FromClient[2 + i]);
            Assert.Equal(TcpFlags.Psh | TcpFlags.Ack, parsed.Flags);
            Assert.Equal(unchecked(ClientIsn + 1 + (uint)(i * length)), parsed.SequenceNumber);
            Assert.Equal(unchecked(ServerIsn + 1), parsed.AcknowledgmentNumber); // no ACK from server was needed or received
            Assert.Equal(length, parsed.Payload.Length);
            Assert.NotEqual((ushort)0, parsed.Window);
        }
        Assert.Equal(unchecked(ClientIsn + 1), link.Server.ReceiveSequence); // all data was dropped; server saw none of it
        Assert.Equal(0, link.Connection.Statistics.HandshakeRetransmissions);

        // The sender never waited for a single ACK; now deliver everything (delivery is still unreliable).
        link.DropClientToServer = null;
        Assert.Equal(length, link.Connection.Send(payload));
        Assert.Single(link.DeliveredToServer);
        Assert.Equal(payload, link.DeliveredToServer[0]);
    }

    [Fact]
    public void OutOfOrderAndDuplicateServerSegments_AreDeliveredAsArrived()
    {
        InMemoryLink link = new();
        link.Handshake();
        byte[] a = TestHelpers.Pattern(11, 1);
        byte[] b = TestHelpers.Pattern(13, 2);
        byte[] c = TestHelpers.Pattern(17, 3);
        Assert.True(link.Server.TrySend(a, out byte[]? aPacket));
        Assert.True(link.Server.TrySend(b, out byte[]? bPacket));
        Assert.True(link.Server.TrySend(c, out byte[]? cPacket));

        // Deliver c (future), a (older), c again (duplicate), b (late) — and never reconstruct order.
        link.DeliverFromServer(cPacket!);
        link.DeliverFromServer(aPacket!);
        uint highest = unchecked(ServerIsn + 1 + 11 + 13 + 17);
        Assert.Equal(highest, link.Connection.ReceiveSequence);

        // A sent packet mirrors the highest seen (c's end) even though b is missing.
        Assert.Equal(1, link.Connection.Send(new byte[] { 9 }));
        ParsedTcpPacket probe = DatagramTcpTestKit.Parse(link.FromClient[^1]);
        Assert.Equal(highest, probe.AcknowledgmentNumber);
        uint clientSendAfterProbe = link.Connection.SendSequence;

        link.DeliverFromServer(cPacket!);
        link.DeliverFromServer(bPacket!);
        Assert.Equal(highest, link.Connection.ReceiveSequence);
        Assert.Equal(clientSendAfterProbe, link.Connection.SendSequence);

        Assert.True(link.Connection.TryReceive(out byte[]? first));
        Assert.Equal(c, first);
        Assert.True(link.Connection.TryReceive(out byte[]? second));
        Assert.Equal(a, second);
        Assert.True(link.Connection.TryReceive(out byte[]? third));
        Assert.Equal(c, third);
        Assert.True(link.Connection.TryReceive(out byte[]? fourth));
        Assert.Equal(b, fourth);
        Assert.False(link.Connection.TryReceive(out _));
        Assert.Equal(4, link.Connection.Statistics.DatagramsReceived);
        Assert.Equal(4, link.Connection.Statistics.PacketsReceived - 1); // minus the SYN-ACK

        // A missing segment is simply never delivered: no gap-filling wait exists.
        byte[] d = TestHelpers.Pattern(9, 4);
        byte[] e = TestHelpers.Pattern(9, 5);
        Assert.True(link.Server.TrySend(d, out byte[]? dPacket));
        Assert.True(link.Server.TrySend(e, out byte[]? ePacket));
        link.DeliverFromServer(ePacket!); // d is lost
        Assert.True(link.Connection.TryReceive(out byte[]? only));
        Assert.Equal(e, only);
        Assert.False(link.Connection.TryReceive(out _));
        Assert.Equal(unchecked(highest + 18), link.Connection.ReceiveSequence); // e spans highest+9..highest+18
    }

    [Fact]
    public void ReceiveOverflow_DropsNewestWithoutBlockingAndKeepsAcceptedOrder()
    {
        InMemoryLink link = new(capacity: 4);
        link.Handshake();
        for (int i = 0; i < 10; i++)
        {
            byte[] payload = TestHelpers.Pattern(20, 100 + i);
            byte[] packet = link.SendFromServer(payload); // synchronous: OnPacket returns even when the queue is full
            Assert.NotNull(packet);
        }
        Assert.Equal(4, link.Connection.QueuedDatagrams);
        Assert.Equal(4, link.Connection.Statistics.DatagramsReceived);
        Assert.Equal(6, link.Connection.Statistics.ReceiveDrops);
        Assert.Equal(10, link.Connection.Statistics.PacketsReceived - 1); // SYN-ACK + 10 data
        // Even dropped payloads advance the endpoint's highest-seen ACK (upstream calls arrived before delivery).
        Assert.Equal(unchecked(ServerIsn + 1 + 10 * 20), link.Connection.ReceiveSequence);

        for (int i = 0; i < 4; i++)
        {
            Assert.True(link.Connection.TryReceive(out byte[]? payload));
            Assert.Equal(TestHelpers.Pattern(20, 100 + i), payload);
        }
        Assert.False(link.Connection.TryReceive(out _));
        Assert.Equal(0, link.Connection.QueuedDatagrams);

        // The queue is usable again immediately after draining.
        byte[] next = TestHelpers.Pattern(20, 999);
        link.SendFromServer(next);
        Assert.True(link.Connection.TryReceive(out byte[]? received));
        Assert.Equal(next, received);
        Assert.Equal(5, link.Connection.Statistics.DatagramsReceived);
        Assert.Equal(6, link.Connection.Statistics.ReceiveDrops);
    }

    [Fact]
    public async Task PeerResetAndFin_CloseConnection_AfterDrainingQueuedDatagrams()
    {
        InMemoryLink resetLink = new();
        resetLink.Handshake();
        byte[] queued = TestHelpers.Pattern(15, 1);
        resetLink.SendFromServer(queued);
        resetLink.DeliverFromServer(resetLink.Server.Reset());
        Assert.True(resetLink.Connection.IsClosed);
        Assert.True(resetLink.Connection.ClosedByReset);
        Assert.True(resetLink.Connection.ClosedByPeer);
        Assert.True(resetLink.Connection.ClosedByReset);
        Assert.Equal(1, resetLink.Connection.QueuedDatagrams);
        Assert.Throws<IOException>(() => resetLink.Connection.Send(new byte[] { 1 }));

        Assert.True(resetLink.Connection.TryReceive(out byte[]? drained));
        Assert.Equal(queued, drained);
        IOException resetError = await Assert.ThrowsAsync<IOException>(async () => await resetLink.Connection.ReceiveAsync());
        Assert.Contains("reset", resetError.Message, StringComparison.OrdinalIgnoreCase);
        resetLink.Connection.Close();
        Assert.Equal(2, resetLink.FromClient.Count); // already closed by peer: Close does not emit another RST

        InMemoryLink finLink = new();
        finLink.Handshake();
        byte[] finPayload = TestHelpers.Pattern(7, 2);
        byte[] fin = TestHelpers.BuildPacket(TcpFlags.Fin | TcpFlags.Ack | TcpFlags.Psh, unchecked(ServerIsn + 1), unchecked(ClientIsn + 1),
            payload: finPayload, window: 1026, srcPort: ServerPort, dstPort: ClientPort, fromClient: false);
        finLink.Connection.OnPacket(fin);
        Assert.True(finLink.Connection.IsClosed);
        Assert.True(finLink.Connection.ClosedByPeer);
        Assert.False(finLink.Connection.ClosedByReset);
        Assert.True(finLink.Connection.TryReceive(out byte[]? finReceived));
        Assert.Equal(finPayload, finReceived);
        IOException finError = await Assert.ThrowsAsync<IOException>(async () => await finLink.Connection.ReceiveAsync());
        Assert.Contains("closed", finError.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Send_RejectsInvalidArgumentsAndTransportErrorsSurface()
    {
        InMemoryLink link = new();
        Assert.Throws<InvalidOperationException>(() => link.Connection.Send(new byte[] { 1 }));
        link.Handshake();
        Assert.Throws<ArgumentException>(() => link.Connection.Send(ReadOnlySpan<byte>.Empty));
        Assert.Throws<ArgumentOutOfRangeException>(() => link.Connection.Send(new byte[Ipv4Tcp.MaxPayload + 1]));

        byte[] max = TestHelpers.Pattern(Ipv4Tcp.MaxPayload, 1);
        Assert.Equal(Ipv4Tcp.MaxPayload, link.Connection.Send(max));
        Assert.Single(link.DeliveredToServer);
        Assert.Equal(max, link.DeliveredToServer[0]);
        ParsedTcpPacket parsed = DatagramTcpTestKit.Parse(link.FromClient[^1]);
        Assert.Equal(unchecked(ClientIsn + 1), parsed.SequenceNumber);
        Assert.Equal(Ipv4Tcp.MaxPayload, parsed.Payload.Length);

        // Transport-level closure and error propagation are covered through FakeRawTcpSocket in the Dial tests.
    }

    [Fact]
    public void Dial_RejectsInvalidArgumentsBeforeOpeningASocket()
    {
        bool factoryCalled = false;
        DatagramTcpConnectionOptions options = new()
        {
            SocketFactory = (_, _) =>
            {
                factoryCalled = true;
                return new FakeRawTcpSocket();
            },
        };
        Assert.Throws<ArgumentOutOfRangeException>(() => DatagramTcpConnection.Dial(new Ipv4EndPoint(TestHelpers.ServerIp, 0), TimeSpan.FromSeconds(1), 1, options));
        Assert.Throws<ArgumentOutOfRangeException>(() => DatagramTcpConnection.Dial(new Ipv4EndPoint(TestHelpers.ServerIp, 443), TimeSpan.Zero, 1, options));
        Assert.Throws<ArgumentOutOfRangeException>(() => DatagramTcpConnection.Dial(new Ipv4EndPoint(TestHelpers.ServerIp, 443), TimeSpan.FromSeconds(1), 1, options with { HandshakeRetryInterval = TimeSpan.Zero }));
        Assert.Throws<ArgumentOutOfRangeException>(() => DatagramTcpConnection.Dial(new Ipv4EndPoint(TestHelpers.ServerIp, 443), TimeSpan.FromSeconds(1), 1, options with { ReceiveQueueCapacity = 0 }));
        Assert.Throws<ArgumentNullException>(() => DatagramTcpConnection.Dial(new Ipv4EndPoint(TestHelpers.ServerIp, 443), TimeSpan.FromSeconds(1), 1, options with { TimeProvider = null! }));
        Assert.False(factoryCalled);
    }

    [Fact]
    public async Task Dial_RetriesSynAfterDroppedSynAck_ThenEstablishesAndReleasesOnClose()
    {
        ManualTimeProvider time = new();
        FakeRawTcpSocket socket = new();
        DatagramTcpEndpoint server = new(TestHelpers.ServerIp, ServerPort, TestHelpers.ClientIp, ClientPort, ServerIsn, isServer: true);
        int synCount = 0;
        int dropSynAcks = 1;
        socket.SendHandler = (packet, destination) =>
        {
            Assert.Equal(TestHelpers.ServerIp, destination);
            ParsedTcpPacket parsed = DatagramTcpTestKit.Parse(packet);
            if (parsed.Flags == TcpFlags.Syn)
                Interlocked.Increment(ref synCount);
            server.OnPacket(packet, out byte[]? reply, out _);
            if (reply is null)
                return;
            if (parsed.Flags == TcpFlags.Syn && Interlocked.Decrement(ref dropSynAcks) >= 0) // only the first SYN-ACK is lost
                return;
            socket.Deliver(reply, TestHelpers.ServerIp, ServerPort);
        };
        DatagramTcpConnectionOptions options = new()
        {
            LocalAddress = TestHelpers.ClientIp,
            LocalPort = ClientPort,
            HandshakeRetryInterval = TimeSpan.FromMilliseconds(300),
            TimeProvider = time,
            SocketFactory = (port, address) =>
            {
                Assert.Equal(ClientPort, port);
                Assert.Equal(TestHelpers.ClientIp, address);
                return socket;
            },
        };

        Task<DatagramTcpConnection> dialing = Task.Run(() =>
            DatagramTcpConnection.Dial(new Ipv4EndPoint(TestHelpers.ServerIp, ServerPort), TimeSpan.FromSeconds(30), ClientIsn, options));
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref synCount) >= 1, TimeSpan.FromSeconds(5)));
        Assert.True(SpinWait.SpinUntil(() => time.PendingTimerCount > 0, TimeSpan.FromSeconds(5)));
        time.Advance(TimeSpan.FromMilliseconds(300));
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref synCount) >= 2, TimeSpan.FromSeconds(5)));
        DatagramTcpConnection connection = await dialing.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(connection.IsEstablished);
        Assert.True(server.Established);
        Assert.Equal(2, Volatile.Read(ref synCount));
        Assert.Equal(1, connection.Statistics.HandshakeRetransmissions);
        List<byte[]> sent = socket.SentPackets;
        Assert.Equal(3, sent.Count); // SYN, retried SYN, final ACK
        Assert.Equal(TcpFlags.Syn, DatagramTcpTestKit.Parse(sent[0]).Flags);
        Assert.Equal(TcpFlags.Syn, DatagramTcpTestKit.Parse(sent[1]).Flags);
        Assert.Equal(ClientIsn, DatagramTcpTestKit.Parse(sent[0]).SequenceNumber);
        Assert.Equal(ClientIsn, DatagramTcpTestKit.Parse(sent[1]).SequenceNumber);
        Assert.Equal(TcpFlags.Ack, DatagramTcpTestKit.Parse(sent[2]).Flags);
        Assert.Equal(new Ipv4EndPoint(TestHelpers.ClientIp, ClientPort), connection.LocalEndPoint);
        Assert.Equal(new Ipv4EndPoint(TestHelpers.ServerIp, ServerPort), connection.RemoteEndPoint);
        Assert.True(socket.IsStarted);

        byte[] payload = TestHelpers.Pattern(20, 5);
        Assert.Equal(20, connection.Send(payload));
        Assert.Equal(4, socket.SentPackets.Count);
        Assert.Equal(TcpFlags.Psh | TcpFlags.Ack, DatagramTcpTestKit.Parse(socket.SentPackets[3]).Flags);

        byte[] serverPayload = TestHelpers.Pattern(9, 6);
        Assert.True(server.TrySend(serverPayload, out byte[]? serverPacket));
        socket.Deliver(serverPacket!, TestHelpers.ServerIp, ServerPort);
        Assert.Equal(serverPayload, await connection.ReceiveAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));

        connection.Close();
        Assert.True(connection.IsClosed);
        Assert.True(socket.IsClosed);
        Assert.Equal(1, socket.DisposeCount);
        Assert.Equal(5, socket.SentPackets.Count);
        Assert.Equal(TcpFlags.Rst | TcpFlags.Ack, DatagramTcpTestKit.Parse(socket.SentPackets[4]).Flags);
        connection.Dispose();
        connection.Close();
        Assert.Equal(1, socket.DisposeCount);
        Assert.Equal(5, socket.SentPackets.Count);
        Assert.Equal(0, time.PendingTimerCount);
    }

    [Fact]
    public async Task Dial_TimesOutRetryingOnlySyn_AndReleasesSocket()
    {
        ManualTimeProvider time = new();
        FakeRawTcpSocket socket = new();
        int synCount = 0;
        socket.SendHandler = (packet, _) =>
        {
            if (DatagramTcpTestKit.Parse(packet).Flags == TcpFlags.Syn)
                Interlocked.Increment(ref synCount);
        };
        DatagramTcpConnectionOptions options = new()
        {
            LocalAddress = TestHelpers.ClientIp,
            LocalPort = ClientPort,
            HandshakeRetryInterval = TimeSpan.FromMilliseconds(200),
            TimeProvider = time,
            SocketFactory = (_, _) => socket,
        };
        Task<DatagramTcpConnection> dialing = Task.Run(() =>
            DatagramTcpConnection.Dial(new Ipv4EndPoint(TestHelpers.ServerIp, ServerPort), TimeSpan.FromMilliseconds(500), ClientIsn, options));
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref synCount) >= 1, TimeSpan.FromSeconds(5)));
        for (int i = 0; i < 6 && !dialing.IsCompleted; i++)
        {
            Assert.True(SpinWait.SpinUntil(() => time.PendingTimerCount > 0 || dialing.IsCompleted, TimeSpan.FromSeconds(5)));
            time.Advance(TimeSpan.FromMilliseconds(200));
        }
        Assert.True(dialing.IsCompleted);
        await Assert.ThrowsAsync<TimeoutException>(async () => await dialing);
        Assert.Equal(3, Volatile.Read(ref synCount)); // t=0, t=200, t=400; retry at t=600 is past the 500ms deadline
        List<byte[]> sent = socket.SentPackets;
        Assert.Equal(3, sent.Count(p => DatagramTcpTestKit.Parse(p).Flags == TcpFlags.Syn));
        Assert.Equal(ClientIsn, DatagramTcpTestKit.Parse(sent[0]).SequenceNumber);
        Assert.Equal(ClientIsn, DatagramTcpTestKit.Parse(sent[1]).SequenceNumber);
        Assert.Equal(ClientIsn, DatagramTcpTestKit.Parse(sent[2]).SequenceNumber);
        Assert.True(socket.IsClosed);
        Assert.Equal(1, socket.DisposeCount);
        Assert.Equal(TcpFlags.Rst | TcpFlags.Ack, DatagramTcpTestKit.Parse(sent[^1]).Flags); // best-effort reset on failed Dial cleanup
    }

    [Fact]
    public async Task Dial_PeerResetDuringHandshake_FailsWithIOException()
    {
        ManualTimeProvider time = new();
        FakeRawTcpSocket socket = new();
        socket.SendHandler = (packet, _) =>
        {
            if (DatagramTcpTestKit.Parse(packet).Flags == TcpFlags.Syn)
            {
                byte[] reset = TestHelpers.BuildPacket(TcpFlags.Rst | TcpFlags.Ack, ServerIsn, unchecked(ClientIsn + 1),
                    srcPort: ServerPort, dstPort: ClientPort, fromClient: false);
                socket.Deliver(reset, TestHelpers.ServerIp, ServerPort);
            }
        };
        DatagramTcpConnectionOptions options = new()
        {
            LocalAddress = TestHelpers.ClientIp,
            LocalPort = ClientPort,
            HandshakeRetryInterval = TimeSpan.FromSeconds(10),
            TimeProvider = time,
            SocketFactory = (_, _) => socket,
        };
        Task<DatagramTcpConnection> dialing = Task.Run(() =>
            DatagramTcpConnection.Dial(new Ipv4EndPoint(TestHelpers.ServerIp, ServerPort), TimeSpan.FromSeconds(30), ClientIsn, options));
        IOException error = await Assert.ThrowsAsync<IOException>(() => dialing.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("reset", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, socket.DisposeCount);
        Assert.True(socket.IsClosed);
        Assert.Equal(0, time.PendingTimerCount);
    }

    [Fact]
    public async Task Dial_TransportClosedDuringHandshake_FailsWithTransportErrorAndReleases()
    {
        ManualTimeProvider time = new();
        FakeRawTcpSocket socket = new();
        socket.SendHandler = (_, _) => { };
        DatagramTcpConnectionOptions options = new()
        {
            LocalAddress = TestHelpers.ClientIp,
            LocalPort = ClientPort,
            HandshakeRetryInterval = TimeSpan.FromSeconds(10),
            TimeProvider = time,
            SocketFactory = (_, _) => socket,
        };
        Task<DatagramTcpConnection> dialing = Task.Run(() =>
            DatagramTcpConnection.Dial(new Ipv4EndPoint(TestHelpers.ServerIp, ServerPort), TimeSpan.FromSeconds(30), ClientIsn, options));
        Assert.True(SpinWait.SpinUntil(() => socket.SentPackets.Count >= 1, TimeSpan.FromSeconds(5)));
        Assert.True(SpinWait.SpinUntil(() => time.PendingTimerCount > 0, TimeSpan.FromSeconds(5)));
        IOException failure = new("raw receive exploded");
        socket.SimulateTransportClosed(failure);
        IOException error = await Assert.ThrowsAsync<IOException>(() => dialing.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("transport failed", error.Message, StringComparison.Ordinal);
        Assert.Contains("raw receive exploded", error.Message, StringComparison.Ordinal);
        Assert.Same(failure, error.InnerException);
        Assert.True(socket.IsClosed);
        Assert.Equal(1, socket.DisposeCount);
    }

    [Fact]
    public async Task Close_ReleaseFailureIsSwallowed_AndCleanupErrorIsObservable()
    {
        ManualTimeProvider time = new();
        FakeRawTcpSocket socket = new();
        DatagramTcpEndpoint server = new(TestHelpers.ServerIp, ServerPort, TestHelpers.ClientIp, ClientPort, ServerIsn, isServer: true);
        socket.SendHandler = (packet, destination) =>
        {
            Assert.Equal(TestHelpers.ServerIp, destination);
            server.OnPacket(packet, out byte[]? reply, out _);
            if (reply is not null)
                socket.Deliver(reply, TestHelpers.ServerIp, ServerPort);
        };
        DatagramTcpConnectionOptions options = new()
        {
            LocalAddress = TestHelpers.ClientIp,
            LocalPort = ClientPort,
            TimeProvider = time,
            SocketFactory = (_, _) => socket,
        };
        Task<DatagramTcpConnection> dialing = Task.Run(() =>
            DatagramTcpConnection.Dial(new Ipv4EndPoint(TestHelpers.ServerIp, ServerPort), TimeSpan.FromSeconds(5), ClientIsn, options));
        DatagramTcpConnection connection = await dialing.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(connection.IsEstablished);
        socket.CleanupError = new InvalidOperationException("cleanup hiccup");
        connection.Close();
        Assert.True(socket.IsClosed);
        Assert.Equal(1, socket.DisposeCount);
        Assert.Same(socket.CleanupError, connection.CleanupError);
        Assert.Equal(0, time.PendingTimerCount);
    }

    [Fact]
    public void Connection_SendPushRun_DefersPushOnlyForNonFinalCompleteTlsRecordsWhenCap312Enabled()
    {
        InMemoryLink link = new();
        link.Handshake();
        Assert.False(link.Connection.UsesCap312);
        byte[] record = [23, 3, 3, 0, 6, 1, 2, 3, 4, 5, 6];
        link.Connection.UsesCap312 = true;
        Assert.True(link.Connection.UsesCap312);

        Assert.Equal(record.Length, link.Connection.Send(record, lastInRun: false));
        ParsedTcpPacket first = DatagramTcpTestKit.Parse(link.FromClient[link.FromClient.Count - 1]);
        Assert.Equal(TcpFlags.Ack, first.Flags);
        Assert.Equal(record, first.Payload.ToArray());
        Assert.Equal(record, Assert.Single(link.DeliveredToServer));

        Assert.Equal(record.Length, link.Connection.Send(record, lastInRun: true));
        ParsedTcpPacket last = DatagramTcpTestKit.Parse(link.FromClient[link.FromClient.Count - 1]);
        Assert.Equal(TcpFlags.Ack | TcpFlags.Psh, last.Flags);

        Assert.Equal(record.Length, link.Connection.Send(record));
        Assert.Equal(TcpFlags.Ack | TcpFlags.Psh, DatagramTcpTestKit.Parse(link.FromClient[link.FromClient.Count - 1]).Flags);

        Assert.Equal("not-a-record"u8.Length, link.Connection.Send("not-a-record"u8, lastInRun: false));
        Assert.Equal(TcpFlags.Ack | TcpFlags.Psh, DatagramTcpTestKit.Parse(link.FromClient[link.FromClient.Count - 1]).Flags);

        link.Connection.UsesCap312 = false;
        Assert.Equal(record.Length, link.Connection.Send(record, lastInRun: false));
        Assert.Equal(TcpFlags.Ack | TcpFlags.Psh, DatagramTcpTestKit.Parse(link.FromClient[link.FromClient.Count - 1]).Flags);
    }
}
