using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using TsubasaSharp.Client.Net;
using TsubasaSharp.L3Vpn;
using TsubasaSharp.Tun.Runtime;
using Xunit;

namespace TsubasaSharp.TunnelHost.Tests;

public sealed class TunnelHostL3NegotiationTests
{
    private static readonly IPAddress ClientV4 = IPAddress.Parse("10.111.222.1");
    private static readonly IPAddress ClientV6 = IPAddress.Parse("fd74:7375:6261::1");
    private static readonly IPAddress RemoteV4 = IPAddress.Parse("198.51.100.7");
    private static readonly IPAddress RemoteV6 = IPAddress.Parse("2001:db8::7");
    private static readonly IPAddress RelayV4 = IPAddress.Parse("192.0.2.10");
    private static readonly IPAddress RelayV6 = IPAddress.Parse("2001:db8::10");

    private static L3VpnGatewayOptions GatewayOptions(bool enableIpv6) => new()
    {
        ClientNetworks = [L3VpnCidr.Parse("10.111.222.0/24"), L3VpnCidr.Parse("fd74:7375:6261::/64")],
        AllowedNetworks = [L3VpnCidr.Parse("0.0.0.0/0"), L3VpnCidr.Parse("::/0")],
        LocalAddresses = [IPAddress.Parse("10.111.222.2"), IPAddress.Parse("fd74:7375:6261::2")],
        Mtu = 1280,
        EnableIpv6 = enableIpv6,
    };

    private static TunnelHostOptions Options(
        TempFolder folder, FakeTunnelPlatform platform, ITunDevice device,
        Func<CancellationToken, ValueTask<L3VpnDatagramSessionTransport?>> factory, bool require = false)
    {
        return new TunnelHostOptions
        {
            EnableL3Vpn = true,
            RequireL3Vpn = require,
            EnableFakeIp = !require,
            Netstack = TunNetstack.Managed,
            EnableIpv6 = false,
            TunnelAddress = ClientV4,
            PrefixLength = 24,
            Mtu = 1400,
            L3VpnIpv6Mode = L3VpnIpv6Mode.Auto,
            L3VpnIpv6Address = ClientV6,
            L3VpnIpv6PrefixLength = 64,
            DnsServers = [IPAddress.Parse("1.1.1.1")],
            RelayBypassAddresses = [RelayV4, RelayV6],
            L3VpnTransportFactory = factory,
            RuleText = require ? null : "RULE MATCH,REJECT",
            Platform = platform,
            DeviceFactory = _ => device,
            JournalPath = folder.JournalPath,
        };
    }

    [Fact]
    public async Task AutoMode_Ipv6Granted_NegotiatesBeforeCapture_AppliesNegotiatedMtuAndExchangesDatagrams()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        var device = new ChannelTunDevice();
        var forwarder = new RecordingForwarder();
        await using var gateway = new L3VpnGateway(GatewayOptions(enableIpv6: true), forwarder);
        await using TestStreamPair pair = await TestStreamPair.CreateAsync();
        var (clientPackets, serverPackets) = L3VpnInMemoryDatagramChannel.CreatePair();
        Task gatewaySession = gateway.RunSessionAsync(pair.Server, serverPackets);
        int factoryCalls = 0;
        Func<CancellationToken, ValueTask<L3VpnDatagramSessionTransport?>> factory = _ =>
        {
            Interlocked.Increment(ref factoryCalls);
            return ValueTask.FromResult<L3VpnDatagramSessionTransport?>(new L3VpnDatagramSessionTransport
            {
                ControlStream = pair.Client,
                Packets = clientPackets,
            });
        };

        await using var host = new TunnelHost(Options(folder, platform, device, factory));
        await host.StartAsync();
        await TestWait.ForStateAsync(host, TunnelHostState.Running);
        await TestWaitUntilAsync(() => host.GetSnapshot().DataPlane.L3Vpn.Active, "L3 datagram pump active");
        TunnelHostSnapshot snapshot = host.GetSnapshot();

        Assert.Equal(1, factoryCalls);
        Assert.Equal(1, platform.CaptureCalls);
        TunnelPlatformRequest request = platform.LastCaptureRequest!;
        Assert.True(request.EnableIpv6);
        Assert.False(request.BlockIpv6);
        Assert.Equal(1280, request.Mtu);
        Assert.Equal(ClientV6, request.Ipv6TunnelAddress);
        Assert.Equal(64, request.Ipv6PrefixLength);
        Assert.Equal(new[] { IPAddress.Parse("10.111.222.2"), IPAddress.Parse("fd74:7375:6261::2") }, request.DnsServers);
        Assert.Equal(new[] { RelayV4, RelayV6 }, request.BypassAddresses);
        Assert.True(snapshot.IsLayer3);
        Assert.Equal("l3-datagram", snapshot.L3Backend);
        Assert.Equal(L3VpnIpv6Mode.Auto, snapshot.Ipv6Mode);
        Assert.True(snapshot.Ipv6Negotiated);
        Assert.Equal(1280, snapshot.NegotiatedMtu);
        Assert.Equal(0, platform.CreateSocketProtectorCalls);

        await device.SendAsync(Udp(ClientV4, 40000, RemoteV4, 53, "ping"u8));
        await TestWaitUntilAsync(() => forwarder.Count == 1, "IPv4 datagram forwarded by the gateway");
        await device.SendAsync(Udp(ClientV6, 40001, RemoteV6, 53, "ping"u8));
        await TestWaitUntilAsync(() => forwarder.Count == 2, "IPv6 datagram forwarded by the gateway");

        await host.StopAsync();
        Assert.Equal(TunnelHostState.Stopped, host.GetSnapshot().State);
        Assert.Equal(1, platform.RestoreCalls);
        Assert.True(platform.RestoreRequests[0].BlockIpv6 == false);
        Assert.True(platform.RestoreRequests[0].EnableIpv6);
        Assert.Equal(1, device.DisposeCount);
        Assert.NotSame(Task.CompletedTask, gatewaySession);
    }

    [Fact]
    public async Task AutoMode_Ipv6Denied_InstallsBlockRoutesWithoutV6AddressDnsOrBypass_AndDropsV6Locally()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        var device = new ChannelTunDevice();
        var forwarder = new RecordingForwarder();
        await using var gateway = new L3VpnGateway(GatewayOptions(enableIpv6: false), forwarder);
        await using TestStreamPair pair = await TestStreamPair.CreateAsync();
        var (clientPackets, serverPackets) = L3VpnInMemoryDatagramChannel.CreatePair();
        Task gatewaySession = gateway.RunSessionAsync(pair.Server, serverPackets);
        Func<CancellationToken, ValueTask<L3VpnDatagramSessionTransport?>> factory = _ =>
            ValueTask.FromResult<L3VpnDatagramSessionTransport?>(new L3VpnDatagramSessionTransport
            {
                ControlStream = pair.Client,
                Packets = clientPackets,
            });

        await using var host = new TunnelHost(Options(folder, platform, device, factory));
        await host.StartAsync();
        await TestWait.ForStateAsync(host, TunnelHostState.Running);
        await TestWaitUntilAsync(() => host.GetSnapshot().DataPlane.L3Vpn.Active, "L3 datagram pump active");
        TunnelHostSnapshot snapshot = host.GetSnapshot();

        TunnelPlatformRequest request = platform.LastCaptureRequest!;
        Assert.True(request.EnableIpv6);
        Assert.True(request.BlockIpv6);
        Assert.Equal(ClientV6, request.Ipv6TunnelAddress);
        Assert.Equal(64, request.Ipv6PrefixLength);
        Assert.Equal(new[] { IPAddress.Parse("10.111.222.2") }, request.DnsServers);
        Assert.Equal(new[] { RelayV4 }, request.BypassAddresses);
        Assert.True(snapshot.IsLayer3);
        Assert.False(snapshot.Ipv6Negotiated);
        Assert.Equal(1280, snapshot.NegotiatedMtu);
        Assert.True(snapshot.DataPlane.L3Vpn.Ipv6Denied);

        await device.SendAsync(Udp(ClientV6, 40001, RemoteV6, 53, "ping"u8));
        await TestWaitUntilAsync(() => host.GetSnapshot().DataPlane.L3Vpn.LocalDrops == 1, "IPv6 packet dropped locally");
        Assert.Equal(0, forwarder.Count);
        await device.SendAsync(Udp(ClientV4, 40000, RemoteV4, 53, "ping"u8));
        await TestWaitUntilAsync(() => forwarder.Count == 1, "IPv4 datagram still forwarded");

        await host.StopAsync();
        Assert.Equal(1, platform.RestoreCalls);
        Assert.True(platform.RestoreRequests[0].BlockIpv6);
        Assert.Equal(1, device.DisposeCount);
        Assert.NotSame(Task.CompletedTask, gatewaySession);
    }

    [Fact]
    public async Task AutoMode_FactoryReturnsNull_FallsBackToManagedLocalTerminationWithIpv6Block()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        var device = new ChannelTunDevice();
        int calls = 0;
        Func<CancellationToken, ValueTask<L3VpnDatagramSessionTransport?>> factory = _ =>
        {
            Interlocked.Increment(ref calls);
            return ValueTask.FromResult<L3VpnDatagramSessionTransport?>(null);
        };

        await using var host = new TunnelHost(Options(folder, platform, device, factory));
        await host.StartAsync();
        TunnelHostSnapshot snapshot = await TestWait.ForStateAsync(host, TunnelHostState.Running);

        Assert.Equal(1, calls);
        TunnelPlatformRequest request = platform.LastCaptureRequest!;
        Assert.True(request.EnableIpv6);
        Assert.True(request.BlockIpv6);
        Assert.Equal(ClientV6, request.Ipv6TunnelAddress);
        Assert.Equal(64, request.Ipv6PrefixLength);
        Assert.DoesNotContain(request.DnsServers, static a => a.AddressFamily == AddressFamily.InterNetworkV6);
        Assert.Equal(new[] { RelayV4 }, request.BypassAddresses);
        Assert.False(snapshot.IsLayer3);
        Assert.Equal("local-termination", snapshot.L3Backend);
        Assert.Equal(L3VpnIpv6Mode.Auto, snapshot.Ipv6Mode);
        Assert.False(snapshot.Ipv6Negotiated);
        Assert.Equal(1400, snapshot.NegotiatedMtu);
        Assert.False(snapshot.DataPlane.L3Vpn.Active);
        Assert.Contains(host.GetLogs(), static e => e.Code == "L3VpnFallback");

        await host.StopAsync();
        Assert.Equal(TunnelHostState.Stopped, host.GetSnapshot().State);
        Assert.Equal(1, platform.RestoreCalls);
        Assert.True(platform.RestoreRequests[0].BlockIpv6);
        Assert.Equal(1, device.DisposeCount);
    }

    [Fact]
    public async Task RequireMode_NoLayer3Gateway_FailsClosedBeforeAnyCaptureOrJournal()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        var device = new ChannelTunDevice();
        Func<CancellationToken, ValueTask<L3VpnDatagramSessionTransport?>> factory = _ =>
            ValueTask.FromResult<L3VpnDatagramSessionTransport?>(null);

        await using var host = new TunnelHost(Options(folder, platform, device, factory, require: true));
        TunnelHostException ex = await Assert.ThrowsAsync<TunnelHostException>(() => host.StartAsync());
        Assert.Equal(TunnelHostErrorCode.L3VpnNegotiationFailed, ex.Code);
        Assert.Equal(0, platform.CaptureCalls);
        Assert.Equal(0, platform.ApplyCalls);
        Assert.False(File.Exists(folder.JournalPath));
        Assert.Equal(TunnelHostState.Stopped, host.GetSnapshot().State);
        Assert.Equal(0, device.DisposeCount);
        Assert.Equal(0, platform.RestoreCalls);
    }

    [Fact]
    public async Task RequireMode_TransportThrows_IsVisibleFailure_NoFallback()
    {
        using var folder = new TempFolder();
        var platform = new FakeTunnelPlatform(folder.JournalPath);
        var device = new ChannelTunDevice();
        Func<CancellationToken, ValueTask<L3VpnDatagramSessionTransport?>> factory = _ =>
            ValueTask.FromException<L3VpnDatagramSessionTransport?>(new IOException("rail lost"));

        await using var host = new TunnelHost(Options(folder, platform, device, factory));
        TunnelHostException ex = await Assert.ThrowsAsync<TunnelHostException>(() => host.StartAsync());
        Assert.Equal(TunnelHostErrorCode.L3VpnNegotiationFailed, ex.Code);
        Assert.Equal(0, platform.CaptureCalls);
        Assert.Equal(TunnelHostState.Stopped, host.GetSnapshot().State);
    }

    private static async Task TestWaitUntilAsync(Func<bool> condition, string what, int timeoutMs = 5000)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Timed out waiting for " + what + ".");
            await Task.Delay(10).ConfigureAwait(false);
        }
    }

    private static byte[] Udp(IPAddress source, int sourcePort, IPAddress destination, int destinationPort, ReadOnlySpan<byte> payload)
    {
        var udp = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt16BigEndian(udp, checked((ushort)sourcePort));
        BinaryPrimitives.WriteUInt16BigEndian(udp.AsSpan(2), checked((ushort)destinationPort));
        BinaryPrimitives.WriteUInt16BigEndian(udp.AsSpan(4), checked((ushort)udp.Length));
        payload.CopyTo(udp.AsSpan(8));
        ushort checksum = TransportChecksum(source, destination, 17, udp);
        if (checksum == 0) checksum = 0xFFFF;
        BinaryPrimitives.WriteUInt16BigEndian(udp.AsSpan(6), checksum);
        if (source.AddressFamily == AddressFamily.InterNetwork)
        {
            var packet = new byte[20 + udp.Length];
            packet[0] = 0x45;
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), checked((ushort)packet.Length));
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4), 1);
            packet[8] = 64;
            packet[9] = 17;
            source.GetAddressBytes().CopyTo(packet, 12);
            destination.GetAddressBytes().CopyTo(packet, 16);
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(10), L3VpnPacketCodec.ComputeChecksum(packet.AsSpan(0, 20)));
            udp.CopyTo(packet.AsSpan(20));
            return packet;
        }
        var v6 = new byte[40 + udp.Length];
        v6[0] = 0x60;
        BinaryPrimitives.WriteUInt16BigEndian(v6.AsSpan(4), checked((ushort)udp.Length));
        v6[6] = 17;
        v6[7] = 64;
        source.GetAddressBytes().CopyTo(v6, 8);
        destination.GetAddressBytes().CopyTo(v6, 24);
        udp.CopyTo(v6.AsSpan(40));
        return v6;
    }

    private static ushort TransportChecksum(IPAddress source, IPAddress destination, byte protocol, ReadOnlySpan<byte> payload)
    {
        bool ipv4 = source.AddressFamily == AddressFamily.InterNetwork;
        int pseudoLength = ipv4 ? 12 : 40;
        var buffer = new byte[pseudoLength + payload.Length];
        source.GetAddressBytes().CopyTo(buffer, 0);
        destination.GetAddressBytes().CopyTo(buffer, ipv4 ? 4 : 16);
        if (ipv4)
        {
            buffer[9] = protocol;
            BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(10), checked((ushort)payload.Length));
        }
        else
        {
            BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(32), checked((uint)payload.Length));
            buffer[39] = protocol;
        }
        payload.CopyTo(buffer.AsSpan(pseudoLength));
        return L3VpnPacketCodec.ComputeChecksum(buffer);
    }

    private sealed class RecordingForwarder : IL3VpnPacketForwarder
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);
        public ValueTask ForwardAsync(ReadOnlyMemory<byte> packet, IL3VpnReturnPath returnPath, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ChannelTunDevice : ITunDevice
    {
        private readonly Channel<byte[]> _inbound = Channel.CreateUnbounded<byte[]>();
        private readonly object _gate = new();
        private readonly List<byte[]> _written = new();
        private int _disposeCount;
        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public ValueTask SendAsync(byte[] packet) { _inbound.Writer.TryWrite(packet); return ValueTask.CompletedTask; }
        public async ValueTask<int> ReadPacketAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            byte[] packet = await _inbound.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            packet.CopyTo(buffer);
            return packet.Length;
        }
        public ValueTask WritePacketAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellationToken = default)
        {
            lock (_gate) _written.Add(packet.ToArray());
            return ValueTask.CompletedTask;
        }
        public ValueTask DisposeAsync() { Interlocked.Increment(ref _disposeCount); _inbound.Writer.TryComplete(); return ValueTask.CompletedTask; }
    }

    private sealed class TestStreamPair : IAsyncDisposable
    {
        private readonly TcpClient _client;
        private readonly TcpClient _server;
        private TestStreamPair(TcpClient client, TcpClient server) { _client = client; _server = server; Client = client.GetStream(); Server = server.GetStream(); }
        public Stream Client { get; }
        public Stream Server { get; }
        public static async Task<TestStreamPair> CreateAsync()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
                Task connect = client.ConnectAsync(IPAddress.Loopback, port);
                TcpClient server = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                await connect.ConfigureAwait(false);
                server.NoDelay = true;
                return new TestStreamPair(client, server);
            }
            finally { listener.Stop(); }
        }
        public ValueTask DisposeAsync() { _client.Dispose(); _server.Dispose(); return ValueTask.CompletedTask; }
    }
}
