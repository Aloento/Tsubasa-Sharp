using TsubasaSharp.FakeTcp;
using Xunit;

namespace TsubasaSharp.FakeTcp.Tests;

public sealed class DatagramTcpEndpointTests
{
    private const ushort ClientPort = DatagramTcpTestKit.ClientPort;
    private const ushort ServerPort = DatagramTcpTestKit.ServerPort;
    private const uint ClientIsn = DatagramTcpTestKit.ClientIsn;
    private const uint ServerIsn = DatagramTcpTestKit.ServerIsn;

    [Fact]
    public void Handshake_ExchangesUpstreamEquivalentSegments()
    {
        DatagramTcpEndpoint client = new(TestHelpers.ClientIp, ClientPort, TestHelpers.ServerIp, ServerPort, ClientIsn, isServer: false);
        DatagramTcpEndpoint server = new(TestHelpers.ServerIp, ServerPort, TestHelpers.ClientIp, ClientPort, ServerIsn, isServer: true);
        Assert.False(client.IsServer);
        Assert.True(server.IsServer);
        Assert.Equal(DatagramTcpState.Init, client.State);
        Assert.Equal(DatagramTcpState.Init, server.State);
        Assert.Equal(new Ipv4EndPoint(TestHelpers.ClientIp, ClientPort), client.LocalEndPoint);
        Assert.Equal(new Ipv4EndPoint(TestHelpers.ServerIp, ServerPort), client.RemoteEndPoint);
        Assert.Equal(new Ipv4EndPoint(TestHelpers.ServerIp, ServerPort), server.LocalEndPoint);
        Assert.Equal(new Ipv4EndPoint(TestHelpers.ClientIp, ClientPort), server.RemoteEndPoint);
        Assert.Null(server.Open()); // a server never emits Open; the SYN-ACK comes from processing a SYN

        byte[] syn = client.Open()!;
        Assert.Equal(DatagramTcpState.SynSent, client.State);
        Assert.False(client.Established);
        ParsedTcpPacket synParsed = DatagramTcpTestKit.Parse(syn);
        Assert.Equal(TcpFlags.Syn, synParsed.Flags);
        Assert.Equal(ClientIsn, synParsed.SequenceNumber);
        Assert.Equal(0u, synParsed.AcknowledgmentNumber);
        Assert.Equal((ushort)64240, synParsed.Window);
        Assert.Equal((byte)128, synParsed.TimeToLive);
        Assert.Equal(unchecked((ushort)0x2266 + 1), synParsed.Identification); // (isn >> 16) ^ isn, then +1
        Assert.Equal("020405b40103030801010402", TestHelpers.ToHex(synParsed.Options));
        Assert.Empty(synParsed.Payload.ToArray());
        Assert.Equal(ClientPort, synParsed.SourcePort);
        Assert.Equal(ServerPort, synParsed.DestinationPort);
        Assert.Equal(TestHelpers.ClientIp, synParsed.SourceAddress);
        Assert.Equal(TestHelpers.ServerIp, synParsed.DestinationAddress);
        Assert.Equal(20 + 20 + 12, synParsed.TotalLength);
        Assert.Equal(32, synParsed.TcpHeaderLength);

        server.OnPacket(syn, out byte[]? synAck, out byte[]? datagram);
        Assert.Null(datagram);
        Assert.NotNull(synAck);
        Assert.Equal(DatagramTcpState.SynRcvd, server.State);
        Assert.Equal(unchecked(ServerIsn + 1), server.SendSequence);
        Assert.Equal(unchecked(ClientIsn + 1), server.ReceiveSequence);
        ParsedTcpPacket synAckParsed = DatagramTcpTestKit.Parse(synAck!);
        Assert.Equal(TcpFlags.Syn | TcpFlags.Ack, synAckParsed.Flags);
        Assert.Equal(ServerIsn, synAckParsed.SequenceNumber);
        Assert.Equal(unchecked(ClientIsn + 1), synAckParsed.AcknowledgmentNumber);
        Assert.Equal((ushort)64240, synAckParsed.Window);
        Assert.Equal((byte)64, synAckParsed.TimeToLive);
        Assert.Equal((ushort)0, synAckParsed.Identification);
        Assert.Equal("020405b40101040201030307", TestHelpers.ToHex(synAckParsed.Options)); // MSS, SACK permitted, WS=7
        Assert.Empty(synAckParsed.Payload.ToArray());
        Assert.Equal(ServerPort, synAckParsed.SourcePort);
        Assert.Equal(ClientPort, synAckParsed.DestinationPort);
        Assert.Equal(TestHelpers.ServerIp, synAckParsed.SourceAddress);
        Assert.Equal(TestHelpers.ClientIp, synAckParsed.DestinationAddress);
        Assert.Equal(20 + 20 + 12, synAckParsed.TotalLength);

        client.OnPacket(synAck!, out byte[]? ack, out datagram);
        Assert.Null(datagram);
        Assert.NotNull(ack);
        Assert.Equal(DatagramTcpState.Established, client.State);
        Assert.Equal(unchecked(ClientIsn + 1), client.SendSequence);
        Assert.Equal(unchecked(ServerIsn + 1), client.ReceiveSequence);
        ParsedTcpPacket ackParsed = DatagramTcpTestKit.Parse(ack!);
        Assert.Equal(TcpFlags.Ack, ackParsed.Flags);
        Assert.Equal(unchecked(ClientIsn + 1), ackParsed.SequenceNumber);
        Assert.Equal(unchecked(ServerIsn + 1), ackParsed.AcknowledgmentNumber);
        Assert.Equal((ushort)(262656 >> 8), ackParsed.Window);
        Assert.Equal((byte)128, ackParsed.TimeToLive);
        Assert.Equal(unchecked((ushort)0x2268), ackParsed.Identification);
        Assert.Equal(string.Empty, TestHelpers.ToHex(ackParsed.Options));
        Assert.Empty(ackParsed.Payload.ToArray());
        Assert.Equal(20 + 20, ackParsed.TotalLength);

        server.OnPacket(ack!, out byte[]? finalReply, out datagram);
        Assert.Null(finalReply);
        Assert.Null(datagram);
        Assert.Equal(DatagramTcpState.Established, server.State);
        Assert.True(client.Established);
        Assert.True(server.Established);
        Assert.False(client.ClosedByReset);
        Assert.False(server.ClosedByReset);
        Assert.Null(client.Open()); // once established there is no further SYN
        Assert.Null(server.Open());
    }

    [Fact]
    public void Handshake_DuplicateSynResendsSynAck_AndDuplicateSynAckIsIgnored()
    {
        DatagramTcpEndpoint client = new(TestHelpers.ClientIp, ClientPort, TestHelpers.ServerIp, ServerPort, ClientIsn, isServer: false);
        DatagramTcpEndpoint server = new(TestHelpers.ServerIp, ServerPort, TestHelpers.ClientIp, ClientPort, ServerIsn, isServer: true);
        byte[] syn = client.Open()!;
        server.OnPacket(syn, out byte[]? synAck1, out _);
        server.OnPacket(syn, out byte[]? synAck2, out _);
        Assert.NotNull(synAck1);
        Assert.NotNull(synAck2);
        Assert.Equal(synAck1, synAck2); // same SYN-ACK (server SYN identification stays 0)
        Assert.Equal(DatagramTcpState.SynRcvd, server.State);
        Assert.Equal(unchecked(ServerIsn + 1), server.SendSequence);
        Assert.Equal(unchecked(ClientIsn + 1), server.ReceiveSequence);

        client.OnPacket(synAck1!, out byte[]? ack, out _);
        Assert.NotNull(ack);
        client.OnPacket(synAck1!, out byte[]? duplicateReply, out byte[]? duplicateDatagram);
        Assert.Null(duplicateReply);
        Assert.Null(duplicateDatagram);
        Assert.Equal(DatagramTcpState.Established, client.State);
        Assert.Equal(unchecked(ClientIsn + 1), client.SendSequence);

        server.OnPacket(ack!, out _, out _);
        Assert.Equal(DatagramTcpState.Established, server.State);
        server.OnPacket(syn, out byte[]? lateSynReply, out _);
        Assert.Null(lateSynReply); // a SYN after establishment is ignored upstream
        Assert.Equal(DatagramTcpState.Established, server.State);
        Assert.Equal(unchecked(ServerIsn + 1), server.SendSequence);
    }

    [Fact]
    public void Handshake_ServerNegotiatesOptionsFromPeerOffer()
    {
        static byte[] SynAckOptionsFor(string synOptionsHex)
        {
            byte[] options = TestHelpers.Hex(synOptionsHex);
            DatagramTcpEndpoint server = new(TestHelpers.ServerIp, ServerPort, TestHelpers.ClientIp, ClientPort, ServerIsn, isServer: true);
            byte[] syn = TestHelpers.BuildPacket(TcpFlags.Syn, ClientIsn, 0, options: options, window: 64240, srcPort: ClientPort, dstPort: ServerPort, fromClient: true);
            server.OnPacket(syn, out byte[]? synAck, out _);
            Assert.NotNull(synAck);
            Assert.Equal(DatagramTcpState.SynRcvd, server.State);
            return DatagramTcpTestKit.Parse(synAck!).Options.ToArray();
        }

        Assert.Equal("020405b4", TestHelpers.ToHex(SynAckOptionsFor("020405b4"))); // MSS only
        Assert.Equal("020405b401010402", TestHelpers.ToHex(SynAckOptionsFor("020405b401010402"))); // MSS + SACK
        Assert.Equal("020405b401030307", TestHelpers.ToHex(SynAckOptionsFor("020405b401030305"))); // MSS + WS (server advertises its own 7)
        Assert.Equal("020405b401030307", TestHelpers.ToHex(SynAckOptionsFor("020405b401030300"))); // offered WS=0 still negotiates
        Assert.Equal("020405b40101040201030307", TestHelpers.ToHex(SynAckOptionsFor("020405b4010104020103030c"))); // all three offered
    }

    [Fact]
    public void DataSegments_AdvanceSequenceAndMirrorHighestAckWithUpstreamHeaderFields()
    {
        (DatagramTcpEndpoint client, DatagramTcpEndpoint server) = DatagramTcpTestKit.EstablishedPair();
        byte[] p1 = TestHelpers.Pattern(100, 1);
        byte[] p2 = TestHelpers.Pattern(7, 2);

        Assert.True(client.TrySend(p1, out byte[]? first));
        ParsedTcpPacket firstParsed = DatagramTcpTestKit.Parse(first!);
        Assert.Equal(TcpFlags.Psh | TcpFlags.Ack, firstParsed.Flags);
        Assert.Equal(unchecked(ClientIsn + 1), firstParsed.SequenceNumber);
        Assert.Equal(unchecked(ServerIsn + 1), firstParsed.AcknowledgmentNumber);
        Assert.Equal((ushort)1026, firstParsed.Window);
        Assert.Equal((byte)128, firstParsed.TimeToLive);
        Assert.Equal((ushort)0x2269, firstParsed.Identification);
        Assert.Equal(string.Empty, TestHelpers.ToHex(firstParsed.Options));
        Assert.Equal(p1, firstParsed.Payload.ToArray());
        Assert.Equal(unchecked(ClientIsn + 101), client.SendSequence);

        server.OnPacket(first!, out byte[]? reply, out byte[]? datagram);
        Assert.Null(reply); // upstream never answers a data segment
        Assert.Equal(p1, datagram);
        Assert.Equal(unchecked(ClientIsn + 101), server.ReceiveSequence);
        Assert.True(client.TrySend(p2, out byte[]? second));
        ParsedTcpPacket secondParsed = DatagramTcpTestKit.Parse(second!);
        Assert.Equal(unchecked(ClientIsn + 101), secondParsed.SequenceNumber);
        Assert.Equal(unchecked(ServerIsn + 1), secondParsed.AcknowledgmentNumber);
        Assert.Equal((ushort)1026, secondParsed.Window);
        Assert.Equal((ushort)0x226A, secondParsed.Identification);
        Assert.Equal(p2, secondParsed.Payload.ToArray());
        Assert.Equal(unchecked(ClientIsn + 108), client.SendSequence);
        server.OnPacket(second!, out reply, out datagram);
        Assert.Null(reply);
        Assert.Equal(p2, datagram);
        Assert.Equal(unchecked(ClientIsn + 108), server.ReceiveSequence);

        byte[] s1 = TestHelpers.Pattern(50, 3);
        Assert.True(server.TrySend(s1, out byte[]? serverData));
        ParsedTcpPacket serverDataParsed = DatagramTcpTestKit.Parse(serverData!);
        Assert.Equal(TcpFlags.Psh | TcpFlags.Ack, serverDataParsed.Flags);
        Assert.Equal(unchecked(ServerIsn + 1), serverDataParsed.SequenceNumber);
        Assert.Equal(unchecked(ClientIsn + 108), serverDataParsed.AcknowledgmentNumber); // mirrors highest received
        Assert.Equal((ushort)500, serverDataParsed.Window); // (64128 - 107) >> 7
        Assert.Equal((byte)64, serverDataParsed.TimeToLive);
        Assert.Equal((ushort)0x22EF, serverDataParsed.Identification); // server SYN-ACK used 0, stays at initial id then +1
        Assert.Equal(s1, serverDataParsed.Payload.ToArray());
        Assert.Equal(unchecked(ServerIsn + 51), server.SendSequence);
        client.OnPacket(serverData!, out reply, out datagram);
        Assert.Null(reply);
        Assert.Equal(s1, datagram);
        Assert.Equal(unchecked(ServerIsn + 51), client.ReceiveSequence);

        byte[] p3 = { 0x5A };
        Assert.True(client.TrySend(p3, out byte[]? third));
        ParsedTcpPacket thirdParsed = DatagramTcpTestKit.Parse(third!);
        Assert.Equal(unchecked(ClientIsn + 108), thirdParsed.SequenceNumber);
        Assert.Equal(unchecked(ServerIsn + 51), thirdParsed.AcknowledgmentNumber);
        Assert.Equal((ushort)((262656 - 50) >> 8), thirdParsed.Window);
        Assert.Equal((ushort)0x226B, thirdParsed.Identification);
        Assert.Equal(unchecked(ClientIsn + 109), client.SendSequence);
    }

    [Fact]
    public void DataSegments_OutOfOrderAndDuplicateDeliveredAsArrived_NoReorderingOrDeduplication()
    {
        (DatagramTcpEndpoint client, DatagramTcpEndpoint server) = DatagramTcpTestKit.EstablishedPair();
        byte[] a = TestHelpers.Pattern(10, 1);
        byte[] b = TestHelpers.Pattern(10, 2);
        byte[] c = TestHelpers.Pattern(10, 3);
        Assert.True(server.TrySend(a, out byte[]? aPacket));
        Assert.True(server.TrySend(b, out byte[]? bPacket));
        Assert.True(server.TrySend(c, out byte[]? cPacket));

        List<byte[]> datagrams = new();

        // Deliver c (newest) and a (older), skipping b. Both arrive as-is; no gap buffering.
        client.OnPacket(cPacket!, out byte[]? reply, out byte[]? datagram);
        Assert.Null(reply);
        Assert.Equal(c, datagram);
        datagrams.Add(datagram!);
        client.OnPacket(aPacket!, out reply, out datagram);
        Assert.Null(reply);
        Assert.Equal(a, datagram);
        datagrams.Add(datagram!);
        Assert.Equal(unchecked(ServerIsn + 31), client.ReceiveSequence); // highest byte end seen

        // The advertised ACK mirrors the highest seen, even though b was never received.
        Assert.True(client.TrySend(new byte[] { 9 }, out byte[]? probe));
        Assert.Equal(unchecked(ServerIsn + 31), DatagramTcpTestKit.Parse(probe!).AcknowledgmentNumber);

        // Duplicate c: delivered again and ACK does not regress. Then b (late): delivered, no reordering.
        client.OnPacket(cPacket!, out reply, out datagram);
        Assert.Null(reply);
        Assert.Equal(c, datagram);
        datagrams.Add(datagram!);
        client.OnPacket(bPacket!, out reply, out datagram);
        Assert.Null(reply);
        Assert.Equal(b, datagram);
        datagrams.Add(datagram!);
        Assert.Equal(unchecked(ServerIsn + 31), client.ReceiveSequence);

        Assert.Equal(new[] { TestHelpers.ToHex(c), TestHelpers.ToHex(a), TestHelpers.ToHex(c), TestHelpers.ToHex(b) },
            new[] { TestHelpers.ToHex(datagrams[0]), TestHelpers.ToHex(datagrams[1]), TestHelpers.ToHex(datagrams[2]), TestHelpers.ToHex(datagrams[3]) });
    }

    [Fact]
    public void TrySend_ValidatesStateSizeAndDestination()
    {
        DatagramTcpEndpoint client = new(TestHelpers.ClientIp, ClientPort, TestHelpers.ServerIp, ServerPort, ClientIsn, isServer: false);
        Assert.False(client.TrySend(new byte[] { 1 }, out byte[]? beforeEstablished));
        Assert.Null(beforeEstablished);
        Assert.False(client.TrySend(new byte[] { 1 }, new byte[200], out int beforeWritten));
        Assert.Equal(0, beforeWritten);
        Assert.Equal(ClientIsn, client.SendSequence);

        (client, _) = DatagramTcpTestKit.EstablishedPair();
        Assert.Throws<ArgumentException>(() => client.TrySend(ReadOnlySpan<byte>.Empty, out _));
        byte[] tooLarge = new byte[Ipv4Tcp.MaxPayload + 1];
        Assert.Throws<ArgumentOutOfRangeException>(() => client.TrySend(tooLarge, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => client.TrySend(tooLarge, new byte[tooLarge.Length + Ipv4Tcp.HeaderOverhead + 10], out _));
        Assert.Throws<ArgumentException>(() => client.TrySend(new byte[10], new byte[Ipv4Tcp.HeaderOverhead + 9], out _));
        Assert.Equal(unchecked(ClientIsn + 1), client.SendSequence);

        byte[] max = TestHelpers.Pattern(Ipv4Tcp.MaxPayload, 7);
        byte[] destination = new byte[Ipv4Tcp.HeaderOverhead + max.Length];
        Assert.True(client.TrySend(max, destination, out int written));
        Assert.Equal(65535, written);
        Assert.Equal(Ipv4Tcp.HeaderOverhead + Ipv4Tcp.MaxPayload, written);
        ParsedTcpPacket parsed = DatagramTcpTestKit.Parse(destination);
        Assert.Equal(TcpFlags.Psh | TcpFlags.Ack, parsed.Flags);
        Assert.Equal(unchecked(ClientIsn + 1), parsed.SequenceNumber);
        Assert.Equal(max, parsed.Payload.ToArray());
        Assert.Equal(unchecked(ClientIsn + 1 + (uint)Ipv4Tcp.MaxPayload), client.SendSequence);
        Assert.Throws<ArgumentException>(() => client.TrySend(new byte[] { 1 }, new byte[Ipv4Tcp.HeaderOverhead], out _));
    }

    [Fact]
    public void ResetAndClose_UseCurrentSequencesAndBestEffortSemantics()
    {
        (DatagramTcpEndpoint client, DatagramTcpEndpoint server) = DatagramTcpTestKit.EstablishedPair();
        Assert.True(client.TrySend(new byte[] { 1, 2, 3, 4 }, out _));
        byte[] reset = client.Reset();
        ParsedTcpPacket parsed = DatagramTcpTestKit.Parse(reset);
        Assert.Equal(TcpFlags.Rst | TcpFlags.Ack, parsed.Flags);
        Assert.Equal(unchecked(ClientIsn + 5), parsed.SequenceNumber);
        Assert.Equal(unchecked(ServerIsn + 1), parsed.AcknowledgmentNumber);
        Assert.Equal((byte)128, parsed.TimeToLive);
        Assert.Equal((ushort)1026, parsed.Window);
        Assert.Equal(DatagramTcpState.Established, client.State); // Reset() does not change state

        byte[]? closedReset = client.Close();
        Assert.NotNull(closedReset);
        Assert.Equal(TcpFlags.Rst | TcpFlags.Ack, DatagramTcpTestKit.Parse(closedReset!).Flags);
        Assert.Equal(unchecked(ClientIsn + 5), DatagramTcpTestKit.Parse(closedReset!).SequenceNumber);
        Assert.Equal(DatagramTcpState.Closed, client.State);
        Assert.False(client.ClosedByReset);
        Assert.False(client.ClosedByFin);
        Assert.Null(client.Close()); // idempotent
        Assert.Null(client.Open()); // closed never opens again
        Assert.False(client.TrySend(new byte[] { 1 }, out byte[]? afterClose));
        Assert.Null(afterClose);

        // A closed endpoint ignores everything, even an in-sequence RST.
        server.OnPacket(closedReset!, out _, out _);
        client.OnPacket(reset, out byte[]? reply, out byte[]? datagram);
        Assert.Null(reply);
        Assert.Null(datagram);
        Assert.Equal(DatagramTcpState.Closed, client.State);
        Assert.False(client.ClosedByReset);
    }

    [Fact]
    public void Rst_UpstreamRules_PerState()
    {
        // SynSent: only RST+ACK acknowledging ISN+1 closes; other RSTs are ignored.
        DatagramTcpEndpoint client = new(TestHelpers.ClientIp, ClientPort, TestHelpers.ServerIp, ServerPort, ClientIsn, isServer: false);
        client.Open();
        byte[] wrongAckRst = TestHelpers.BuildPacket(TcpFlags.Rst | TcpFlags.Ack, ServerIsn, ClientIsn + 2, srcPort: ServerPort, dstPort: ClientPort, fromClient: false);
        client.OnPacket(wrongAckRst, out byte[]? reply, out _);
        Assert.Null(reply);
        Assert.Equal(DatagramTcpState.SynSent, client.State);
        byte[] bareRst = TestHelpers.BuildPacket(TcpFlags.Rst, ServerIsn, 0, srcPort: ServerPort, dstPort: ClientPort, fromClient: false);
        client.OnPacket(bareRst, out _, out _);
        Assert.Equal(DatagramTcpState.SynSent, client.State);
        byte[] validRst = TestHelpers.BuildPacket(TcpFlags.Rst | TcpFlags.Ack, ServerIsn, ClientIsn + 1, srcPort: ServerPort, dstPort: ClientPort, fromClient: false);
        client.OnPacket(validRst, out reply, out _);
        Assert.Null(reply);
        Assert.Equal(DatagramTcpState.Closed, client.State);
        Assert.True(client.ClosedByReset);
        Assert.True(client.ClosedByFin == false);

        // SynRcvd: only RST whose sequence equals rcvSeq closes.
        DatagramTcpEndpoint server = new(TestHelpers.ServerIp, ServerPort, TestHelpers.ClientIp, ClientPort, ServerIsn, isServer: true);
        byte[] syn = TestHelpers.BuildPacket(TcpFlags.Syn, ClientIsn, 0, srcPort: ClientPort, dstPort: ServerPort, fromClient: true);
        server.OnPacket(syn, out _, out _);
        server.OnPacket(TestHelpers.BuildPacket(TcpFlags.Rst, ClientIsn, 0, srcPort: ClientPort, dstPort: ServerPort, fromClient: true), out _, out _);
        Assert.Equal(DatagramTcpState.SynRcvd, server.State);
        server.OnPacket(TestHelpers.BuildPacket(TcpFlags.Rst | TcpFlags.Ack, ClientIsn + 1, 0, srcPort: ClientPort, dstPort: ServerPort, fromClient: true), out _, out _);
        Assert.Equal(DatagramTcpState.Closed, server.State);
        Assert.True(server.ClosedByReset);

        // Established: exact RST closes; in-window offset gets a challenge ACK; out-of-window offset is ignored.
        (DatagramTcpEndpoint ec, DatagramTcpEndpoint es) = DatagramTcpTestKit.EstablishedPair();
        byte[] inWindowRst = TestHelpers.BuildPacket(TcpFlags.Rst | TcpFlags.Ack, unchecked(es.ReceiveSequence + 100), ServerIsn + 1,
            window: 1000, srcPort: ClientPort, dstPort: ServerPort, fromClient: true);
        es.OnPacket(inWindowRst, out byte[]? challenge, out _);
        Assert.NotNull(challenge);
        ParsedTcpPacket challengeParsed = DatagramTcpTestKit.Parse(challenge!);
        Assert.Equal(TcpFlags.Ack, challengeParsed.Flags);
        Assert.Equal(es.SendSequence, challengeParsed.SequenceNumber);
        Assert.Equal(es.ReceiveSequence, challengeParsed.AcknowledgmentNumber);
        Assert.Equal(DatagramTcpState.Established, es.State);

        byte[] beyondWindowRst = TestHelpers.BuildPacket(TcpFlags.Rst | TcpFlags.Ack, unchecked(es.ReceiveSequence + (uint)64240), ServerIsn + 1,
            srcPort: ClientPort, dstPort: ServerPort, fromClient: true);
        es.OnPacket(beyondWindowRst, out byte[]? ignoredReply, out _);
        Assert.Null(ignoredReply);
        Assert.Equal(DatagramTcpState.Established, es.State);
        Assert.False(es.ClosedByReset);

        byte[] exactRst = TestHelpers.BuildPacket(TcpFlags.Rst | TcpFlags.Ack, es.ReceiveSequence, ServerIsn + 1,
            srcPort: ClientPort, dstPort: ServerPort, fromClient: true);
        es.OnPacket(exactRst, out byte[]? closeReply, out _);
        Assert.Null(closeReply);
        Assert.Equal(DatagramTcpState.Closed, es.State);
        Assert.True(es.ClosedByReset);
    }

    [Fact]
    public void Fin_ClosesAfterDeliveringPayload_AndNoReplyIsSent()
    {
        (DatagramTcpEndpoint client, DatagramTcpEndpoint server) = DatagramTcpTestKit.EstablishedPair();
        byte[] payload = TestHelpers.Pattern(12, 4);
        byte[] fin = TestHelpers.BuildPacket(TcpFlags.Fin | TcpFlags.Ack, unchecked(ClientIsn + 1), ServerIsn + 1, payload: payload,
            window: 1026, srcPort: ClientPort, dstPort: ServerPort, fromClient: true);
        server.OnPacket(fin, out byte[]? reply, out byte[]? datagram);
        Assert.Null(reply);
        Assert.Equal(payload, datagram);
        Assert.Equal(unchecked(ClientIsn + 1 + 12), server.ReceiveSequence);
        Assert.Equal(DatagramTcpState.Closed, server.State);
        Assert.True(server.ClosedByFin);
        Assert.False(server.ClosedByReset);
        Assert.False(server.TrySend(new byte[] { 1 }, out byte[]? afterFin));
        server.OnPacket(fin, out reply, out datagram);
        Assert.Null(reply);
        Assert.Null(datagram);

        // A pure FIN (no payload) closes without a datagram.
        (DatagramTcpEndpoint c2, DatagramTcpEndpoint s2) = DatagramTcpTestKit.EstablishedPair();
        byte[] pureFin = TestHelpers.BuildPacket(TcpFlags.Fin, unchecked(ClientIsn + 1), ServerIsn + 1, srcPort: ClientPort, dstPort: ServerPort, fromClient: true);
        s2.OnPacket(pureFin, out reply, out datagram);
        Assert.Null(reply);
        Assert.Null(datagram);
        Assert.Equal(DatagramTcpState.Closed, s2.State);
        Assert.True(s2.ClosedByFin);
    }

    [Fact]
    public void SequenceNumbers_WrapAroundWithoutLosingPlausibility()
    {
        const uint wrappedClientIsn = 0xFFFFFFFA;
        const uint serverIsn = 0x00001000;
        DatagramTcpEndpoint client = new(TestHelpers.ClientIp, ClientPort, TestHelpers.ServerIp, ServerPort, wrappedClientIsn, isServer: false);
        DatagramTcpEndpoint server = new(TestHelpers.ServerIp, ServerPort, TestHelpers.ClientIp, ClientPort, serverIsn, isServer: true);
        byte[] syn = client.Open()!;
        Assert.Equal(wrappedClientIsn, DatagramTcpTestKit.Parse(syn).SequenceNumber);
        server.OnPacket(syn, out byte[]? synAck, out _);
        Assert.Equal(unchecked(wrappedClientIsn + 1), DatagramTcpTestKit.Parse(synAck!).AcknowledgmentNumber);
        client.OnPacket(synAck!, out byte[]? ack, out _);
        server.OnPacket(ack!, out _, out _);
        Assert.Equal(unchecked(wrappedClientIsn + 1), client.SendSequence);
        Assert.Equal(unchecked(wrappedClientIsn + 1), server.ReceiveSequence);
        Assert.Equal(unchecked(serverIsn + 1), client.ReceiveSequence);

        byte[] payload = TestHelpers.Pattern(12, 9);
        Assert.True(client.TrySend(payload, out byte[]? packet));
        Assert.Equal(unchecked(wrappedClientIsn + 1), DatagramTcpTestKit.Parse(packet!).SequenceNumber);
        Assert.Equal(unchecked(wrappedClientIsn + 1 + 12), client.SendSequence);
        Assert.Equal(0x00000007u, client.SendSequence); // 0xfffffffb + 12 wraps through zero
        server.OnPacket(packet!, out byte[]? reply, out byte[]? datagram);
        Assert.Null(reply);
        Assert.Equal(payload, datagram);
        Assert.Equal(0x00000007u, server.ReceiveSequence);

        // A late segment below the wrapped high-water mark does not regress the ACK.
        byte[] oldSegment = TestHelpers.BuildPacket(TcpFlags.Psh | TcpFlags.Ack, unchecked(wrappedClientIsn + 1), serverIsn + 1,
            payload: TestHelpers.Pattern(12, 9), window: 1026, id: 99, ttl: 128, srcPort: ClientPort, dstPort: ServerPort, fromClient: true);
        server.OnPacket(oldSegment, out reply, out datagram);
        Assert.Null(reply);
        Assert.Equal(payload, datagram);
        Assert.Equal(0x00000007u, server.ReceiveSequence);
    }

    [Fact]
    public void WrongFlowAndMalformedPackets_AreIgnored()
    {
        (DatagramTcpEndpoint client, DatagramTcpEndpoint server) = DatagramTcpTestKit.EstablishedPair();
        byte[] payload = { 1, 2, 3 };
        byte[] serverData = TestHelpers.BuildPacket(TcpFlags.Psh | TcpFlags.Ack, unchecked(ServerIsn + 1), unchecked(ClientIsn + 1),
            payload: payload, window: 1026, srcPort: ServerPort, dstPort: ClientPort, fromClient: false);
        DatagramTcpTestKit.Parse(serverData); // valid header

        // Wrong source port, source address, destination address and destination port.
        client.OnPacket(TestHelpers.BuildPacket(TcpFlags.Psh | TcpFlags.Ack, unchecked(ServerIsn + 1), unchecked(ClientIsn + 1),
            payload: payload, window: 1026, srcPort: (ushort)(ServerPort + 1), dstPort: ClientPort, fromClient: false), out byte[]? reply, out byte[]? datagram);
        Assert.Null(reply);
        Assert.Null(datagram);
        client.OnPacket(TestHelpers.BuildPacket(TcpFlags.Psh | TcpFlags.Ack, unchecked(ServerIsn + 1), unchecked(ClientIsn + 1),
            payload: payload, window: 1026, srcPort: ServerPort, dstPort: ClientPort, fromClient: false, source: Ipv4Address.Parse("10.0.0.99")), out reply, out datagram);
        Assert.Null(datagram);
        client.OnPacket(TestHelpers.BuildPacket(TcpFlags.Psh | TcpFlags.Ack, unchecked(ServerIsn + 1), unchecked(ClientIsn + 1),
            payload: payload, window: 1026, srcPort: ServerPort, dstPort: ClientPort, fromClient: false, destination: Ipv4Address.Parse("10.0.0.98")), out reply, out datagram);
        Assert.Null(datagram);
        client.OnPacket(TestHelpers.BuildPacket(TcpFlags.Psh | TcpFlags.Ack, unchecked(ServerIsn + 1), unchecked(ClientIsn + 1),
            payload: payload, window: 1026, srcPort: ServerPort, dstPort: (ushort)(ClientPort + 1), fromClient: false), out reply, out datagram);
        Assert.Null(datagram);
        Assert.Equal(unchecked(ServerIsn + 1), client.ReceiveSequence);

        // Corrupted TCP checksum and truncated packets are ignored.
        byte[] corrupted = serverData.ToArray();
        corrupted[corrupted.Length - payload.Length - 6] ^= 0xFF; // TCP checksum low byte
        client.OnPacket(corrupted, out reply, out datagram);
        Assert.Null(reply);
        Assert.Null(datagram);
        client.OnPacket(serverData.AsSpan(0, 30), out reply, out datagram);
        Assert.Null(reply);
        Assert.Null(datagram);
        Assert.Equal(unchecked(ServerIsn + 1), client.ReceiveSequence);

        client.OnPacket(serverData, out reply, out datagram);
        Assert.Null(reply);
        Assert.Equal(payload, datagram);
        Assert.Equal(unchecked(ServerIsn + 1 + payload.Length), client.ReceiveSequence);
    }

    [Fact]
    public void ReceiveSequence_MirrorsHighestSeenButDeliversLowerSegments()
    {
        (DatagramTcpEndpoint client, DatagramTcpEndpoint server) = DatagramTcpTestKit.EstablishedPair();
        byte[] high = TestHelpers.Pattern(20, 1);
        byte[] low = TestHelpers.Pattern(10, 2);
        byte[] highSegment = TestHelpers.BuildPacket(TcpFlags.Psh | TcpFlags.Ack, unchecked(ServerIsn + 50), ClientIsn + 1,
            payload: high, window: 1026, srcPort: ServerPort, dstPort: ClientPort, fromClient: false);
        byte[] lowSegment = TestHelpers.BuildPacket(TcpFlags.Psh | TcpFlags.Ack, unchecked(ServerIsn + 10), ClientIsn + 1,
            payload: low, window: 1026, srcPort: ServerPort, dstPort: ClientPort, fromClient: false);
        client.OnPacket(highSegment, out _, out byte[]? datagram);
        Assert.Equal(high, datagram);
        Assert.Equal(unchecked(ServerIsn + 70), client.ReceiveSequence);
        client.OnPacket(lowSegment, out _, out datagram);
        Assert.Equal(low, datagram);
        Assert.Equal(unchecked(ServerIsn + 70), client.ReceiveSequence);
    }
}
