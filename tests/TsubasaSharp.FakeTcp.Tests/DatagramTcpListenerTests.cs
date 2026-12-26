using System.Net;
using TsubasaSharp.FakeTcp;
using Xunit;

namespace TsubasaSharp.FakeTcp.Tests;

public sealed class DatagramTcpListenerTests
{
    private const uint BaseIsn = 0x01000000;

    /// <summary>In-memory listener + N client endpoints wired by destination port.</summary>
    private sealed class Harness : IDisposable
    {
        private readonly object _gate = new();
        private readonly List<(byte[] Packet, Ipv4Address Destination)> _sent = new();
        private readonly List<byte[]> _arrivedAtClients = new();
        private readonly Dictionary<ushort, DatagramTcpEndpoint> _clients = new();

        public Harness(ushort port = DatagramTcpTestKit.ServerPort, uint baseIsn = BaseIsn, DatagramTcpListenerOptions? options = null)
        {
            DatagramTcpListenerOptions effective = (options ?? new DatagramTcpListenerOptions()) with { TimeProvider = Time };
            Listener = new DatagramTcpListener(port, baseIsn, effective, OnSend);
        }

        public ManualTimeProvider Time { get; } = new();
        public DatagramTcpListener Listener { get; }
        public bool AutoRoute { get; set; } = true;

        public DatagramTcpEndpoint AddClient(ushort port, uint clientIsn = DatagramTcpTestKit.ClientIsn)
        {
            DatagramTcpEndpoint client = new(TestHelpers.ClientIp, port, TestHelpers.ServerIp, Listener.Port, clientIsn, isServer: false);
            lock (_gate)
                _clients[port] = client;
            return client;
        }

        /// <summary>Performs the full handshake through the listener's raw receive entry point.</summary>
        public DatagramTcpEndpoint OpenPeer(ushort port, uint clientIsn = DatagramTcpTestKit.ClientIsn)
        {
            DatagramTcpEndpoint client = AddClient(port, clientIsn);
            byte[] syn = client.Open()!;
            Listener.OnRawPacket(client.LocalEndPoint.Address, client.LocalEndPoint.Port, syn);
            Assert.True(client.Established);
            return client;
        }

        public void SendFrom(DatagramTcpEndpoint client, ReadOnlySpan<byte> payload)
        {
            Assert.True(client.TrySend(payload, out byte[]? packet));
            Listener.OnRawPacket(client.LocalEndPoint.Address, client.LocalEndPoint.Port, packet!);
        }

        public List<(byte[] Packet, Ipv4Address Destination)> SentSnapshot()
        {
            lock (_gate)
                return new List<(byte[] Packet, Ipv4Address Destination)>(_sent);
        }

        public List<byte[]> ArrivedAtClients()
        {
            lock (_gate)
                return new List<byte[]>(_arrivedAtClients);
        }

        private void OnSend(ReadOnlySpan<byte> packet, Ipv4Address destination)
        {
            byte[] copy = packet.ToArray();
            lock (_gate)
                _sent.Add((copy, destination));
            if (!AutoRoute)
                return;
            ParsedTcpPacket parsed = DatagramTcpTestKit.Parse(copy);
            DatagramTcpEndpoint? client;
            lock (_gate)
                _clients.TryGetValue(parsed.DestinationPort, out client);
            if (client is null)
                return;
            client.OnPacket(copy, out byte[]? reply, out byte[]? datagram);
            if (datagram is not null)
            {
                lock (_gate)
                    _arrivedAtClients.Add(datagram);
            }
            if (reply is not null)
                Listener.OnRawPacket(client.LocalEndPoint.Address, client.LocalEndPoint.Port, reply);
        }

        public void Dispose() => Listener.Dispose();
    }

    [Fact]
    public void Handshake_MultiplePeers_MapsFourTupleAndIndependentSequenceSpaces()
    {
        using Harness h = new();
        DatagramTcpEndpoint a = h.OpenPeer(41001, 0x11111111);
        DatagramTcpEndpoint b = h.OpenPeer(41002, 0x22222222);
        Assert.Equal(2, h.Listener.PeerCount);
        List<(byte[] Packet, Ipv4Address Destination)> sent = h.SentSnapshot();
        Assert.Equal(2, sent.Count);

        ParsedTcpPacket synAckA = DatagramTcpTestKit.Parse(sent[0].Packet);
        Assert.Equal(0x02000000u, synAckA.SequenceNumber);
        Assert.Equal(0x11111112u, synAckA.AcknowledgmentNumber);
        Assert.Equal(TcpFlags.Syn | TcpFlags.Ack, synAckA.Flags);
        Assert.Equal((ushort)64240, synAckA.Window);
        Assert.Equal((byte)64, synAckA.TimeToLive);
        Assert.Equal((ushort)0, synAckA.Identification);
        Assert.Equal(TestHelpers.ServerIp, synAckA.SourceAddress);
        Assert.Equal(TestHelpers.ClientIp, synAckA.DestinationAddress);
        Assert.Equal((ushort)41001, synAckA.DestinationPort);
        Assert.Equal("020405b40101040201030307", TestHelpers.ToHex(synAckA.Options));
        Assert.Equal(TestHelpers.ClientIp, sent[0].Destination);

        ParsedTcpPacket synAckB = DatagramTcpTestKit.Parse(sent[1].Packet);
        Assert.Equal(0x03000000u, synAckB.SequenceNumber);
        Assert.Equal(0x22222223u, synAckB.AcknowledgmentNumber);
        Assert.Equal(TcpFlags.Syn | TcpFlags.Ack, synAckB.Flags);
        Assert.Equal((ushort)41002, synAckB.DestinationPort);
        Assert.Equal((ushort)64240, synAckB.Window);
        Assert.Equal((byte)64, synAckB.TimeToLive);
        Assert.Equal(TestHelpers.ClientIp, sent[1].Destination);

        // First datagram to A: one PSH+ACK, seq one past A's server ISN, ack mirrors client ISN+1.
        byte[] aPayload = "from-server-a"u8.ToArray();
        Assert.True(h.Listener.SendTo(a.LocalEndPoint, aPayload));
        sent = h.SentSnapshot();
        Assert.Equal(3, sent.Count);
        ParsedTcpPacket first = DatagramTcpTestKit.Parse(sent[2].Packet);
        Assert.Equal(TcpFlags.Psh | TcpFlags.Ack, first.Flags);
        Assert.Equal(0x02000001u, first.SequenceNumber);
        Assert.Equal(0x11111112u, first.AcknowledgmentNumber);
        Assert.Equal(aPayload, first.Payload.ToArray());
        Assert.Equal(TestHelpers.ClientIp, first.DestinationAddress);
        Assert.Equal((ushort)41001, first.DestinationPort);
        Assert.True(first.Window > 0);
        Assert.Equal(TestHelpers.ClientIp, sent[2].Destination);

        // Client data arrives without any reply; the next SendTo advances ack to the highest end seen.
        h.SendFrom(a, "client-a"u8);
        Assert.Equal(3, h.SentSnapshot().Count);
        Assert.True(h.Listener.TryReceive(out DatagramTcpDatagram? fromA));
        Assert.Equal("client-a"u8.ToArray(), fromA!.Payload);
        Assert.Equal(a.LocalEndPoint, fromA.RemoteEndPoint);
        Assert.Equal(unchecked(0x11111111u + 1 + 8), a.SendSequence);

        Assert.True(h.Listener.SendTo(a.LocalEndPoint, "second"u8));
        sent = h.SentSnapshot();
        Assert.Equal(4, sent.Count);
        ParsedTcpPacket second = DatagramTcpTestKit.Parse(sent[3].Packet);
        Assert.Equal(unchecked(0x02000001u + (uint)aPayload.Length), second.SequenceNumber);
        Assert.Equal(unchecked(0x11111111u + 1 + 8), second.AcknowledgmentNumber);
        Assert.Equal("second"u8.ToArray(), second.Payload.ToArray());

        // B keeps its own independent sequence space and ack.
        Assert.True(h.Listener.SendTo(b.LocalEndPoint, "to-b"u8));
        sent = h.SentSnapshot();
        Assert.Equal(5, sent.Count);
        ParsedTcpPacket toB = DatagramTcpTestKit.Parse(sent[4].Packet);
        Assert.Equal(0x03000001u, toB.SequenceNumber);
        Assert.Equal(0x22222223u, toB.AcknowledgmentNumber);
        Assert.Equal("to-b"u8.ToArray(), toB.Payload.ToArray());
        Assert.Equal((ushort)41002, toB.DestinationPort);

        Assert.False(h.Listener.SendTo(new Ipv4EndPoint(TestHelpers.ClientIp, 49991), "ghost"u8));
        Assert.Equal(5, h.SentSnapshot().Count);
        DatagramTcpStatistics statistics = h.Listener.Statistics;
        Assert.Equal(5, statistics.PacketsSent);
        Assert.Equal(3, statistics.DatagramsSent);
        Assert.Equal(1, statistics.DatagramsReceived);
        Assert.Equal(0, statistics.ReceiveDrops);
        Assert.Equal(0, statistics.HandshakeRetransmissions);
    }

    [Fact]
    public void DuplicateSynBeforeEstablished_ResendsSynAck_DataGetsNoReplyAndAckAdvances()
    {
        using Harness h = new() { AutoRoute = false };
        DatagramTcpEndpoint c1 = h.AddClient(41101, 0x11111111);
        byte[] syn = c1.Open()!;
        h.Listener.OnRawPacket(c1.LocalEndPoint.Address, c1.LocalEndPoint.Port, syn);
        Assert.Single(h.SentSnapshot());
        byte[] synAck = h.SentSnapshot()[0].Packet;
        ParsedTcpPacket parsedSynAck = DatagramTcpTestKit.Parse(synAck);
        Assert.Equal(0x02000000u, parsedSynAck.SequenceNumber);
        Assert.Equal(0x11111112u, parsedSynAck.AcknowledgmentNumber);
        Assert.Equal(TcpFlags.Syn | TcpFlags.Ack, parsedSynAck.Flags);

        // The SYN-ACK was lost, so the client retransmits its SYN; the listener resends the same SYN-ACK.
        h.Listener.OnRawPacket(c1.LocalEndPoint.Address, c1.LocalEndPoint.Port, syn);
        Assert.Equal(2, h.SentSnapshot().Count);
        byte[] synAckAgain = h.SentSnapshot()[1].Packet;
        ParsedTcpPacket parsedAgain = DatagramTcpTestKit.Parse(synAckAgain);
        Assert.Equal(parsedSynAck.SequenceNumber, parsedAgain.SequenceNumber);
        Assert.Equal(parsedSynAck.AcknowledgmentNumber, parsedAgain.AcknowledgmentNumber);
        Assert.Equal(TcpFlags.Syn | TcpFlags.Ack, parsedAgain.Flags);
        Assert.Equal(1, h.Listener.Statistics.HandshakeRetransmissions);
        Assert.Equal(1, h.Listener.PeerCount);

        c1.OnPacket(synAckAgain, out byte[]? thirdAck, out _);
        Assert.NotNull(thirdAck);
        h.Listener.OnRawPacket(c1.LocalEndPoint.Address, c1.LocalEndPoint.Port, thirdAck!);
        Assert.True(c1.Established);
        Assert.Equal(2, h.SentSnapshot().Count);
        Assert.Equal(1, h.Listener.PeerCount);

        // A duplicate SYN after establishment is ignored (no reply, no peer churn).
        h.Listener.OnRawPacket(c1.LocalEndPoint.Address, c1.LocalEndPoint.Port, syn);
        Assert.Equal(2, h.SentSnapshot().Count);
        Assert.Equal(1, h.Listener.Statistics.HandshakeRetransmissions);
        Assert.Equal(1, h.Listener.PeerCount);

        // A second peer's handshake is independent and uses the next sequence slice.
        DatagramTcpEndpoint c2 = h.AddClient(41102, 0x22222222);
        byte[] syn2 = c2.Open()!;
        h.Listener.OnRawPacket(c2.LocalEndPoint.Address, c2.LocalEndPoint.Port, syn2);
        Assert.Equal(3, h.SentSnapshot().Count);
        byte[] synAck2 = h.SentSnapshot()[2].Packet;
        ParsedTcpPacket parsed2 = DatagramTcpTestKit.Parse(synAck2);
        Assert.Equal(0x03000000u, parsed2.SequenceNumber);
        Assert.Equal(0x22222223u, parsed2.AcknowledgmentNumber);
        c2.OnPacket(synAck2, out byte[]? ack2, out _);
        Assert.NotNull(ack2);
        h.Listener.OnRawPacket(c2.LocalEndPoint.Address, c2.LocalEndPoint.Port, ack2!);
        Assert.True(c2.Established);
        Assert.Equal(3, h.SentSnapshot().Count);
        Assert.Equal(2, h.Listener.PeerCount);
        Assert.Equal(1, h.Listener.Statistics.HandshakeRetransmissions);

        // Data segments from an established peer are delivered and never acknowledged.
        h.SendFrom(c1, "a"u8);
        Assert.Equal(3, h.SentSnapshot().Count);
        Assert.True(h.Listener.TryReceive(out DatagramTcpDatagram? first));
        Assert.Equal(new byte[] { (byte)'a' }, first!.Payload);
        Assert.Equal(c1.LocalEndPoint, first.RemoteEndPoint);
        Assert.Equal(1, first.Length);
        Assert.False(h.Listener.TryReceive(out DatagramTcpDatagram? none));
        Assert.Null(none);

        h.SendFrom(c1, "bc"u8);
        Assert.Equal(3, h.SentSnapshot().Count);
        Assert.True(h.Listener.TryReceive(out DatagramTcpDatagram? second));
        Assert.Equal("bc"u8.ToArray(), second!.Payload);
        Assert.Equal(c1.LocalEndPoint, second.RemoteEndPoint);

        // Outbound seq/ack: seq advanced by the listener's previous payload; ack mirrors the highest end seen.
        h.AutoRoute = true;
        Assert.True(h.Listener.SendTo(c1.LocalEndPoint, "r"u8));
        Assert.Equal(4, h.SentSnapshot().Count);
        ParsedTcpPacket reply = DatagramTcpTestKit.Parse(h.SentSnapshot()[3].Packet);
        Assert.Equal(TcpFlags.Psh | TcpFlags.Ack, reply.Flags);
        Assert.Equal(0x02000001u, reply.SequenceNumber);
        Assert.Equal(unchecked(0x11111111u + 1 + 3), reply.AcknowledgmentNumber);
        Assert.Equal("r"u8.ToArray(), reply.Payload.ToArray());
        Assert.True(reply.Window > 0);
        Assert.Equal("r"u8.ToArray(), Assert.Single(h.ArrivedAtClients()));

        DatagramTcpStatistics statistics = h.Listener.Statistics;
        Assert.Equal(4, statistics.PacketsSent);
        Assert.Equal(8, statistics.PacketsReceived); // 2x SYN, dup SYN, ACK, dup SYN, SYN, ACK, 2 data
        Assert.Equal(2, statistics.DatagramsReceived);
        Assert.Equal(1, statistics.DatagramsSent);
        Assert.Equal(3, statistics.BytesReceived);
        Assert.Equal(1, statistics.BytesSent);
        Assert.Equal(1, statistics.HandshakeRetransmissions);
        Assert.Equal(0, statistics.ReceiveDrops);
    }

    [Fact]
    public async Task OutOfOrderAndDuplicateArrivals_AreDeliveredAsArrived_WithoutReliableReordering()
    {
        using Harness h = new();
        DatagramTcpEndpoint client = h.OpenPeer(41151, 0x11111111);
        int baseline = h.SentSnapshot().Count;
        Assert.Equal(1, baseline);

        byte[] p1 = "first"u8.ToArray();
        byte[] p2 = "second"u8.ToArray();
        byte[] p3 = "third"u8.ToArray();
        Assert.True(client.TrySend(p1, out byte[]? q1));
        Assert.True(client.TrySend(p2, out byte[]? q2));
        Assert.True(client.TrySend(p3, out byte[]? q3));

        // Deliver third first, then first, then the third duplicate, then second: as arrived.
        h.Listener.OnRawPacket(client.LocalEndPoint.Address, client.LocalEndPoint.Port, q3!);
        h.Listener.OnRawPacket(client.LocalEndPoint.Address, client.LocalEndPoint.Port, q1!);
        h.Listener.OnRawPacket(client.LocalEndPoint.Address, client.LocalEndPoint.Port, q3!);
        h.Listener.OnRawPacket(client.LocalEndPoint.Address, client.LocalEndPoint.Port, q2!);
        Assert.Equal(baseline, h.SentSnapshot().Count); // no data ACKs

        byte[][] expected = [p3, p1, p3, p2];
        for (int i = 0; i < expected.Length; i++)
        {
            DatagramTcpDatagram received = await h.Listener.ReceiveAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(expected[i], received.Payload);
            Assert.Equal(client.LocalEndPoint, received.RemoteEndPoint);
            Assert.Equal(expected[i].Length, received.Length);
        }
        Assert.Equal(0, h.Listener.QueuedDatagrams);
        Assert.Equal(4, h.Listener.Statistics.DatagramsReceived);
        Assert.Equal(0, h.Listener.Statistics.ReceiveDrops);

        // ACK mirrors the highest sequence end seen (isn+1+5+6+5), not the most recent arrival.
        Assert.True(h.Listener.SendTo(client.LocalEndPoint, "probe"u8));
        List<(byte[] Packet, Ipv4Address Destination)> sent = h.SentSnapshot();
        ParsedTcpPacket probe = DatagramTcpTestKit.Parse(sent[^1].Packet);
        Assert.Equal(unchecked(0x11111111u + 1 + 5 + 6 + 5), probe.AcknowledgmentNumber);
        Assert.Equal(client.SendSequence, probe.AcknowledgmentNumber);
        Assert.Equal(0x02000001u, probe.SequenceNumber);
        Assert.Equal(baseline + 1, sent.Count);
    }

    [Fact]
    public async Task ReceiveOverflow_DropsNewestWithoutBlockingRawReceive_AndKeepsAcceptedOrder()
    {
        using Harness h = new(options: new DatagramTcpListenerOptions { ReceiveQueueCapacity = 4 });
        DatagramTcpEndpoint c1 = h.OpenPeer(41201, 0x11111111);
        byte[][] payloads = new byte[10][];
        for (int i = 0; i < payloads.Length; i++)
            payloads[i] = TestHelpers.Pattern(20, 100 + i);
        foreach (byte[] payload in payloads)
            h.SendFrom(c1, payload);

        DatagramTcpStatistics full = h.Listener.Statistics;
        Assert.Equal(4, h.Listener.QueuedDatagrams);
        Assert.Equal(4, full.DatagramsReceived);
        Assert.Equal(6, full.ReceiveDrops);
        Assert.Equal(80, full.BytesReceived);
        Assert.Equal(1, full.PacketsSent); // only the handshake SYN-ACK; data is never answered
        Assert.Equal(12, full.PacketsReceived); // SYN, ACK, 10 data segments
        Assert.Single(h.SentSnapshot());

        // While the queue is full, the raw receive path still accepts new peers and keeps dropping.
        DatagramTcpEndpoint c2 = h.OpenPeer(41202, 0x22222222);
        Assert.Equal(2, h.Listener.PeerCount);
        Assert.Equal(1, h.SentSnapshot().Count - 1); // one more SYN-ACK was sent for c2
        h.SendFrom(c2, TestHelpers.Pattern(20, 200));
        DatagramTcpStatistics afterSecondPeer = h.Listener.Statistics;
        Assert.Equal(4, afterSecondPeer.DatagramsReceived);
        Assert.Equal(7, afterSecondPeer.ReceiveDrops);
        Assert.Equal(80, afterSecondPeer.BytesReceived);
        Assert.Equal(4, h.Listener.QueuedDatagrams);
        Assert.True(h.Listener.SendTo(c2.LocalEndPoint, "to-c2"u8));

        // Accepted datagrams are the first four, in arrival order, each tagged with its remote tuple.
        for (int i = 0; i < 4; i++)
        {
            DatagramTcpDatagram received = await h.Listener.ReceiveAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(payloads[i], received.Payload);
            Assert.Equal(c1.LocalEndPoint, received.RemoteEndPoint);
            Assert.Equal(20, received.Length);
        }
        Assert.Equal(0, h.Listener.QueuedDatagrams);

        // Once drained, the queue accepts new datagrams from either peer again.
        byte[] afterDrain = TestHelpers.Pattern(20, 300);
        h.SendFrom(c2, afterDrain);
        Assert.Equal(1, h.Listener.QueuedDatagrams);
        Assert.True(h.Listener.TryReceive(out DatagramTcpDatagram? last));
        Assert.Equal(afterDrain, last!.Payload);
        Assert.Equal(c2.LocalEndPoint, last.RemoteEndPoint);
        DatagramTcpStatistics drained = h.Listener.Statistics;
        Assert.Equal(5, drained.DatagramsReceived);
        Assert.Equal(7, drained.ReceiveDrops);
        Assert.Equal(100, drained.BytesReceived);
        Assert.Equal(1, drained.DatagramsSent);
    }

    [Fact]
    public void IdleSweep_IsLazyOnSynArrival_RespectsInterval_RefreshesActivePeers_AndRemovesExpired()
    {
        using Harness h = new(options: new DatagramTcpListenerOptions
        {
            PeerTtl = TimeSpan.FromSeconds(10),
            SweepInterval = TimeSpan.FromSeconds(5),
        });
        DatagramTcpEndpoint a = h.OpenPeer(41301, 0x11111111);
        Assert.Equal(1, h.Listener.PeerCount);

        h.Time.Advance(TimeSpan.FromSeconds(3));
        h.SendFrom(a, "keepalive"u8); // existing peer activity refreshes last-seen
        Assert.True(h.Listener.TryReceive(out DatagramTcpDatagram? keepalive));
        Assert.Equal("keepalive"u8.ToArray(), keepalive!.Payload);

        h.Time.Advance(TimeSpan.FromSeconds(3)); // t=6, sweep interval (5s) elapsed
        DatagramTcpEndpoint b = h.OpenPeer(41302, 0x22222222);
        Assert.Equal(2, h.Listener.PeerCount);
        Assert.True(h.Listener.SendTo(a.LocalEndPoint, "a-alive"u8)); // idle 3s < ttl 10s

        h.Time.Advance(TimeSpan.FromSeconds(5)); // t=11: only 5s since last sweep, not strictly greater
        DatagramTcpEndpoint c = h.OpenPeer(41303, 0x33333333);
        Assert.Equal(3, h.Listener.PeerCount);

        h.Time.Advance(TimeSpan.FromSeconds(2)); // t=13
        h.SendFrom(a, "a2"u8);
        Assert.True(h.Listener.TryReceive(out DatagramTcpDatagram? a2));
        Assert.Equal("a2"u8.ToArray(), a2!.Payload);

        h.Time.Advance(TimeSpan.FromSeconds(1)); // t=14, sweep: a refreshed (idle 1s), b idle 8s, c idle 3s
        DatagramTcpEndpoint d = h.OpenPeer(41304, 0x44444444);
        Assert.Equal(4, h.Listener.PeerCount);

        h.Time.Advance(TimeSpan.FromSeconds(8)); // t=22, sweep: b idle 16s > 10s, c idle 11s > 10s; a idle 9s, d idle 8s survive
        DatagramTcpEndpoint e = h.OpenPeer(41305, 0x55555555);
        Assert.Equal(3, h.Listener.PeerCount);
        Assert.False(h.Listener.SendTo(b.LocalEndPoint, "b-gone"u8));
        Assert.False(h.Listener.SendTo(c.LocalEndPoint, "c-gone"u8));
        Assert.True(h.Listener.SendTo(a.LocalEndPoint, "a-survived"u8));
        Assert.True(h.Listener.SendTo(d.LocalEndPoint, "d-survived"u8));
        Assert.True(h.Listener.SendTo(e.LocalEndPoint, "e-new"u8));

        // A swept peer's non-SYN traffic cannot resurrect or enlarge its state.
        int sentBeforeGhost = h.SentSnapshot().Count;
        h.SendFrom(b, "ghost"u8);
        Assert.Equal(sentBeforeGhost, h.SentSnapshot().Count);
        Assert.Equal(0, h.Listener.QueuedDatagrams);
        Assert.False(h.Listener.TryReceive(out DatagramTcpDatagram? ghost));
        Assert.Null(ghost);
        Assert.Equal(3, h.Listener.PeerCount);
    }

    [Fact]
    public void MaxPeers_BoundsStateTable_DropsNewSyn_KeepsExistingPeers_AndCloseFreesSlot()
    {
        using Harness h = new(options: new DatagramTcpListenerOptions
        {
            MaxPeers = 2,
            PeerTtl = TimeSpan.FromMinutes(5),
            SweepInterval = TimeSpan.FromMinutes(10),
        });
        DatagramTcpEndpoint a = h.OpenPeer(41401, 0x11111111);
        DatagramTcpEndpoint b = h.OpenPeer(41402, 0x22222222);
        Assert.Equal(2, h.Listener.PeerCount);

        DatagramTcpEndpoint c = h.AddClient(41403, 0x33333333);
        byte[] synC = c.Open()!;
        int sentBefore = h.SentSnapshot().Count;
        h.Listener.OnRawPacket(c.LocalEndPoint.Address, c.LocalEndPoint.Port, synC);
        Assert.Equal(sentBefore, h.SentSnapshot().Count); // new SYN dropped at capacity
        Assert.False(c.Established);
        Assert.Equal(2, h.Listener.PeerCount);

        // Existing peers are unaffected.
        Assert.True(h.Listener.SendTo(a.LocalEndPoint, "still-a"u8));
        h.SendFrom(a, "from-a"u8);
        Assert.True(h.Listener.TryReceive(out DatagramTcpDatagram? fromA));
        Assert.Equal(a.LocalEndPoint, fromA!.RemoteEndPoint);

        Assert.True(h.Listener.ClosePeer(b.LocalEndPoint));
        Assert.Equal(1, h.Listener.PeerCount);

        // The retried SYN is now accepted and allocates its own ISN slice (base + 3 * 0x01000000).
        h.Listener.OnRawPacket(c.LocalEndPoint.Address, c.LocalEndPoint.Port, synC);
        Assert.True(c.Established);
        Assert.Equal(2, h.Listener.PeerCount);
        Assert.True(h.Listener.SendTo(c.LocalEndPoint, "welcome-c"u8));
        List<(byte[] Packet, Ipv4Address Destination)> sent = h.SentSnapshot();
        byte[] cSynAck = sent.First(entry => DatagramTcpTestKit.Parse(entry.Packet).DestinationPort == 41403).Packet;
        ParsedTcpPacket parsed = DatagramTcpTestKit.Parse(cSynAck);
        Assert.Equal(TcpFlags.Syn | TcpFlags.Ack, parsed.Flags);
        Assert.Equal(0x04000000u, parsed.SequenceNumber);
        Assert.Equal(0x33333334u, parsed.AcknowledgmentNumber);

        Assert.False(h.Listener.ClosePeer(new Ipv4EndPoint(TestHelpers.ClientIp, 49999)));
        Assert.Equal(2, h.Listener.PeerCount);
    }

    [Fact]
    public void ClosePeer_RemoteReset_AndFin_RemovePromptly_AndFreshSynReopensSameFourTuple()
    {
        using Harness h = new();
        DatagramTcpEndpoint a = h.OpenPeer(41501, 0x11111111);
        DatagramTcpEndpoint b = h.OpenPeer(41502, 0x22222222);
        DatagramTcpEndpoint c = h.OpenPeer(41503, 0x33333333);
        Assert.Equal(3, h.Listener.PeerCount);
        int baseline = h.SentSnapshot().Count;
        Assert.Equal(3, baseline);

        // Pre-build data from A while established; deliver it after the server closed A's peer.
        Assert.True(a.TrySend("late"u8, out byte[]? lateA));
        Assert.True(h.Listener.ClosePeer(a.LocalEndPoint));
        Assert.Equal(2, h.Listener.PeerCount);
        List<(byte[] Packet, Ipv4Address Destination)> sent = h.SentSnapshot();
        Assert.Equal(baseline + 1, sent.Count);
        ParsedTcpPacket closeReset = DatagramTcpTestKit.Parse(sent[^1].Packet);
        Assert.Equal(TcpFlags.Rst | TcpFlags.Ack, closeReset.Flags);
        Assert.Equal(0x02000001u, closeReset.SequenceNumber);
        Assert.Equal(0x11111112u, closeReset.AcknowledgmentNumber);
        Assert.Equal((ushort)41501, closeReset.DestinationPort);
        Assert.Equal(TestHelpers.ClientIp, sent[^1].Destination);
        Assert.False(h.Listener.ClosePeer(a.LocalEndPoint));
        Assert.True(a.State == DatagramTcpState.Closed); // RST was routed back to the client endpoint
        Assert.Equal(baseline + 1, h.SentSnapshot().Count);

        h.Listener.OnRawPacket(a.LocalEndPoint.Address, a.LocalEndPoint.Port, lateA!);
        Assert.Equal(baseline + 1, h.SentSnapshot().Count); // unknown non-SYN is ignored, no reply
        Assert.False(h.Listener.TryReceive(out DatagramTcpDatagram? stale));
        Assert.Null(stale);
        Assert.Equal(2, h.Listener.PeerCount);

        // Client RST on an established, fully-acknowledged flow closes and removes the peer without a reply.
        byte[] resetB = b.Reset();
        int beforeResetB = h.SentSnapshot().Count;
        h.Listener.OnRawPacket(b.LocalEndPoint.Address, b.LocalEndPoint.Port, resetB);
        Assert.Equal(1, h.Listener.PeerCount);
        Assert.Equal(beforeResetB, h.SentSnapshot().Count);
        Assert.False(h.Listener.SendTo(b.LocalEndPoint, "gone"u8));

        // FIN delivers its payload, then closes and removes the peer without a reply.
        byte[] bye = "bye-fin"u8.ToArray();
        byte[] fin = TestHelpers.BuildPacket(
            TcpFlags.Fin | TcpFlags.Ack | TcpFlags.Psh,
            c.SendSequence,
            c.ReceiveSequence,
            bye,
            srcPort: 41503,
            dstPort: DatagramTcpTestKit.ServerPort,
            fromClient: true);
        int beforeFin = h.SentSnapshot().Count;
        h.Listener.OnRawPacket(c.LocalEndPoint.Address, c.LocalEndPoint.Port, fin);
        Assert.Equal(0, h.Listener.PeerCount);
        Assert.Equal(beforeFin, h.SentSnapshot().Count);
        Assert.True(h.Listener.TryReceive(out DatagramTcpDatagram? finDatagram));
        Assert.Equal(bye, finDatagram!.Payload);
        Assert.Equal(c.LocalEndPoint, finDatagram.RemoteEndPoint);
        Assert.False(h.Listener.SendTo(c.LocalEndPoint, "gone"u8));

        // A fresh SYN on the same 4-tuple after close creates a new peer with the next ISN slice.
        DatagramTcpEndpoint c2 = h.OpenPeer(41503, 0x44444444);
        Assert.Equal(1, h.Listener.PeerCount);
        Assert.True(c2.Established);
        List<(byte[] Packet, Ipv4Address Destination)> afterReopen = h.SentSnapshot();
        byte[] reopenedSynAck = afterReopen.Last(entry => DatagramTcpTestKit.Parse(entry.Packet).DestinationPort == 41503
            && (DatagramTcpTestKit.Parse(entry.Packet).Flags & TcpFlags.Syn) != 0).Packet;
        ParsedTcpPacket parsedReopen = DatagramTcpTestKit.Parse(reopenedSynAck);
        Assert.Equal(0x05000000u, parsedReopen.SequenceNumber);
        Assert.Equal(0x44444445u, parsedReopen.AcknowledgmentNumber);
        Assert.True(h.Listener.SendTo(c2.LocalEndPoint, "fresh"u8));
    }

    [Fact]
    public async Task ReceiveAsync_WakesOnArrival_AndHonoursCancellation()
    {
        using Harness h = new();
        DatagramTcpEndpoint a = h.OpenPeer(41601, 0x11111111);
        using CancellationTokenSource cancellation = new();
        ValueTask<DatagramTcpDatagram> canceled = h.Listener.ReceiveAsync(cancellation.Token);
        Assert.False(canceled.IsCompleted);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await canceled);

        ValueTask<DatagramTcpDatagram> waiting = h.Listener.ReceiveAsync();
        Assert.False(waiting.IsCompleted);
        byte[] payload = [1, 2, 3, 4];
        h.SendFrom(a, payload);
        DatagramTcpDatagram received = await waiting.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(payload, received.Payload);
        Assert.Equal(a.LocalEndPoint, received.RemoteEndPoint);
        Assert.Equal(4, received.Length);
        Assert.Equal(0, h.Listener.QueuedDatagrams);
    }

    [Fact]
    public async Task Dispose_DrainsThenWakesReceivers_ReleasesRawState_AndRejectsFurtherUse()
    {
        Harness h = new();
        DatagramTcpEndpoint a = h.OpenPeer(41701, 0x11111111);
        h.SendFrom(a, "queued"u8);
        Assert.Equal(1, h.Listener.QueuedDatagrams);
        DatagramTcpDatagram first = await h.Listener.ReceiveAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("queued"u8.ToArray(), first.Payload);

        ValueTask<DatagramTcpDatagram> pending = h.Listener.ReceiveAsync();
        Assert.False(pending.IsCompleted);
        h.Listener.Dispose();
        IOException closed = await Assert.ThrowsAsync<IOException>(async () => await pending);
        Assert.Contains("closed", closed.Message, StringComparison.Ordinal);
        Assert.Equal(0, h.Listener.PeerCount);
        Assert.Throws<IOException>(() => h.Listener.SendTo(a.LocalEndPoint, "x"u8));
        Assert.Throws<IOException>(() => h.Listener.ClosePeer(a.LocalEndPoint));

        int sentAfterDispose = h.SentSnapshot().Count;
        Assert.True(a.TrySend("ignored"u8, out byte[]? ignoredPacket));
        h.Listener.OnRawPacket(a.LocalEndPoint.Address, a.LocalEndPoint.Port, ignoredPacket!);
        Assert.Equal(sentAfterDispose, h.SentSnapshot().Count);
        Assert.Equal(0, h.Listener.QueuedDatagrams);
        h.Listener.Dispose(); // idempotent
        Assert.Equal(sentAfterDispose, h.SentSnapshot().Count);
        Assert.Equal(0, h.Listener.PeerCount);
    }

    [Fact]
    public void OptionsAndBindArguments_AreValidated()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new DatagramTcpListener(443, 1, new DatagramTcpListenerOptions { MaxPeers = 0 }, (_, _) => { }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DatagramTcpListener(443, 1, new DatagramTcpListenerOptions { PeerTtl = TimeSpan.Zero }, (_, _) => { }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DatagramTcpListener(443, 1, new DatagramTcpListenerOptions { SweepInterval = TimeSpan.FromTicks(-1) }, (_, _) => { }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DatagramTcpListener(443, 1, new DatagramTcpListenerOptions { ReceiveQueueCapacity = 0 }, (_, _) => { }));
        Assert.Throws<ArgumentNullException>(() => new DatagramTcpListener(443, 1, new DatagramTcpListenerOptions { TimeProvider = null! }, (_, _) => { }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DatagramTcpListener(0, 1, new DatagramTcpListenerOptions(), (_, _) => { }));

        if (!FakeTcpCapabilities.Probe().Supported)
            return;
        Assert.Throws<ArgumentOutOfRangeException>(() => DatagramTcpListener.Bind(0, 1));
        // IPv6 loopback/any are valid bind addresses now (covered by the gated IPv6 raw test).
        Assert.Throws<ArgumentException>(() => DatagramTcpListener.Bind(4443, 1, localAddress: IPAddress.Parse("::ffff:127.0.0.1")));
        Assert.Throws<ArgumentException>(() => DatagramTcpListener.Bind(4443, 1, localAddress: IPAddress.Parse("fe80::1%1")));
    }

    [Fact]
    public void Listener_SendPushRun_DefersPushOnlyForNegotiatedCap312TlsRecords()
    {
        using Harness h = new();
        DatagramTcpEndpoint peer = h.OpenPeer(41010);
        byte[] record = [23, 3, 3, 0, 6, 1, 2, 3, 4, 5, 6];
        Assert.False(h.Listener.SetPeerUsesCap312(new Ipv4EndPoint(TestHelpers.ClientIp, 49992), true));
        Assert.True(h.Listener.SetPeerUsesCap312(peer.LocalEndPoint, true));

        Assert.True(h.Listener.SendTo(peer.LocalEndPoint, record, lastInRun: false));
        Assert.Equal(TcpFlags.Ack, DatagramTcpTestKit.Parse(h.SentSnapshot()[^1].Packet).Flags);

        Assert.True(h.Listener.SendTo(peer.LocalEndPoint, record, lastInRun: true));
        Assert.Equal(TcpFlags.Ack | TcpFlags.Psh, DatagramTcpTestKit.Parse(h.SentSnapshot()[^1].Packet).Flags);

        Assert.True(h.Listener.SendTo(peer.LocalEndPoint, record));
        Assert.Equal(TcpFlags.Ack | TcpFlags.Psh, DatagramTcpTestKit.Parse(h.SentSnapshot()[^1].Packet).Flags);

        Assert.True(h.Listener.SendTo(peer.LocalEndPoint, "not-a-record"u8, lastInRun: false));
        Assert.Equal(TcpFlags.Ack | TcpFlags.Psh, DatagramTcpTestKit.Parse(h.SentSnapshot()[^1].Packet).Flags);

        Assert.True(h.Listener.SetPeerUsesCap312(peer.LocalIPEndPoint, false));
        Assert.True(h.Listener.SendTo(peer.LocalIPEndPoint, record, lastInRun: false));
        Assert.Equal(TcpFlags.Ack | TcpFlags.Psh, DatagramTcpTestKit.Parse(h.SentSnapshot()[^1].Packet).Flags);

        Assert.True(h.Listener.SetPeerUsesCap312(peer.LocalIPEndPoint, true));
        Assert.True(h.Listener.SendTo(peer.LocalIPEndPoint, record, lastInRun: false));
        Assert.Equal(TcpFlags.Ack, DatagramTcpTestKit.Parse(h.SentSnapshot()[^1].Packet).Flags);
    }
}
