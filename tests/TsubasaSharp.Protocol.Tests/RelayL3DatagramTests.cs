using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using TsubasaSharp.Carrier;
using TsubasaSharp.Cli;
using TsubasaSharp.Client.Relay;
using TsubasaSharp.Crypto;
using TsubasaSharp.FakeTcp;
using TsubasaSharp.L3Vpn;
using TsubasaSharp.Protocol;
using TsubasaSharp.Streams;
using TsubasaSharp.Tun.Runtime;

namespace TsubasaSharp.Protocol.Tests;

public sealed class RelayL3DatagramTests
{
    private const string SamplePassword = "l3-datagram-relay-test-password-0123456789abcdef";
    private static readonly IPAddress GatewayV4 = IPAddress.Parse("10.94.0.254");
    private static readonly IPAddress ClientV4 = IPAddress.Parse("10.94.0.2");

    private static L3VpnGateway CreateGateway() => new(new L3VpnGatewayOptions
    {
        ClientNetworks = [L3VpnCidr.Parse("10.94.0.0/24")],
        AllowedNetworks = [L3VpnCidr.Parse("10.94.0.0/24")],
        LocalAddresses = [GatewayV4],
        Mtu = 1400,
        MaxPacketBytes = L3VpnProtocol.MaxPacketBytes,
        MaxSessions = 4,
    });

    private static TunnelDatagramRailOptions ResilientRail() => new()
    {
        FecRepairs = 2,
        FecGeneration = 4,
        Harq = true,
        Reorder = new ReorderConfig(Depth: 64, Hold: TimeSpan.FromMilliseconds(60), AcceptLate: TimeSpan.FromSeconds(2)),
        InboundQueueCapacity = 64,
        OutboundQueueCapacity = 64,
    };

    [Fact]
    public async Task GatewaySession_OverUdpLossReorderProxy_RecoversAllEchoesInBothDirections()
    {
        int relayPort = GetFreeUdpPort();
        byte[] psk = PasswordKeyDerivation.DerivePsk(SamplePassword);
        await using L3VpnGateway gateway = CreateGateway();
        TunnelDatagramRailOptions railOptions = ResilientRail();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        Task<int> relayTask = Task.Run(() => StreamRelayRuntime.RunRelayAsync(
            new IPEndPoint(IPAddress.Loopback, relayPort), psk, cts.Token, transport: CarrierSelectionMode.Udp,
            vpnGateway: gateway,
            l3DatagramHandler: (control, packets, ct) => gateway.RunSessionAsync(control, packets, ct),
            l3DatagramRailOptions: railOptions));
        try
        {
            await Task.Delay(150, cts.Token);
            await using var proxy = new UdpLossReorderProxy(relayPort);
            await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, proxy.ListenPort), psk,
                options: new RelayStreamClientOptions
                {
                    Carrier = CarrierSelectionMode.Udp,
                    HandshakeTimeout = TimeSpan.FromSeconds(10),
                    L3Datagrams = railOptions,
                }, ct: cts.Token);
            Assert.True(client.SupportsL3Datagrams);
            Assert.True(client.SupportsL3Vpn);
            Assert.IsType<RelayL3DatagramChannel>(client.L3DatagramChannel);

            await using MuxStream control = await client.OpenL3VpnAsync(cts.Token);
            L3VpnClientSession session = await L3VpnClientSession.ConnectAsync(control, client.L3DatagramChannel!, new L3VpnClientOptions
            {
                IPv4Address = ClientV4,
                Mtu = 1400,
            }, cts.Token);
            Assert.Equal(1, gateway.GetSnapshot().ActiveSessions);

            // Control Hello/Ack is complete, so subsequent large datagrams are rail FEC symbols.
            // Drop the first two rail symbols in each direction and swap the next server->client pair.
            proxy.Arm(dropClientToServerLarge: 2, dropServerToClientLarge: 2, swapNextServerToClientLargePair: true);
            const int count = 4;
            const int payloadLength = 400;
            for (int sequence = 0; sequence < count; sequence++)
            {
                byte[] request = BuildIcmpEcho(ClientV4, GatewayV4, 0x4242, (ushort)sequence, new byte[payloadLength]);
                Assert.True(await session.SendPacketAsync(request, cts.Token));
            }
            var receivedSequences = new SortedSet<int>();
            for (int i = 0; i < count; i++)
            {
                byte[]? reply = await session.ReadPacketAsync(cts.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(15));
                Assert.NotNull(reply);
                Assert.True(L3VpnPacketCodec.TryParse(reply!, out L3VpnPacket parsed, out string? error), error);
                Assert.Equal(GatewayV4, parsed.Source);
                Assert.Equal(ClientV4, parsed.Destination);
                Assert.Equal((byte)1, parsed.Protocol);
                Assert.Equal((byte)0, reply![parsed.TransportOffset]);
                Assert.Equal((byte)0, reply[parsed.TransportOffset + 1]);
                Assert.Equal((ushort)0x4242, BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(parsed.TransportOffset + 4)));
                Assert.Equal(payloadLength, parsed.TransportLength - 8);
                receivedSequences.Add(BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(parsed.TransportOffset + 6)));
            }
            Assert.Equal([0, 1, 2, 3], receivedSequences.ToArray());
            Assert.Equal(2, proxy.DroppedClientToServerLarge);
            Assert.Equal(2, proxy.DroppedServerToClientLarge);
            Assert.Equal(1, proxy.SwappedServerToClientLargePairs);
            Assert.True(gateway.GetSnapshot().EchoReplies >= count);

            await session.CloseAsync(cts.Token);
            Assert.True(client.IsAlive);
            await client.DisposeAsync();
            Assert.True(client.L3DatagramChannel!.IsClosed);
            Assert.False(await client.SendRawIpAsync(new byte[20], cts.Token));
            Assert.Null(await client.ReceiveRawIpAsync(cts.Token));
        }
        finally
        {
            cts.Cancel();
            Assert.Equal(0, await relayTask.WaitAsync(TimeSpan.FromSeconds(15)));
            // Peer shutdown closes the server rail so the gateway session loop observes null and exits.
            Assert.Equal(0, gateway.GetSnapshot().ActiveSessions);
        }
    }

    [Fact]
    public async Task TunConnector_UsesNegotiatedDatagramRailForControlAndWholeRawPackets()
    {
        int relayPort = GetFreeUdpPort();
        byte[] psk = PasswordKeyDerivation.DerivePsk(SamplePassword);
        await using L3VpnGateway gateway = CreateGateway();
        TunnelDatagramRailOptions railOptions = ResilientRail();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        Task<int> relayTask = Task.Run(() => StreamRelayRuntime.RunRelayAsync(
            new IPEndPoint(IPAddress.Loopback, relayPort), psk, cts.Token, transport: CarrierSelectionMode.Udp,
            vpnGateway: gateway,
            l3DatagramHandler: (control, packets, ct) => gateway.RunSessionAsync(control, packets, ct),
            l3DatagramRailOptions: railOptions));
        try
        {
            await Task.Delay(150, cts.Token);
            await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, relayPort), psk,
                options: new RelayStreamClientOptions
                {
                    Carrier = CarrierSelectionMode.Udp,
                    HandshakeTimeout = TimeSpan.FromSeconds(10),
                    L3Datagrams = railOptions,
                }, ct: cts.Token);
            L3VpnDatagramSessionTransport? transport = await TunCommand.DefaultL3VpnRelayTransportConnectorAsync(client, cts.Token);
            Assert.NotNull(transport);
            await using (transport)
            {
                L3VpnClientSession session = await L3VpnClientSession.ConnectAsync(transport.ControlStream, transport.Packets, new L3VpnClientOptions
                {
                    IPv4Address = ClientV4,
                    Mtu = 1400,
                }, cts.Token);
                Assert.Equal(1, gateway.GetSnapshot().ActiveSessions);
                byte[] request = BuildIcmpEcho(ClientV4, GatewayV4, 0x5252, 7, new byte[400]);
                Assert.True(await session.SendPacketAsync(request, cts.Token));
                byte[]? reply = await session.ReadPacketAsync(cts.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(15));
                Assert.NotNull(reply);
                Assert.True(L3VpnPacketCodec.TryParse(reply!, out L3VpnPacket parsed, out string? error), error);
                Assert.Equal(GatewayV4, parsed.Source);
                Assert.Equal(ClientV4, parsed.Destination);
                Assert.Equal((byte)1, parsed.Protocol);
                Assert.Equal((byte)0, reply![parsed.TransportOffset]);
                Assert.Equal((byte)0, reply[parsed.TransportOffset + 1]);
                await session.CloseAsync(cts.Token);
            }
            Assert.True(client.L3DatagramChannel!.IsClosed);
        }
        finally
        {
            cts.Cancel();
            Assert.Equal(0, await relayTask.WaitAsync(TimeSpan.FromSeconds(15)));
        }
    }

    [Fact]
    public async Task RawIpBridge_EchoesFragmentedDatagram_AndClientDisposeClosesOnlyItsRail()
    {
        int relayPort = GetFreeUdpPort();
        byte[] psk = PasswordKeyDerivation.DerivePsk(SamplePassword);
        await using L3VpnGateway gateway = CreateGateway();
        TunnelDatagramRailOptions railOptions = new();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        byte[] expected = new byte[3000];
        for (int i = 0; i < expected.Length; i++) expected[i] = (byte)(i + 1);
        int handlerCalls = 0;
        Task<int> relayTask = Task.Run(() => StreamRelayRuntime.RunRelayAsync(
            new IPEndPoint(IPAddress.Loopback, relayPort), psk, cts.Token, transport: CarrierSelectionMode.Udp,
            vpnGateway: gateway,
            l3DatagramHandler: async (controlStream, packets, ct) =>
            {
                Interlocked.Increment(ref handlerCalls);
                byte[]? packet = await packets.ReceiveAsync(ct);
                Assert.NotNull(packet);
                Assert.True(await packets.TrySendAsync(packet!, ct));
                // Keep the authenticated session alive until the client closes its control stream.
                byte[] drain = new byte[32];
                while (await controlStream.ReadAsync(drain, ct) > 0) { }
            },
            l3DatagramRailOptions: railOptions));
        try
        {
            await Task.Delay(150, cts.Token);
            await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, relayPort), psk,
                options: new RelayStreamClientOptions
                {
                    Carrier = CarrierSelectionMode.Udp,
                    HandshakeTimeout = TimeSpan.FromSeconds(10),
                    L3Datagrams = railOptions,
                }, ct: cts.Token);
            Assert.True(client.SupportsL3Datagrams);
            Assert.NotNull(client.L3DatagramChannel);
            await using MuxStream control = await client.OpenL3VpnAsync(cts.Token);
            await WaitUntilAsync(() => Volatile.Read(ref handlerCalls) == 1, "relay L3 handler invocation");

            Assert.True(await client.SendRawIpAsync(expected, cts.Token));
            byte[]? echoed = await client.ReceiveRawIpAsync(cts.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(expected, echoed);

            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await client.SendRawIpAsync(ReadOnlyMemory<byte>.Empty, cts.Token));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await client.SendRawIpAsync(new byte[65576], cts.Token));

            await client.DisposeAsync();
            Assert.False(client.IsAlive);
            Assert.True(client.L3DatagramChannel!.IsClosed);
            Assert.False(await client.SendRawIpAsync(new byte[20], cts.Token));
            Assert.Null(await client.ReceiveRawIpAsync(cts.Token));
        }
        finally
        {
            cts.Cancel();
            Assert.Equal(0, await relayTask.WaitAsync(TimeSpan.FromSeconds(15)));
        }
    }

    [Fact]
    public void FakeTcpHandshakePolicy_AllowsOnlyExplicitL3DatagramOptInForTsm()
    {
        Assert.True(StreamRelayRuntime.IsFakeTcpHandshakeAllowed(ProtocolV2.CapStream, l3DatagramEnabled: false));
        Assert.True(StreamRelayRuntime.IsFakeTcpHandshakeAllowed(
            ProtocolV2.CapStream | ProtocolV2.CapTsm | RelayLiveCarrierProtocol.Capability,
            l3DatagramEnabled: false));
        Assert.False(StreamRelayRuntime.IsFakeTcpHandshakeAllowed(ProtocolV2.CapTsm, l3DatagramEnabled: true));
        Assert.False(StreamRelayRuntime.IsFakeTcpHandshakeAllowed(ProtocolV2.CapTsm | L3VpnProtocol.Capability, l3DatagramEnabled: true));
        Assert.False(StreamRelayRuntime.IsFakeTcpHandshakeAllowed(ProtocolV2.CapTsm | TunnelDatagramProtocol.Capability, l3DatagramEnabled: true));
        Assert.False(StreamRelayRuntime.IsFakeTcpHandshakeAllowed(
            ProtocolV2.CapTsm | L3VpnProtocol.Capability | TunnelDatagramProtocol.Capability,
            l3DatagramEnabled: false));
        Assert.True(StreamRelayRuntime.IsFakeTcpHandshakeAllowed(
            ProtocolV2.CapTsm | L3VpnProtocol.Capability | TunnelDatagramProtocol.Capability,
            l3DatagramEnabled: true));
    }

    [Fact]
    public async Task FakeTcp_WhenAvailable_DefaultProxyModeNegotiatesUpstreamStreamsNotTsm()
    {
        if (!FakeTcpCapabilities.Probe().Supported) return;
        int relayPort = GetFreeTcpPort();
        byte[] psk = PasswordKeyDerivation.DerivePsk(SamplePassword);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Task<int> relayTask = Task.Run(() => StreamRelayRuntime.RunRelayAsync(
            new IPEndPoint(IPAddress.Loopback, relayPort), psk, cts.Token, transport: CarrierSelectionMode.FakeTcp));
        try
        {
            await Task.Delay(150, cts.Token);
            await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, relayPort), psk,
                options: new RelayStreamClientOptions
                {
                    Carrier = CarrierSelectionMode.FakeTcp,
                    HandshakeTimeout = TimeSpan.FromSeconds(10),
                }, ct: cts.Token);
            Assert.Equal(CarrierKind.FakeTcp, client.SelectedCarrier);
            Assert.True(client.UsesUpstreamStreams);
            Assert.False(client.SupportsL3Vpn);
            Assert.False(client.SupportsL3Datagrams);
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await client.OpenL3VpnAsync(cts.Token));
        }
        finally
        {
            cts.Cancel();
            Assert.Equal(0, await relayTask.WaitAsync(TimeSpan.FromSeconds(15)));
        }
    }

    [Fact]
    public async Task FakeTcp_WhenAvailable_RawIpBridgeEchoesFragmentedDatagramOnSharedRail()
    {
        if (!FakeTcpCapabilities.Probe().Supported) return;
        int relayPort = GetFreeTcpPort();
        byte[] psk = PasswordKeyDerivation.DerivePsk(SamplePassword);
        await using L3VpnGateway gateway = CreateGateway();
        TunnelDatagramRailOptions railOptions = ResilientRail();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        byte[] expected = new byte[3000];
        for (int i = 0; i < expected.Length; i++) expected[i] = (byte)(i + 1);
        int handlerCalls = 0;
        Task<int> relayTask = Task.Run(() => StreamRelayRuntime.RunRelayAsync(
            new IPEndPoint(IPAddress.Loopback, relayPort), psk, cts.Token, transport: CarrierSelectionMode.FakeTcp,
            vpnGateway: gateway,
            l3DatagramHandler: async (controlStream, packets, ct) =>
            {
                Interlocked.Increment(ref handlerCalls);
                byte[]? packet = await packets.ReceiveAsync(ct);
                Assert.NotNull(packet);
                Assert.True(await packets.TrySendAsync(packet!, ct));
                byte[] drain = new byte[32];
                while (await controlStream.ReadAsync(drain, ct) > 0) { }
            },
            l3DatagramRailOptions: railOptions));
        try
        {
            await Task.Delay(150, cts.Token);
            await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, relayPort), psk,
                options: new RelayStreamClientOptions
                {
                    Carrier = CarrierSelectionMode.FakeTcp,
                    HandshakeTimeout = TimeSpan.FromSeconds(10),
                    L3Datagrams = railOptions,
                }, ct: cts.Token);
            Assert.Equal(CarrierKind.FakeTcp, client.SelectedCarrier);
            Assert.False(client.UsesUpstreamStreams);
            Assert.True(client.SupportsL3Datagrams);
            Assert.True(client.SupportsL3Vpn);
            await using MuxStream control = await client.OpenL3VpnAsync(cts.Token);
            await WaitUntilAsync(() => Volatile.Read(ref handlerCalls) == 1, "relay fake-TCP L3 handler invocation");
            Assert.True(await client.SendRawIpAsync(expected, cts.Token));
            byte[]? echoed = await client.ReceiveRawIpAsync(cts.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(expected, echoed);
            await client.DisposeAsync();
            Assert.True(client.L3DatagramChannel!.IsClosed);
            Assert.Null(await client.ReceiveRawIpAsync(cts.Token));
        }
        finally
        {
            cts.Cancel();
            Assert.Equal(0, await relayTask.WaitAsync(TimeSpan.FromSeconds(15)));
        }
    }

    [Fact]
    public async Task Relay_WithoutGateway_DoesNotAdvertiseDatagramCapability_EvenWhenHandlerIsWired()
    {
        int relayPort = GetFreeUdpPort();
        byte[] psk = PasswordKeyDerivation.DerivePsk(SamplePassword);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        int handlerCalls = 0;
        Task<int> relayTask = Task.Run(() => StreamRelayRuntime.RunRelayAsync(
            new IPEndPoint(IPAddress.Loopback, relayPort), psk, cts.Token, transport: CarrierSelectionMode.Udp,
            l3DatagramHandler: (control, packets, ct) =>
            {
                Interlocked.Increment(ref handlerCalls);
                return Task.CompletedTask;
            },
            l3DatagramRailOptions: new TunnelDatagramRailOptions()));
        try
        {
            await Task.Delay(150, cts.Token);
            await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, relayPort), psk,
                options: new RelayStreamClientOptions
                {
                    Carrier = CarrierSelectionMode.Udp,
                    HandshakeTimeout = TimeSpan.FromSeconds(10),
                    L3Datagrams = new TunnelDatagramRailOptions(),
                }, ct: cts.Token);
            Assert.False(client.SupportsL3Datagrams);
            Assert.False(client.SupportsL3Vpn);
            Assert.Null(client.L3DatagramChannel);
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await client.SendRawIpAsync(new byte[20], cts.Token));
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await client.ReceiveRawIpAsync(cts.Token));
            Assert.Equal(0, Volatile.Read(ref handlerCalls));
            Assert.True(client.IsAlive);
        }
        finally
        {
            cts.Cancel();
            Assert.Equal(0, await relayTask.WaitAsync(TimeSpan.FromSeconds(15)));
        }
    }

    [Fact]
    public async Task Relay_WithGatewayButNoHandler_DoesNotNegotiateDatagrams_AndClientFallsBackAtHigherLayer()
    {
        int relayPort = GetFreeUdpPort();
        byte[] psk = PasswordKeyDerivation.DerivePsk(SamplePassword);
        await using L3VpnGateway gateway = CreateGateway();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Task<int> relayTask = Task.Run(() => StreamRelayRuntime.RunRelayAsync(
            new IPEndPoint(IPAddress.Loopback, relayPort), psk, cts.Token, transport: CarrierSelectionMode.Udp,
            vpnGateway: gateway));
        try
        {
            await Task.Delay(150, cts.Token);
            await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, relayPort), psk,
                options: new RelayStreamClientOptions
                {
                    Carrier = CarrierSelectionMode.Udp,
                    HandshakeTimeout = TimeSpan.FromSeconds(10),
                    L3Datagrams = new TunnelDatagramRailOptions(),
                }, ct: cts.Token);
            Assert.True(client.SupportsL3Vpn);
            Assert.False(client.SupportsL3Datagrams);
            Assert.Null(client.L3DatagramChannel);
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await client.SendRawIpAsync(new byte[20], cts.Token));
            // The reserved stream remains a legacy control/stream transport for old peers only; no raw-IP rail exists.
            await using MuxStream control = await client.OpenL3VpnAsync(cts.Token);
            Assert.Equal(L3VpnProtocol.StreamHost, control.TargetHost);
        }
        finally
        {
            cts.Cancel();
            Assert.Equal(0, await relayTask.WaitAsync(TimeSpan.FromSeconds(15)));
        }
    }

    [Fact]
    public async Task L3DatagramOptions_RejectUpstreamStreamCombination_AndInvalidRailTuning()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => ConnectWithInvalidOptionsAsync(new RelayStreamClientOptions
        {
            UseUpstreamStreams = true,
            L3Datagrams = new TunnelDatagramRailOptions(),
        }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ConnectWithInvalidOptionsAsync(new RelayStreamClientOptions
        {
            L3Datagrams = new TunnelDatagramRailOptions { Harq = true },
        }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ConnectWithInvalidOptionsAsync(new RelayStreamClientOptions
        {
            L3Datagrams = new TunnelDatagramRailOptions { InboundQueueCapacity = 0 },
        }));
    }

    private static async Task ConnectWithInvalidOptionsAsync(RelayStreamClientOptions options)
    {
        byte[] psk = new byte[ProtocolConstants.KeySize];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await RelayStreamClient.ConnectAsync(new IPEndPoint(IPAddress.Loopback, 1), psk, options: options, ct: cts.Token);
    }

    private static int GetFreeTcpPort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    private static int GetFreeUdpPort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what, int timeoutMs = 5000)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("Timed out waiting for " + what + ".");
            await Task.Delay(10);
        }
    }

    private static byte[] BuildIcmpEcho(IPAddress source, IPAddress destination, ushort identifier, ushort sequence, ReadOnlySpan<byte> payload)
    {
        var icmp = new byte[8 + payload.Length];
        icmp[0] = 8;
        BinaryPrimitives.WriteUInt16BigEndian(icmp.AsSpan(4), identifier);
        BinaryPrimitives.WriteUInt16BigEndian(icmp.AsSpan(6), sequence);
        payload.CopyTo(icmp.AsSpan(8));
        BinaryPrimitives.WriteUInt16BigEndian(icmp.AsSpan(2), L3VpnPacketCodec.ComputeChecksum(icmp));

        var packet = new byte[20 + icmp.Length];
        packet[0] = 0x45;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), checked((ushort)packet.Length));
        packet[8] = 64;
        packet[9] = 1;
        source.GetAddressBytes().CopyTo(packet, 12);
        destination.GetAddressBytes().CopyTo(packet, 16);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(10), L3VpnPacketCodec.ComputeChecksum(packet.AsSpan(0, 20)));
        icmp.CopyTo(packet.AsSpan(20));
        return packet;
    }

    /// <summary>Lossy/reordering UDP relay path for one client; small control datagrams pass untouched.</summary>
    private sealed class UdpLossReorderProxy : IAsyncDisposable
    {
        private const int LargeDatagramFloor = 300;
        private readonly IPEndPoint _relayEndPoint;
        private readonly Socket _listen;
        private readonly Socket _upstream;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _clientToServer;
        private readonly Task _serverToClient;
        private readonly object _gate = new();
        private IPEndPoint? _clientEndPoint;
        private int _dropClientToServerLarge;
        private int _dropServerToClientLarge;
        private bool _swapNextServerToClientLargePair;
        private byte[]? _heldServerToClient;
        private int _droppedClientToServerLarge;
        private int _droppedServerToClientLarge;
        private int _swappedServerToClientLargePairs;

        public UdpLossReorderProxy(int relayPort)
        {
            _relayEndPoint = new IPEndPoint(IPAddress.Loopback, relayPort);
            _listen = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _listen.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            _upstream = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _upstream.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            ListenPort = ((IPEndPoint)_listen.LocalEndPoint!).Port;
            _clientToServer = Task.Run(ClientToServerAsync);
            _serverToClient = Task.Run(ServerToClientAsync);
        }

        public int ListenPort { get; }
        public int DroppedClientToServerLarge => Volatile.Read(ref _droppedClientToServerLarge);
        public int DroppedServerToClientLarge => Volatile.Read(ref _droppedServerToClientLarge);
        public int SwappedServerToClientLargePairs => Volatile.Read(ref _swappedServerToClientLargePairs);

        public void Arm(int dropClientToServerLarge, int dropServerToClientLarge, bool swapNextServerToClientLargePair)
        {
            lock (_gate)
            {
                _dropClientToServerLarge = dropClientToServerLarge;
                _dropServerToClientLarge = dropServerToClientLarge;
                _swapNextServerToClientLargePair = swapNextServerToClientLargePair;
            }
        }

        private async Task ClientToServerAsync()
        {
            var buffer = new byte[65535];
            EndPoint any = new IPEndPoint(IPAddress.Any, 0);
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    SocketReceiveFromResult received = await _listen.ReceiveFromAsync(buffer, SocketFlags.None, any, _cts.Token);
                    if (received.ReceivedBytes <= 0) continue;
                    var remote = (IPEndPoint)received.RemoteEndPoint;
                    Volatile.Write(ref _clientEndPoint, remote);
                    bool drop = false;
                    if (received.ReceivedBytes >= LargeDatagramFloor)
                    {
                        lock (_gate)
                        {
                            if (_dropClientToServerLarge > 0)
                            {
                                _dropClientToServerLarge--;
                                drop = true;
                            }
                        }
                    }
                    if (drop)
                    {
                        Interlocked.Increment(ref _droppedClientToServerLarge);
                        continue;
                    }
                    await _upstream.SendToAsync(buffer.AsMemory(0, received.ReceivedBytes), SocketFlags.None, _relayEndPoint, _cts.Token);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException || (ex is SocketException && _cts.IsCancellationRequested))
            {
            }
        }

        private async Task ServerToClientAsync()
        {
            var buffer = new byte[65535];
            EndPoint any = new IPEndPoint(IPAddress.Any, 0);
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    SocketReceiveFromResult received = await _upstream.ReceiveFromAsync(buffer, SocketFlags.None, any, _cts.Token);
                    if (received.ReceivedBytes <= 0) continue;
                    IPEndPoint? client = Volatile.Read(ref _clientEndPoint);
                    if (client is null) continue;
                    byte[] payload = buffer.AsSpan(0, received.ReceivedBytes).ToArray();
                    byte[]? first = null;
                    byte[]? second = null;
                    bool drop = false;
                    if (payload.Length >= LargeDatagramFloor)
                    {
                        lock (_gate)
                        {
                            if (_dropServerToClientLarge > 0)
                            {
                                _dropServerToClientLarge--;
                                drop = true;
                            }
                            else if (_swapNextServerToClientLargePair)
                            {
                                if (_heldServerToClient is null)
                                {
                                    _heldServerToClient = payload;
                                    continue;
                                }
                                first = payload;
                                second = _heldServerToClient;
                                _heldServerToClient = null;
                                _swapNextServerToClientLargePair = false;
                                _swappedServerToClientLargePairs++;
                            }
                        }
                    }
                    if (drop)
                    {
                        Interlocked.Increment(ref _droppedServerToClientLarge);
                        continue;
                    }
                    if (first is not null)
                    {
                        await _listen.SendToAsync(first, SocketFlags.None, client, _cts.Token);
                        await _listen.SendToAsync(second!, SocketFlags.None, client, _cts.Token);
                        continue;
                    }
                    await _listen.SendToAsync(payload, SocketFlags.None, client, _cts.Token);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException || (ex is SocketException && _cts.IsCancellationRequested))
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listen.Dispose();
            _upstream.Dispose();
            try { await Task.WhenAll(_clientToServer, _serverToClient).ConfigureAwait(false); } catch (Exception) { }
            _cts.Dispose();
        }
    }
}
