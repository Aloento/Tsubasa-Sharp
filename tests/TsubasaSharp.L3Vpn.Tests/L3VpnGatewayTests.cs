using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Xunit;

namespace TsubasaSharp.L3Vpn.Tests;

internal sealed class GatewayTestConnection : IAsyncDisposable
{
    private GatewayTestConnection(TestStreamPair pair, L3VpnClientSession client, Task server)
    {
        Pair = pair;
        Client = client;
        Server = server;
    }

    public TestStreamPair Pair { get; }
    public L3VpnClientSession Client { get; }
    public Task Server { get; }

    public static L3VpnClientOptions DefaultClient => new()
    {
        IPv4Address = L3VpnTestPackets.ClientV4,
        IPv6Address = L3VpnTestPackets.ClientV6,
        Mtu = 1400,
    };

    public static async Task<GatewayTestConnection> ConnectAsync(L3VpnGateway gateway, L3VpnClientOptions? options = null, CancellationToken cancellationToken = default)
    {
        TestStreamPair pair = await TestStreamPair.CreateAsync();
        Task server = gateway.RunSessionAsync(pair.Server, cancellationToken);
        try
        {
            L3VpnClientSession client = await L3VpnClientSession.ConnectAsync(pair.Client, options ?? DefaultClient, cancellationToken);
            return new GatewayTestConnection(pair, client, server);
        }
        catch
        {
            try { await server.WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception) { }
            await pair.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Client.CloseAsync();
        try { await Server.WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception) { }
        await Pair.DisposeAsync();
    }
}

public sealed class L3VpnGatewayTests
{
    private static L3VpnGatewayOptions CreateOptions(int mtu = 1200, int maxSessions = 64, int maxPacketBytes = 65575, bool enableEcho = true) => new()
    {
        ClientNetworks = [L3VpnCidr.Parse("10.0.0.0/24"), L3VpnCidr.Parse("fd00::/64")],
        AllowedNetworks = [L3VpnCidr.Parse("203.0.113.0/24"), L3VpnCidr.Parse("2001:db8::/32"), L3VpnCidr.Parse("10.0.0.0/24"), L3VpnCidr.Parse("fd00::/64")],
        LocalAddresses = [L3VpnTestPackets.GatewayV4, L3VpnTestPackets.GatewayV6],
        Mtu = mtu,
        MaxSessions = maxSessions,
        MaxPacketBytes = maxPacketBytes,
        EnableIcmpEcho = enableEcho,
    };

    [Fact]
    public async Task Gateway_NegotiatesMtuAndForwardsIpv4UdpWithReturnTraffic()
    {
        var forwarder = new RecordingL3VpnForwarder();
        await using var gateway = new L3VpnGateway(CreateOptions(maxPacketBytes: 2000), forwarder);
        await using var connection = await GatewayTestConnection.ConnectAsync(gateway);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        Assert.Equal(1200, connection.Client.Mtu);
        Assert.Equal(2000, connection.Client.MaxPacketBytes);
        Assert.Equal(L3VpnTestPackets.ClientV4, connection.Client.IPv4Address);
        Assert.Equal(L3VpnTestPackets.ClientV6, connection.Client.IPv6Address);

        byte[] request = L3VpnTestPackets.Udp(L3VpnTestPackets.ClientV4, 5000, L3VpnTestPackets.ServerV4, 5353, "hello"u8, hopLimit: 64);
        Assert.True(await connection.Client.SendPacketAsync(request, cts.Token));
        await L3VpnTestWait.UntilAsync(() => forwarder.Packets.Length == 1, "forwarded IPv4 UDP request");
        var forwarded = forwarder.Packets[0];
        Assert.Equal(L3VpnTestPackets.ServerV4, forwarded.Parsed.Destination);
        Assert.Equal(L3VpnTestPackets.ClientV4, forwarded.Parsed.Source);
        Assert.Equal(63, forwarded.Parsed.HopLimit);
        Assert.Equal(17, forwarded.Parsed.Protocol);
        Assert.Equal(request.Length, forwarded.Packet.Length);
        Assert.Equal("hello"u8.ToArray(), forwarded.Packet.AsSpan(forwarded.Parsed.TransportOffset + 8).ToArray());
        Assert.Equal(5000, BinaryPrimitives.ReadUInt16BigEndian(forwarded.Packet.AsSpan(forwarded.Parsed.TransportOffset)));
        Assert.Equal(5353, BinaryPrimitives.ReadUInt16BigEndian(forwarded.Packet.AsSpan(forwarded.Parsed.TransportOffset + 2)));
        Assert.True(L3VpnPacketCodec.TryParse(forwarded.Packet, out _, out _));

        byte[] reply = L3VpnTestPackets.Udp(L3VpnTestPackets.ServerV4, 5353, L3VpnTestPackets.ClientV4, 5000, "world"u8);
        Assert.True(await forwarded.ReturnPath.TrySendPacketAsync(reply, cts.Token));
        Assert.Equal(reply, await connection.Client.ReadPacketAsync(cts.Token));
        await L3VpnTestWait.UntilAsync(() => gateway.GetSnapshot().PacketsOut == 1, "packet-out statistics after forwarded reply");

        L3VpnGatewaySnapshot snapshot = gateway.GetSnapshot();
        Assert.Equal(1, snapshot.ActiveSessions);
        Assert.Equal(1, snapshot.TotalSessions);
        Assert.Equal(1, snapshot.PacketsIn);
        Assert.Equal(request.Length, snapshot.BytesIn);
        Assert.Equal(1, snapshot.PacketsOut);
        Assert.Equal(reply.Length, snapshot.BytesOut);
        Assert.Equal(1, snapshot.Forwarded);
        Assert.Equal(0, snapshot.RejectedPackets);
        Assert.Equal(0, snapshot.ProtocolErrors);

        await connection.Client.CloseAsync();
        await connection.Server.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(forwarded.ReturnPath.IsAccepting);
        Assert.False(gateway.TryGetReturnPath(L3VpnTestPackets.ClientV4, out _));
        Assert.False(gateway.TryGetReturnPath(L3VpnTestPackets.ClientV6, out _));
        Assert.False(await forwarded.ReturnPath.TrySendPacketAsync(reply));
        snapshot = gateway.GetSnapshot();
        Assert.Equal(0, snapshot.ActiveSessions);
        Assert.True(snapshot.ReturnDrops >= 1);
    }

    [Fact]
    public async Task Gateway_ForwardsIpv6UdpAndAnswersIcmpEchoForLocalAddresses()
    {
        var forwarder = new RecordingL3VpnForwarder();
        await using var gateway = new L3VpnGateway(CreateOptions(), forwarder);
        await using var connection = await GatewayTestConnection.ConnectAsync(gateway);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        byte[] request6 = L3VpnTestPackets.Udp(L3VpnTestPackets.ClientV6, 5001, L3VpnTestPackets.ServerV6, 53, "six"u8, hopLimit: 64);
        Assert.True(await connection.Client.SendPacketAsync(request6, cts.Token));
        await L3VpnTestWait.UntilAsync(() => forwarder.Packets.Length == 1, "forwarded IPv6 UDP request");
        L3VpnPacket parsed6 = forwarder.Packets[0].Parsed;
        Assert.Equal(AddressFamily.InterNetworkV6, parsed6.AddressFamily);
        Assert.Equal(63, parsed6.HopLimit);
        Assert.Equal(17, parsed6.Protocol);
        Assert.Equal(L3VpnTestPackets.ServerV6, parsed6.Destination);

        byte[] echo4 = L3VpnTestPackets.IcmpEcho(L3VpnTestPackets.ClientV4, L3VpnTestPackets.GatewayV4, 7, 11, "ping4"u8);
        Assert.True(await connection.Client.SendPacketAsync(echo4, cts.Token));
        byte[] reply4 = (await connection.Client.ReadPacketAsync(cts.Token))!;
        Assert.True(L3VpnPacketCodec.TryParse(reply4, out L3VpnPacket echo4Reply, out string? error), error);
        Assert.Equal(L3VpnTestPackets.GatewayV4, echo4Reply.Source);
        Assert.Equal(L3VpnTestPackets.ClientV4, echo4Reply.Destination);
        Assert.Equal(0, reply4[echo4Reply.TransportOffset]);
        Assert.Equal(64, echo4Reply.HopLimit);
        Assert.Equal("ping4"u8.ToArray(), reply4.AsSpan(echo4Reply.TransportOffset + 8).ToArray());

        byte[] echo6 = L3VpnTestPackets.IcmpEcho(L3VpnTestPackets.ClientV6, L3VpnTestPackets.GatewayV6, 9, 12, "ping6"u8);
        Assert.True(await connection.Client.SendPacketAsync(echo6, cts.Token));
        byte[] reply6 = (await connection.Client.ReadPacketAsync(cts.Token))!;
        Assert.True(L3VpnPacketCodec.TryParse(reply6, out L3VpnPacket echo6Reply, out error), error);
        Assert.Equal(L3VpnTestPackets.GatewayV6, echo6Reply.Source);
        Assert.Equal(L3VpnTestPackets.ClientV6, echo6Reply.Destination);
        Assert.Equal(58, echo6Reply.Protocol);
        Assert.Equal(129, reply6[echo6Reply.TransportOffset]);
        Assert.Equal(64, echo6Reply.HopLimit);
        Assert.Equal("ping6"u8.ToArray(), reply6.AsSpan(echo6Reply.TransportOffset + 8).ToArray());
        await L3VpnTestWait.UntilAsync(() => gateway.GetSnapshot().PacketsOut == 2, "packet-out statistics after both echo replies");

        L3VpnGatewaySnapshot snapshot = gateway.GetSnapshot();
        Assert.Equal(1, snapshot.Forwarded);
        Assert.Equal(2, snapshot.EchoReplies);
        Assert.Equal(2, snapshot.PacketsOut);
        Assert.Equal(0, snapshot.DroppedPackets);
        Assert.Equal(0, snapshot.RejectedPackets);
    }

    [Fact]
    public async Task Gateway_WithEchoDisabled_DropsLocalIcmpEchoWithoutForwarding()
    {
        var forwarder = new RecordingL3VpnForwarder();
        await using var gateway = new L3VpnGateway(CreateOptions(enableEcho: false), forwarder);
        await using var connection = await GatewayTestConnection.ConnectAsync(gateway);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        byte[] echo = L3VpnTestPackets.IcmpEcho(L3VpnTestPackets.ClientV4, L3VpnTestPackets.GatewayV4, 1, 1, "no-reply"u8);
        Assert.True(await connection.Client.SendPacketAsync(echo, cts.Token));
        await L3VpnTestWait.UntilAsync(() => gateway.GetSnapshot().DroppedPackets == 1, "dropped local echo");
        Assert.Empty(forwarder.Packets);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { await connection.Client.ReadPacketAsync(cts.Token); });
        Assert.Equal(0, gateway.GetSnapshot().EchoReplies);
    }

    [Fact]
    public async Task ReturnPath_RejectsWrongOwnerSpoofedSourceOversizeAndMalformed()
    {
        var forwarder = new RecordingL3VpnForwarder();
        await using var gateway = new L3VpnGateway(CreateOptions(maxPacketBytes: 1500), forwarder);
        await using var connection = await GatewayTestConnection.ConnectAsync(gateway);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.True(gateway.TryGetReturnPath(L3VpnTestPackets.ClientV4, out IL3VpnReturnPath? path));
        Assert.NotNull(path);
        Assert.Same(path, GetPath(gateway, L3VpnTestPackets.ClientV6));
        Assert.False(gateway.TryGetReturnPath(L3VpnTestPackets.OtherClientV4, out _));

        byte[] wrongOwner = L3VpnTestPackets.Udp(L3VpnTestPackets.ServerV4, 53, L3VpnTestPackets.OtherClientV4, 5000, "x"u8);
        Assert.False(await path!.TrySendPacketAsync(wrongOwner, cts.Token));

        byte[] spoofSource = L3VpnTestPackets.Udp(IPAddress.Parse("192.0.2.77"), 53, L3VpnTestPackets.ClientV4, 5000, "x"u8);
        Assert.False(await path.TrySendPacketAsync(spoofSource, cts.Token));

        byte[] multicastSource = L3VpnTestPackets.RawIpv4(IPAddress.Parse("224.0.0.1"), L3VpnTestPackets.ClientV4, 17, new byte[20]);
        Assert.False(await path.TrySendPacketAsync(multicastSource, cts.Token));

        Assert.False(await path.TrySendPacketAsync(new byte[20], cts.Token));

        byte[] oversized = L3VpnTestPackets.Udp(L3VpnTestPackets.ServerV4, 53, L3VpnTestPackets.ClientV4, 5000, new byte[1480]);
        Assert.True(oversized.Length > 1500);
        Assert.False(await path.TrySendPacketAsync(oversized, cts.Token));

        byte[] valid6 = L3VpnTestPackets.Udp(L3VpnTestPackets.ServerV6, 53, L3VpnTestPackets.ClientV6, 5001, "ok"u8);
        Assert.True(await path.TrySendPacketAsync(valid6, cts.Token));
        Assert.Equal(valid6, await connection.Client.ReadPacketAsync(cts.Token));
        byte[] echoReply = [];
        Assert.True(L3VpnPacketCodec.TryCreateIcmpEchoReply(L3VpnTestPackets.IcmpEcho(L3VpnTestPackets.ClientV4, L3VpnTestPackets.GatewayV4, 2, 3, "local"u8), out echoReply));
        byte[] localEchoReply = echoReply;
        Assert.True(await path.TrySendPacketAsync(localEchoReply, cts.Token));
        Assert.Equal(localEchoReply, await connection.Client.ReadPacketAsync(cts.Token));

        L3VpnGatewaySnapshot snapshot = gateway.GetSnapshot();
        Assert.Equal(2, snapshot.PacketsOut);
        Assert.Equal(5, snapshot.ReturnDrops);
        Assert.Equal(0, snapshot.Forwarded);
    }

    private static IL3VpnReturnPath GetPath(L3VpnGateway gateway, IPAddress address)
    {
        Assert.True(gateway.TryGetReturnPath(address, out IL3VpnReturnPath? path));
        return path!;
    }

    [Fact]
    public async Task Gateway_RoutesReturnTrafficByDestinationOwner_ForMultipleClients()
    {
        var forwarder = new RecordingL3VpnForwarder();
        await using var gateway = new L3VpnGateway(CreateOptions(), forwarder);
        await using var first = await GatewayTestConnection.ConnectAsync(gateway);
        await using var second = await GatewayTestConnection.ConnectAsync(gateway, new L3VpnClientOptions
        {
            IPv4Address = L3VpnTestPackets.OtherClientV4,
            IPv6Address = IPAddress.Parse("fd00::3"),
            Mtu = 1400,
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.True(gateway.TryGetReturnPath(L3VpnTestPackets.OtherClientV4, out IL3VpnReturnPath? secondPath));
        Assert.NotNull(secondPath);
        Assert.True(gateway.TryGetReturnPath(L3VpnTestPackets.ClientV4, out IL3VpnReturnPath? firstPath));
        Assert.NotNull(firstPath);
        Assert.NotSame(firstPath, secondPath);

        byte[] clientToClient = L3VpnTestPackets.Udp(L3VpnTestPackets.ClientV4, 4000, L3VpnTestPackets.OtherClientV4, 4001, "peer"u8);
        Assert.True(await first.Client.SendPacketAsync(clientToClient, cts.Token));
        await L3VpnTestWait.UntilAsync(() => forwarder.Packets.Length == 1, "client-to-client packet forwarded");
        byte[] delivered = forwarder.Packets[0].Packet;
        Assert.True(await secondPath!.TrySendPacketAsync(delivered, cts.Token));
        Assert.Equal(delivered, await second.Client.ReadPacketAsync(cts.Token));
        Assert.Equal(2, gateway.GetSnapshot().ActiveSessions);
    }

    [Fact]
    public async Task Gateway_RejectsAddressOutsideAllowlist_AndAddressInUse_AndAllowsReuseAfterClose()
    {
        await using var gateway = new L3VpnGateway(CreateOptions());
        await using (var first = await GatewayTestConnection.ConnectAsync(gateway))
        {
            TestStreamPair pair = await TestStreamPair.CreateAsync();
            try
            {
                Task server = gateway.RunSessionAsync(pair.Server);
                L3VpnRejectedException inUse = await Assert.ThrowsAsync<L3VpnRejectedException>(async () => await L3VpnClientSession.ConnectAsync(pair.Client, GatewayTestConnection.DefaultClient));
                Assert.Equal(L3VpnRejectCode.AddressInUse, inUse.Code);
                await server.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally { await pair.DisposeAsync(); }

            await using var notAllowed = await TestStreamPair.CreateAsync();
            Task notAllowedServer = gateway.RunSessionAsync(notAllowed.Server);
            L3VpnRejectedException denied = await Assert.ThrowsAsync<L3VpnRejectedException>(async () => await L3VpnClientSession.ConnectAsync(notAllowed.Client, new L3VpnClientOptions
            {
                IPv4Address = IPAddress.Parse("10.0.1.2"),
                Mtu = 1400,
            }));
            Assert.Equal(L3VpnRejectCode.AddressNotAllowed, denied.Code);
            await notAllowedServer.WaitAsync(TimeSpan.FromSeconds(5));
        }

        await using var reused = await GatewayTestConnection.ConnectAsync(gateway);
        Assert.Equal(1, gateway.GetSnapshot().ActiveSessions);
    }

    [Fact]
    public async Task Gateway_SendsRejectForNonHelloFirstFrame_AndHandlesBusyLimit()
    {
        await using var gateway = new L3VpnGateway(CreateOptions(maxSessions: 1));
        await using (var pair = await TestStreamPair.CreateAsync())
        {
            Task server = gateway.RunSessionAsync(pair.Server);
            byte[] packet = L3VpnTestPackets.Udp(L3VpnTestPackets.ClientV4, 5000, L3VpnTestPackets.ServerV4, 53, "x"u8);
            await new L3VpnFrameWriter(pair.Client).WriteAsync(L3VpnFrameType.Packet, packet);
            L3VpnFrame? response = await new L3VpnFrameReader(pair.Client).ReadAsync(L3VpnProtocol.MaxPacketBytes).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(response);
            Assert.Equal(L3VpnFrameType.Reject, response.Value.Type);
            Assert.True(L3VpnWire.TryDecodeReject(response.Value.Payload, out L3VpnRejectCode code, out _, out _));
            Assert.Equal(L3VpnRejectCode.InvalidHandshake, code);
            await server.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal(1, gateway.GetSnapshot().RejectedSessions);

        await using var first = await GatewayTestConnection.ConnectAsync(gateway);
        await using (var secondPair = await TestStreamPair.CreateAsync())
        {
            Task secondServer = gateway.RunSessionAsync(secondPair.Server);
            L3VpnRejectedException busy = await Assert.ThrowsAsync<L3VpnRejectedException>(async () => await L3VpnClientSession.ConnectAsync(secondPair.Client, new L3VpnClientOptions
            {
                IPv4Address = L3VpnTestPackets.OtherClientV4,
                Mtu = 1400,
            }));
            Assert.Equal(L3VpnRejectCode.ServerBusy, busy.Code);
            await secondServer.WaitAsync(TimeSpan.FromSeconds(5));
        }
        L3VpnGatewaySnapshot snapshot = gateway.GetSnapshot();
        Assert.Equal(1, snapshot.ActiveSessions);
        Assert.Equal(2, snapshot.RejectedSessions);
    }

    [Fact]
    public async Task Gateway_EnforcesSourceDestinationHopAndMalformedPacketPolicy_WithoutClosingSession()
    {
        var forwarder = new RecordingL3VpnForwarder();
        await using var gateway = new L3VpnGateway(CreateOptions(), forwarder);
        await using var connection = await TestStreamPair.CreateAsync();
        Task server = gateway.RunSessionAsync(connection.Server);
        var writer = new L3VpnFrameWriter(connection.Client);
        var reader = new L3VpnFrameReader(connection.Client);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await writer.WriteAsync(L3VpnFrameType.Hello, L3VpnWire.EncodeHello(L3VpnTestPackets.ClientV4, null, 1400), cts.Token);
        L3VpnFrame? ackFrame = await reader.ReadAsync(L3VpnProtocol.MaxPacketBytes, cts.Token);
        Assert.NotNull(ackFrame);
        Assert.Equal(L3VpnFrameType.HelloAck, ackFrame.Value.Type);

        byte[] spoofed = L3VpnTestPackets.Udp(L3VpnTestPackets.OtherClientV4, 5000, L3VpnTestPackets.ServerV4, 53, "spoof"u8);
        await writer.WriteAsync(L3VpnFrameType.Packet, spoofed, cts.Token);
        await L3VpnTestWait.UntilAsync(() => gateway.GetSnapshot().RejectedPackets == 1, "spoofed source rejection");

        byte[] disallowed = L3VpnTestPackets.Udp(L3VpnTestPackets.ClientV4, 5000, IPAddress.Parse("198.51.100.5"), 53, "deny"u8);
        await writer.WriteAsync(L3VpnFrameType.Packet, disallowed, cts.Token);
        await L3VpnTestWait.UntilAsync(() => gateway.GetSnapshot().RejectedPackets == 2, "disallowed destination rejection");

        byte[] multicast = L3VpnTestPackets.Udp(L3VpnTestPackets.ClientV4, 5000, IPAddress.Parse("224.0.0.1"), 53, "multicast"u8);
        await writer.WriteAsync(L3VpnFrameType.Packet, multicast, cts.Token);
        await L3VpnTestWait.UntilAsync(() => gateway.GetSnapshot().RejectedPackets == 3, "multicast destination rejection");

        byte[] hopOne = L3VpnTestPackets.Udp(L3VpnTestPackets.ClientV4, 5000, L3VpnTestPackets.ServerV4, 53, "hop"u8, hopLimit: 1);
        await writer.WriteAsync(L3VpnFrameType.Packet, hopOne, cts.Token);
        await L3VpnTestWait.UntilAsync(() => gateway.GetSnapshot().DroppedPackets == 1, "hop-limit drop");

        // Hop-limit expiry now reports ICMP time exceeded (type 11 / code 0) to the sender.
        L3VpnFrame? timeExceededFrame = await reader.ReadAsync(L3VpnProtocol.MaxPacketBytes, cts.Token);
        Assert.NotNull(timeExceededFrame);
        Assert.Equal(L3VpnFrameType.Packet, timeExceededFrame.Value.Type);
        Assert.True(L3VpnPacketCodec.TryParse(timeExceededFrame.Value.Payload, out L3VpnPacket timeExceeded, out _));
        Assert.Equal(L3VpnTestPackets.ServerV4, timeExceeded.Source);
        Assert.Equal(L3VpnTestPackets.ClientV4, timeExceeded.Destination);
        Assert.Equal((byte)1, timeExceeded.Protocol);
        Assert.Equal((byte)11, timeExceededFrame.Value.Payload[timeExceeded.TransportOffset]);
        Assert.Equal((byte)0, timeExceededFrame.Value.Payload[timeExceeded.TransportOffset + 1]);
        Assert.Equal(1, gateway.GetSnapshot().IcmpErrorsSent);
        Assert.Equal(1, gateway.GetSnapshot().DroppedPackets);

        byte[] badEcho = L3VpnTestPackets.IcmpEcho(L3VpnTestPackets.ClientV4, L3VpnTestPackets.GatewayV4, 1, 1, "bad"u8);
        badEcho[^1] ^= 0x55;
        await writer.WriteAsync(L3VpnFrameType.Packet, badEcho, cts.Token);
        await L3VpnTestWait.UntilAsync(() => gateway.GetSnapshot().DroppedPackets == 2, "invalid echo checksum drop");

        byte[] ipv6WithoutDeclaration = L3VpnTestPackets.Udp(L3VpnTestPackets.ClientV6, 5000, L3VpnTestPackets.ServerV6, 53, "v6"u8);
        await writer.WriteAsync(L3VpnFrameType.Packet, ipv6WithoutDeclaration, cts.Token);
        await L3VpnTestWait.UntilAsync(() => gateway.GetSnapshot().RejectedPackets == 4, "undeclared IPv6 identity rejection");

        byte[] valid = L3VpnTestPackets.Udp(L3VpnTestPackets.ClientV4, 5000, L3VpnTestPackets.ServerV4, 53, "still-alive"u8);
        await writer.WriteAsync(L3VpnFrameType.Packet, valid, cts.Token);
        await L3VpnTestWait.UntilAsync(() => forwarder.Packets.Length == 1, "valid packet after drops");
        Assert.Equal(1, gateway.GetSnapshot().Forwarded);
        Assert.Equal(0, gateway.GetSnapshot().EchoReplies);
        Assert.Equal(1, gateway.GetSnapshot().IcmpErrorsSent);
        Assert.Equal(1, gateway.GetSnapshot().ActiveSessions);

        await writer.WriteAsync(L3VpnFrameType.Hello, L3VpnWire.EncodeHello(L3VpnTestPackets.ClientV4, null, 1400), cts.Token);
        L3VpnFrame? protocolReject = await reader.ReadAsync(L3VpnProtocol.MaxPacketBytes, cts.Token);
        Assert.NotNull(protocolReject);
        Assert.Equal(L3VpnFrameType.Reject, protocolReject.Value.Type);
        Assert.True(L3VpnWire.TryDecodeReject(protocolReject.Value.Payload, out L3VpnRejectCode rejectCode, out _, out _));
        Assert.Equal(L3VpnRejectCode.ProtocolError, rejectCode);
        await server.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, gateway.GetSnapshot().ProtocolErrors);
    }

    [Fact]
    public async Task Gateway_OversizePacketFrame_RepliesPacketTooLarge_AndCountsProtocolError()
    {
        await using var gateway = new L3VpnGateway(CreateOptions(maxPacketBytes: 1000));
        await using var connection = await GatewayTestConnection.ConnectAsync(gateway);
        Assert.Equal(1000, connection.Client.MaxPacketBytes);
        byte[] oversizedHeader = new byte[L3VpnProtocol.HeaderBytes];
        BinaryPrimitives.WriteUInt32BigEndian(oversizedHeader, L3VpnProtocol.Magic);
        oversizedHeader[4] = L3VpnProtocol.Version;
        oversizedHeader[5] = (byte)L3VpnFrameType.Packet;
        BinaryPrimitives.WriteUInt32BigEndian(oversizedHeader.AsSpan(8), 1001);
        await connection.Pair.Client.WriteAsync(oversizedHeader);
        await connection.Pair.Client.FlushAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        L3VpnRejectedException rejected = await Assert.ThrowsAsync<L3VpnRejectedException>(async () => await connection.Client.ReadPacketAsync(cts.Token));
        Assert.Equal(L3VpnRejectCode.PacketTooLarge, rejected.Code);
        await connection.Server.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, gateway.GetSnapshot().ProtocolErrors);
    }

    [Fact]
    public async Task ForwarderFailure_IsCounted_AndDoesNotCloseSession()
    {
        int calls = 0;
        var forwarder = new RecordingL3VpnForwarder
        {
            Handler = (_, _, _) =>
            {
                if (Interlocked.Increment(ref calls) == 1) throw new InvalidOperationException("injected forwarder failure");
                return ValueTask.CompletedTask;
            },
        };
        await using var gateway = new L3VpnGateway(CreateOptions(), forwarder);
        await using var connection = await GatewayTestConnection.ConnectAsync(gateway);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        byte[] first = L3VpnTestPackets.Udp(L3VpnTestPackets.ClientV4, 5000, L3VpnTestPackets.ServerV4, 53, "one"u8);
        byte[] second = L3VpnTestPackets.Udp(L3VpnTestPackets.ClientV4, 5000, L3VpnTestPackets.ServerV4, 53, "two"u8);
        Assert.True(await connection.Client.SendPacketAsync(first, cts.Token));
        Assert.True(await connection.Client.SendPacketAsync(second, cts.Token));
        await L3VpnTestWait.UntilAsync(() => forwarder.Packets.Length == 2, "two forwarded attempts");
        Assert.Equal(1, gateway.GetSnapshot().ForwarderErrors);
        Assert.Equal(2, gateway.GetSnapshot().Forwarded);
        Assert.Equal(1, gateway.GetSnapshot().ActiveSessions);
    }

    [Fact]
    public async Task Forwarder_CanReturnPacketsThroughTheSessionPath()
    {
        RecordingL3VpnForwarder? forwarder = null;
        forwarder = new RecordingL3VpnForwarder
        {
            Handler = async (packet, returnPath, ct) =>
            {
                Assert.True(L3VpnPacketCodec.TryParse(packet.Span, out L3VpnPacket parsed, out _));
                byte[] reply = L3VpnTestPackets.Udp(parsed.Destination, 53, parsed.Source, 5000, "echo-via-forwarder"u8);
                Assert.True(await returnPath.TrySendPacketAsync(reply, ct));
            },
        };
        await using var gateway = new L3VpnGateway(CreateOptions(), forwarder);
        await using var connection = await GatewayTestConnection.ConnectAsync(gateway);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        byte[] request = L3VpnTestPackets.Udp(L3VpnTestPackets.ClientV4, 5000, L3VpnTestPackets.ServerV4, 53, "ask"u8);
        Assert.True(await connection.Client.SendPacketAsync(request, cts.Token));
        byte[] reply = (await connection.Client.ReadPacketAsync(cts.Token))!;
        Assert.True(L3VpnPacketCodec.TryParse(reply, out L3VpnPacket parsedReply, out _));
        Assert.Equal(L3VpnTestPackets.ServerV4, parsedReply.Source);
        Assert.Equal(L3VpnTestPackets.ClientV4, parsedReply.Destination);
        Assert.Single(forwarder.Packets);
        await L3VpnTestWait.UntilAsync(() => gateway.GetSnapshot().PacketsOut == 1, "packet-out statistics after forwarder reply");
        Assert.Equal(1, gateway.GetSnapshot().PacketsOut);
    }

    [Fact]
    public async Task ClientSession_RejectsSpoofedMulticastOversizeAndPostCloseSends()
    {
        var forwarder = new RecordingL3VpnForwarder();
        await using var gateway = new L3VpnGateway(CreateOptions(maxPacketBytes: 1000), forwarder);
        await using var connection = await GatewayTestConnection.ConnectAsync(gateway);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        byte[] spoofed = L3VpnTestPackets.Udp(L3VpnTestPackets.OtherClientV4, 5000, L3VpnTestPackets.ServerV4, 53, "spoof"u8);
        Assert.False(await connection.Client.SendPacketAsync(spoofed, cts.Token));
        byte[] multicast = L3VpnTestPackets.Udp(L3VpnTestPackets.ClientV4, 5000, IPAddress.Parse("224.0.0.1"), 53, "m"u8);
        Assert.False(await connection.Client.SendPacketAsync(multicast, cts.Token));
        byte[] oversized = L3VpnTestPackets.Udp(L3VpnTestPackets.ClientV4, 5000, L3VpnTestPackets.ServerV4, 53, new byte[1000]);
        Assert.True(oversized.Length > 1000);
        Assert.False(await connection.Client.SendPacketAsync(oversized, cts.Token));
        Assert.False(await connection.Client.SendPacketAsync(ReadOnlyMemory<byte>.Empty, cts.Token));
        Assert.Empty(forwarder.Packets);

        byte[] valid = L3VpnTestPackets.Udp(L3VpnTestPackets.ClientV4, 5000, L3VpnTestPackets.ServerV4, 53, "ok"u8);
        Assert.True(await connection.Client.SendPacketAsync(valid, cts.Token));
        await L3VpnTestWait.UntilAsync(() => forwarder.Packets.Length == 1, "valid packet after local rejects");
        Assert.Equal(0, gateway.GetSnapshot().RejectedPackets);

        await connection.Client.CloseAsync();
        Assert.False(await connection.Client.SendPacketAsync(valid, cts.Token));
        Assert.Null(await connection.Client.ReadPacketAsync(cts.Token));
        await connection.Server.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, gateway.GetSnapshot().ActiveSessions);
    }
}
