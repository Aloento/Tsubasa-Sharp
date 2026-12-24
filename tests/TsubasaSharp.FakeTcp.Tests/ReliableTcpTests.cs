using System.Text;
using TsubasaSharp.FakeTcp;
using Xunit;

namespace TsubasaSharp.FakeTcp.Tests;

public sealed class ReliableTcpTests
{
    private static ReliableTcpOptions RtoOptions(int initialMs = 100, int maxMs = 1000) => new()
    {
        InitialRto = TimeSpan.FromMilliseconds(initialMs),
        MaxRto = TimeSpan.FromMilliseconds(maxMs),
    };

    private static (ReliableTcpEndpoint Client, ReliableTcpEndpoint Server) NewPair(
        uint clientIsn = 1000,
        uint serverIsn = 5000,
        ReliableTcpOptions? options = null,
        ushort clientPort = 40000)
    {
        options ??= RtoOptions();
        ReliableTcpEndpoint client = new(TestHelpers.ClientIp, clientPort, TestHelpers.ServerIp, 443, clientIsn, false, options);
        ReliableTcpEndpoint server = new(TestHelpers.ServerIp, 443, TestHelpers.ClientIp, clientPort, serverIsn, true, options);
        return (client, server);
    }

    private static List<byte[]> Drain(ReliableTcpEndpoint endpoint)
    {
        List<byte[]> packets = new();
        while (endpoint.TryDequeueOutgoing(out byte[]? packet))
            packets.Add(packet!);
        return packets;
    }

    private static void Handshake(ReliableTcpEndpoint client, ReliableTcpEndpoint server, TimeSpan now)
    {
        byte[]? syn = client.Open(now);
        Assert.NotNull(syn);
        server.OnPacket(syn, now);
        List<byte[]> fromServer = Drain(server);
        Assert.Single(fromServer);
        client.OnPacket(fromServer[0], now);
        List<byte[]> fromClient = Drain(client);
        Assert.Single(fromClient);
        server.OnPacket(fromClient[0], now);
        Assert.Empty(Drain(server));
        Assert.Equal(ReliableTcpState.Established, client.State);
        Assert.Equal(ReliableTcpState.Established, server.State);
    }

    private static byte[] Send(ReliableTcpEndpoint endpoint, byte[] payload, TimeSpan now)
    {
        Assert.True(endpoint.TrySend(payload, now, out byte[]? packet));
        Assert.NotNull(packet);
        return packet;
    }

    private static List<byte[]> Deliver(ReliableTcpEndpoint receiver, TimeSpan now, params byte[][] packets)
    {
        foreach (byte[] packet in packets)
            receiver.OnPacket(packet, now);
        return Drain(receiver);
    }

    private static byte[] ReceiveOne(ReliableTcpEndpoint endpoint)
    {
        Assert.True(endpoint.TryReceive(out byte[]? datagram));
        return datagram!;
    }

    private static List<byte[]> ReceiveAll(ReliableTcpEndpoint endpoint)
    {
        List<byte[]> datagrams = new();
        while (endpoint.TryReceive(out byte[]? datagram))
            datagrams.Add(datagram!);
        return datagrams;
    }

    private static ParsedPacketInfo Packet(byte[] raw)
    {
        Assert.True(Ipv4Tcp.TryParse(raw, out ParsedTcpPacket parsed, out FakeTcpParseError error), error.ToString());
        return new ParsedPacketInfo(parsed.SequenceNumber, parsed.AcknowledgmentNumber, parsed.Flags, parsed.Payload.ToArray());
    }

    private readonly record struct ParsedPacketInfo(uint Sequence, uint Ack, TcpFlags Flags, byte[] Payload);

    private static void CloseGracefully(ReliableTcpEndpoint client, ReliableTcpEndpoint server, TimeSpan now)
    {
        byte[]? clientFin = client.Close(now);
        Assert.NotNull(clientFin);
        server.OnPacket(clientFin, now);
        foreach (byte[] reply in Drain(server))
            client.OnPacket(reply, now);
        Assert.Equal(ReliableTcpState.FinWait2, client.State);

        byte[]? serverFin = server.Close(now);
        Assert.NotNull(serverFin);
        Assert.Equal(ReliableTcpState.LastAck, server.State);
        client.OnPacket(serverFin, now);
        Assert.Equal(ReliableTcpState.Closed, client.State);
        foreach (byte[] reply in Drain(client))
            server.OnPacket(reply, now);
        Assert.Equal(ReliableTcpState.Closed, server.State);
    }

    [Fact]
    public void Handshake_MatchesLegacyEndpointWireBytes_AndEstablishes()
    {
        Endpoint legacyClient = new(TestHelpers.ClientIp, 40000, TestHelpers.ServerIp, 443, 1000, isServer: false);
        Endpoint legacyServer = new(TestHelpers.ServerIp, 443, TestHelpers.ClientIp, 40000, 5000, isServer: true);
        (ReliableTcpEndpoint client, ReliableTcpEndpoint server) = NewPair(options: new ReliableTcpOptions());
        TimeSpan now = TimeSpan.Zero;

        byte[]? legacySyn = legacyClient.Open();
        byte[]? syn = client.Open(now);
        Assert.NotNull(syn);
        Assert.Equal(legacySyn, syn);

        EndpointResult legacySynAck = legacyServer.OnPacket(legacySyn);
        server.OnPacket(syn, now);
        List<byte[]> serverOut = Drain(server);
        Assert.Single(serverOut);
        Assert.Equal(legacySynAck.Reply, serverOut[0]);

        EndpointResult legacyAck = legacyClient.OnPacket(legacySynAck.Reply);
        client.OnPacket(serverOut[0], now);
        List<byte[]> clientOut = Drain(client);
        Assert.Single(clientOut);
        Assert.Equal(legacyAck.Reply, clientOut[0]);

        legacyServer.OnPacket(legacyAck.Reply);
        server.OnPacket(clientOut[0], now);
        Assert.Empty(Drain(server));
        Assert.Equal(FakeTcpState.Established, legacyClient.State);
        Assert.Equal(FakeTcpState.Established, legacyServer.State);
        Assert.Equal(ReliableTcpState.Established, client.State);
        Assert.Equal(ReliableTcpState.Established, server.State);
        Assert.Null(server.Open(now));
    }

    [Fact]
    public void Options_AreValidated()
    {
        ReliableTcpOptions[] invalid =
        {
            new() { MaxSegmentPayload = 0 },
            new() { MaxSegmentPayload = Ipv4Tcp.MaxPayload + 1 },
            new() { MaxSendBufferedBytes = 0 },
            new() { MaxSendBufferedSegments = 0 },
            new() { MaxReceiveBufferedBytes = 0 },
            new() { MaxReceiveBufferedSegments = 0 },
            new() { MaxDeliveredDatagrams = 0 },
            new() { MaxOutgoingPackets = 0 },
            new() { InitialRto = TimeSpan.Zero },
            new() { InitialRto = TimeSpan.FromSeconds(2), MaxRto = TimeSpan.FromSeconds(1) },
            new() { MaxRto = TimeSpan.Zero },
        };
        foreach (ReliableTcpOptions options in invalid)
            Assert.Throws<ArgumentOutOfRangeException>(() => new ReliableTcpEndpoint(
                TestHelpers.ClientIp, 40000, TestHelpers.ServerIp, 443, 1, false, options));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ReliableTcpEndpoint(
            TestHelpers.ClientIp, 0, TestHelpers.ServerIp, 443, 1, false));
    }

    [Fact]
    public void Lifecycle_Guards_AndMalformedOrForeignPacketsAreIgnored()
    {
        (ReliableTcpEndpoint client, ReliableTcpEndpoint server) = NewPair();
        TimeSpan now = TimeSpan.Zero;
        Assert.Null(server.Open(now));
        Assert.Null(client.Close(now));
        Assert.False(client.TrySend(new byte[] { 1 }, now, out byte[]? refused));
        Assert.Null(refused);
        Assert.Equal(1, client.Statistics.SendRejections);
        Assert.False(client.TryDequeueOutgoing(out byte[]? nothing));
        Assert.Null(nothing);
        Assert.False(client.TryReceive(out byte[]? none));
        Assert.Null(none);

        Handshake(client, server, now);
        Assert.Throws<ArgumentException>(() => client.TrySend(ReadOnlySpan<byte>.Empty, now, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => client.TrySend(new byte[client.Options.MaxSegmentPayload + 1], now, out _));

        byte[] payload = Encoding.UTF8.GetBytes("reliable");
        byte[] good = Send(client, payload, now);
        byte[] bad = (byte[])good.Clone();
        bad[^1] ^= 0x40;
        server.OnPacket(bad, now);
        Assert.Empty(Drain(server));
        Assert.Equal(0, server.QueuedDatagrams);
        Assert.True(server.TryReceive(out _) == false);

        byte[] foreignPort = TestHelpers.BuildPacket(
            TcpFlags.Psh | TcpFlags.Ack, client.InitialSequenceNumber + 1, server.InitialSequenceNumber + 1,
            payload, srcPort: 40001, dstPort: 443, fromClient: true);
        server.OnPacket(foreignPort, now);
        Assert.Empty(Drain(server));
        Assert.False(server.TryReceive(out _));

        server.OnPacket(good, now);
        Assert.Equal(payload, ReceiveOne(server));
        Assert.Single(Drain(server));

        byte[] fin = client.Close(now)!;
        Assert.NotNull(fin);
        Assert.Null(client.Close(now));
        Assert.Equal(ReliableTcpState.FinWait1, client.State);
        Assert.False(client.TrySend(new byte[] { 2 }, now, out byte[]? afterFin));
        Assert.Null(afterFin);
        Assert.Equal(2, client.Statistics.SendRejections);
        Assert.True(client.LocalClosed);
        Assert.False(client.ClosedByReset);
    }

    [Fact]
    public void SendAndAck_AdvanceSequence_AndFreeTheSendBuffer()
    {
        (ReliableTcpEndpoint client, ReliableTcpEndpoint server) = NewPair();
        TimeSpan now = TimeSpan.Zero;
        Handshake(client, server, now);
        byte[] a = TestHelpers.Pattern(5, 1);
        byte[] b = TestHelpers.Pattern(7, 2);

        byte[] pa = Send(client, a, now);
        byte[] pb = Send(client, b, now);
        ParsedPacketInfo infoA = Packet(pa);
        ParsedPacketInfo infoB = Packet(pb);
        Assert.Equal(TcpFlags.Psh | TcpFlags.Ack, infoA.Flags);
        Assert.Equal(client.InitialSequenceNumber + 1, infoA.Sequence);
        Assert.Equal(server.InitialSequenceNumber + 1, infoA.Ack);
        Assert.Equal(a, infoA.Payload);
        Assert.Equal(ReliableTcpState.Established, client.State);
        Assert.Equal(client.InitialSequenceNumber + 1 + 5, infoB.Sequence);
        Assert.Equal(b, infoB.Payload);
        Assert.Equal(a.Length + b.Length, client.PendingSendBytes);
        Assert.Equal(2, client.PendingSendSegments);

        server.OnPacket(pa, now);
        List<byte[]> ackPackets = Drain(server);
        Assert.Single(ackPackets);
        ParsedPacketInfo ack = Packet(ackPackets[0]);
        Assert.Equal(TcpFlags.Ack, ack.Flags);
        Assert.Equal(client.InitialSequenceNumber + 1 + 5, ack.Ack);
        Assert.Equal(a, ReceiveOne(server));
        client.OnPacket(ackPackets[0], now);
        Assert.Equal(b.Length, client.PendingSendBytes);
        Assert.Equal(1, client.PendingSendSegments);

        server.OnPacket(pb, now);
        List<byte[]> ackPackets2 = Drain(server);
        Assert.Single(ackPackets2);
        Assert.Equal(client.InitialSequenceNumber + 1 + a.Length + b.Length, Packet(ackPackets2[0]).Ack);
        client.OnPacket(ackPackets2[0], now);
        Assert.Equal(0, client.PendingSendBytes);
        Assert.Equal(0, client.PendingSendSegments);
        Assert.Equal(b, ReceiveOne(server));
        Assert.False(server.TryReceive(out _));
        Assert.Equal(0, client.OnTick(now + TimeSpan.FromSeconds(10)));
        Assert.Empty(Drain(client));
    }

    [Fact]
    public void Rto_RetransmitsDroppedData_WithNewIpId_ThenAckCompletes()
    {
        ReliableTcpOptions options = RtoOptions();
        (ReliableTcpEndpoint client, ReliableTcpEndpoint server) = NewPair(options: options);
        TimeSpan now = TimeSpan.Zero;
        Handshake(client, server, now);
        byte[] payload = TestHelpers.Pattern(200, 9);
        byte[] original = Send(client, payload, now);
        TimeSpan rto = options.InitialRto;

        Assert.Equal(0, client.OnTick(now + rto - TimeSpan.FromMilliseconds(1)));
        Assert.Equal(1, client.OnTick(now + rto));
        List<byte[]> retransmitted = Drain(client);
        Assert.Single(retransmitted);
        Assert.NotEqual(original, retransmitted[0]);
        ParsedPacketInfo first = Packet(original);
        ParsedPacketInfo second = Packet(retransmitted[0]);
        Assert.Equal(first.Sequence, second.Sequence);
        Assert.Equal(first.Ack, second.Ack);
        Assert.Equal(first.Flags, second.Flags);
        Assert.Equal(first.Payload, second.Payload);
        Assert.Equal(1, client.Statistics.Retransmissions);
        Assert.Equal(2, client.Statistics.SegmentsSent); // SYN plus the original data segment

        server.OnPacket(retransmitted[0], now + rto);
        Assert.Equal(payload, ReceiveOne(server));
        List<byte[]> acks = Drain(server);
        Assert.Single(acks);
        client.OnPacket(acks[0], now + rto);
        Assert.Equal(0, client.PendingSendBytes);
        Assert.Equal(0, client.OnTick(now + TimeSpan.FromSeconds(5)));
        Assert.Empty(Drain(client));
        Assert.Equal(1, server.Statistics.DataSegmentsReceived);
    }

    [Fact]
    public void Rto_BacksOffExponentially_AndCapsAtMaxRto()
    {
        ReliableTcpOptions options = RtoOptions(100, 250);
        (ReliableTcpEndpoint client, ReliableTcpEndpoint server) = NewPair(options: options);
        TimeSpan now = TimeSpan.Zero;
        Handshake(client, server, now);
        byte[] payload = TestHelpers.Pattern(32, 4);
        byte[] original = Send(client, payload, now);

        TimeSpan t = now + TimeSpan.FromMilliseconds(100);
        Assert.Equal(1, client.OnTick(t));
        Assert.Equal(0, client.OnTick(t + TimeSpan.FromMilliseconds(199)));
        Assert.Equal(1, client.OnTick(t + TimeSpan.FromMilliseconds(200)));
        Assert.Equal(0, client.OnTick(t + TimeSpan.FromMilliseconds(449)));
        Assert.Equal(1, client.OnTick(t + TimeSpan.FromMilliseconds(450)));
        Assert.Equal(0, client.OnTick(t + TimeSpan.FromMilliseconds(699)));
        Assert.Equal(1, client.OnTick(t + TimeSpan.FromMilliseconds(700)));
        List<byte[]> retransmitted = Drain(client);
        Assert.Equal(4, retransmitted.Count);
        foreach (byte[] packet in retransmitted)
        {
            ParsedPacketInfo info = Packet(packet);
            Assert.Equal(Packet(original).Sequence, info.Sequence);
            Assert.Equal(payload, info.Payload);
        }
        Assert.Equal(4, client.Statistics.Retransmissions);

        server.OnPacket(retransmitted[^1], now + TimeSpan.FromMilliseconds(800));
        Assert.Equal(payload, ReceiveOne(server));
        client.OnPacket(Drain(server).Single(), now + TimeSpan.FromMilliseconds(800));
        Assert.Equal(0, client.PendingSendSegments);
        Assert.Equal(0, client.OnTick(now + TimeSpan.FromHours(1)));
    }

    [Fact]
    public void OutOfOrder_AndDuplicate_AreReassembledAndAckedCumulatively()
    {
        (ReliableTcpEndpoint client, ReliableTcpEndpoint server) = NewPair();
        TimeSpan now = TimeSpan.Zero;
        Handshake(client, server, now);
        byte[] a = TestHelpers.Pattern(3, 1);
        byte[] b = TestHelpers.Pattern(4, 2);
        byte[] c = TestHelpers.Pattern(5, 3);
        byte[] pa = Send(client, a, now);
        byte[] pb = Send(client, b, now);
        byte[] pc = Send(client, c, now);
        uint start = client.InitialSequenceNumber + 1;

        List<byte[]> acks = Deliver(server, now, pb, pc, pb);
        Assert.Equal(3, acks.Count);
        foreach (byte[] ack in acks)
            Assert.Equal(start, Packet(ack).Ack);
        Assert.Equal(0, server.QueuedDatagrams);
        Assert.Equal(2, server.ReceiveBufferedSegments);
        Assert.Equal(b.Length + c.Length, server.ReceiveBufferedBytes);
        Assert.Equal(2, server.Statistics.OutOfOrderSegments);
        Assert.Equal(1, server.Statistics.DuplicateSegments);

        foreach (byte[] ack in acks)
            client.OnPacket(ack, now);
        Assert.Equal(a.Length + b.Length + c.Length, client.PendingSendBytes);

        List<byte[]> finalAck = Deliver(server, now, pa);
        Assert.Single(finalAck);
        Assert.Equal(start + (uint)(a.Length + b.Length + c.Length), Packet(finalAck[0]).Ack);
        Assert.Equal(0, server.ReceiveBufferedSegments);
        Assert.Equal(0, server.ReceiveBufferedBytes);
        Assert.Equal(3, server.QueuedDatagrams);
        Assert.Equal(a, ReceiveOne(server));
        Assert.Equal(b, ReceiveOne(server));
        Assert.Equal(c, ReceiveOne(server));
        Assert.False(server.TryReceive(out _));
        Assert.Equal(3, server.Statistics.DataSegmentsReceived);

        client.OnPacket(finalAck[0], now);
        Assert.Equal(0, client.PendingSendBytes);
        Assert.Equal(0, client.PendingSendSegments);
    }

    [Fact]
    public void Duplicate_IsDeliveredOnce_AndAckedAgain()
    {
        (ReliableTcpEndpoint client, ReliableTcpEndpoint server) = NewPair();
        TimeSpan now = TimeSpan.Zero;
        Handshake(client, server, now);
        byte[] payload = Encoding.UTF8.GetBytes("one copy only");
        byte[] packet = Send(client, payload, now);

        List<byte[]> firstAcks = Deliver(server, now, packet);
        Assert.Equal(payload, ReceiveOne(server));
        Assert.Single(firstAcks);
        uint expectedAck = client.InitialSequenceNumber + 1 + (uint)payload.Length;
        Assert.Equal(expectedAck, Packet(firstAcks[0]).Ack);

        List<byte[]> duplicateAcks = Deliver(server, now, packet, packet);
        Assert.Equal(2, duplicateAcks.Count);
        foreach (byte[] ack in duplicateAcks)
            Assert.Equal(expectedAck, Packet(ack).Ack);
        Assert.False(server.TryReceive(out _));
        Assert.Equal(2, server.Statistics.DuplicateSegments);

        client.OnPacket(firstAcks[0], now);
        Assert.Equal(0, client.PendingSendSegments);
        client.OnPacket(duplicateAcks[0], now);
        Assert.Equal(0, client.PendingSendSegments);
        Assert.Equal(ReliableTcpState.Established, client.State);
    }

    [Fact]
    public void LossReorderDuplicate_DeterministicRecovery_DeliversEverythingExactlyOnce()
    {
        ReliableTcpOptions options = RtoOptions(50, 400);
        (ReliableTcpEndpoint client, ReliableTcpEndpoint server) = NewPair(options: options);
        TimeSpan now = TimeSpan.Zero;
        Handshake(client, server, now);
        byte[][] payloads =
        {
            TestHelpers.Pattern(1, 11), TestHelpers.Pattern(2, 12), TestHelpers.Pattern(7, 13),
            TestHelpers.Pattern(40, 14), TestHelpers.Pattern(300, 15), TestHelpers.Pattern(17, 16),
        };
        byte[][] packets = new byte[payloads.Length][];
        for (int i = 0; i < payloads.Length; i++)
            packets[i] = Send(client, payloads[i], now);

        // Deliver 2, 5, 3 and repeat 2 and 3. None is contiguous yet.
        List<byte[]> heldAcks = Deliver(server, now, packets[2], packets[5], packets[3], packets[2], packets[3]);
        Assert.Equal(0, server.QueuedDatagrams);
        Assert.Equal(3, server.ReceiveBufferedSegments);
        Assert.Equal(2, server.Statistics.DuplicateSegments);
        foreach (byte[] ack in heldAcks)
        {
            Assert.Equal(client.InitialSequenceNumber + 1, Packet(ack).Ack);
            client.OnPacket(ack, now);
        }
        Assert.Equal(payloads.Length, client.PendingSendSegments);

        TimeSpan retryTime = now + options.InitialRto;
        Assert.Equal(6, client.OnTick(retryTime));
        Assert.Equal(0, client.OnTick(retryTime));
        List<byte[]> retransmitted = Drain(client);
        Assert.Equal(6, retransmitted.Count);
        Assert.Equal(6, client.Statistics.Retransmissions);

        List<byte[]> allAcks = new();
        allAcks.AddRange(Deliver(server, retryTime, retransmitted[0]));
        allAcks.AddRange(Deliver(server, retryTime, retransmitted[1]));
        Assert.Equal(4, server.QueuedDatagrams);
        Assert.Equal(client.InitialSequenceNumber + 1 + (uint)(payloads[0].Length + payloads[1].Length + payloads[2].Length + payloads[3].Length), Packet(allAcks[^1]).Ack);
        allAcks.AddRange(Deliver(server, retryTime, retransmitted[2], retransmitted[4]));
        Assert.Equal(6, server.QueuedDatagrams);
        allAcks.AddRange(Deliver(server, retryTime, retransmitted[5]));
        Assert.Equal(4, server.Statistics.DuplicateSegments);
        Assert.Equal(client.InitialSequenceNumber + 1 + (uint)payloads.Sum(p => p.Length), Packet(allAcks[^1]).Ack);

        List<byte[]> received = ReceiveAll(server);
        Assert.Equal(6, received.Count);
        for (int i = 0; i < payloads.Length; i++)
            Assert.Equal(payloads[i], received[i]);
        Assert.Equal(0, server.ReceiveBufferedSegments);
        Assert.Equal(0, server.ReceiveBufferedBytes);

        foreach (byte[] ack in allAcks)
            client.OnPacket(ack, retryTime);
        Assert.Equal(0, client.PendingSendBytes);
        Assert.Equal(0, client.PendingSendSegments);
        Assert.Equal(0, client.OnTick(retryTime + TimeSpan.FromSeconds(10)));
        Assert.Equal(0, client.OnTick(retryTime + TimeSpan.FromSeconds(20)));
    }

    [Fact]
    public void SendBuffer_IsBoundedByBytesAndSegments_AndRecoversAfterAck()
    {
        ReliableTcpOptions options = RtoOptions() with { MaxSegmentPayload = 8, MaxSendBufferedBytes = 16 };
        (ReliableTcpEndpoint client, ReliableTcpEndpoint server) = NewPair(options: options);
        TimeSpan now = TimeSpan.Zero;
        Handshake(client, server, now);
        byte[] a = TestHelpers.Pattern(8, 1);
        byte[] b = TestHelpers.Pattern(8, 2);
        byte[] c = TestHelpers.Pattern(8, 3);
        byte[] pa = Send(client, a, now);
        byte[] pb = Send(client, b, now);
        Assert.False(client.TrySend(c, now, out byte[]? refused));
        Assert.Null(refused);
        Assert.Equal(1, client.Statistics.SendRejections);
        Assert.Equal(16, client.PendingSendBytes);
        Assert.Equal(2, client.PendingSendSegments);

        server.OnPacket(pa, now);
        client.OnPacket(Drain(server).Single(), now);
        Assert.Equal(8, client.PendingSendBytes);
        Assert.Equal(1, client.PendingSendSegments);
        byte[] pc = Send(client, c, now);
        Assert.Equal(client.InitialSequenceNumber + 1 + 16, Packet(pc).Sequence);
        server.OnPacket(pb, now);
        server.OnPacket(pc, now);
        List<byte[]> acks = Drain(server);
        Assert.Equal(2, acks.Count);
        foreach (byte[] ack in acks)
            client.OnPacket(ack, now);
        Assert.Equal(0, client.PendingSendBytes);
        Assert.Equal(a, ReceiveOne(server));
        Assert.Equal(b, ReceiveOne(server));
        Assert.Equal(c, ReceiveOne(server));

        ReliableTcpOptions segmentBound = RtoOptions() with { MaxSendBufferedSegments = 2, MaxSendBufferedBytes = 1000 };
        (ReliableTcpEndpoint client2, ReliableTcpEndpoint server2) = NewPair(clientIsn: 1001, serverIsn: 5001, options: segmentBound, clientPort: 40002);
        Handshake(client2, server2, now);
        Assert.NotEmpty(Send(client2, a, now));
        Assert.NotEmpty(Send(client2, a, now));
        Assert.False(client2.TrySend(a, now, out byte[]? refused2));
        Assert.Null(refused2);
        Assert.Equal(2, client2.PendingSendSegments);
        Assert.Equal(1, client2.Statistics.SendRejections);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReceiveReassembly_HonorsCountOrByteBound_AndRecoversByRetransmission(bool byteBound)
    {
        ReliableTcpOptions options = RtoOptions(50, 400);
        options = byteBound
            ? options with { MaxReceiveBufferedBytes = 3, MaxReceiveBufferedSegments = 8 }
            : options with { MaxReceiveBufferedSegments = 1, MaxReceiveBufferedBytes = 64 * 1024 };
        (ReliableTcpEndpoint client, ReliableTcpEndpoint server) = NewPair(options: options);
        TimeSpan now = TimeSpan.Zero;
        Handshake(client, server, now);
        byte[] p0 = TestHelpers.Pattern(2, 1);
        byte[] p1 = TestHelpers.Pattern(3, 2);
        byte[] p2 = TestHelpers.Pattern(4, 3);
        byte[] packet0 = Send(client, p0, now);
        byte[] packet1 = Send(client, p1, now);
        byte[] packet2 = Send(client, p2, now);
        uint start = client.InitialSequenceNumber + 1;

        Deliver(server, now, packet1, packet2, packet2);
        Assert.Equal(0, server.QueuedDatagrams);
        Assert.Equal(1, server.ReceiveBufferedSegments);
        Assert.Equal(p1.Length, server.ReceiveBufferedBytes);
        Assert.Equal(2, server.Statistics.ReassemblyDrops);
        Assert.True(server.ReceiveBufferedSegments <= options.MaxReceiveBufferedSegments);
        Assert.True(server.ReceiveBufferedBytes <= options.MaxReceiveBufferedBytes);
        foreach (byte[] ack in Drain(server))
            Assert.Equal(start, Packet(ack).Ack);

        List<byte[]> acksAfterGap = Deliver(server, now, packet0);
        Assert.Equal(p0, ReceiveOne(server));
        Assert.Equal(p1, ReceiveOne(server));
        Assert.False(server.TryReceive(out _));
        Assert.Equal(start + (uint)(p0.Length + p1.Length), Packet(acksAfterGap[^1]).Ack);
        foreach (byte[] ack in acksAfterGap)
            client.OnPacket(ack, now);
        Assert.Equal(p2.Length, client.PendingSendBytes);
        Assert.Equal(1, client.PendingSendSegments);

        TimeSpan retry = now + options.InitialRto;
        Assert.Equal(1, client.OnTick(retry));
        byte[] retransmitted = Drain(client).Single();
        Assert.Equal(start + (uint)(p0.Length + p1.Length), Packet(retransmitted).Sequence);
        List<byte[]> finalAcks = Deliver(server, retry, retransmitted);
        Assert.Equal(p2, ReceiveOne(server));
        Assert.Equal(start + (uint)(p0.Length + p1.Length + p2.Length), Packet(finalAcks[^1]).Ack);
        client.OnPacket(finalAcks[^1], retry);
        Assert.Equal(0, client.PendingSendBytes);
        Assert.Equal(0, server.ReceiveBufferedSegments);
    }

    [Fact]
    public void DeliveryQueue_IsBounded_AndPumpingResumesOnDuplicateAck()
    {
        ReliableTcpOptions options = RtoOptions() with { MaxDeliveredDatagrams = 1 };
        (ReliableTcpEndpoint client, ReliableTcpEndpoint server) = NewPair(options: options);
        TimeSpan now = TimeSpan.Zero;
        Handshake(client, server, now);
        byte[] p0 = TestHelpers.Pattern(3, 5);
        byte[] p1 = TestHelpers.Pattern(4, 6);
        byte[] packet0 = Send(client, p0, now);
        byte[] packet1 = Send(client, p1, now);

        Deliver(server, now, packet0);
        Assert.Equal(1, server.QueuedDatagrams);
        List<byte[]> acks = Deliver(server, now, packet1);
        Assert.Equal(1, server.QueuedDatagrams);
        Assert.Equal(1, server.ReceiveBufferedSegments);
        uint partialAck = client.InitialSequenceNumber + 1 + (uint)p0.Length;
        Assert.Equal(partialAck, Packet(acks[^1]).Ack);
        client.OnPacket(acks[^1], now);
        Assert.Equal(p1.Length, client.PendingSendBytes);
        Assert.Equal(p0, ReceiveOne(server));
        Assert.Equal(0, server.QueuedDatagrams);

        List<byte[]> resumedAcks = Deliver(server, now, packet1);
        Assert.Equal(1, server.QueuedDatagrams);
        Assert.Equal(0, server.ReceiveBufferedSegments);
        uint fullAck = partialAck + (uint)p1.Length;
        Assert.Equal(fullAck, Packet(resumedAcks[^1]).Ack);
        Assert.Equal(1, server.Statistics.DuplicateSegments);
        client.OnPacket(resumedAcks[^1], now);
        Assert.Equal(p1, ReceiveOne(server));
        Assert.Equal(0, client.PendingSendBytes);
        Assert.Equal(0, client.PendingSendSegments);
        Assert.False(server.TryReceive(out _));
    }

    [Fact]
    public void Rst_ExpectedCloses_InWindowProbeGetsAck_OutsideIgnored_AndResetPacketIsBuilt()
    {
        (ReliableTcpEndpoint client, ReliableTcpEndpoint server) = NewPair();
        TimeSpan now = TimeSpan.Zero;
        Handshake(client, server, now);
        uint expected = server.InitialSequenceNumber + 1;

        byte[] probe = TestHelpers.BuildPacket(TcpFlags.Rst, expected + 1, 0, srcPort: 443, dstPort: 40000, fromClient: false);
        client.OnPacket(probe, now);
        List<byte[]> probeReplies = Drain(client);
        Assert.Single(probeReplies);
        ParsedPacketInfo probeAck = Packet(probeReplies[0]);
        Assert.Equal(TcpFlags.Ack, probeAck.Flags);
        Assert.Equal(expected, probeAck.Ack);
        Assert.Equal(ReliableTcpState.Established, client.State);

        uint window = 262656;
        byte[] boundary = TestHelpers.BuildPacket(TcpFlags.Rst, expected + window, 0, srcPort: 443, dstPort: 40000, fromClient: false);
        byte[] outside = TestHelpers.BuildPacket(TcpFlags.Rst, expected - 1, 0, srcPort: 443, dstPort: 40000, fromClient: false);
        client.OnPacket(boundary, now);
        client.OnPacket(outside, now);
        Assert.Empty(Drain(client));
        Assert.Equal(ReliableTcpState.Established, client.State);

        byte[] pending = Send(client, TestHelpers.Pattern(20, 7), now);
        byte[] expectedRst = TestHelpers.BuildPacket(TcpFlags.Rst | TcpFlags.Ack, expected, 0, srcPort: 443, dstPort: 40000, fromClient: false);
        client.OnPacket(expectedRst, now);
        Assert.Equal(ReliableTcpState.Closed, client.State);
        Assert.True(client.ClosedByReset);
        Assert.Equal(0, client.PendingSendBytes);
        Assert.Equal(0, client.PendingSendSegments);
        Assert.Empty(Drain(client));
        Assert.Equal(0, client.OnTick(now + TimeSpan.FromSeconds(10)));
        Assert.False(client.TrySend(new byte[] { 1 }, now, out byte[]? afterClose));
        Assert.Null(afterClose);
        Assert.False(client.TryReceive(out _));

        ParsedPacketInfo reset = Packet(client.Reset());
        Assert.Equal(TcpFlags.Rst | TcpFlags.Ack, reset.Flags);

        ReliableTcpEndpoint otherClient = new(TestHelpers.ClientIp, 40001, TestHelpers.ServerIp, 443, 777, false, RtoOptions());
        byte[]? syn = otherClient.Open(now);
        Assert.NotNull(syn);
        byte[] earlyRst = TestHelpers.BuildPacket(TcpFlags.Rst | TcpFlags.Ack, 0, 778, srcPort: 443, dstPort: 40001, fromClient: false);
        otherClient.OnPacket(earlyRst, now);
        Assert.Equal(ReliableTcpState.Closed, otherClient.State);
        Assert.True(otherClient.ClosedByReset);
    }

    [Fact]
    public void Fin_GracefulClose_AllowsHalfCloseData_AndReachesClosedOnBothSides()
    {
        (ReliableTcpEndpoint client, ReliableTcpEndpoint server) = NewPair();
        TimeSpan now = TimeSpan.Zero;
        Handshake(client, server, now);
        byte[] fromClient = Encoding.UTF8.GetBytes("client data before FIN");
        byte[] fromServer = Encoding.UTF8.GetBytes("server data after seeing client FIN");
        byte[] dataPacket = Send(client, fromClient, now);
        byte[]? clientFin = client.Close(now);
        Assert.NotNull(clientFin);
        Assert.Equal(ReliableTcpState.FinWait1, client.State);
        Assert.Equal(TcpFlags.Fin | TcpFlags.Ack, Packet(clientFin).Flags);

        server.OnPacket(dataPacket, now);
        server.OnPacket(clientFin, now);
        Assert.Equal(fromClient, ReceiveOne(server));
        Assert.True(server.RemoteClosed);
        Assert.Equal(ReliableTcpState.CloseWait, server.State);
        Assert.Equal(0, server.PendingSendSegments);
        List<byte[]> serverAcks = Drain(server);
        Assert.Equal(2, serverAcks.Count);
        foreach (byte[] ack in serverAcks)
            client.OnPacket(ack, now);
        Assert.Equal(ReliableTcpState.FinWait2, client.State);
        Assert.Equal(0, client.PendingSendBytes);
        Assert.Equal(0, client.PendingSendSegments);

        // Half-close: the peer that received FIN may still send, and we still receive it.
        byte[] serverPacket = Send(server, fromServer, now);
        client.OnPacket(serverPacket, now);
        Assert.Equal(fromServer, ReceiveOne(client));
        List<byte[]> clientAcks = Drain(client);
        Assert.Single(clientAcks);
        Assert.Equal(server.InitialSequenceNumber + 1 + (uint)fromServer.Length, Packet(clientAcks[0]).Ack);
        server.OnPacket(clientAcks[0], now);
        Assert.Equal(0, server.PendingSendBytes);
        Assert.Equal(ReliableTcpState.FinWait2, client.State);

        byte[]? serverFin = server.Close(now);
        Assert.NotNull(serverFin);
        Assert.Equal(ReliableTcpState.LastAck, server.State);
        client.OnPacket(serverFin, now);
        Assert.Equal(ReliableTcpState.Closed, client.State);
        Assert.True(client.LocalClosed && client.RemoteClosed && !client.ClosedByReset);
        List<byte[]> finalAcks = Drain(client);
        Assert.Single(finalAcks);
        server.OnPacket(finalAcks[0], now);
        Assert.Equal(ReliableTcpState.Closed, server.State);
        Assert.True(server.LocalClosed && server.RemoteClosed && !server.ClosedByReset);
        Assert.Equal(0, client.OnTick(now + TimeSpan.FromSeconds(1)));
        Assert.Equal(0, server.OnTick(now + TimeSpan.FromSeconds(1)));
        Assert.Empty(Drain(client));
        Assert.Empty(Drain(server));
    }

    [Fact]
    public void Fin_BeforeMissingData_IsHeldUntilTheGapFills()
    {
        (ReliableTcpEndpoint client, ReliableTcpEndpoint server) = NewPair();
        TimeSpan now = TimeSpan.Zero;
        Handshake(client, server, now);
        byte[] a = TestHelpers.Pattern(10, 8);
        byte[] b = TestHelpers.Pattern(11, 9);
        byte[] pa = Send(client, a, now);
        byte[] pb = Send(client, b, now);
        byte[]? fin = client.Close(now);
        Assert.NotNull(fin);
        Assert.False(client.TrySend(new byte[] { 1 }, now, out _));

        Deliver(server, now, fin);
        Assert.False(server.RemoteClosed);
        Assert.Equal(ReliableTcpState.Established, server.State);
        Assert.Equal(1, server.ReceiveBufferedSegments);
        Assert.Equal(0, server.QueuedDatagrams);
        Deliver(server, now, pb);
        Assert.False(server.RemoteClosed);
        Assert.Equal(2, server.ReceiveBufferedSegments);
        Assert.Equal(0, server.QueuedDatagrams);

        List<byte[]> acks = Deliver(server, now, pa);
        Assert.Equal(a, ReceiveOne(server));
        Assert.Equal(b, ReceiveOne(server));
        Assert.True(server.RemoteClosed);
        Assert.Equal(ReliableTcpState.CloseWait, server.State);
        Assert.Equal(0, server.ReceiveBufferedSegments);
        Assert.Equal(client.InitialSequenceNumber + 1 + (uint)(a.Length + b.Length) + 1, Packet(acks[^1]).Ack);
        foreach (byte[] ack in acks)
            client.OnPacket(ack, now);
        Assert.Equal(ReliableTcpState.FinWait2, client.State);
        Assert.Equal(0, client.PendingSendSegments);
    }

    [Fact]
    public void Fin_LostFinRetransmits_AndGracefullyClosedPeerReacksDuplicateFin()
    {
        ReliableTcpOptions options = RtoOptions();
        (ReliableTcpEndpoint client, ReliableTcpEndpoint server) = NewPair(options: options);
        TimeSpan now = TimeSpan.Zero;
        Handshake(client, server, now);
        byte[]? fin = client.Close(now);
        Assert.NotNull(fin);
        uint finSequence = Packet(fin).Sequence;

        server.OnPacket(fin, now);
        Assert.Equal(ReliableTcpState.CloseWait, server.State);
        List<byte[]> lostAck = Drain(server);
        Assert.Single(lostAck);

        TimeSpan retry = now + options.InitialRto;
        Assert.Equal(1, client.OnTick(retry));
        List<byte[]> retransmitted = Drain(client);
        Assert.Single(retransmitted);
        ParsedPacketInfo retransmittedFin = Packet(retransmitted[0]);
        Assert.Equal(TcpFlags.Fin | TcpFlags.Ack, retransmittedFin.Flags);
        Assert.Equal(finSequence, retransmittedFin.Sequence);
        Assert.Equal(1, client.Statistics.Retransmissions);

        server.OnPacket(retransmitted[0], retry);
        Assert.Equal(1, server.Statistics.DuplicateSegments);
        List<byte[]> duplicateFinAcks = Drain(server);
        Assert.Single(duplicateFinAcks);
        client.OnPacket(duplicateFinAcks[0], retry);
        Assert.Equal(ReliableTcpState.FinWait2, client.State);

        byte[]? serverFin = server.Close(retry);
        Assert.NotNull(serverFin);
        client.OnPacket(serverFin, retry);
        Assert.Equal(ReliableTcpState.Closed, client.State);
        List<byte[]> finalAck = Drain(client);
        Assert.Single(finalAck);
        server.OnPacket(finalAck[0], retry);
        Assert.Equal(ReliableTcpState.Closed, server.State);

        client.OnPacket(serverFin, retry);
        List<byte[]> reAck = Drain(client);
        Assert.Single(reAck);
        ParsedPacketInfo reAckInfo = Packet(reAck[0]);
        Assert.Equal(TcpFlags.Ack, reAckInfo.Flags);
        Assert.Equal(server.InitialSequenceNumber + 1 + 1, reAckInfo.Ack);
        Assert.Equal(ReliableTcpState.Closed, client.State);
        Assert.False(client.ClosedByReset);
    }

    [Fact]
    public void SequenceNumbers_WrapAcrossDataAndFin_WithOutOfOrderRecovery()
    {
        (ReliableTcpEndpoint client, ReliableTcpEndpoint server) = NewPair(clientIsn: 0xFFFFFFF0, serverIsn: 0xFFFFFFF8);
        TimeSpan now = TimeSpan.Zero;
        Handshake(client, server, now);
        byte[][] outgoing =
        {
            TestHelpers.Pattern(8, 21), TestHelpers.Pattern(8, 22), TestHelpers.Pattern(8, 23), TestHelpers.Pattern(8, 24),
        };
        byte[][] packets = new byte[outgoing.Length][];
        for (int i = 0; i < outgoing.Length; i++)
            packets[i] = Send(client, outgoing[i], now);
        Assert.Equal(0x00000001u, Packet(packets[2]).Sequence);

        // 2, 3 then 0 then 1: reorder across the uint32 wrap boundary.
        foreach (byte[] ack in Deliver(server, now, packets[2], packets[3]))
            client.OnPacket(ack, now);
        Assert.Equal(0, server.QueuedDatagrams);
        Assert.Equal(2, server.ReceiveBufferedSegments);
        foreach (byte[] ack in Deliver(server, now, packets[0]))
            client.OnPacket(ack, now);
        Assert.Equal(1, server.QueuedDatagrams);
        Assert.Equal(2, server.ReceiveBufferedSegments);
        foreach (byte[] ack in Deliver(server, now, packets[1]))
            client.OnPacket(ack, now);
        List<byte[]> received = ReceiveAll(server);
        Assert.Equal(4, received.Count);
        for (int i = 0; i < outgoing.Length; i++)
            Assert.Equal(outgoing[i], received[i]);
        Assert.Equal(0, client.PendingSendSegments);
        Assert.Equal(0x00000011u, client.InitialSequenceNumber + 1 + 32);

        byte[][] reverse =
        {
            TestHelpers.Pattern(5, 31), TestHelpers.Pattern(5, 32), TestHelpers.Pattern(5, 33),
        };
        byte[][] reversePackets = new byte[reverse.Length][];
        for (int i = 0; i < reverse.Length; i++)
            reversePackets[i] = Send(server, reverse[i], now);
        List<byte[]> reverseAcks = Deliver(client, now, reversePackets[2], reversePackets[0], reversePackets[1]);
        for (int i = 0; i < reverse.Length; i++)
            Assert.Equal(reverse[i], ReceiveOne(client));
        foreach (byte[] ack in reverseAcks)
            server.OnPacket(ack, now);
        Assert.Equal(0, server.PendingSendSegments);
        Assert.Equal(0x00000008u, server.InitialSequenceNumber + 1 + 15);

        CloseGracefully(client, server, now);
        Assert.Equal(ReliableTcpState.Closed, client.State);
        Assert.Equal(ReliableTcpState.Closed, server.State);
        Assert.Equal(0, client.PendingSendSegments);
        Assert.Equal(0, server.PendingSendSegments);
        Assert.False(client.ClosedByReset);
        Assert.False(server.ClosedByReset);
    }

    [Fact]
    public void Syn_AndSynAck_AreRetransmittedOnRto()
    {
        ReliableTcpOptions options = RtoOptions();
        ReliableTcpEndpoint client = new(TestHelpers.ClientIp, 40000, TestHelpers.ServerIp, 443, 1000, false, options);
        ReliableTcpEndpoint server = new(TestHelpers.ServerIp, 443, TestHelpers.ClientIp, 40000, 5000, true, options);
        TimeSpan now = TimeSpan.Zero;
        byte[] syn = client.Open(now)!;
        Assert.Equal(TcpFlags.Syn, Packet(syn).Flags);
        Assert.Equal(0, client.OnTick(now + options.InitialRto - TimeSpan.FromMilliseconds(1)));
        Assert.Equal(1, client.OnTick(now + options.InitialRto));
        byte[] synRetry = Drain(client).Single();
        Assert.Equal(Packet(syn).Sequence, Packet(synRetry).Sequence);
        Assert.Equal(TcpFlags.Syn, Packet(synRetry).Flags);
        Assert.Equal(1, client.Statistics.Retransmissions);

        server.OnPacket(synRetry, now + options.InitialRto);
        byte[] synAck = Drain(server).Single();
        Assert.Equal(TcpFlags.Syn | TcpFlags.Ack, Packet(synAck).Flags);
        TimeSpan serverNow = now + options.InitialRto;
        Assert.Equal(0, server.OnTick(serverNow + options.InitialRto - TimeSpan.FromMilliseconds(1)));
        Assert.Equal(1, server.OnTick(serverNow + options.InitialRto));
        byte[] synAckRetry = Drain(server).Single();
        Assert.Equal(Packet(synAck).Sequence, Packet(synAckRetry).Sequence);
        Assert.Equal(Packet(synAck).Ack, Packet(synAckRetry).Ack);
        Assert.Equal(1, server.Statistics.Retransmissions);

        client.OnPacket(synAckRetry, serverNow);
        List<byte[]> ack = Drain(client);
        Assert.Single(ack);
        server.OnPacket(ack[0], serverNow);
        Assert.Equal(ReliableTcpState.Established, client.State);
        Assert.Equal(ReliableTcpState.Established, server.State);
        Assert.Equal(0, client.OnTick(serverNow + TimeSpan.FromSeconds(5)));
        Assert.Equal(0, server.OnTick(serverNow + TimeSpan.FromSeconds(5)));
        Assert.Null(client.Open(serverNow));
    }

    [Fact]
    public void LostThirdHandshakeAck_IsRecoveredFromEstablishedClientOnRetransmittedSynAck()
    {
        ReliableTcpOptions options = RtoOptions();
        (ReliableTcpEndpoint client, ReliableTcpEndpoint server) = NewPair(options: options);
        TimeSpan now = TimeSpan.Zero;
        byte[] syn = client.Open(now)!;
        server.OnPacket(syn, now);
        byte[] synAck = Drain(server).Single();
        client.OnPacket(synAck, now);
        byte[] lostFinalAck = Drain(client).Single();
        Assert.Equal(TcpFlags.Ack, Packet(lostFinalAck).Flags);
        Assert.Equal(ReliableTcpState.Established, client.State);
        Assert.Equal(ReliableTcpState.SynRcvd, server.State);

        TimeSpan retry = now + options.InitialRto;
        Assert.Equal(1, server.OnTick(retry));
        byte[] synAckRetry = Drain(server).Single();
        Assert.Equal(TcpFlags.Syn | TcpFlags.Ack, Packet(synAckRetry).Flags);
        client.OnPacket(synAckRetry, retry);
        byte[] recoveredAck = Drain(client).Single();
        Assert.Equal(TcpFlags.Ack, Packet(recoveredAck).Flags);
        Assert.Equal(Packet(lostFinalAck).Ack, Packet(recoveredAck).Ack);
        server.OnPacket(recoveredAck, retry);
        Assert.Equal(ReliableTcpState.Established, server.State);
        Assert.Equal(ReliableTcpState.Established, client.State);

        byte[] payload = TestHelpers.Pattern(31, 5);
        byte[] data = Send(client, payload, retry);
        server.OnPacket(data, retry);
        Assert.Equal(payload, ReceiveOne(server));
        foreach (byte[] ack in Drain(server))
            client.OnPacket(ack, retry);
        Assert.Equal(0, client.PendingSendBytes);
    }
}

