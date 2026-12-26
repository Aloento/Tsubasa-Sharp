using System.Net;
using System.Net.Sockets;
using Xunit;

namespace TsubasaSharp.L3Vpn.Tests;

public sealed class L3VpnDatagramChannelTests
{
    private static L3VpnGatewayOptions CreateOptions(bool enableIpv6 = true) => new()
    {
        ClientNetworks = [L3VpnCidr.Parse("10.0.0.0/24"), L3VpnCidr.Parse("fd00::/64")],
        AllowedNetworks = [L3VpnCidr.Parse("203.0.113.0/24"), L3VpnCidr.Parse("2001:db8::/32")],
        LocalAddresses = [L3VpnTestPackets.GatewayV4, L3VpnTestPackets.GatewayV6],
        Mtu = 1200,
        MaxSessions = 8,
        EnableIpv6 = enableIpv6,
    };

    private static L3VpnClientOptions DefaultClient => new()
    {
        IPv4Address = L3VpnTestPackets.ClientV4,
        IPv6Address = L3VpnTestPackets.ClientV6,
        Mtu = 1400,
    };

    [Fact]
    public async Task InMemoryChannel_PreservesPackets_RefusesWhenBounded_AndCompletesOnClose()
    {
        var (left, right) = L3VpnInMemoryDatagramChannel.CreatePair(capacity: 2);
        byte[] first = [1, 2, 3];
        byte[] second = [4, 5, 6, 7];
        byte[] third = [8];
        Assert.True(await left.TrySendAsync(first));
        Assert.True(await left.TrySendAsync(second));
        Assert.False(await left.TrySendAsync(third));
        Assert.Equal(1, left.DroppedSends);

        // Packets stay separate whole datagrams, in order.
        Assert.Equal(first, await right.ReceiveAsync());
        Assert.Equal(second, await right.ReceiveAsync());

        Assert.True(await left.TrySendAsync(third));
        await left.CloseAsync();
        // Queue drains before the peer observes closure.
        Assert.Equal(third, await right.ReceiveAsync());
        Assert.Null(await right.ReceiveAsync());
        Assert.True(left.IsClosed);
        Assert.True(right.IsClosed);
        Assert.False(await right.TrySendAsync(first));
        Assert.True(await left.TrySendAsync(first) == false);
        await left.CloseAsync();
    }

    [Fact]
    public async Task DatagramSession_ExchangesPacketsAsDatagrams_WithIpv6Granted()
    {
        var forwarder = new RecordingL3VpnForwarder();
        await using var gateway = new L3VpnGateway(CreateOptions(), forwarder);
        await using TestStreamPair control = await TestStreamPair.CreateAsync();
        var (clientPackets, serverPackets) = L3VpnInMemoryDatagramChannel.CreatePair();
        Task server = gateway.RunSessionAsync(control.Server, serverPackets);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        L3VpnClientSession client = await L3VpnClientSession.ConnectAsync(control.Client, clientPackets, DefaultClient, cts.Token);
        Assert.True(client.Ipv6Negotiated);
        Assert.Equal(L3VpnTestPackets.ClientV6, client.IPv6Address);
        Assert.Equal(1200, client.Mtu);

        byte[] request = L3VpnTestPackets.Udp(L3VpnTestPackets.ClientV4, 5000, L3VpnTestPackets.ServerV4, 5353, "hello"u8);
        Assert.True(await client.SendPacketAsync(request, cts.Token));
        await L3VpnTestWait.UntilAsync(() => forwarder.Packets.Length == 1, "datagram request forwarded");
        Assert.Equal(L3VpnTestPackets.ServerV4, forwarder.Packets[0].Parsed.Destination);

        forwarder.Handler = async (_, returnPath, ct) =>
        {
            byte[] reply = L3VpnTestPackets.Udp(L3VpnTestPackets.ServerV4, 5353, L3VpnTestPackets.ClientV4, 5000, "reply"u8);
            Assert.True(await returnPath.TrySendPacketAsync(reply, ct));
        };
        byte[] second = L3VpnTestPackets.Udp(L3VpnTestPackets.ClientV6, 5001, L3VpnTestPackets.ServerV6, 5353, "v6"u8);
        Assert.True(await client.SendPacketAsync(second, cts.Token));
        await L3VpnTestWait.UntilAsync(() => forwarder.Packets.Length == 2, "IPv6 datagram request forwarded");
        Assert.Equal(L3VpnTestPackets.ClientV6, forwarder.Packets[1].Parsed.Source);
        byte[]? replyPacket = await client.ReadPacketAsync(cts.Token);
        Assert.NotNull(replyPacket);
        Assert.True(L3VpnPacketCodec.TryParse(replyPacket, out L3VpnPacket parsed, out _));
        Assert.Equal(L3VpnTestPackets.ServerV4, parsed.Source);
        Assert.Equal(L3VpnTestPackets.ClientV4, parsed.Destination);

        await client.CloseAsync();
        await server.WaitAsync(TimeSpan.FromSeconds(5));
        await L3VpnTestWait.UntilAsync(() => gateway.GetSnapshot().ActiveSessions == 0, "gateway session released");
        Assert.Equal(2, gateway.GetSnapshot().Forwarded);
    }

    [Fact]
    public async Task DatagramSession_DeniedIpv6_AutoContinuesWithIpv4Only_AndRejectsIpv6Locally()
    {
        var forwarder = new RecordingL3VpnForwarder();
        await using var gateway = new L3VpnGateway(CreateOptions(enableIpv6: false), forwarder);
        await using TestStreamPair control = await TestStreamPair.CreateAsync();
        var (clientPackets, serverPackets) = L3VpnInMemoryDatagramChannel.CreatePair();
        Task server = gateway.RunSessionAsync(control.Server, serverPackets);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        L3VpnClientSession client = await L3VpnClientSession.ConnectAsync(control.Client, clientPackets, DefaultClient, cts.Token);
        Assert.False(client.Ipv6Negotiated);
        Assert.Null(client.IPv6Address);

        byte[] v6 = L3VpnTestPackets.Udp(L3VpnTestPackets.ClientV6, 5000, L3VpnTestPackets.ServerV6, 5353, "v6"u8);
        Assert.False(await client.SendPacketAsync(v6, cts.Token));
        byte[] v4 = L3VpnTestPackets.Udp(L3VpnTestPackets.ClientV4, 5000, L3VpnTestPackets.ServerV4, 5353, "v4"u8);
        Assert.True(await client.SendPacketAsync(v4, cts.Token));
        await L3VpnTestWait.UntilAsync(() => forwarder.Packets.Length == 1, "IPv4 still forwarded after IPv6 denial");
        Assert.Equal(1, gateway.GetSnapshot().Forwarded);
        await client.CloseAsync();
        await server.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task DatagramSession_RequireIpv6_FailsWhenGatewayDoesNotGrantIt()
    {
        await using var gateway = new L3VpnGateway(CreateOptions(enableIpv6: false));
        await using TestStreamPair control = await TestStreamPair.CreateAsync();
        var (clientPackets, serverPackets) = L3VpnInMemoryDatagramChannel.CreatePair();
        Task server = gateway.RunSessionAsync(control.Server, serverPackets);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        L3VpnClientOptions options = DefaultClient;
        options = new L3VpnClientOptions
        {
            IPv4Address = options.IPv4Address,
            IPv6Address = options.IPv6Address,
            Mtu = options.Mtu,
            Ipv6Mode = L3VpnIpv6Mode.Require,
        };
        L3VpnRejectedException rejected = await Assert.ThrowsAsync<L3VpnRejectedException>(async () =>
            await L3VpnClientSession.ConnectAsync(control.Client, clientPackets, options, cts.Token));
        Assert.Equal(L3VpnRejectCode.AddressNotAllowed, rejected.Code);
        await clientPackets.CloseAsync();
        await server.WaitAsync(TimeSpan.FromSeconds(5));
        await L3VpnTestWait.UntilAsync(() => gateway.GetSnapshot().RejectedSessions == 1, "required IPv6 refusal counted");
        Assert.Equal(0, gateway.GetSnapshot().ActiveSessions);
    }

    [Fact]
    public async Task DatagramSession_CompletesPromptly_WhenControlByeArrives_WithoutPeerClosingDatagramChannel()
    {
        var forwarder = new RecordingL3VpnForwarder();
        await using var gateway = new L3VpnGateway(CreateOptions(), forwarder);
        await using TestStreamPair control = await TestStreamPair.CreateAsync();
        var (clientPackets, serverPackets) = L3VpnInMemoryDatagramChannel.CreatePair();
        Task server = gateway.RunSessionAsync(control.Server, serverPackets);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        L3VpnClientSession client = await L3VpnClientSession.ConnectAsync(control.Client, clientPackets, DefaultClient, cts.Token);
        byte[] request = L3VpnTestPackets.Udp(L3VpnTestPackets.ClientV4, 5000, L3VpnTestPackets.ServerV4, 5353, "hello"u8);
        Assert.True(await client.SendPacketAsync(request, cts.Token));
        await L3VpnTestWait.UntilAsync(() => forwarder.Packets.Length == 1, "datagram request forwarded before bye");

        // Send only the control Bye: the datagram channel on the client side stays open here.
        await new L3VpnFrameWriter(control.Client).WriteAsync(L3VpnFrameType.Bye, ReadOnlyMemory<byte>.Empty, cts.Token);

        await server.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(serverPackets.IsClosed);
        Assert.False(await clientPackets.TrySendAsync(new byte[] { 1, 2, 3 }));
        await L3VpnTestWait.UntilAsync(() => gateway.GetSnapshot().ActiveSessions == 0, "gateway session released after control bye");
        Assert.Equal(1, gateway.GetSnapshot().Forwarded);
        Assert.False(gateway.TryGetReturnPath(L3VpnTestPackets.ClientV4, out _));
    }

    [Fact]
    public async Task DatagramSession_CompletesPromptly_WhenControlStreamReachesEof_WithoutPeerClosingDatagramChannel()
    {
        var forwarder = new RecordingL3VpnForwarder();
        await using var gateway = new L3VpnGateway(CreateOptions(), forwarder);
        await using TestStreamPair control = await TestStreamPair.CreateAsync();
        var (clientPackets, serverPackets) = L3VpnInMemoryDatagramChannel.CreatePair();
        Task server = gateway.RunSessionAsync(control.Server, serverPackets);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        _ = await L3VpnClientSession.ConnectAsync(control.Client, clientPackets, DefaultClient, cts.Token);
        ((NetworkStream)control.Client).Socket.Shutdown(SocketShutdown.Send);

        await server.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(serverPackets.IsClosed);
        await L3VpnTestWait.UntilAsync(() => gateway.GetSnapshot().ActiveSessions == 0, "gateway session released after control eof");
        Assert.False(await clientPackets.TrySendAsync(new byte[] { 1, 2, 3 }));
    }
}
