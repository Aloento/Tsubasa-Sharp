using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using TsubasaSharp.Cli;
using TsubasaSharp.Client.Relay;
using TsubasaSharp.Crypto;
using TsubasaSharp.L3Vpn;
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
            await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(
                new IPEndPoint(IPAddress.Loopback, port), psk,
                options: new RelayStreamClientOptions { HandshakeTimeout = TimeSpan.FromSeconds(10) }, ct: cts.Token);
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
