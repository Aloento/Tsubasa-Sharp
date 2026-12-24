using System.Collections.Concurrent;
using System.Text;
using TsubasaSharp.FakeTcp;
using Xunit;

namespace TsubasaSharp.FakeTcp.Tests;

public sealed class EndpointTests
{
    private static ParsedTcpPacketFields Fields(byte[] raw)
    {
        Assert.True(Ipv4Tcp.TryParse(raw, out ParsedTcpPacket parsed, out FakeTcpParseError error), error.ToString());
        return new ParsedTcpPacketFields(
            parsed.SourceAddress, parsed.DestinationAddress, parsed.SourcePort, parsed.DestinationPort,
            parsed.SequenceNumber, parsed.AcknowledgmentNumber, parsed.Flags, parsed.Window,
            parsed.Identification, parsed.TimeToLive, parsed.Options.ToArray(), parsed.Payload.ToArray(), parsed.TotalLength);
    }

    private sealed record ParsedTcpPacketFields(
        Ipv4Address SourceAddress, Ipv4Address DestinationAddress, ushort SourcePort, ushort DestinationPort,
        uint Sequence, uint Ack, TcpFlags Flags, ushort Window, ushort Identification, byte Ttl,
        byte[] Options, byte[] Payload, int TotalLength);

    [Fact]
    public void InitialState_AndOpenGuards()
    {
        (Endpoint client, Endpoint server) = TestHelpers.NewPair();
        Assert.Equal(FakeTcpState.Init, client.State);
        Assert.Equal(FakeTcpState.Init, server.State);
        Assert.False(client.Established);
        Assert.False(server.Established);
        Assert.Null(server.Open());
        Assert.Null(client.Seal("x"u8));
        Assert.Null(server.Seal("x"u8));
        Assert.Equal(FakeTcpState.Init, client.State);
        Assert.Equal((ushort)40000, client.LocalEndPoint.Port);
        Assert.Equal((ushort)443, client.RemoteEndPoint.Port);
        Assert.Equal(TestHelpers.ServerIp, client.RemoteEndPoint.Address);
    }

    [Fact]
    public void Handshake_FlagsFieldsOptionsWindowIdAndTimestampsAbsent()
    {
        (Endpoint client, Endpoint server) = TestHelpers.NewPair(1000, 5000);
        byte[] syn = client.Open()!;
        ParsedTcpPacketFields s = Fields(syn);
        Assert.Equal(TcpFlags.Syn, s.Flags);
        Assert.Equal(1000u, s.Sequence);
        Assert.Equal(0u, s.Ack);
        Assert.Equal((ushort)64240, s.Window);
        Assert.Equal((byte)128, s.Ttl);
        Assert.Equal((ushort)1001, s.Identification);
        Assert.Equal(TestHelpers.ClientIp, s.SourceAddress);
        Assert.Equal(TestHelpers.ServerIp, s.DestinationAddress);
        Assert.Equal((ushort)40000, s.SourcePort);
        Assert.Equal((ushort)443, s.DestinationPort);
        Assert.Equal(new byte[] { 2, 4, 5, 0xB4, 1, 3, 3, 8, 1, 1, 4, 2 }, s.Options);
        Assert.Equal(52, s.TotalLength);
        Assert.NotEqual((byte)0, (byte)(syn[6] & 0x40));
        Assert.Equal(FakeTcpState.SynSent, client.State);

        EndpointResult synAckResult = server.OnPacket(syn);
        Assert.Null(synAckResult.Payload);
        byte[] synAck = synAckResult.Reply!;
        ParsedTcpPacketFields a = Fields(synAck);
        Assert.Equal(TcpFlags.Syn | TcpFlags.Ack, a.Flags);
        Assert.Equal(5000u, a.Sequence);
        Assert.Equal(1001u, a.Ack);
        Assert.Equal((ushort)64240, a.Window);
        Assert.Equal((byte)64, a.Ttl);
        Assert.Equal((ushort)0, a.Identification);
        Assert.Equal(new byte[] { 2, 4, 5, 0xB4, 1, 1, 4, 2, 1, 3, 3, 7 }, a.Options);
        Assert.Equal(52, a.TotalLength);
        Assert.Equal(FakeTcpState.SynRcvd, server.State);

        EndpointResult ackResult = client.OnPacket(synAck);
        Assert.Null(ackResult.Payload);
        byte[] ackPacket = ackResult.Reply!;
        ParsedTcpPacketFields c = Fields(ackPacket);
        Assert.Equal(TcpFlags.Ack, c.Flags);
        Assert.Equal(1001u, c.Sequence);
        Assert.Equal(5001u, c.Ack);
        Assert.Equal((ushort)(262656 >> 8), c.Window);
        Assert.Equal((byte)128, c.Ttl);
        Assert.Equal((ushort)1002, c.Identification);
        Assert.Empty(c.Options);
        Assert.Equal(40, c.TotalLength);
        Assert.True(client.Established);
        Assert.False(server.Established);

        EndpointResult final = server.OnPacket(ackPacket);
        Assert.Null(final.Reply);
        Assert.Null(final.Payload);
        Assert.True(server.Established);
        Assert.Null(client.Open());

        byte[] one = server.Seal("one"u8)!;
        ParsedTcpPacketFields d1 = Fields(one);
        Assert.Equal(TcpFlags.Psh | TcpFlags.Ack, d1.Flags);
        Assert.Equal(5001u, d1.Sequence);
        Assert.Equal(1001u, d1.Ack);
        Assert.Equal((ushort)(64128 >> 7), d1.Window);
        Assert.Equal((byte)64, d1.Ttl);
        Assert.Equal((ushort)5001, d1.Identification);
        Assert.Empty(d1.Options);
        Assert.Equal("one"u8.ToArray(), d1.Payload);
        Assert.Equal(43, d1.TotalLength);

        byte[] two = server.Seal("two"u8)!;
        ParsedTcpPacketFields d2 = Fields(two);
        Assert.Equal(5004u, d2.Sequence);
        Assert.Equal((ushort)5002, d2.Identification);
    }

    [Theory]
    [MemberData(nameof(SynOptionCases))]
    public void ServerSynAck_EchoesOnlyRequestedOptions(byte[] clientOptions, byte[] expectedServerOptions)
    {
        (_, Endpoint server) = TestHelpers.NewPair();
        byte[] syn = TestHelpers.BuildPacket(TcpFlags.Syn, 1000, 0, options: clientOptions, window: 64240, ttl: 128, fromClient: true);
        EndpointResult result = server.OnPacket(syn);
        byte[] reply = result.Reply!;
        ParsedTcpPacketFields fields = Fields(reply);
        Assert.Equal(TcpFlags.Syn | TcpFlags.Ack, fields.Flags);
        Assert.Equal(expectedServerOptions, fields.Options);
        Assert.Equal((ushort)64240, fields.Window);
        Assert.Equal((byte)64, fields.Ttl);
        Assert.Equal((ushort)0, fields.Identification);
    }

    public static IEnumerable<object[]> SynOptionCases()
    {
        yield return new object[] { new byte[] { 2, 4, 5, 0xB4 }, new byte[] { 2, 4, 5, 0xB4 } };
        yield return new object[] { new byte[] { 2, 4, 5, 0xB4, 1, 1, 4, 2 }, new byte[] { 2, 4, 5, 0xB4, 1, 1, 4, 2 } };
        yield return new object[] { new byte[] { 2, 4, 5, 0xB4, 1, 3, 3, 5 }, new byte[] { 2, 4, 5, 0xB4, 1, 3, 3, 7 } };
        yield return new object[]
        {
            new byte[] { 2, 4, 5, 0xB4, 4, 2, 8, 10, 1, 2, 3, 4, 5, 6, 7, 8, 1, 3, 3, 9 },
            new byte[] { 2, 4, 5, 0xB4, 1, 1, 4, 2, 1, 3, 3, 7 },
        };
        // An end-of-options-list byte stops parsing: later SACK/WS bytes are not offers.
        yield return new object[] { new byte[] { 2, 4, 5, 0xB4, 0, 1, 1, 4, 2, 1, 3, 3, 8, 0, 0, 0 }, new byte[] { 2, 4, 5, 0xB4 } };
        // A malformed option length stops parsing without echoing anything after it.
        yield return new object[] { new byte[] { 2, 4, 5, 0xB4, 4, 0, 0, 0 }, new byte[] { 2, 4, 5, 0xB4 } };
        // A valid timestamp option consumes the rest of the list, so a later WS is never parsed and no timestamp is echoed.
        yield return new object[] { new byte[] { 4, 2, 8, 10, 1, 2, 3, 3, 8, 1, 1, 1 }, new byte[] { 2, 4, 5, 0xB4, 1, 1, 4, 2 } };
    }

    [Fact]
    public void SynRetransmission_ClientIdAdvances_ServerReplyIdentical()
    {
        (Endpoint client, Endpoint server) = TestHelpers.NewPair();
        byte[] syn1 = client.Open()!;
        byte[] syn2 = client.Open()!;
        Assert.NotSame(syn1, syn2);
        ParsedTcpPacketFields a = Fields(syn1);
        ParsedTcpPacketFields b = Fields(syn2);
        Assert.Equal(a.Sequence, b.Sequence);
        Assert.Equal(a.Ack, b.Ack);
        Assert.Equal(a.Options, b.Options);
        Assert.Equal((ushort)(a.Identification + 1), b.Identification);
        Assert.Equal(FakeTcpState.SynSent, client.State);

        byte[] synAck1 = server.OnPacket(syn1).Reply!;
        byte[] synAck2 = server.OnPacket(syn2).Reply!;
        Assert.Equal(synAck1, synAck2);
        Assert.Equal(FakeTcpState.SynRcvd, server.State);

        byte[] ack = client.OnPacket(synAck1).Reply!;
        Assert.NotNull(ack);
        Assert.True(client.Established);
        Assert.Null(client.Open());
        EndpointResult duplicateSynAck = client.OnPacket(synAck1);
        Assert.Null(duplicateSynAck.Reply);
        Assert.Null(duplicateSynAck.Payload);
        Assert.True(client.Established);
    }

    [Fact]
    public void DataSegments_SeqAndAckAdvanceLikeAByteStream()
    {
        (Endpoint client, Endpoint server) = TestHelpers.NewPair();
        TestHelpers.Handshake(client, server);
        byte[] p1 = TestHelpers.Seal(client, "ABCDE");
        byte[] p2 = TestHelpers.Seal(client, "XYZ");
        ParsedTcpPacketFields f1 = Fields(p1);
        ParsedTcpPacketFields f2 = Fields(p2);
        Assert.Equal(1001u, f1.Sequence);
        Assert.Equal(5001u, f1.Ack);
        Assert.Equal(1006u, f2.Sequence);
        Assert.Equal(5001u, f2.Ack);
        EndpointResult r1 = server.OnPacket(p1);
        Assert.Equal("ABCDE"u8.ToArray(), r1.Payload);
        Assert.Null(r1.Reply);
        EndpointResult r2 = server.OnPacket(p2);
        Assert.Equal("XYZ"u8.ToArray(), r2.Payload);

        byte[] reply = server.Seal("world"u8)!;
        ParsedTcpPacketFields rf = Fields(reply);
        Assert.Equal(5001u, rf.Sequence);
        Assert.Equal(1009u, rf.Ack); // 1001 + 5 + 3
        Assert.Equal("world"u8.ToArray(), client.OnPacket(reply).Payload);
        byte[] next = client.Seal("x"u8)!;
        ParsedTcpPacketFields nf = Fields(next);
        Assert.Equal(1009u, nf.Sequence);
        Assert.Equal(5006u, nf.Ack);
    }

    [Fact]
    public void DataSegments_AckValueIsHighestBytesSeenPlusOne()
    {
        (Endpoint client, Endpoint server) = TestHelpers.NewPair();
        TestHelpers.Handshake(client, server);
        byte[] p1 = TestHelpers.Seal(client, "ABCDE");
        byte[] p2 = TestHelpers.Seal(client, "XYZ");
        Assert.Equal(1001u, Fields(p1).Sequence);
        Assert.Equal(1006u, Fields(p2).Sequence);
        Assert.Equal(5001u, Fields(p1).Ack);
        server.OnPacket(p1);
        server.OnPacket(p2);
        byte[] reply = server.Seal("world"u8)!;
        ParsedTcpPacketFields rf = Fields(reply);
        Assert.Equal(5001u, rf.Sequence);
        Assert.Equal(1009u, rf.Ack); // 8 bytes received: 1001 + 8

        EndpointResult got = client.OnPacket(reply);
        Assert.Equal("world"u8.ToArray(), got.Payload);
        byte[] next = client.Seal("x"u8)!;
        ParsedTcpPacketFields nf = Fields(next);
        Assert.Equal(1009u, nf.Sequence);
        Assert.Equal(5006u, nf.Ack); // 5001 + 5
    }

    [Fact]
    public void OutOfOrder_Duplicate_DeliveredButAckNeverRegresses()
    {
        (Endpoint client, Endpoint server) = TestHelpers.NewPair();
        TestHelpers.Handshake(client, server);
        byte[] first = server.Seal(new byte[500])!;
        byte[] second = server.Seal(new byte[500])!;
        EndpointResult a = client.OnPacket(second);
        Assert.NotNull(a.Payload);
        Assert.Equal(500, a.Payload!.Length);
        Assert.Equal(5001u + 1000u, Fields(client.Seal("x"u8)!).Ack);

        EndpointResult b = client.OnPacket(first);
        Assert.NotNull(b.Payload);
        Assert.Equal(5001u + 1000u, Fields(client.Seal("x"u8)!).Ack);

        EndpointResult duplicate = client.OnPacket(first);
        Assert.NotNull(duplicate.Payload);
        Assert.Equal(5001u + 1000u, Fields(client.Seal("x"u8)!).Ack);
        Assert.True(client.Established);
    }

    [Fact]
    public void Seal_BeforeEstablishedEmptyPayloadMaxPayloadAndOversize()
    {
        (Endpoint client, Endpoint server) = TestHelpers.NewPair();
        Assert.Null(client.Seal("early"u8));
        byte[]? syn = client.Open();
        Assert.NotNull(syn);
        byte[]? synAck = server.OnPacket(syn).Reply;
        Assert.Null(client.Seal("still-early"u8));
        client.OnPacket(synAck!);
        server.OnPacket(TestHelpers.BuildPacket(TcpFlags.Ack, 1001, 5001, window: 1000, ttl: 64, fromClient: true));
        Assert.True(client.Established);
        Assert.True(server.Established);

        byte[] empty = client.Seal(ReadOnlySpan<byte>.Empty)!;
        ParsedTcpPacketFields ef = Fields(empty);
        Assert.Equal(40, ef.TotalLength);
        Assert.Empty(ef.Payload);
        Assert.Equal(TcpFlags.Psh | TcpFlags.Ack, ef.Flags);
        Assert.Equal(1001u, ef.Sequence);

        byte[] max = client.Seal(new byte[Ipv4Tcp.MaxPayload])!;
        ParsedTcpPacketFields mf = Fields(max);
        Assert.Equal(65535, mf.TotalLength);
        Assert.Equal(Ipv4Tcp.MaxPayload, mf.Payload.Length);
        Assert.Equal(1001u, mf.Sequence); // empty payload did not consume a sequence number

        Assert.Null(client.Seal(new byte[Ipv4Tcp.MaxPayload + 1]));
        Assert.Equal(1001u + (uint)Ipv4Tcp.MaxPayload, Fields(client.Seal("z"u8)!).Sequence);
    }

    [Fact]
    public void Server_AckEstablishesAndSamePacketDataIsDelivered()
    {
        (Endpoint client, Endpoint server) = TestHelpers.NewPair();
        byte[] syn = client.Open()!;
        byte[] synAck = server.OnPacket(syn).Reply!;
        Assert.Equal(FakeTcpState.SynRcvd, server.State);
        Assert.NotNull(synAck);
        byte[] ackAndData = TestHelpers.BuildPacket(TcpFlags.Ack | TcpFlags.Psh, 1001, 5001, "early"u8, window: 64240, ttl: 64, fromClient: true);
        EndpointResult result = server.OnPacket(ackAndData);
        Assert.True(server.Established);
        Assert.Null(result.Reply);
        Assert.Equal("early"u8.ToArray(), result.Payload);
        Assert.Equal(FakeTcpState.SynSent, client.State); // client never saw the SYN-ACK in this test
    }

    [Fact]
    public void Server_DataWithoutAckInSynRcvdIsIgnored()
    {
        (Endpoint client, Endpoint server) = TestHelpers.NewPair();
        byte[] syn = client.Open()!;
        server.OnPacket(syn);
        byte[] dataOnly = TestHelpers.BuildPacket(TcpFlags.Psh, 1001, 5001, "nope"u8, window: 64240, ttl: 64, fromClient: true);
        EndpointResult result = server.OnPacket(dataOnly);
        Assert.Null(result.Reply);
        Assert.Null(result.Payload);
        Assert.Equal(FakeTcpState.SynRcvd, server.State);
        Assert.False(server.Established);
    }

    [Fact]
    public void Window_ClientMatchesUpstreamGrowthAndQuarterCap()
    {
        (Endpoint client, Endpoint server) = TestHelpers.NewPair();
        TestHelpers.Handshake(client, server);
        Assert.Equal((ushort)(262656 >> 8), TestHelpers.WindowOf(client));
        for (int i = 0; i < 20; i++)
            client.OnPacket(server.Seal(new byte[1000])!);
        Assert.Equal((ushort)((262656 - 20000) >> 8), TestHelpers.WindowOf(client));
        Assert.Equal((ushort)(262656 >> 8), TestHelpers.WindowOf(client));
        for (int i = 0; i < 120; i++)
            client.OnPacket(server.Seal(new byte[1000])!);
        Assert.Equal((ushort)((2 * 262656 - 120000) >> 8), TestHelpers.WindowOf(client));
        for (int i = 0; i < 400; i++)
            client.OnPacket(server.Seal(new byte[1000])!);
        Assert.Equal((ushort)((4 * 262656 - 4 * 262656 / 4) >> 8), TestHelpers.WindowOf(client));
    }

    [Fact]
    public void Window_ServerMatchesUpstreamGrowthAndQuarterCap()
    {
        (Endpoint client, Endpoint server) = TestHelpers.NewPair();
        TestHelpers.Handshake(client, server);
        Assert.Equal((ushort)(64128 >> 7), TestHelpers.WindowOf(server));
        for (int i = 0; i < 20; i++)
            server.OnPacket(client.Seal(new byte[1000])!);
        // 20000 unread bytes exceed a quarter of the initial 64128-byte window, so the
        // advertised free space saturates at 3/4 window: 48096 >> 7 = 375.
        Assert.Equal((ushort)375, TestHelpers.WindowOf(server));
        Assert.Equal((ushort)(64128 >> 7), TestHelpers.WindowOf(server));
        for (int i = 0; i < 120; i++)
            server.OnPacket(client.Seal(new byte[1000])!);
        // Window doubled at 33k and 98k received bytes; 256512 - 64128 = 192384 >> 7 = 1503.
        Assert.Equal((ushort)1503, TestHelpers.WindowOf(server));
        for (int i = 0; i < 400; i++)
            server.OnPacket(client.Seal(new byte[1000])!);
        // Doubled again at 129k and 256k received bytes: 1026048 - 256512 = 769536 >> 7 = 6012.
        Assert.Equal((ushort)6012, TestHelpers.WindowOf(server));
    }

    [Fact]
    public void BareSyn_GetsOnlyMssAndNoWindowScale()
    {
        (_, Endpoint server) = TestHelpers.NewPair();
        byte[] bareSyn = TestHelpers.BuildPacket(TcpFlags.Syn, 1000, 0, window: 0xFFFF, ttl: 64, fromClient: true);
        byte[] synAck = server.OnPacket(bareSyn).Reply!;
        ParsedTcpPacketFields sa = Fields(synAck);
        Assert.Equal(new byte[] { 2, 4, 5, 0xB4 }, sa.Options);
        Assert.Equal((ushort)64240, sa.Window);
        Assert.Equal((ushort)0, sa.Identification);
        byte[] bareAck = TestHelpers.BuildPacket(TcpFlags.Ack, 1001, 5001, window: 0xFFFF, ttl: 64, fromClient: true);
        server.OnPacket(bareAck);
        Assert.True(server.Established);
        Assert.Equal((ushort)64128, TestHelpers.WindowOf(server));

        (Endpoint client, _) = TestHelpers.NewPair();
        client.Open();
        byte[] bareSynAck = TestHelpers.BuildPacket(TcpFlags.Syn | TcpFlags.Ack, 5000, 1001, window: 0xFFFF, ttl: 64, fromClient: false);
        byte[] ack = client.OnPacket(bareSynAck).Reply!;
        Assert.Equal(TcpFlags.Ack, Fields(ack).Flags);
        Assert.True(client.Established);
        Assert.Equal((ushort)0xFFFF, TestHelpers.WindowOf(client));
    }

    [Fact]
    public void Rst_AtExpectedSequenceCloses_AndDataIsIgnoredAfterward()
    {
        (Endpoint client, Endpoint server) = TestHelpers.NewPair();
        TestHelpers.Handshake(client, server);
        byte[] hello = TestHelpers.Seal(client, "hello");
        server.OnPacket(hello);
        byte[] rst = TestHelpers.BuildPacket(TcpFlags.Rst | TcpFlags.Ack, 1006, 5001, window: 1000, ttl: 64, fromClient: true);
        EndpointResult result = server.OnPacket(rst);
        Assert.Null(result.Reply);
        Assert.Null(result.Payload);
        Assert.Equal(FakeTcpState.Closed, server.State);
        Assert.False(server.Established);
        Assert.Null(server.Seal("x"u8));
        Assert.Null(server.OnPacket(hello).Payload);
        byte[] reset = server.Reset();
        ParsedTcpPacketFields rf = Fields(reset);
        Assert.Equal(TcpFlags.Rst | TcpFlags.Ack, rf.Flags);
        EndpointResult peer = client.OnPacket(reset);
        Assert.Null(peer.Reply);
        Assert.Null(peer.Payload);
        Assert.Equal(FakeTcpState.Closed, client.State);
    }

    [Fact]
    public void Rst_InWindowButOffByOneGetsAck_OutsideIsIgnored()
    {
        (Endpoint client, Endpoint server) = TestHelpers.NewPair();
        TestHelpers.Handshake(client, server);
        byte[] hello = TestHelpers.Seal(client, "hello");
        server.OnPacket(hello);
        uint next = 1006;

        foreach (uint seq in new[] { 3u, 0u, next - 1, next + (1u << 30) })
        {
            EndpointResult ignored = server.OnPacket(TestHelpers.BuildPacket(TcpFlags.Rst | TcpFlags.Ack, seq, 5001, ttl: 64, fromClient: true));
            Assert.Null(ignored.Reply);
            Assert.Null(ignored.Payload);
            Assert.True(server.Established);
        }

        EndpointResult ackResult = server.OnPacket(TestHelpers.BuildPacket(TcpFlags.Rst | TcpFlags.Ack, next + 100, 5001, ttl: 64, fromClient: true));
        ParsedTcpPacketFields ack = Fields(ackResult.Reply!);
        Assert.Equal(TcpFlags.Ack, ack.Flags);
        Assert.Equal(next, ack.Ack);
        Assert.True(server.Established);

        byte[] still = TestHelpers.Seal(client, "still");
        Assert.Equal("still"u8.ToArray(), server.OnPacket(still).Payload);
        uint nextNow = next + 5;
        server.OnPacket(TestHelpers.BuildPacket(TcpFlags.Rst, nextNow, 0, ttl: 64, fromClient: true));
        Assert.Equal(FakeTcpState.Closed, server.State);
    }

    [Fact]
    public void Rst_WindowBoundariesAndDefaultWindow()
    {
        (Endpoint client, Endpoint server) = TestHelpers.NewPair();
        TestHelpers.Handshake(client, server);
        uint clientNext = 5001;
        uint clientWindow = 262656;
        // In-window at the highest offset below the window: ACK.
        EndpointResult ack = client.OnPacket(TestHelpers.BuildPacket(TcpFlags.Rst, clientNext + clientWindow - 1, 1001, ttl: 64, fromClient: false));
        Assert.NotNull(ack.Reply);
        Assert.Equal(clientNext, Fields(ack.Reply!).Ack);
        // Exactly at the window edge: ignored.
        EndpointResult edge = client.OnPacket(TestHelpers.BuildPacket(TcpFlags.Rst, clientNext + clientWindow, 1001, ttl: 64, fromClient: false));
        Assert.Null(edge.Reply);
        Assert.True(client.Established);

        // A freshly established server has not sent a non-SYN packet yet, so the
        // window used for the RFC 5961 check falls back to synWindow (64240).
        (Endpoint c2, Endpoint s2) = TestHelpers.NewPair();
        TestHelpers.Handshake(c2, s2);
        uint serverNext = 1001;
        EndpointResult sAck = s2.OnPacket(TestHelpers.BuildPacket(TcpFlags.Rst, serverNext + 64239, 5001, ttl: 64, fromClient: true));
        Assert.NotNull(sAck.Reply);
        Assert.Equal(serverNext, Fields(sAck.Reply!).Ack);
        EndpointResult sEdge = s2.OnPacket(TestHelpers.BuildPacket(TcpFlags.Rst, serverNext + 64240, 5001, ttl: 64, fromClient: true));
        Assert.Null(sEdge.Reply);
        Assert.True(s2.Established);
    }

    [Fact]
    public void Rst_HandshakeStatesAndClosedState()
    {
        // Client in SynSent: only RST+ACK with ack == ISN+1 closes.
        (Endpoint client, _) = TestHelpers.NewPair();
        client.Open();
        Assert.Null(client.OnPacket(TestHelpers.BuildPacket(TcpFlags.Rst, 0, 1001, ttl: 64, fromClient: false)).Reply);
        Assert.Equal(FakeTcpState.SynSent, client.State);
        Assert.Null(client.OnPacket(TestHelpers.BuildPacket(TcpFlags.Rst | TcpFlags.Ack, 0, 77, ttl: 64, fromClient: false)).Reply);
        Assert.Equal(FakeTcpState.SynSent, client.State);
        client.OnPacket(TestHelpers.BuildPacket(TcpFlags.Rst | TcpFlags.Ack, 0, 1001, ttl: 64, fromClient: false));
        Assert.Equal(FakeTcpState.Closed, client.State);
        Assert.Null(client.Open());

        // Server in SynRcvd: only a reset at the byte after the SYN closes it.
        (Endpoint c2, Endpoint server) = TestHelpers.NewPair();
        server.OnPacket(c2.Open()!);
        server.OnPacket(TestHelpers.BuildPacket(TcpFlags.Rst, 1000 + (1 << 20), 0, ttl: 64, fromClient: true));
        Assert.Equal(FakeTcpState.SynRcvd, server.State);
        server.OnPacket(TestHelpers.BuildPacket(TcpFlags.Rst, 1001, 0, ttl: 64, fromClient: true));
        Assert.Equal(FakeTcpState.Closed, server.State);

        // Init ignores RST; closed stays closed and ignores everything.
        (Endpoint a, Endpoint b) = TestHelpers.NewPair();
        Assert.Null(a.OnPacket(TestHelpers.BuildPacket(TcpFlags.Rst | TcpFlags.Ack, 0, 1001, ttl: 64, fromClient: false)).Reply);
        Assert.Equal(FakeTcpState.Init, a.State);
        Assert.Null(b.OnPacket(TestHelpers.BuildPacket(TcpFlags.Rst | TcpFlags.Ack, 1, 5001, ttl: 64, fromClient: true)).Reply);
        Assert.Equal(FakeTcpState.Init, b.State);
        (a, b) = TestHelpers.NewPair();
        TestHelpers.Handshake(a, b);
        b.OnPacket(TestHelpers.BuildPacket(TcpFlags.Rst, 1001, 1, ttl: 64, fromClient: true));
        Assert.Equal(FakeTcpState.Closed, b.State);
        Assert.Null(b.OnPacket(TestHelpers.BuildPacket(TcpFlags.Rst | TcpFlags.Ack, 1, 1, ttl: 64, fromClient: true)).Reply);
        Assert.Equal(FakeTcpState.Closed, b.State);
    }

    [Fact]
    public void Reset_DoesNotCloseLocalEndpoint_AndPeerClosesAtExpectedByte()
    {
        (Endpoint client, Endpoint server) = TestHelpers.NewPair();
        TestHelpers.Handshake(client, server);
        byte[] rst = server.Reset();
        ParsedTcpPacketFields f = Fields(rst);
        Assert.Equal(TcpFlags.Rst | TcpFlags.Ack, f.Flags);
        Assert.Equal(5001u, f.Sequence);
        Assert.Equal(1001u, f.Ack);
        Assert.Equal(FakeTcpState.Established, server.State); // Reset only emits the packet

        client.OnPacket(rst);
        Assert.Equal(FakeTcpState.Closed, client.State);
        Assert.Null(client.Seal("x"u8));
    }

    [Fact]
    public void SequenceNumbersWrapAtUint32Boundary()
    {
        (Endpoint c2, Endpoint s2) = TestHelpers.NewPair(0xFFFF_FFFC, 0xFFFF_FFFF);
        byte[] cSyn = c2.Open()!;
        byte[] sSynAck = s2.OnPacket(cSyn).Reply!;
        ParsedTcpPacketFields sf = Fields(sSynAck);
        Assert.Equal(0xFFFF_FFFFu, sf.Sequence);
        Assert.Equal(0xFFFF_FFFDu, sf.Ack);
        byte[] cAck = c2.OnPacket(sSynAck).Reply!;
        ParsedTcpPacketFields cf = Fields(cAck);
        Assert.Equal(0xFFFF_FFFDu, cf.Sequence);
        Assert.Equal(0u, cf.Ack); // server SYN consumed 0xFFFFFFFF -> 0
        s2.OnPacket(cAck);

        byte[] data1 = c2.Seal("ABCDE"u8)!;
        ParsedTcpPacketFields d1 = Fields(data1);
        Assert.Equal(0xFFFF_FFFDu, d1.Sequence);
        Assert.Equal(0u, d1.Ack);
        EndpointResult r1 = s2.OnPacket(data1);
        Assert.Equal("ABCDE"u8.ToArray(), r1.Payload);
        byte[] data2 = c2.Seal("XYZ"u8)!;
        Assert.Equal(2u, Fields(data2).Sequence); // 0xFFFFFFFD + 5 wraps to 2
        s2.OnPacket(data2);

        byte[] reply = s2.Seal("xy"u8)!;
        ParsedTcpPacketFields rf = Fields(reply);
        Assert.Equal(0u, rf.Sequence); // server's sndSeq wrapped after SYN-ACK
        Assert.Equal(5u, rf.Ack);      // 0xFFFFFFFD + 5 + 3 wraps to 5
        EndpointResult rr = c2.OnPacket(reply);
        Assert.Equal("xy"u8.ToArray(), rr.Payload);
        byte[] data3 = c2.Seal("q"u8)!;
        ParsedTcpPacketFields d3 = Fields(data3);
        Assert.Equal(5u, d3.Sequence); // 0xFFFFFFFD + 5 + 3 = 5
        Assert.Equal(2u, d3.Ack);
    }

    [Fact]
    public void MalformedPacket_IsIgnoredWithoutStateChange()
    {
        (Endpoint client, Endpoint server) = TestHelpers.NewPair();
        TestHelpers.Handshake(client, server);
        byte[] bad = TestHelpers.Seal(client, "hello");
        bad[^1] ^= 0xFF;
        EndpointResult result = server.OnPacket(bad);
        Assert.Null(result.Reply);
        Assert.Null(result.Payload);
        Assert.True(server.Established);
        Assert.Null(server.OnPacket(new byte[] { 1, 2, 3 }).Reply);
        Assert.True(server.Established);
    }

    [Fact]
    public async Task ConcurrentSealsAndPackets_AreThreadSafeAndSequencesAreContiguous()
    {
        (Endpoint client, Endpoint server) = TestHelpers.NewPair();
        TestHelpers.Handshake(client, server);
        const int tasks = 4;
        const int perTask = 100;
        const int payloadSize = 8;
        ConcurrentBag<byte[]> packets = new();
        ConcurrentBag<byte> deliveredTags = new();

        Task[] workers = new Task[tasks];
        for (int t = 0; t < tasks; t++)
        {
            int tag = t;
            workers[t] = Task.Run(() =>
            {
                for (int i = 0; i < perTask; i++)
                {
                    byte[] payload = new byte[payloadSize];
                    payload[0] = (byte)tag;
                    payload[1] = (byte)i;
                    byte[]? packet = client.Seal(payload);
                    Assert.NotNull(packet);
                    packets.Add(packet);
                    EndpointResult result = server.OnPacket(packet);
                    if (result.Payload is not null)
                        deliveredTags.Add(result.Payload[0]);
                }
            });
        }
        await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(tasks * perTask, packets.Count);
        Assert.Equal(tasks * perTask, deliveredTags.Count);
        for (int t = 0; t < tasks; t++)
            Assert.Equal(perTask, deliveredTags.Count(x => x == t));

        uint[] sequences = packets.Select(p => Fields(p).Sequence).OrderBy(x => x).ToArray();
        uint expected = 1001;
        foreach (uint sequence in sequences)
        {
            Assert.Equal(expected, sequence);
            expected += payloadSize;
        }
        Assert.True(client.Established);
        Assert.True(server.Established);
    }
}

