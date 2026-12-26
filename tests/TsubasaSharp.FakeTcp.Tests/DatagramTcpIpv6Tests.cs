using System.Net;
using System.Net.Sockets;
using TsubasaSharp.FakeTcp;
using Xunit;

namespace TsubasaSharp.FakeTcp.Tests;

/// <summary>Deterministic IPv6 coverage for the endpoint, listener, dialer and dial options.</summary>
public sealed class DatagramTcpIpv6Tests
{
    private static ParsedIpv6TcpPacket Parse(byte[] raw)
    {
        Assert.True(Ipv6Tcp.TryParse(raw, out ParsedIpv6TcpPacket parsed, out FakeTcpParseError error), error.ToString());
        return parsed;
    }

    [Fact]
    public void Endpoint_Ipv6_Handshake_Datagrams_SequenceAndFlowMetadata()
    {
        var client = new DatagramTcpEndpoint(TestHelpers.ClientIp6, 40000, TestHelpers.ServerIp6, 443, 0x11223344, isServer: false);
        var server = new DatagramTcpEndpoint(TestHelpers.ServerIp6, 443, TestHelpers.ClientIp6, 40000, 0x55667788, isServer: true);

        Assert.Equal(AddressFamily.InterNetworkV6, client.AddressFamily);
        Assert.Equal(new Ipv6EndPoint(TestHelpers.ClientIp6, 40000), client.LocalIpv6EndPoint);
        Assert.Equal(new Ipv6EndPoint(TestHelpers.ServerIp6, 443), client.RemoteIpv6EndPoint);
        Assert.Equal(AddressFamily.InterNetworkV6, client.LocalIPEndPoint.AddressFamily);
        Assert.Equal(TestHelpers.ClientIp6, Ipv6Address.FromIPAddress(client.LocalIPEndPoint.Address));
        Assert.Equal(AddressFamily.InterNetworkV6, client.RemoteIPEndPoint.AddressFamily);
        Assert.Equal(0x11223344u, client.InitialSequenceNumber);
        Assert.Throws<InvalidOperationException>(() => client.LocalEndPoint);
        Assert.Throws<InvalidOperationException>(() => client.RemoteEndPoint);
        Assert.Equal(DatagramTcpState.Init, client.State);

        byte[] syn = client.Open()!;
        ParsedIpv6TcpPacket synParsed = Parse(syn);
        Assert.Equal(TcpFlags.Syn, synParsed.Flags);
        Assert.Equal(TestHelpers.ClientIp6, synParsed.SourceAddress);
        Assert.Equal(TestHelpers.ServerIp6, synParsed.DestinationAddress);
        Assert.Equal((ushort)40000, synParsed.SourcePort);
        Assert.Equal((ushort)443, synParsed.DestinationPort);
        Assert.Equal(0x11223344u, synParsed.SequenceNumber);
        Assert.Equal(0u, synParsed.AcknowledgmentNumber);
        Assert.Equal(Ipv6Tcp.Ipv6HeaderLength, synParsed.IpHeaderLength);
        Assert.Equal(synParsed.TcpHeaderLength + Ipv6Tcp.Ipv6HeaderLength, synParsed.TotalLength);
        Assert.True(synParsed.Options.Length > 0);
        Assert.Equal(0, synParsed.Payload.Length);
        Assert.Equal(0, synParsed.TrafficClass);
        Assert.NotEqual(0u, synParsed.FlowLabel);
        Assert.Equal(128, synParsed.HopLimit);
        Assert.True(synParsed.Window > 0);
        uint synFlowLabel = synParsed.FlowLabel;

        server.OnPacket(syn, out byte[]? synAck, out byte[]? datagram);
        Assert.Null(datagram);
        byte[] synAckBytes = Assert.IsType<byte[]>(synAck);
        ParsedIpv6TcpPacket synAckParsed = Parse(synAckBytes);
        Assert.Equal(TcpFlags.Syn | TcpFlags.Ack, synAckParsed.Flags);
        Assert.Equal(TestHelpers.ServerIp6, synAckParsed.SourceAddress);
        Assert.Equal(TestHelpers.ClientIp6, synAckParsed.DestinationAddress);
        Assert.Equal(0x55667788u, synAckParsed.SequenceNumber);
        Assert.Equal(unchecked(0x11223344u + 1u), synAckParsed.AcknowledgmentNumber);
        Assert.NotEqual(0u, synAckParsed.FlowLabel);
        Assert.NotEqual(synFlowLabel, synAckParsed.FlowLabel);
        Assert.Equal(64, synAckParsed.HopLimit);
        Assert.True(synAckParsed.Options.Length > 0);
        uint synAckFlowLabel = synAckParsed.FlowLabel;

        client.OnPacket(synAckBytes, out byte[]? ack, out datagram);
        Assert.Null(datagram);
        byte[] ackBytes = Assert.IsType<byte[]>(ack);
        ParsedIpv6TcpPacket ackParsed = Parse(ackBytes);
        Assert.Equal(TcpFlags.Ack, ackParsed.Flags);
        Assert.Equal(unchecked(0x11223344u + 1u), ackParsed.SequenceNumber);
        Assert.Equal(unchecked(0x55667788u + 1u), ackParsed.AcknowledgmentNumber);
        Assert.Equal(synFlowLabel, ackParsed.FlowLabel);
        Assert.Equal(128, ackParsed.HopLimit);
        Assert.True(client.Established);
        Assert.False(server.Established);

        server.OnPacket(ackBytes, out byte[]? reply, out datagram);
        Assert.Null(reply);
        Assert.Null(datagram);
        Assert.True(server.Established);

        byte[] payload = "ipv6-datagram-payload"u8.ToArray();
        Assert.Throws<ArgumentException>(() => client.TrySend(ReadOnlySpan<byte>.Empty, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => client.TrySend(new byte[Ipv6Tcp.MaxPayload + 1], out _));
        Assert.True(client.TrySend(payload, out byte[]? dataBytes));
        ParsedIpv6TcpPacket dataParsed = Parse(dataBytes!);
        Assert.Equal(TcpFlags.Psh | TcpFlags.Ack, dataParsed.Flags);
        Assert.Equal(unchecked(0x11223344u + 1u), dataParsed.SequenceNumber);
        Assert.Equal(unchecked(0x55667788u + 1u), dataParsed.AcknowledgmentNumber);
        Assert.Equal(payload, dataParsed.Payload.ToArray());
        Assert.Equal(synFlowLabel, dataParsed.FlowLabel);
        Assert.Equal(128, dataParsed.HopLimit);
        Assert.Equal(0, dataParsed.TrafficClass);

        server.OnPacket(dataBytes!, out reply, out datagram);
        Assert.Null(reply);
        Assert.Equal(payload, datagram);
        Assert.Equal(unchecked(0x11223344u + 1u + (uint)payload.Length), server.ReceiveSequence);

        byte[] echo = "echo-ipv6"u8.ToArray();
        Assert.True(server.TrySend(echo, out byte[]? echoBytes));
        ParsedIpv6TcpPacket echoParsed = Parse(echoBytes!);
        Assert.Equal(TcpFlags.Psh | TcpFlags.Ack, echoParsed.Flags);
        Assert.Equal(unchecked(0x55667788u + 1u), echoParsed.SequenceNumber);
        Assert.Equal(unchecked(0x11223344u + 1u + (uint)payload.Length), echoParsed.AcknowledgmentNumber);
        Assert.Equal(synAckFlowLabel, echoParsed.FlowLabel);
        Assert.Equal(64, echoParsed.HopLimit);
        client.OnPacket(echoBytes!, out reply, out datagram);
        Assert.Null(reply);
        Assert.Equal(echo, datagram);
        Assert.Equal(unchecked(0x55667788u + 1u + (uint)echo.Length), client.ReceiveSequence);

        byte[] resetBytes = client.Close()!;
        ParsedIpv6TcpPacket resetParsed = Parse(resetBytes);
        Assert.Equal(TcpFlags.Rst | TcpFlags.Ack, resetParsed.Flags);
        Assert.Equal(unchecked(0x11223344u + 1u + (uint)payload.Length), resetParsed.SequenceNumber);
        Assert.Equal(unchecked(0x55667788u + 1u + (uint)echo.Length), resetParsed.AcknowledgmentNumber);
        Assert.Equal(128, resetParsed.HopLimit);
        Assert.Null(client.Close());
        Assert.Equal(DatagramTcpState.Closed, client.State);

        // An IPv4 packet with the same ports is not accepted by an IPv6 endpoint.
        var v6Server = new DatagramTcpEndpoint(TestHelpers.ServerIp6, 443, TestHelpers.ClientIp6, 40000, 2, isServer: true);
        byte[] v4Syn = TestHelpers.BuildPacket(TcpFlags.Syn, 1, 0, srcPort: 40000, dstPort: 443, fromClient: true);
        v6Server.OnPacket(v4Syn, out reply, out datagram);
        Assert.Equal(DatagramTcpState.Init, v6Server.State);
        Assert.Null(reply);
        Assert.Null(datagram);
    }

    [Fact]
    public void Listener_Ipv6_InMemory_AcceptsPeer_ExchangesDatagrams_FiltersFamily_AndClosesPeer()
    {
        List<byte[]> sent = new();
        using DatagramTcpListener listener = DatagramTcpListener.CreateIpv6(
            443,
            0x55667788,
            new DatagramTcpListenerOptions(),
            (packet, _) => sent.Add(packet.ToArray()));
        Assert.Throws<ArgumentNullException>(() => DatagramTcpListener.CreateIpv6(443, 1, null!, (_, _) => { }));
        Assert.Throws<ArgumentNullException>(() => DatagramTcpListener.CreateIpv6(443, 1, new DatagramTcpListenerOptions(), null!));

        var client = new DatagramTcpEndpoint(TestHelpers.ClientIp6, 40000, TestHelpers.ServerIp6, 443, 0x11223344, isServer: false);
        byte[] syn = client.Open()!;
        listener.OnRawPacket6(TestHelpers.ClientIp6, 40000, syn);
        Assert.Single(sent);
        ParsedIpv6TcpPacket synAckParsed = Parse(sent[0]);
        Assert.Equal(TcpFlags.Syn | TcpFlags.Ack, synAckParsed.Flags);
        Assert.Equal(TestHelpers.ServerIp6, synAckParsed.SourceAddress);
        Assert.Equal(TestHelpers.ClientIp6, synAckParsed.DestinationAddress);
        Assert.Equal((ushort)443, synAckParsed.SourcePort);
        Assert.Equal((ushort)40000, synAckParsed.DestinationPort);
        Assert.Equal(1, listener.PeerCount);
        Assert.Equal(1, listener.Statistics.PacketsReceived);
        Assert.Equal(1, listener.Statistics.PacketsSent);

        client.OnPacket(sent[0], out byte[]? ack, out _);
        listener.OnPacket(ack!);
        Assert.True(client.Established);
        Assert.Single(sent); // the third handshake packet produces no listener reply

        byte[] payload = "listener-ipv6-hello"u8.ToArray();
        Assert.True(client.TrySend(payload, out byte[]? dataBytes));
        listener.OnPacket(dataBytes!);
        Assert.True(listener.TryReceive(out DatagramTcpDatagram? received));
        Assert.NotNull(received);
        Assert.Equal(AddressFamily.InterNetworkV6, received!.AddressFamily);
        Assert.Equal(payload, received.Payload);
        Assert.Equal(payload.Length, received.Length);
        Assert.Equal(new Ipv6EndPoint(TestHelpers.ClientIp6, 40000), received.RemoteIpv6EndPoint);
        Assert.Equal(new IPEndPoint(TestHelpers.ClientIp6.ToIPAddress(), 40000), received.RemoteIPEndPoint);
        Assert.Throws<InvalidOperationException>(() => received.RemoteEndPoint);
        Assert.False(listener.TryReceive(out _));

        byte[] echo = "listener-echo"u8.ToArray();
        Assert.True(listener.SendTo(new Ipv6EndPoint(TestHelpers.ClientIp6, 40000), echo));
        Assert.Equal(2, sent.Count);
        ParsedIpv6TcpPacket echoParsed = Parse(sent[1]);
        Assert.Equal(TcpFlags.Psh | TcpFlags.Ack, echoParsed.Flags);
        Assert.Equal(echo, echoParsed.Payload.ToArray());
        client.OnPacket(sent[1], out byte[]? reply, out byte[]? datagram);
        Assert.Null(reply);
        Assert.Equal(echo, datagram);

        byte[] echo2 = "listener-echo-through-ipendpoint"u8.ToArray();
        Assert.True(listener.SendTo(new IPEndPoint(TestHelpers.ClientIp6.ToIPAddress(), 40000), echo2));
        client.OnPacket(sent[2], out reply, out datagram);
        Assert.Equal(echo2, datagram);

        // Wrong family, unknown peer, malformed payload sizes and cross-family close do not affect the IPv6 peer.
        Assert.False(listener.SendTo(new Ipv4EndPoint(TestHelpers.ClientIp, 40000), "wrong-family"u8));
        Assert.False(listener.SendTo(new IPEndPoint(IPAddress.Parse("10.0.0.1"), 40000), "wrong-family"u8));
        Assert.False(listener.ClosePeer(new Ipv4EndPoint(TestHelpers.ClientIp, 40000)));
        Assert.False(listener.ClosePeer(new Ipv6EndPoint(TestHelpers.ClientIp6, 40001)));
        Assert.False(listener.ClosePeer(new IPEndPoint(IPAddress.Parse("10.0.0.1"), 40000)));
        Assert.Throws<ArgumentException>(() => listener.SendTo(new Ipv6EndPoint(TestHelpers.ClientIp6, 40000), ReadOnlySpan<byte>.Empty));
        Assert.Throws<ArgumentOutOfRangeException>(() => listener.SendTo(new Ipv6EndPoint(TestHelpers.ClientIp6, 40000), new byte[Ipv6Tcp.MaxPayload + 1]));
        listener.OnPacket(TestHelpers.BuildPacket(TcpFlags.Syn, 9, 0, srcPort: 55555, dstPort: 443, fromClient: true));
        listener.OnPacket(TestHelpers.BuildIpv6Packet(TcpFlags.Ack, 9, 0, srcPort: 55555, dstPort: 443, fromClient: true));
        listener.OnPacket(TestHelpers.BuildIpv6Packet(TcpFlags.Syn, 9, 0, srcPort: 55555, dstPort: 444, fromClient: true));
        Assert.Equal(1, listener.PeerCount);
        Assert.Equal(3, sent.Count);

        Assert.True(listener.ClosePeer(new Ipv6EndPoint(TestHelpers.ClientIp6, 40000)));
        Assert.Equal(0, listener.PeerCount);
        Assert.Equal(4, sent.Count);
        ParsedIpv6TcpPacket resetParsed = Parse(sent[3]);
        Assert.Equal(TcpFlags.Rst | TcpFlags.Ack, resetParsed.Flags);
        // The listener advances its initial sequence number before assigning the peer ISN.
        Assert.Equal(unchecked(0x55667788u + 0x01000000u + 1u + (uint)echo.Length + (uint)echo2.Length), resetParsed.SequenceNumber);
        client.OnPacket(sent[3], out reply, out datagram);
        Assert.True(client.ClosedByReset);
        Assert.False(listener.ClosePeer(new Ipv6EndPoint(TestHelpers.ClientIp6, 40000)));
        Assert.Null(listener.ReceiveError);
        Assert.Null(listener.CleanupError);
    }

    [Fact]
    public async Task Connection_Dial_Ipv6_WithSocketFactory6_Handshakes_RoundTrips_AndReleases()
    {
        var server = new DatagramTcpEndpoint(TestHelpers.ServerIp6, 443, TestHelpers.ClientIp6, 40000, 0x55667788, isServer: true);
        var socket = new FakeRawTcpSocket6();
        List<byte[]> serverDatagrams = new();
        socket.SendHandler = (packet, destination) =>
        {
            Assert.Equal(TestHelpers.ServerIp6, destination);
            server.OnPacket(packet, out byte[]? reply, out byte[]? datagram);
            if (datagram is not null)
                serverDatagrams.Add(datagram);
            if (reply is not null)
                socket.Deliver(reply, TestHelpers.ServerIp6, 443);
        };
        DatagramTcpConnectionOptions options = new()
        {
            LocalIPAddress = TestHelpers.ClientIp6.ToIPAddress(),
            LocalPort = 40000,
            HandshakeRetryInterval = TimeSpan.FromMilliseconds(50),
            SocketFactory6 = (port, address) =>
            {
                Assert.Equal((ushort)40000, port);
                Assert.Equal(TestHelpers.ClientIp6, address);
                return socket;
            },
        };
        using DatagramTcpConnection connection = DatagramTcpConnection.Dial(
            new Ipv6EndPoint(TestHelpers.ServerIp6, 443),
            TimeSpan.FromSeconds(5),
            0x11223344,
            options);

        Assert.True(connection.IsEstablished);
        Assert.True(server.Established);
        Assert.Equal(AddressFamily.InterNetworkV6, connection.AddressFamily);
        Assert.Equal(new Ipv6EndPoint(TestHelpers.ClientIp6, 40000), connection.LocalIpv6EndPoint);
        Assert.Equal(new Ipv6EndPoint(TestHelpers.ServerIp6, 443), connection.RemoteIpv6EndPoint);
        Assert.Equal(AddressFamily.InterNetworkV6, connection.LocalIPEndPoint.AddressFamily);
        Assert.Equal(AddressFamily.InterNetworkV6, connection.RemoteIPEndPoint.AddressFamily);
        Assert.Equal((ushort)40000, connection.LocalIPEndPoint.Port);
        Assert.Throws<InvalidOperationException>(() => connection.LocalEndPoint);
        Assert.Throws<InvalidOperationException>(() => connection.RemoteEndPoint);
        Assert.True(socket.IsStarted);
        Assert.Equal(0, connection.Statistics.HandshakeRetransmissions);
        Assert.Equal(2, socket.SentPackets.Count);
        ParsedIpv6TcpPacket synParsed = Parse(socket.SentPackets[0]);
        Assert.Equal(TcpFlags.Syn, synParsed.Flags);
        Assert.Equal(0x11223344u, synParsed.SequenceNumber);
        Assert.Equal(128, synParsed.HopLimit);
        Assert.NotEqual(0u, synParsed.FlowLabel);
        ParsedIpv6TcpPacket ackParsed = Parse(socket.SentPackets[1]);
        Assert.Equal(TcpFlags.Ack, ackParsed.Flags);
        Assert.Equal(unchecked(0x11223344u + 1u), ackParsed.SequenceNumber);
        Assert.Equal(unchecked(0x55667788u + 1u), ackParsed.AcknowledgmentNumber);

        byte[] payload = "dial-ipv6-payload"u8.ToArray();
        Assert.Equal(payload.Length, connection.Send(payload));
        Assert.Equal(payload, Assert.Single(serverDatagrams));
        Assert.Equal(3, socket.SentPackets.Count);
        ParsedIpv6TcpPacket dataParsed = Parse(socket.SentPackets[2]);
        Assert.Equal(TcpFlags.Psh | TcpFlags.Ack, dataParsed.Flags);
        Assert.Equal(unchecked(0x11223344u + 1u), dataParsed.SequenceNumber);
        Assert.Equal(payload, dataParsed.Payload.ToArray());
        Assert.Equal(synParsed.FlowLabel, dataParsed.FlowLabel);

        byte[] echo = "server-echo-ipv6"u8.ToArray();
        Assert.True(server.TrySend(echo, out byte[]? echoPacket));
        socket.Deliver(echoPacket!, TestHelpers.ServerIp6, 443);
        byte[] got = await connection.ReceiveAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(echo, got);
        Assert.Equal(unchecked(0x55667788u + 1u + (uint)echo.Length), connection.ReceiveSequence);

        connection.Close();
        Assert.True(server.ClosedByReset);
        Assert.True(connection.IsClosed);
        Assert.Equal(4, socket.SentPackets.Count);
        ParsedIpv6TcpPacket resetParsed = Parse(socket.SentPackets[3]);
        Assert.Equal(TcpFlags.Rst | TcpFlags.Ack, resetParsed.Flags);
        Assert.Equal(1, socket.DisposeCount);
        connection.Dispose();
        Assert.Equal(1, socket.DisposeCount);
        Assert.Equal(4, socket.SentPackets.Count);
        Assert.Null(connection.ReceiveError);
        Assert.Null(connection.CleanupError);
    }

    [Fact]
    public async Task Connection_Dial_Ipv6_TransportClosedDuringHandshake_FailsWithTransportErrorAndReleases()
    {
        ManualTimeProvider time = new();
        FakeRawTcpSocket6 socket = new();
        socket.SendHandler = (_, _) => { };
        DatagramTcpConnectionOptions options = new()
        {
            LocalIPAddress = TestHelpers.ClientIp6.ToIPAddress(),
            LocalPort = 40000,
            HandshakeRetryInterval = TimeSpan.FromSeconds(10),
            TimeProvider = time,
            SocketFactory6 = (_, _) => socket,
        };
        Task<DatagramTcpConnection> dialing = Task.Run(() => DatagramTcpConnection.Dial(
            new Ipv6EndPoint(TestHelpers.ServerIp6, 443), TimeSpan.FromSeconds(30), 0x11223344, options));
        Assert.True(SpinWait.SpinUntil(() => socket.SentPackets.Count >= 1, TimeSpan.FromSeconds(5)));
        Assert.True(SpinWait.SpinUntil(() => time.PendingTimerCount > 0, TimeSpan.FromSeconds(5)));
        IOException failure = new("raw IPv6 receive exploded");
        socket.SimulateTransportClosed(failure);
        IOException error = await Assert.ThrowsAsync<IOException>(() => dialing.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("transport failed", error.Message, StringComparison.Ordinal);
        Assert.Contains("raw IPv6 receive exploded", error.Message, StringComparison.Ordinal);
        Assert.Same(failure, error.InnerException);
        Assert.True(socket.IsClosed);
        Assert.Equal(1, socket.DisposeCount);
    }

    [Fact]
    public void Dial_Ipv6_RejectsMismatchedOptionsAndMappedEndpoints_BeforeCreatingASocket()
    {
        int factoryCalls = 0;
        var socket = new FakeRawTcpSocket6();
        Ipv6EndPoint server = new(TestHelpers.ServerIp6, 443);
        DatagramTcpConnectionOptions FactoryOptions() => new()
        {
            LocalIPAddress = TestHelpers.ClientIp6.ToIPAddress(),
            LocalPort = 40000,
            SocketFactory6 = (_, _) =>
            {
                factoryCalls++;
                return socket;
            },
        };

        Assert.Throws<ArgumentOutOfRangeException>(() => DatagramTcpConnection.Dial(server, TimeSpan.Zero, 1, FactoryOptions()));
        Assert.Throws<ArgumentOutOfRangeException>(() => DatagramTcpConnection.Dial(new Ipv6EndPoint(TestHelpers.ServerIp6, 0), TimeSpan.FromSeconds(1), 1, FactoryOptions()));
        Assert.Throws<ArgumentException>(() => DatagramTcpConnection.Dial(
            new Ipv6EndPoint(Ipv6Address.Parse("::ffff:10.0.0.2"), 443), TimeSpan.FromSeconds(1), 1, FactoryOptions()));

        DatagramTcpConnectionOptions withLocalAddress = FactoryOptions() with { LocalAddress = TestHelpers.ClientIp, LocalIPAddress = null };
        ArgumentException localAddressError = Assert.Throws<ArgumentException>(() => DatagramTcpConnection.Dial(server, TimeSpan.FromSeconds(1), 1, withLocalAddress));
        Assert.Contains("LocalAddress", localAddressError.Message);

        DatagramTcpConnectionOptions bothAddresses = FactoryOptions() with { LocalAddress = TestHelpers.ClientIp };
        Assert.Throws<ArgumentException>(() => DatagramTcpConnection.Dial(server, TimeSpan.FromSeconds(1), 1, bothAddresses));

        DatagramTcpConnectionOptions ipv4Local = FactoryOptions() with { LocalIPAddress = IPAddress.Parse("10.0.0.1") };
        ArgumentException ipv4LocalError = Assert.Throws<ArgumentException>(() => DatagramTcpConnection.Dial(server, TimeSpan.FromSeconds(1), 1, ipv4Local));
        Assert.Contains("IPv6", ipv4LocalError.Message);

        DatagramTcpConnectionOptions mappedLocal = FactoryOptions() with { LocalIPAddress = IPAddress.Parse("::ffff:10.0.0.1") };
        ArgumentException mappedLocalError = Assert.Throws<ArgumentException>(() => DatagramTcpConnection.Dial(server, TimeSpan.FromSeconds(1), 1, mappedLocal));
        Assert.Contains("mapped", mappedLocalError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, factoryCalls);
    }

    [Fact]
    public void CapabilityProbe_IsPerAddressFamily_AndRejectsOtherFamilies()
    {
        FakeTcpCapability v4 = FakeTcpCapabilities.Probe();
        FakeTcpCapability v6 = FakeTcpCapabilities.Probe(AddressFamily.InterNetworkV6);
        Assert.Same(v4, FakeTcpCapabilities.Probe());
        Assert.Same(v6, FakeTcpCapabilities.Probe(AddressFamily.InterNetworkV6));
        Assert.Same(v6, FakeTcpCapabilities.ProbeIpv6());
        Assert.Equal(AddressFamily.InterNetwork, v4.AddressFamily);
        Assert.Equal(AddressFamily.InterNetworkV6, v6.AddressFamily);
        Assert.NotEqual(string.Empty, v4.Detail);
        Assert.NotEqual(string.Empty, v6.Detail);
        if (v4.Supported)
            Assert.True(FakeTcpPlatform.Supports(AddressFamily.InterNetwork));
        if (v6.Supported)
            Assert.True(FakeTcpPlatform.Supports(AddressFamily.InterNetworkV6));
        Assert.False(FakeTcpPlatform.Supports(AddressFamily.Unix));
        Assert.Throws<ArgumentOutOfRangeException>(() => FakeTcpCapabilities.Probe(AddressFamily.Unix));
        Assert.Throws<ArgumentOutOfRangeException>(() => FakeTcpCapabilities.Probe((AddressFamily)(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => RstDropRule.Acquire(4433, AddressFamily.Unix));
    }
}
