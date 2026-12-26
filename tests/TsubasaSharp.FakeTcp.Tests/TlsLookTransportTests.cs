using System.Net;
using System.Net.Sockets;
using TsubasaSharp.FakeTcp;
using TsubasaSharp.Protocol;
using Xunit;

namespace TsubasaSharp.FakeTcp.Tests;

public sealed class TlsLookTransportTests
{
    private static byte[] FixedPsk(byte offset = 0)
    {
        byte[] psk = new byte[32];
        for (int i = 0; i < psk.Length; i++) psk[i] = (byte)(i + offset);
        return psk;
    }

    private static DatagramTcpEndpoint NewEndpoint(bool ipv6, ushort localPort, uint isn, bool server = false, bool usesCap312 = false)
    {
        return ipv6
            ? new DatagramTcpEndpoint(TestHelpers.ClientIp6, localPort, TestHelpers.ServerIp6, DatagramTcpTestKit.ServerPort, isn, server, usesCap312)
            : new DatagramTcpEndpoint(TestHelpers.ClientIp, localPort, TestHelpers.ServerIp, DatagramTcpTestKit.ServerPort, isn, server, usesCap312);
    }

    private static (DatagramTcpEndpoint Client, DatagramTcpEndpoint Server) Established(bool ipv6, bool usesCap312)
    {
        DatagramTcpEndpoint client = ipv6
            ? new DatagramTcpEndpoint(TestHelpers.ClientIp6, 40000, TestHelpers.ServerIp6, 443, 0x11223344, false, usesCap312)
            : new DatagramTcpEndpoint(TestHelpers.ClientIp, 40000, TestHelpers.ServerIp, 443, 0x11223344, false, usesCap312);
        DatagramTcpEndpoint server = ipv6
            ? new DatagramTcpEndpoint(TestHelpers.ServerIp6, 443, TestHelpers.ClientIp6, 40000, 0x55667788, true, usesCap312)
            : new DatagramTcpEndpoint(TestHelpers.ServerIp, 443, TestHelpers.ClientIp, 40000, 0x55667788, true, usesCap312);
        byte[] syn = client.Open()!;
        server.OnPacket(syn, out byte[]? synAck, out _);
        Assert.NotNull(synAck);
        client.OnPacket(synAck!, out byte[]? ack, out _);
        Assert.NotNull(ack);
        server.OnPacket(ack!, out _, out _);
        Assert.True(client.Established);
        Assert.True(server.Established);
        return (client, server);
    }

    private static (TcpFlags Flags, uint Sequence, byte[] Payload) ParsePacket(byte[] raw)
    {
        if ((raw[0] >> 4) == 6)
        {
            Assert.True(Ipv6Tcp.TryParse(raw, out ParsedIpv6TcpPacket parsed, out FakeTcpParseError error), error.ToString());
            return (parsed.Flags, parsed.SequenceNumber, parsed.Payload.ToArray());
        }
        Assert.True(Ipv4Tcp.TryParse(raw, out ParsedTcpPacket parsed4, out FakeTcpParseError error4), error4.ToString());
        return (parsed4.Flags, parsed4.SequenceNumber, parsed4.Payload.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Endpoint_Cap312DefersPush_OnlyForCompleteTlsRecordsOfNonFinalSegments(bool ipv6)
    {
        (DatagramTcpEndpoint client, DatagramTcpEndpoint server) = Established(ipv6, usesCap312: true);
        Assert.True(client.UsesCap312);
        Assert.True(server.UsesCap312);
        byte[] record = [23, 3, 3, 0, 6, 1, 2, 3, 4, 5, 6];
        Assert.Equal(11, record.Length);

        uint seq = client.SendSequence;
        Assert.True(client.TrySend(record, lastInRun: false, out byte[]? first));
        (TcpFlags flags, uint sequence, byte[] payload) = ParsePacket(first!);
        Assert.Equal(TcpFlags.Ack, flags);
        Assert.Equal(seq, sequence);
        Assert.Equal(record, payload);
        seq = unchecked(seq + (uint)record.Length);
        server.OnPacket(first!, out byte[]? reply, out byte[]? datagram);
        Assert.Null(reply);
        Assert.Equal(record, datagram);
        Assert.Equal(seq, server.ReceiveSequence);

        Assert.True(client.TrySend(record, lastInRun: true, out byte[]? last));
        (flags, sequence, payload) = ParsePacket(last!);
        Assert.Equal(TcpFlags.Ack | TcpFlags.Psh, flags);
        Assert.Equal(seq, sequence);
        Assert.Equal(record, payload);
        seq = unchecked(seq + (uint)record.Length);
        server.OnPacket(last!, out reply, out datagram);
        Assert.Null(reply);
        Assert.Equal(record, datagram);

        byte[] destination = new byte[256];
        Assert.True(client.TrySend(record, lastInRun: false, destination, out int written));
        (flags, sequence, payload) = ParsePacket(destination[..written]);
        Assert.Equal(TcpFlags.Ack, flags);
        Assert.Equal(seq, sequence);
        Assert.Equal(record, payload);
        seq = unchecked(seq + (uint)record.Length);

        byte[] nonTls = [1, 2, 3, 4];
        Assert.True(client.TrySend(nonTls, lastInRun: false, out byte[]? other));
        (flags, sequence, payload) = ParsePacket(other!);
        Assert.Equal(TcpFlags.Ack | TcpFlags.Psh, flags);
        Assert.Equal(seq, sequence);
        Assert.Equal(nonTls, payload);
        seq = unchecked(seq + (uint)nonTls.Length);

        byte[] oldVersion = [23, 3, 2, 0, 1, 0xAA];
        Assert.True(client.TrySend(oldVersion, lastInRun: false, out byte[]? versioned));
        (flags, sequence, _) = ParsePacket(versioned!);
        Assert.Equal(TcpFlags.Ack | TcpFlags.Psh, flags);
        Assert.Equal(seq, sequence);
        seq = unchecked(seq + (uint)oldVersion.Length);

        byte[] incomplete = [23, 3, 3, 0, 10, 1, 2, 3];
        Assert.True(client.TrySend(incomplete, lastInRun: false, out byte[]? partial));
        (flags, sequence, _) = ParsePacket(partial!);
        Assert.Equal(TcpFlags.Ack | TcpFlags.Psh, flags);
        Assert.Equal(seq, sequence);
        seq = unchecked(seq + (uint)incomplete.Length);

        Assert.True(client.TrySend(record, out byte[]? ordinary));
        (flags, sequence, _) = ParsePacket(ordinary!);
        Assert.Equal(TcpFlags.Ack | TcpFlags.Psh, flags);
        Assert.Equal(seq, sequence);
        seq = unchecked(seq + (uint)record.Length);

        client.UsesCap312 = false;
        Assert.False(client.UsesCap312);
        Assert.True(client.TrySend(record, lastInRun: false, out byte[]? disabled));
        (flags, sequence, _) = ParsePacket(disabled!);
        Assert.Equal(TcpFlags.Ack | TcpFlags.Psh, flags);
        Assert.Equal(seq, sequence);
        seq = unchecked(seq + (uint)record.Length);

        client.UsesCap312 = true;
        Assert.True(client.TrySend(record, lastInRun: false, out byte[]? enabled));
        (flags, sequence, _) = ParsePacket(enabled!);
        Assert.Equal(TcpFlags.Ack, flags);
        Assert.Equal(seq, sequence);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TlsLookSessions_RoundTripThroughShaperEndpointsAndCoalescer(bool ipv6)
    {
        byte[] psk = FixedPsk(17);
        ManualTimeProvider time = new();
        TlsLookClientHandshake clientHandshake = new(psk, "wire.test", new TlsLookClientOptions { TimeProvider = time });
        TlsLookServer serverHandshake = new(new TlsLookServerOptions { PreSharedKeys = [psk], TimeProvider = time });
        TlsLookServerResult accepted = serverHandshake.AcceptClientHello(clientHandshake.Hello.SelectMany(static s => s).ToArray());
        Assert.Equal(TlsLookServerVerdict.Answered, accepted.Verdict);
        Assert.Equal(TlsLookClientVerdict.Completed, clientHandshake.Receive(accepted.Answer!.Segments[0]).Verdict);
        using Session clientSession = clientHandshake.Session!;
        using Session serverSession = accepted.Answer.Session!;
        Assert.Equal(clientSession.SessionId, serverSession.SessionId);
        TlsLookRecordShaper shaper = new(psk, shortHeaders: true);
        TlsLookRecordCoalescer coalescer = new();
        (DatagramTcpEndpoint client, DatagramTcpEndpoint server) = Established(ipv6, usesCap312: true);
        byte[][] messages = ["first-tls-look-payload"u8.ToArray(), "second-tls-look-payload"u8.ToArray()];
        int buffered = 0;
        for (int i = 0; i < messages.Length; i++)
        {
            byte[] wire = clientSession.Send(messages[i]);
            byte[] record = shaper.Wrap(wire);
            Assert.True(shaper.TryPeekSessionId(record, out uint peeked));
            Assert.Equal(clientSession.SessionId, peeked);
            bool last = i == messages.Length - 1;
            Assert.True(client.TrySend(record, lastInRun: last, out byte[]? packet));
            (TcpFlags flags, _, byte[] payload) = ParsePacket(packet!);
            Assert.Equal(last, (flags & TcpFlags.Psh) != 0);
            server.OnPacket(packet!, out byte[]? reply, out byte[]? datagram);
            Assert.Null(reply);
            Assert.Equal(record, payload);
            Assert.Equal(record, datagram);
            coalescer.Push(datagram, push: (flags & TcpFlags.Psh) != 0);
            if (!last)
            {
                buffered += record.Length;
                Assert.Equal(buffered, coalescer.BufferedBytes);
                Assert.Equal(0, coalescer.QueuedRecords);
                Assert.False(coalescer.TryRead(out _));
            }
        }
        Assert.Equal(2, coalescer.QueuedRecords);
        Assert.Equal(0, coalescer.BufferedBytes);
        for (int i = 0; i < messages.Length; i++)
        {
            Assert.True(coalescer.TryRead(out byte[]? record));
            Assert.NotNull(record);
            Assert.True(shaper.TryUnwrap(record!, out byte[]? wire));
            SessionOpenResult opened = serverSession.Open(wire);
            Assert.True(opened.Success);
            Assert.Equal(messages[i], opened.Plaintext);
        }
        Assert.False(coalescer.TryRead(out _));
    }

    private static void FeedListener(DatagramTcpListener listener, bool ipv6, ushort sourcePort, ReadOnlySpan<byte> raw)
    {
        if (ipv6) listener.OnRawPacket6(TestHelpers.ClientIp6, sourcePort, raw);
        else listener.OnRawPacket(TestHelpers.ClientIp, sourcePort, raw);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Listener_SynGate_RefusesUnsignedSourcesButKeepsAdmittedPeers(bool ipv6)
    {
        byte[] psk = FixedPsk(27);
        ManualTimeProvider time = new();
        FakeTcpSynGate gate = new(psk, time);
        List<byte[]> sent = new();
        List<byte[]> unadmitted = new();
        DatagramTcpListenerOptions options = new()
        {
            TimeProvider = time,
            SynGate = gate,
            UnadmittedPacket = packet => unadmitted.Add(packet),
        };
        using DatagramTcpListener listener = ipv6
            ? DatagramTcpListener.CreateIpv6(DatagramTcpTestKit.ServerPort, 0x55000000, options, (packet, _) => sent.Add(packet.ToArray()))
            : new DatagramTcpListener(DatagramTcpTestKit.ServerPort, 0x55000000, options, (packet, _) => sent.Add(packet.ToArray()));

        DatagramTcpEndpoint uninvited = NewEndpoint(ipv6, 40010, 0xDEADBEEF);
        byte[] badSyn = uninvited.Open()!;
        FeedListener(listener, ipv6, 40010, badSyn);
        Assert.Empty(sent);
        Assert.Equal(badSyn, Assert.Single(unadmitted));
        Assert.Equal(0, listener.PeerCount);
        Assert.Equal(1, listener.StrangerCount);
        Assert.Equal(DatagramTcpState.SynSent, uninvited.State);
        Assert.False(uninvited.Established);
        Assert.Equal(0u, uninvited.ReceiveSequence);

        FeedListener(listener, ipv6, 40010, badSyn);
        Assert.Equal(2, unadmitted.Count);
        Assert.Equal(badSyn, unadmitted[1]);
        Assert.Empty(sent);
        Assert.Equal(1, listener.StrangerCount);

        byte[] unsolicitedAck = ipv6
            ? TestHelpers.BuildIpv6Packet(TcpFlags.Ack, 0x10101010, 0, srcPort: 40012, dstPort: listener.Port)
            : TestHelpers.BuildPacket(TcpFlags.Ack, 0x10101010, 0, srcPort: 40012, dstPort: listener.Port);
        FeedListener(listener, ipv6, 40012, unsolicitedAck);
        Assert.Equal(2, unadmitted.Count);
        Assert.Equal(1, listener.StrangerCount);
        Assert.Equal(0, listener.PeerCount);

        uint validIsn = FakeTcpSynToken.CreateInitialSequenceNumber(psk, time.GetUtcNow(), 0x4242);
        DatagramTcpEndpoint invited = NewEndpoint(ipv6, 40011, validIsn);
        byte[] syn = invited.Open()!;
        FeedListener(listener, ipv6, 40011, syn);
        byte[] synAck = Assert.Single(sent);
        (TcpFlags synAckFlags, uint _, byte[] synAckPayload) = ParsePacket(synAck);
        Assert.Equal(TcpFlags.Syn | TcpFlags.Ack, synAckFlags);
        Assert.Empty(synAckPayload);
        Assert.Equal(1, listener.PeerCount);
        Assert.Equal(1, listener.StrangerCount);
        Assert.Equal(2, unadmitted.Count);

        invited.OnPacket(synAck, out byte[]? ack, out _);
        Assert.NotNull(ack);
        Assert.True(invited.Established);
        gate.UpdateKeys([]);
        FeedListener(listener, ipv6, 40011, ack!);
        Assert.True(invited.TrySend("accepted-after-key-update"u8, out byte[]? data));
        FeedListener(listener, ipv6, 40011, data!);
        Assert.True(listener.TryReceive(out DatagramTcpDatagram? received));
        Assert.NotNull(received);
        Assert.Equal("accepted-after-key-update"u8.ToArray(), received.Payload);
        Assert.True(received.Push);
        Assert.Equal(ipv6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork, received.RemoteIPEndPoint.AddressFamily);
        Assert.Equal((ushort)40011, received.RemoteIPEndPoint.Port);
        Assert.Equal(1, listener.PeerCount);
        Assert.Single(sent);
        Assert.False(listener.TryReceive(out _));
    }

    [Fact]
    public void Listener_StrangerEntryExpires_AndAllowsALaterSignedSyn()
    {
        byte[] psk = FixedPsk(37);
        ManualTimeProvider time = new();
        List<byte[]> sent = new();
        List<byte[]> unadmitted = new();
        DatagramTcpListenerOptions options = new()
        {
            TimeProvider = time,
            PeerTtl = TimeSpan.FromSeconds(1),
            SweepInterval = TimeSpan.Zero,
            SynGate = new FakeTcpSynGate(psk, time),
            UnadmittedPacket = packet => unadmitted.Add(packet),
        };
        using DatagramTcpListener listener = new(443, 0x77000000, options, (packet, _) => sent.Add(packet.ToArray()));
        DatagramTcpEndpoint bad = NewEndpoint(ipv6: false, 40020, 0xBAD00001);
        byte[] badSyn = bad.Open()!;
        FeedListener(listener, false, 40020, badSyn);
        Assert.Single(unadmitted);
        Assert.Equal(1, listener.StrangerCount);
        time.Advance(TimeSpan.FromSeconds(2));
        uint validIsn = FakeTcpSynToken.CreateInitialSequenceNumber(psk, time.GetUtcNow(), 0x5151);
        DatagramTcpEndpoint good = NewEndpoint(ipv6: false, 40021, validIsn);
        byte[] goodSyn = good.Open()!;
        FeedListener(listener, false, 40021, goodSyn);
        Assert.Equal(TcpFlags.Syn | TcpFlags.Ack, ParsePacket(Assert.Single(sent)).Flags);
        Assert.Equal(1, listener.PeerCount);
        Assert.Equal(0, listener.StrangerCount);
        Assert.Single(unadmitted);
    }
}
