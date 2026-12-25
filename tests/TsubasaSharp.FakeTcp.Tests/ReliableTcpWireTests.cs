using System.Collections.Concurrent;
using System.Text;
using TsubasaSharp.FakeTcp;
using Xunit;

namespace TsubasaSharp.FakeTcp.Tests;

/// <summary>Wire-level behavior of the production reliable endpoint state machine.</summary>
public sealed class ReliableTcpWireTests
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

    private static (ReliableTcpEndpoint Client, ReliableTcpEndpoint Server) NewPair(
        uint clientIsn = 1000,
        uint serverIsn = 5000,
        ReliableTcpOptions? options = null)
    {
        options ??= new ReliableTcpOptions();
        ReliableTcpEndpoint client = new(TestHelpers.ClientIp, 40000, TestHelpers.ServerIp, 443, clientIsn, isServer: false, options);
        ReliableTcpEndpoint server = new(TestHelpers.ServerIp, 443, TestHelpers.ClientIp, 40000, serverIsn, isServer: true, options);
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
        List<byte[]> serverOut = Drain(server);
        Assert.Single(serverOut);
        client.OnPacket(serverOut[0], now);
        List<byte[]> clientOut = Drain(client);
        Assert.Single(clientOut);
        server.OnPacket(clientOut[0], now);
        Assert.Empty(Drain(server));
        Assert.Equal(ReliableTcpState.Established, client.State);
        Assert.Equal(ReliableTcpState.Established, server.State);
    }

    private static byte[] Send(ReliableTcpEndpoint endpoint, string text, TimeSpan now)
    {
        Assert.True(endpoint.TrySend(Encoding.UTF8.GetBytes(text), now, out byte[]? packet));
        Assert.NotNull(packet);
        return packet!;
    }

    [Fact]
    public void InitialState_AndOpenGuards()
    {
        (ReliableTcpEndpoint client, ReliableTcpEndpoint server) = NewPair();
        TimeSpan now = TimeSpan.Zero;
        Assert.Equal(ReliableTcpState.Init, client.State);
        Assert.Equal(ReliableTcpState.Init, server.State);
        Assert.False(client.Established);
        Assert.False(server.Established);
        Assert.Null(server.Open(now));
        Assert.False(client.TrySend("x"u8, now, out _));
        Assert.False(server.TrySend("x"u8, now, out _));
        Assert.Equal(ReliableTcpState.Init, client.State);
        Assert.Equal((ushort)40000, client.LocalEndPoint.Port);
        Assert.Equal((ushort)443, client.RemoteEndPoint.Port);
        Assert.Equal(TestHelpers.ServerIp, client.RemoteEndPoint.Address);
    }

    [Fact]
    public void Handshake_FlagsFieldsOptionsWindowIdAndTimestampsAbsent()
    {
        (ReliableTcpEndpoint client, ReliableTcpEndpoint server) = NewPair();
        TimeSpan now = TimeSpan.Zero;
        byte[] syn = client.Open(now)!;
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
        Assert.Equal(ReliableTcpState.SynSent, client.State);

        server.OnPacket(syn, now);
        List<byte[]> serverOut = Drain(server);
        Assert.Single(serverOut);
        byte[] synAck = serverOut[0];
        ParsedTcpPacketFields a = Fields(synAck);
        Assert.Equal(TcpFlags.Syn | TcpFlags.Ack, a.Flags);
        Assert.Equal(5000u, a.Sequence);
        Assert.Equal(1001u, a.Ack);
        Assert.Equal((ushort)64240, a.Window);
        Assert.Equal((byte)64, a.Ttl);
        Assert.Equal((ushort)0, a.Identification);
        Assert.Equal(new byte[] { 2, 4, 5, 0xB4, 1, 1, 4, 2, 1, 3, 3, 7 }, a.Options);
        Assert.Equal(52, a.TotalLength);
        Assert.Equal(ReliableTcpState.SynRcvd, server.State);

        client.OnPacket(synAck, now);
        List<byte[]> clientOut = Drain(client);
        Assert.Single(clientOut);
        byte[] ackPacket = clientOut[0];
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

        server.OnPacket(ackPacket, now);
        Assert.Empty(Drain(server));
        Assert.True(server.Established);
        Assert.Null(client.Open(now));

        byte[] one = Send(server, "one", now);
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

        byte[] two = Send(server, "two", now);
        ParsedTcpPacketFields d2 = Fields(two);
        Assert.Equal(5004u, d2.Sequence);
        Assert.Equal((ushort)5002, d2.Identification);
    }

    [Theory]
    [MemberData(nameof(SynOptionCases))]
    public void ServerSynAck_EchoesOnlyRequestedOptions(byte[] clientOptions, byte[] expectedServerOptions)
    {
        ReliableTcpEndpoint server = NewPair().Server;
        TimeSpan now = TimeSpan.Zero;
        byte[] syn = TestHelpers.BuildPacket(TcpFlags.Syn, 1000, 0, options: clientOptions, window: 64240, ttl: 128, fromClient: true);
        server.OnPacket(syn, now);
        List<byte[]> replies = Drain(server);
        Assert.Single(replies);
        ParsedTcpPacketFields fields = Fields(replies[0]);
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
    public void SynRetransmission_ClientIdAdvances_ServerReplyIdentical_DuplicateSynAckGetsAck()
    {
        (ReliableTcpEndpoint client, ReliableTcpEndpoint server) = NewPair();
        TimeSpan now = TimeSpan.Zero;
        byte[] syn1 = client.Open(now)!;
        byte[] syn2 = client.Open(now)!;
        Assert.NotSame(syn1, syn2);
        ParsedTcpPacketFields a = Fields(syn1);
        ParsedTcpPacketFields b = Fields(syn2);
        Assert.Equal(a.Sequence, b.Sequence);
        Assert.Equal(a.Ack, b.Ack);
        Assert.Equal(a.Options, b.Options);
        Assert.Equal((ushort)(a.Identification + 1), b.Identification);
        Assert.Equal(ReliableTcpState.SynSent, client.State);

        server.OnPacket(syn1, now);
        byte[] synAck1 = Drain(server).Single();
        server.OnPacket(syn2, now);
        byte[] synAck2 = Drain(server).Single();
        Assert.Equal(synAck1, synAck2);
        Assert.Equal(ReliableTcpState.SynRcvd, server.State);

        client.OnPacket(synAck1, now);
        byte[] ack = Drain(client).Single();
        server.OnPacket(ack, now);
        Assert.True(client.Established);
        Assert.True(server.Established);
        Assert.Null(client.Open(now));

        client.OnPacket(synAck1, now);
        List<byte[]> duplicateOut = Drain(client);
        Assert.Single(duplicateOut);
        ParsedTcpPacketFields duplicateAck = Fields(duplicateOut[0]);
        Assert.Equal(TcpFlags.Ack, duplicateAck.Flags);
        Assert.Equal(5001u, duplicateAck.Ack);
        Assert.True(client.Established);
        server.OnPacket(duplicateOut[0], now);
        Assert.True(server.Established);
    }

    [Fact]
    public void DataSegments_SeqAndAckAdvanceLikeAByteStream()
    {
        (ReliableTcpEndpoint client, ReliableTcpEndpoint server) = NewPair();
        TimeSpan now = TimeSpan.Zero;
        Handshake(client, server, now);
        byte[] p1 = Send(client, "ABCDE", now);
        byte[] p2 = Send(client, "XYZ", now);
        ParsedTcpPacketFields f1 = Fields(p1);
        ParsedTcpPacketFields f2 = Fields(p2);
        Assert.Equal(1001u, f1.Sequence);
        Assert.Equal(5001u, f1.Ack);
        Assert.Equal(1006u, f2.Sequence);
        Assert.Equal(5001u, f2.Ack);

        server.OnPacket(p1, now);
        List<byte[]> ack1 = Drain(server);
        Assert.Single(ack1);
        Assert.Equal(1006u, Fields(ack1[0]).Ack);
        Assert.True(server.TryReceive(out byte[]? d1));
        Assert.Equal("ABCDE"u8.ToArray(), d1);
        client.OnPacket(ack1[0], now);
        Assert.Empty(Drain(client));

        server.OnPacket(p2, now);
        List<byte[]> ack2 = Drain(server);
        Assert.Single(ack2);
        Assert.Equal(1009u, Fields(ack2[0]).Ack);
        Assert.True(server.TryReceive(out byte[]? d2));
        Assert.Equal("XYZ"u8.ToArray(), d2);
        client.OnPacket(ack2[0], now);
        Assert.Empty(Drain(client));

        byte[] reply = Send(server, "world", now);
        ParsedTcpPacketFields rf = Fields(reply);
        Assert.Equal(5001u, rf.Sequence);
        Assert.Equal(1009u, rf.Ack);
        client.OnPacket(reply, now);
        List<byte[]> replyAck = Drain(client);
        Assert.Single(replyAck);
        Assert.Equal(5006u, Fields(replyAck[0]).Ack);
        Assert.True(client.TryReceive(out byte[]? got));
        Assert.Equal("world"u8.ToArray(), got);
        server.OnPacket(replyAck[0], now);
        Assert.Empty(Drain(server));

        byte[] next = Send(client, "x", now);
        ParsedTcpPacketFields nf = Fields(next);
        Assert.Equal(1009u, nf.Sequence);
        Assert.Equal(5006u, nf.Ack);
    }

    [Fact]
    public void Server_AckEstablishesAndSamePacketDataIsDelivered()
    {
        (ReliableTcpEndpoint client, ReliableTcpEndpoint server) = NewPair();
        TimeSpan now = TimeSpan.Zero;
        byte[] syn = client.Open(now)!;
        server.OnPacket(syn, now);
        Assert.Single(Drain(server));
        Assert.Equal(ReliableTcpState.SynRcvd, server.State);
        byte[] ackAndData = TestHelpers.BuildPacket(TcpFlags.Ack | TcpFlags.Psh, 1001, 5001, "early"u8, window: 64240, ttl: 64, fromClient: true);
        server.OnPacket(ackAndData, now);
        Assert.True(server.Established);
        List<byte[]> replies = Drain(server);
        Assert.Single(replies);
        Assert.Equal(1006u, Fields(replies[0]).Ack);
        Assert.True(server.TryReceive(out byte[]? payload));
        Assert.Equal("early"u8.ToArray(), payload);
        Assert.Equal(ReliableTcpState.SynSent, client.State);
    }

    [Fact]
    public void Server_DataWithoutAckInSynRcvdIsIgnored()
    {
        (ReliableTcpEndpoint client, ReliableTcpEndpoint server) = NewPair();
        TimeSpan now = TimeSpan.Zero;
        byte[] syn = client.Open(now)!;
        server.OnPacket(syn, now);
        Assert.Single(Drain(server));
        byte[] dataOnly = TestHelpers.BuildPacket(TcpFlags.Psh, 1001, 5001, "nope"u8, window: 64240, ttl: 64, fromClient: true);
        server.OnPacket(dataOnly, now);
        Assert.Empty(Drain(server));
        Assert.False(server.TryReceive(out _));
        Assert.Equal(ReliableTcpState.SynRcvd, server.State);
        Assert.False(server.Established);
    }

    [Fact]
    public void BareSyn_GetsOnlyMssAndNoWindowScale()
    {
        TimeSpan now = TimeSpan.Zero;
        ReliableTcpEndpoint server = NewPair().Server;
        byte[] bareSyn = TestHelpers.BuildPacket(TcpFlags.Syn, 1000, 0, window: 0xFFFF, ttl: 64, fromClient: true);
        server.OnPacket(bareSyn, now);
        List<byte[]> synAckOut = Drain(server);
        Assert.Single(synAckOut);
        ParsedTcpPacketFields sa = Fields(synAckOut[0]);
        Assert.Equal(new byte[] { 2, 4, 5, 0xB4 }, sa.Options);
        Assert.Equal((ushort)64240, sa.Window);
        Assert.Equal((ushort)0, sa.Identification);
        byte[] bareAck = TestHelpers.BuildPacket(TcpFlags.Ack, 1001, 5001, window: 0xFFFF, ttl: 64, fromClient: true);
        server.OnPacket(bareAck, now);
        Assert.True(server.Established);
        byte[] probe = Send(server, "p", now);
        Assert.Equal((ushort)64128, Fields(probe).Window);

        ReliableTcpEndpoint client = NewPair().Client;
        client.Open(now);
        byte[] bareSynAck = TestHelpers.BuildPacket(TcpFlags.Syn | TcpFlags.Ack, 5000, 1001, window: 0xFFFF, ttl: 64, srcPort: 443, dstPort: 40000, fromClient: false);
        client.OnPacket(bareSynAck, now);
        List<byte[]> ackOut = Drain(client);
        Assert.Single(ackOut);
        ParsedTcpPacketFields ack = Fields(ackOut[0]);
        Assert.Equal(TcpFlags.Ack, ack.Flags);
        Assert.True(client.Established);
        Assert.Equal((ushort)0xFFFF, ack.Window);
    }

    [Fact]
    public void Rst_AtExpectedSequenceCloses_AndDataIsIgnoredAfterward()
    {
        (ReliableTcpEndpoint client, ReliableTcpEndpoint server) = NewPair();
        TimeSpan now = TimeSpan.Zero;
        Handshake(client, server, now);
        byte[] hello = Send(client, "hello", now);
        server.OnPacket(hello, now);
        Assert.Single(Drain(server));
        Assert.True(server.TryReceive(out byte[]? payload));
        Assert.Equal("hello"u8.ToArray(), payload);
        byte[] rst = TestHelpers.BuildPacket(TcpFlags.Rst | TcpFlags.Ack, 1006, 5001, window: 1000, ttl: 64, fromClient: true);
        server.OnPacket(rst, now);
        Assert.Empty(Drain(server));
        Assert.Equal(ReliableTcpState.Closed, server.State);
        Assert.False(server.Established);
        Assert.True(server.ClosedByReset);
        Assert.False(server.TrySend("x"u8, now, out _));
        server.OnPacket(hello, now);
        Assert.Empty(Drain(server));
        Assert.False(server.TryReceive(out _));
        byte[] reset = server.Reset();
        ParsedTcpPacketFields rf = Fields(reset);
        Assert.Equal(TcpFlags.Rst | TcpFlags.Ack, rf.Flags);
        Assert.Equal(ReliableTcpState.Closed, server.State);
        client.OnPacket(reset, now);
        Assert.Empty(Drain(client));
        Assert.Equal(ReliableTcpState.Closed, client.State);
        Assert.True(client.ClosedByReset);
    }

    [Fact]
    public void Rst_InWindowButOffByOneGetsAck_OutsideIsIgnored()
    {
        (ReliableTcpEndpoint client, ReliableTcpEndpoint server) = NewPair();
        TimeSpan now = TimeSpan.Zero;
        Handshake(client, server, now);
        byte[] hello = Send(client, "hello", now);
        server.OnPacket(hello, now);
        Assert.Single(Drain(server));
        Assert.True(server.TryReceive(out _));
        uint next = 1006;

        foreach (uint seq in new[] { 3u, 0u, next - 1, next + (1u << 30) })
        {
            server.OnPacket(TestHelpers.BuildPacket(TcpFlags.Rst | TcpFlags.Ack, seq, 5001, ttl: 64, fromClient: true), now);
            Assert.Empty(Drain(server));
            Assert.True(server.Established);
        }

        server.OnPacket(TestHelpers.BuildPacket(TcpFlags.Rst | TcpFlags.Ack, next + 100, 5001, ttl: 64, fromClient: true), now);
        List<byte[]> probeOut = Drain(server);
        Assert.Single(probeOut);
        ParsedTcpPacketFields ack = Fields(probeOut[0]);
        Assert.Equal(TcpFlags.Ack, ack.Flags);
        Assert.Equal(next, ack.Ack);
        Assert.True(server.Established);

        byte[] still = Send(client, "still", now);
        server.OnPacket(still, now);
        Assert.Single(Drain(server));
        Assert.True(server.TryReceive(out byte[]? stillPayload));
        Assert.Equal("still"u8.ToArray(), stillPayload);
        uint nextNow = next + 5;
        server.OnPacket(TestHelpers.BuildPacket(TcpFlags.Rst, nextNow, 0, ttl: 64, fromClient: true), now);
        Assert.Equal(ReliableTcpState.Closed, server.State);
    }

    [Fact]
    public void Rst_WindowBoundariesAndDefaultWindow()
    {
        (ReliableTcpEndpoint client, ReliableTcpEndpoint server) = NewPair();
        TimeSpan now = TimeSpan.Zero;
        Handshake(client, server, now);
        uint clientNext = 5001;
        uint clientWindow = 262656;
        // In-window at the highest offset below the window: ACK.
        client.OnPacket(TestHelpers.BuildPacket(TcpFlags.Rst, clientNext + clientWindow - 1, 1001, ttl: 64, srcPort: 443, dstPort: 40000, fromClient: false), now);
        List<byte[]> clientProbe = Drain(client);
        Assert.Single(clientProbe);
        Assert.Equal(clientNext, Fields(clientProbe[0]).Ack);
        // Exactly at the window edge: ignored.
        client.OnPacket(TestHelpers.BuildPacket(TcpFlags.Rst, clientNext + clientWindow, 1001, ttl: 64, srcPort: 443, dstPort: 40000, fromClient: false), now);
        Assert.Empty(Drain(client));
        Assert.True(client.Established);

        // A freshly established server has not sent a non-SYN packet yet, so the
        // window used for the RFC 5961 check falls back to synWindow (64240).
        (ReliableTcpEndpoint c2, ReliableTcpEndpoint s2) = NewPair();
        Handshake(c2, s2, now);
        uint serverNext = 1001;
        s2.OnPacket(TestHelpers.BuildPacket(TcpFlags.Rst, serverNext + 64239, 5001, ttl: 64, fromClient: true), now);
        List<byte[]> serverProbe = Drain(s2);
        Assert.Single(serverProbe);
        Assert.Equal(serverNext, Fields(serverProbe[0]).Ack);
        s2.OnPacket(TestHelpers.BuildPacket(TcpFlags.Rst, serverNext + 64240, 5001, ttl: 64, fromClient: true), now);
        Assert.Empty(Drain(s2));
        Assert.True(s2.Established);
    }

    [Fact]
    public void Rst_HandshakeStatesAndClosedState()
    {
        TimeSpan now = TimeSpan.Zero;
        // Client in SynSent: only RST+ACK with ack == ISN+1 closes.
        (ReliableTcpEndpoint client, _) = NewPair();
        client.Open(now);
        client.OnPacket(TestHelpers.BuildPacket(TcpFlags.Rst, 0, 1001, ttl: 64, srcPort: 443, dstPort: 40000, fromClient: false), now);
        Assert.Empty(Drain(client));
        Assert.Equal(ReliableTcpState.SynSent, client.State);
        client.OnPacket(TestHelpers.BuildPacket(TcpFlags.Rst | TcpFlags.Ack, 0, 77, ttl: 64, srcPort: 443, dstPort: 40000, fromClient: false), now);
        Assert.Empty(Drain(client));
        Assert.Equal(ReliableTcpState.SynSent, client.State);
        client.OnPacket(TestHelpers.BuildPacket(TcpFlags.Rst | TcpFlags.Ack, 0, 1001, ttl: 64, srcPort: 443, dstPort: 40000, fromClient: false), now);
        Assert.Equal(ReliableTcpState.Closed, client.State);
        Assert.Null(client.Open(now));

        // Server in SynRcvd: only a reset at the byte after the SYN closes it.
        (ReliableTcpEndpoint c2, ReliableTcpEndpoint server) = NewPair();
        byte[] syn = c2.Open(now)!;
        server.OnPacket(syn, now);
        Assert.Single(Drain(server));
        server.OnPacket(TestHelpers.BuildPacket(TcpFlags.Rst, 1000 + (1 << 20), 0, ttl: 64, fromClient: true), now);
        Assert.Equal(ReliableTcpState.SynRcvd, server.State);
        server.OnPacket(TestHelpers.BuildPacket(TcpFlags.Rst, 1001, 0, ttl: 64, fromClient: true), now);
        Assert.Equal(ReliableTcpState.Closed, server.State);

        // Init ignores RST; closed stays closed and ignores everything.
        (ReliableTcpEndpoint a, ReliableTcpEndpoint b) = NewPair();
        a.OnPacket(TestHelpers.BuildPacket(TcpFlags.Rst | TcpFlags.Ack, 0, 1001, ttl: 64, srcPort: 443, dstPort: 40000, fromClient: false), now);
        Assert.Equal(ReliableTcpState.Init, a.State);
        b.OnPacket(TestHelpers.BuildPacket(TcpFlags.Rst | TcpFlags.Ack, 1, 5001, ttl: 64, fromClient: true), now);
        Assert.Equal(ReliableTcpState.Init, b.State);
        (a, b) = NewPair();
        Handshake(a, b, now);
        b.OnPacket(TestHelpers.BuildPacket(TcpFlags.Rst, 1001, 1, ttl: 64, fromClient: true), now);
        Assert.Equal(ReliableTcpState.Closed, b.State);
        b.OnPacket(TestHelpers.BuildPacket(TcpFlags.Rst | TcpFlags.Ack, 1, 1, ttl: 64, fromClient: true), now);
        Assert.Empty(Drain(b));
        Assert.Equal(ReliableTcpState.Closed, b.State);
    }

    [Fact]
    public void Reset_DoesNotCloseLocalEndpoint_AndPeerClosesAtExpectedByte()
    {
        (ReliableTcpEndpoint client, ReliableTcpEndpoint server) = NewPair();
        TimeSpan now = TimeSpan.Zero;
        Handshake(client, server, now);
        byte[] rst = server.Reset();
        ParsedTcpPacketFields f = Fields(rst);
        Assert.Equal(TcpFlags.Rst | TcpFlags.Ack, f.Flags);
        Assert.Equal(5001u, f.Sequence);
        Assert.Equal(1001u, f.Ack);
        Assert.Equal(ReliableTcpState.Established, server.State); // Reset only emits the packet
        client.OnPacket(rst, now);
        Assert.Empty(Drain(client));
        Assert.Equal(ReliableTcpState.Closed, client.State);
        Assert.True(client.ClosedByReset);
        Assert.False(client.TrySend("x"u8, now, out _));
    }

    [Fact]
    public void MalformedPacket_IsIgnoredWithoutStateChange()
    {
        (ReliableTcpEndpoint client, ReliableTcpEndpoint server) = NewPair();
        TimeSpan now = TimeSpan.Zero;
        Handshake(client, server, now);
        byte[] bad = Send(client, "hello", now);
        bad[^1] ^= 0xFF;
        server.OnPacket(bad, now);
        Assert.Empty(Drain(server));
        Assert.False(server.TryReceive(out _));
        Assert.True(server.Established);
        server.OnPacket(new byte[] { 1, 2, 3 }, now);
        Assert.Empty(Drain(server));
        Assert.True(server.Established);
    }

    [Fact]
    public async Task ConcurrentSendsAndPackets_AreThreadSafeAndSequencesAreContiguous()
    {
        ReliableTcpOptions options = new()
        {
            MaxSendBufferedSegments = 512,
            MaxReceiveBufferedSegments = 512,
            MaxDeliveredDatagrams = 512,
            MaxOutgoingPackets = 2048,
        };
        (ReliableTcpEndpoint client, ReliableTcpEndpoint server) = NewPair(options: options);
        TimeSpan now = TimeSpan.Zero;
        Handshake(client, server, now);
        const int tasks = 4;
        const int perTask = 100;
        const int payloadSize = 8;
        ConcurrentBag<byte[]> packets = new();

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
                    Assert.True(client.TrySend(payload, now, out byte[]? packet));
                    Assert.NotNull(packet);
                    packets.Add(packet!);
                    server.OnPacket(packet!, now);
                }
            });
        }
        await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(tasks * perTask, packets.Count);

        List<byte> deliveredTags = new();
        while (server.TryReceive(out byte[]? payload))
        {
            Assert.NotNull(payload);
            Assert.Equal(payloadSize, payload!.Length);
            deliveredTags.Add(payload[0]);
        }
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
