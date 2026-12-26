using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using TsubasaSharp.Carrier;
using TsubasaSharp.Cli;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Client.Relay;
using TsubasaSharp.Crypto;
using TsubasaSharp.L3Vpn;
using TsubasaSharp.Share;
using TsubasaSharp.Streams;

namespace TsubasaSharp.Protocol.Tests;

public sealed class CliL3VpnRelayTests
{
    private const string SamplePassword = "l3-vpn-relay-test-password-0123456789abcdef";

    [Fact]
    public async Task Relay_WithoutGateway_DoesNotNegotiateL3VpnCapability()
    {
        int port = GetFreeUdpPort();
        byte[] psk = PasswordKeyDerivation.DerivePsk(SamplePassword);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        Task<int> relayTask = Task.Run(() => StreamRelayRuntime.RunRelayAsync(new IPEndPoint(IPAddress.Loopback, port), psk, cts.Token));
        try
        {
            await Task.Delay(100, cts.Token);
            await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, port), psk,
                options: new RelayStreamClientOptions { HandshakeTimeout = TimeSpan.FromSeconds(10) }, ct: cts.Token);
            Assert.False(client.SupportsL3Vpn);
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.OpenL3VpnAsync(cts.Token).AsTask());
            Assert.True(client.IsAlive);
        }
        finally
        {
            cts.Cancel();
            Assert.Equal(0, await relayTask.WaitAsync(TimeSpan.FromSeconds(15)));
        }
    }

    [Fact]
    public async Task Relay_WithGateway_AdvertisesL3Vpn_DispatchesReservedStream_AndAnswersLocalIcmpEcho()
    {
        int port = GetFreeUdpPort();
        byte[] psk = PasswordKeyDerivation.DerivePsk(SamplePassword);
        IPAddress gatewayV4 = IPAddress.Parse("10.66.0.254");
        IPAddress clientV4 = IPAddress.Parse("10.66.0.2");
        await using var gateway = new L3VpnGateway(new L3VpnGatewayOptions
        {
            ClientNetworks = [L3VpnCidr.Parse("10.66.0.0/24")],
            AllowedNetworks = [L3VpnCidr.Parse("10.66.0.0/24")],
            LocalAddresses = [gatewayV4],
            Mtu = 1400,
            MaxPacketBytes = L3VpnProtocol.MaxPacketBytes,
            MaxSessions = 4,
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        Task<int> relayTask = Task.Run(() => StreamRelayRuntime.RunRelayAsync(
            new IPEndPoint(IPAddress.Loopback, port), psk, cts.Token, vpnGateway: gateway));
        try
        {
            await Task.Delay(100, cts.Token);
            // The legacy stream VPN is explicit fixed-carrier TSMS/1. Auto mode now negotiates
            // the upstream stream protocol and (when advertised) live carrier migration.
            await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, port), psk,
                options: new RelayStreamClientOptions { Carrier = TsubasaSharp.Carrier.CarrierSelectionMode.Udp, HandshakeTimeout = TimeSpan.FromSeconds(10) }, ct: cts.Token);
            Assert.True(client.SupportsL3Vpn);

            await using MuxStream stream = await client.OpenL3VpnAsync(cts.Token);
            Assert.Equal(L3VpnProtocol.StreamHost, stream.TargetHost);
            Assert.Equal(L3VpnProtocol.StreamPort, stream.TargetPort);
            L3VpnClientSession session = await L3VpnClientSession.ConnectAsync(stream, new L3VpnClientOptions
            {
                IPv4Address = clientV4,
                Mtu = 1400,
            }, cts.Token);
            Assert.Equal(1400, session.Mtu);
            Assert.Equal(1, gateway.GetSnapshot().ActiveSessions);

            byte[] payload = Encoding.UTF8.GetBytes("gateway-local-echo");
            byte[] request = BuildIcmpEcho(clientV4, gatewayV4, 0x1111, 3, payload);
            Assert.True(await session.SendPacketAsync(request, cts.Token));
            byte[]? reply = await session.ReadPacketAsync(cts.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotNull(reply);
            Assert.True(L3VpnPacketCodec.TryParse(reply!, out L3VpnPacket parsed, out string? error), error);
            Assert.Equal((byte)1, parsed.Protocol);
            Assert.Equal(gatewayV4, parsed.Source);
            Assert.Equal(clientV4, parsed.Destination);
            Assert.Equal((byte)0, reply![parsed.TransportOffset]);
            Assert.Equal((byte)0, reply[parsed.TransportOffset + 1]);
            Assert.Equal((ushort)0x1111, BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(parsed.TransportOffset + 4)));
            Assert.Equal((ushort)3, BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(parsed.TransportOffset + 6)));
            Assert.Equal(payload, reply.AsSpan(parsed.TransportOffset + 8, parsed.TransportLength - 8).ToArray());

            await session.CloseAsync(cts.Token);
            await WaitUntilAsync(() => gateway.GetSnapshot().ActiveSessions == 0, "gateway session to close");
            Assert.Equal(1, gateway.GetSnapshot().EchoReplies);
            Assert.Equal(1, gateway.GetSnapshot().TotalSessions);
            Assert.True(client.IsAlive);
        }
        finally
        {
            cts.Cancel();
            Assert.Equal(0, await relayTask.WaitAsync(TimeSpan.FromSeconds(15)));
        }
    }

    [Fact]
    public async Task Serve_DefaultServerConfig_OffersLayer3GatewayWithDefaultIdentitiesAndGrantsIpv6()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        string directory = Directory.CreateTempSubdirectory("tsubasa-l3-serve-").FullName;
        Task<int>? serveTask = null;
        try
        {
            int port = GetFreeUdpPort();
            string credential = "l3-default-serve-password-0123456789abcdef";
            var profile = new ShareProfile
            {
                Name = "l3-default-serve",
                ServerHost = "127.0.0.1",
                ServerPort = port,
                FecGeneration = 16,
                FecRepairs = 0,
                Harq = false,
                Reorder = false,
                ObfsPrefix = ObfsPrefix.Off,
                Password = credential,
            };
            string configPath = Path.Combine(directory, "server.json");
            string statePath = Path.Combine(directory, "serve-state.json");
            // No explicit vpn argument: the default generated server config must already carry a gateway.
            ServerConfigFile.Create(profile, new IPEndPoint(IPAddress.Loopback, port), CarrierSelectionMode.Udp).Save(configPath, overwrite: false);
            Assert.NotNull(ServerConfigFile.Load(configPath).Vpn);

            var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<int> serving = Task.Run(() => ServeCommand.RunRelayAsync(new ServeOptions(configPath, statePath), cts.Token, () => running.TrySetResult()));
            serveTask = serving;
            Task first = await Task.WhenAny(running.Task, serving, Task.Delay(15000, cts.Token));
            Assert.True(first == running.Task, "serve did not reach the running state in time.");

            byte[] psk = PasswordKeyDerivation.DerivePsk(credential);
            await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, port), psk,
                options: new RelayStreamClientOptions { HandshakeTimeout = TimeSpan.FromSeconds(10), L3Datagrams = new TunnelDatagramRailOptions() }, ct: cts.Token);
            Assert.True(client.SupportsL3Vpn);
            Assert.True(client.SupportsL3Datagrams);
            Assert.NotNull(client.L3DatagramChannel);

            await using MuxStream stream = await client.OpenL3VpnAsync(cts.Token);
            L3VpnClientSession session = await L3VpnClientSession.ConnectAsync(stream, client.L3DatagramChannel!, new L3VpnClientOptions
            {
                IPv4Address = IPAddress.Parse("10.111.222.1"),
                IPv6Address = IPAddress.Parse("fd74:7375:6261::1"),
                Ipv6Mode = L3VpnIpv6Mode.Auto,
                Mtu = L3VpnProtocol.DefaultMtu,
            }, cts.Token);
            Assert.True(session.Ipv6Negotiated);
            Assert.Equal(L3VpnProtocol.DefaultMtu, session.Mtu);

            // The default gateway owns 10.111.222.2 (v4 DNS sink / local address) and answers its echo.
            IPAddress sink = IPAddress.Parse("10.111.222.2");
            byte[] request = BuildIcmpEcho(IPAddress.Parse("10.111.222.1"), sink, 0x2222, 1, Encoding.UTF8.GetBytes("default-gateway"));
            Assert.True(await session.SendPacketAsync(request, cts.Token));
            byte[]? reply = await session.ReadPacketAsync(cts.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotNull(reply);
            Assert.True(L3VpnPacketCodec.TryParse(reply!, out L3VpnPacket parsed, out string? error), error);
            Assert.Equal((byte)1, parsed.Protocol);
            Assert.Equal(sink, parsed.Source);
            Assert.Equal(IPAddress.Parse("10.111.222.1"), parsed.Destination);
            Assert.Equal((byte)0, reply![parsed.TransportOffset]);
            Assert.Equal(request.AsSpan(parsed.TransportOffset + 8).ToArray(), reply.AsSpan(parsed.TransportOffset + 8, parsed.TransportLength - 8).ToArray());

            await session.CloseAsync(cts.Token);
        }
        finally
        {
            await cts.CancelAsync();
            if (serveTask is not null) Assert.Equal(0, await serveTask.WaitAsync(TimeSpan.FromSeconds(15)));
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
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
}
