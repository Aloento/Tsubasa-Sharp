using System.Buffers.Binary;
using System.Net;
using System.Text;
using TsubasaSharp.Client.Relay;
using TsubasaSharp.Crypto;
using TsubasaSharp.L3Vpn;

namespace TsubasaSharp.Tun.Runtime.Tests;

/// <summary>
/// In-process Layer 3 loopback topology: FakeTunDevice -> real TunDataPlane Layer 3 tunnel -> real relay
/// client/mux over loopback UDP -> real L3VpnGateway session -> userspace forwarder (managed UDP
/// NAT and TCP terminator) -> real loopback echo servers. No host TUN device or admin rights.
/// </summary>
internal sealed class L3VpnE2EHarness : IAsyncDisposable
{
    public required LoopbackRelay Relay { get; init; }
    public required FakeTunDevice Device { get; init; }
    public required TunDataPlane Plane { get; init; }
    public required L3VpnGateway Gateway { get; init; }
    public required L3VpnUserspaceForwarder Forwarder { get; init; }

    public static async Task<L3VpnE2EHarness> StartAsync(
        int clientMtu = 1400,
        int gatewayMtu = 1400,
        int maxPacketBytes = L3VpnProtocol.MaxPacketBytes,
        int tunnelMaxPacketBytes = L3VpnProtocol.MaxPacketBytes)
    {
        L3VpnCidr[] allowed = [L3VpnCidr.Parse("127.0.0.0/8"), L3VpnCidr.Parse("::1/128")];
        var forwarder = new L3VpnUserspaceForwarder(new L3VpnUserspaceForwarderOptions
        {
            AllowedNetworks = allowed,
            MaxPacketBytes = maxPacketBytes,
        });
        var gateway = new L3VpnGateway(new L3VpnGatewayOptions
        {
            ClientNetworks = [L3VpnCidr.Parse("10.0.0.0/24"), L3VpnCidr.Parse("fd00::/64")],
            AllowedNetworks = allowed,
            LocalAddresses = [L3VpnTunPackets.GatewayV4, L3VpnTunPackets.GatewayV6],
            MaxPacketBytes = maxPacketBytes,
            Mtu = gatewayMtu,
            MaxSessions = 8,
        }, forwarder);

        byte[] psk = RelayTestData.NewPsk();
        var relay = new LoopbackRelay(
            psk,
            capabilities: ProtocolV2.CapTsm | ProtocolV2.Cap312 | L3VpnProtocol.Capability,
            handler: async (stream, ct) =>
            {
                stream.AcceptOpen();
                await gateway.RunSessionAsync(stream, ct).ConfigureAwait(false);
            });
        var device = new FakeTunDevice();
        var plane = new TunDataPlane(new TunDataPlaneOptions
        {
            Device = device,
            L3Vpn = new L3VpnTunnelOptions
            {
                Client = new L3VpnClientOptions
                {
                    IPv4Address = L3VpnTunPackets.ClientV4,
                    IPv6Address = L3VpnTunPackets.ClientV6,
                    Mtu = clientMtu,
                },
                MaxPacketBytes = tunnelMaxPacketBytes,
            },
            RelayClientFactory = ct => RelayStreamClient.ConnectAsync(
                relay.EndPoint, psk,
                options: new RelayStreamClientOptions { HandshakeTimeout = TimeSpan.FromSeconds(10) },
                ct: ct),
        });
        await plane.StartAsync();
        await TestWait.UntilAsync(
            () => plane.GetSnapshot().L3Vpn.Active && relay.ActiveHandlers == 1,
            "the Layer 3 tunnel and gateway session to become active");
        return new L3VpnE2EHarness
        {
            Relay = relay,
            Device = device,
            Plane = plane,
            Gateway = gateway,
            Forwarder = forwarder,
        };
    }

    public async ValueTask DisposeAsync()
    {
        try { await Plane.DisposeAsync().ConfigureAwait(false); }
        finally
        {
            try { await Gateway.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                try { await Forwarder.DisposeAsync().ConfigureAwait(false); }
                finally { await Relay.DisposeAsync().ConfigureAwait(false); }
            }
        }
    }
}

public sealed class L3VpnE2ETests
{
    [Fact]
    public async Task Ipv4AndIpv6Udp_FlowEndToEnd_ThroughRelayGatewayAndUserspaceNat()
    {
        await using L3VpnE2EHarness harness = await L3VpnE2EHarness.StartAsync();

        await using (var server4 = new LoopbackUdpEchoServer(IPAddress.Loopback))
        {
            byte[] payload = Encoding.UTF8.GetBytes("ipv4 udp through the l3 data plane");
            harness.Device.Enqueue(IpPacketWriter.BuildUdp(
                IpVersion.IPv4,
                L3VpnTunPackets.ToIp(L3VpnTunPackets.ClientV4), 40001,
                L3VpnTunPackets.ToIp(IPAddress.Loopback), server4.Port,
                payload));
            UdpObservation reply = await TestWire.ReadUdpAsync(harness.Device, observation =>
                observation.Ip.Version == IpVersion.IPv4
                && observation.Udp.SourcePort == server4.Port
                && observation.Udp.DestinationPort == 40001
                && observation.Payload.AsSpan().SequenceEqual(payload), timeoutMs: 10000);
            Assert.Equal(payload, reply.Payload);
            Assert.Equal(L3VpnTunPackets.ClientV4.ToString(), reply.Ip.Destination.ToString());
            Assert.Equal(IPAddress.Loopback.ToString(), reply.Ip.Source.ToString());
            Assert.True(server4.Received >= 1);
        }

        await using (var server6 = new LoopbackUdpEchoServer(IPAddress.IPv6Loopback))
        {
            byte[] payload = Encoding.UTF8.GetBytes("ipv6 udp through the l3 data plane");
            harness.Device.Enqueue(IpPacketWriter.BuildUdp(
                IpVersion.IPv6,
                L3VpnTunPackets.ToIp(L3VpnTunPackets.ClientV6), 40002,
                L3VpnTunPackets.ToIp(IPAddress.IPv6Loopback), server6.Port,
                payload));
            UdpObservation reply = await TestWire.ReadUdpAsync(harness.Device, observation =>
                observation.Ip.Version == IpVersion.IPv6
                && observation.Udp.SourcePort == server6.Port
                && observation.Udp.DestinationPort == 40002
                && observation.Payload.AsSpan().SequenceEqual(payload), timeoutMs: 10000);
            Assert.Equal(payload, reply.Payload);
            Assert.Equal(L3VpnTunPackets.ClientV6.ToString(), reply.Ip.Destination.ToString());
            Assert.Equal(IPAddress.IPv6Loopback.ToString(), reply.Ip.Source.ToString());
            Assert.True(server6.Received >= 1);
        }

        await TestWait.UntilAsync(() => harness.Forwarder.GetSnapshot().UdpForwarded >= 2, "both UDP flows to be forwarded");
        PipelineSnapshot pipeline = harness.Forwarder.GetSnapshot();
        Assert.Equal(2, pipeline.PacketsIn);
        Assert.True(pipeline.UdpForwarded >= 2);
        L3VpnGatewaySnapshot gateway = harness.Gateway.GetSnapshot();
        Assert.True(gateway.Forwarded >= 2);
        Assert.True(gateway.PacketsOut >= 2);
        Assert.Equal(1, gateway.ActiveSessions);
        // The receive pump records the packet after handing it to the TUN device; the reply can
        // already be observed by this thread before that next statement runs.
        L3VpnTunnelSnapshot tunnel = await WaitForReceivedPacketsAsync(harness, 2);
        Assert.True(tunnel.Active);
        Assert.Equal(2, tunnel.PacketsToRelay);
        Assert.Equal(2, tunnel.PacketsFromRelay);
        Assert.Equal(1400, tunnel.NegotiatedMtu);
        Assert.Equal(L3VpnProtocol.MaxPacketBytes, tunnel.MaxPacketBytes);
        Assert.Equal(0, tunnel.LocalDrops);
        Assert.Contains((L3VpnProtocol.StreamHost, L3VpnProtocol.StreamPort), harness.Relay.AcceptedTargets);
    }

    [Fact]
    public async Task Ipv4AndIpv6Tcp_FlowEndToEnd_ThroughUserspaceTcpTerminator()
    {
        await using L3VpnE2EHarness harness = await L3VpnE2EHarness.StartAsync();

        byte[] request4 = Encoding.UTF8.GetBytes("ipv4 tcp through the l3 terminator");
        await using (var echo4 = new LoopbackTcpEchoServer(IPAddress.Loopback))
        {
            const int clientPort = 41000;
            (uint clientNext, uint serverNext) = await TestWire.CompleteHandshakeAsync(
                harness.Device, clientPort, L3VpnTunPackets.ToIp(IPAddress.Loopback), echo4.Port);
            harness.Device.Enqueue(IpPacketWriter.BuildTcp(
                IpVersion.IPv4,
                L3VpnTunPackets.ToIp(L3VpnTunPackets.ClientV4), clientPort,
                L3VpnTunPackets.ToIp(IPAddress.Loopback), echo4.Port,
                clientNext, serverNext, TcpFlags.Psh | TcpFlags.Ack, payload: request4));
            byte[] echoed4 = await TestWire.ReadTcpPayloadAsync(harness.Device, echo4.Port, clientPort, request4.Length);
            Assert.Equal(request4, echoed4);
            Assert.True(echo4.Accepted >= 1);
        }

        byte[] request6 = Encoding.UTF8.GetBytes("ipv6 tcp through the l3 terminator");
        await using (var echo6 = new LoopbackTcpEchoServer(IPAddress.IPv6Loopback))
        {
            const int clientPort = 41001;
            const uint clientInitialSequence = 1000;
            harness.Device.Enqueue(IpPacketWriter.BuildTcp(
                IpVersion.IPv6,
                L3VpnTunPackets.ToIp(L3VpnTunPackets.ClientV6), clientPort,
                L3VpnTunPackets.ToIp(IPAddress.IPv6Loopback), echo6.Port,
                clientInitialSequence, 0, TcpFlags.Syn));
            TcpObservation synAck = await TestWire.ReadTcpAsync(harness.Device, observation =>
                observation.Ip.Version == IpVersion.IPv6
                && observation.Tcp.SourcePort == echo6.Port
                && observation.Tcp.DestinationPort == clientPort
                && (observation.Tcp.Flags & (TcpFlags.Syn | TcpFlags.Ack)) == (TcpFlags.Syn | TcpFlags.Ack),
                timeoutMs: 10000);
            Assert.Equal(clientInitialSequence + 1, synAck.Tcp.AcknowledgmentNumber);
            uint clientNext = clientInitialSequence + 1;
            uint serverNext = synAck.Tcp.SequenceNumber + 1;
            harness.Device.Enqueue(IpPacketWriter.BuildTcp(
                IpVersion.IPv6,
                L3VpnTunPackets.ToIp(L3VpnTunPackets.ClientV6), clientPort,
                L3VpnTunPackets.ToIp(IPAddress.IPv6Loopback), echo6.Port,
                clientNext, serverNext, TcpFlags.Ack));
            harness.Device.Enqueue(IpPacketWriter.BuildTcp(
                IpVersion.IPv6,
                L3VpnTunPackets.ToIp(L3VpnTunPackets.ClientV6), clientPort,
                L3VpnTunPackets.ToIp(IPAddress.IPv6Loopback), echo6.Port,
                clientNext, serverNext, TcpFlags.Psh | TcpFlags.Ack, payload: request6));
            byte[] echoed6 = await TestWire.ReadTcpPayloadAsync(harness.Device, echo6.Port, clientPort, request6.Length);
            Assert.Equal(request6, echoed6);
            Assert.True(echo6.Accepted >= 1);
        }

        await TestWait.UntilAsync(
            () => harness.Forwarder.GetTcpSnapshot().DirectConnected >= 2,
            "both TCP flows to reach the direct connector");
        TunTcpFlowSnapshot tcp = harness.Forwarder.GetTcpSnapshot();
        Assert.True(tcp.DirectConnected >= 2);
        Assert.True(harness.Forwarder.GetSnapshot().TcpDelegated >= 2);
        Assert.True(harness.Gateway.GetSnapshot().Forwarded >= 2);
        Assert.True(harness.Plane.GetSnapshot().L3Vpn.Active);
    }

    [Fact]
    public async Task IcmpEcho_ToGatewayLocalIpv4AndIpv6Addresses_IsAnsweredByGateway()
    {
        await using L3VpnE2EHarness harness = await L3VpnE2EHarness.StartAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        byte[] payload4 = Encoding.UTF8.GetBytes("echo4-local");
        harness.Device.Enqueue(L3VpnTunPackets.IcmpEcho(
            L3VpnTunPackets.ClientV4, L3VpnTunPackets.GatewayV4, 0x1234, 7, payload4));
        byte[] reply4 = await harness.Device.ReadWrittenAsync(10000).WaitAsync(timeout.Token);
        Assert.True(L3VpnPacketCodec.TryParse(reply4, out L3VpnPacket parsed4, out string? error4), error4);
        Assert.Equal((byte)1, parsed4.Protocol);
        Assert.Equal(L3VpnTunPackets.GatewayV4, parsed4.Source);
        Assert.Equal(L3VpnTunPackets.ClientV4, parsed4.Destination);
        Assert.Equal((byte)0, reply4[parsed4.TransportOffset]);
        Assert.Equal((byte)0, reply4[parsed4.TransportOffset + 1]);
        Assert.Equal((ushort)0x1234, BinaryPrimitives.ReadUInt16BigEndian(reply4.AsSpan(parsed4.TransportOffset + 4)));
        Assert.Equal((ushort)7, BinaryPrimitives.ReadUInt16BigEndian(reply4.AsSpan(parsed4.TransportOffset + 6)));
        Assert.Equal(payload4, reply4.AsSpan(parsed4.TransportOffset + 8, parsed4.TransportLength - 8).ToArray());

        byte[] payload6 = Encoding.UTF8.GetBytes("echo6-local");
        harness.Device.Enqueue(L3VpnTunPackets.IcmpEcho(
            L3VpnTunPackets.ClientV6, L3VpnTunPackets.GatewayV6, 0x5678, 9, payload6));
        byte[] reply6 = await harness.Device.ReadWrittenAsync(10000).WaitAsync(timeout.Token);
        Assert.True(L3VpnPacketCodec.TryParse(reply6, out L3VpnPacket parsed6, out string? error6), error6);
        Assert.Equal((byte)58, parsed6.Protocol);
        Assert.Equal(L3VpnTunPackets.GatewayV6, parsed6.Source);
        Assert.Equal(L3VpnTunPackets.ClientV6, parsed6.Destination);
        Assert.Equal((byte)129, reply6[parsed6.TransportOffset]);
        Assert.Equal((byte)0, reply6[parsed6.TransportOffset + 1]);
        Assert.Equal((ushort)0x5678, BinaryPrimitives.ReadUInt16BigEndian(reply6.AsSpan(parsed6.TransportOffset + 4)));
        Assert.Equal((ushort)9, BinaryPrimitives.ReadUInt16BigEndian(reply6.AsSpan(parsed6.TransportOffset + 6)));
        Assert.Equal(payload6, reply6.AsSpan(parsed6.TransportOffset + 8, parsed6.TransportLength - 8).ToArray());

        await TestWait.UntilAsync(() => harness.Gateway.GetSnapshot().EchoReplies == 2, "both local ICMP echo replies");
        L3VpnGatewaySnapshot gateway = harness.Gateway.GetSnapshot();
        Assert.Equal(2, gateway.PacketsIn);
        Assert.Equal(2, gateway.PacketsOut);
        Assert.Equal(0, gateway.Forwarded);
        Assert.Equal(0, harness.Forwarder.GetSnapshot().PacketsIn);
        L3VpnTunnelSnapshot tunnel = await WaitForReceivedPacketsAsync(harness, 2);
        Assert.Equal(2, tunnel.PacketsToRelay);
        Assert.Equal(2, tunnel.PacketsFromRelay);
        Assert.True(tunnel.Active);
    }

    [Fact]
    public async Task IncompleteFragments_AreHeldPending_AndUnsupportedProtocol_GetsProtocolUnreachable_WithoutClosingSession()
    {
        await using L3VpnE2EHarness harness = await L3VpnE2EHarness.StartAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        harness.Device.Enqueue(L3VpnTunPackets.FragmentIpv4(
            L3VpnTunPackets.ClientV4, IPAddress.Loopback, 17, 0x4242, 0, true, new byte[16]));
        harness.Device.Enqueue(L3VpnTunPackets.FragmentIpv6(
            L3VpnTunPackets.ClientV6, IPAddress.IPv6Loopback, 17, 0x4343, 0, true, new byte[16]));
        harness.Device.Enqueue(L3VpnTunPackets.RawIpv4(
            L3VpnTunPackets.ClientV4, IPAddress.Loopback, 47, new byte[8]));

        // Unsupported protocol is not forwarded raw: the forwarder synthesizes protocol unreachable.
        byte[] errorPacket = await harness.Device.ReadWrittenAsync(10000).WaitAsync(timeout.Token);
        Assert.True(L3VpnPacketCodec.TryParse(errorPacket, out L3VpnPacket parsed, out string? error), error);
        Assert.Equal((byte)1, parsed.Protocol);
        Assert.Equal(L3VpnTunPackets.ClientV4, parsed.Destination);
        Assert.Equal(IPAddress.Loopback, parsed.Source);
        Assert.Equal((byte)3, errorPacket[parsed.TransportOffset]);
        Assert.Equal((byte)2, errorPacket[parsed.TransportOffset + 1]);

        // Incomplete fragments stay pending for reassembly and never reach the managed pipeline.
        await TestWait.UntilAsync(() =>
            harness.Forwarder.GetReassemblySnapshot().PendingDatagrams == 2,
            "both incomplete fragments to be held pending reassembly");
        PipelineSnapshot pipeline = harness.Forwarder.GetSnapshot();
        Assert.Equal(0, pipeline.PacketsIn);
        Assert.Equal(0, pipeline.Fragmented);
        Assert.Equal(0, pipeline.UnsupportedProtocol);
        Assert.Equal(1, harness.Forwarder.IcmpErrorsSent);
        Assert.True(harness.Plane.GetSnapshot().L3Vpn.Active);
        Assert.Equal(1, harness.Gateway.GetSnapshot().ActiveSessions);

        await using var server = new LoopbackUdpEchoServer(IPAddress.Loopback);
        byte[] payload = Encoding.UTF8.GetBytes("still-alive");
        harness.Device.Enqueue(IpPacketWriter.BuildUdp(
            IpVersion.IPv4,
            L3VpnTunPackets.ToIp(L3VpnTunPackets.ClientV4), 40003,
            L3VpnTunPackets.ToIp(IPAddress.Loopback), server.Port,
            payload));
        UdpObservation reply = await TestWire.ReadUdpAsync(harness.Device, observation =>
            observation.Udp.SourcePort == server.Port
            && observation.Udp.DestinationPort == 40003
            && observation.Payload.AsSpan().SequenceEqual(payload), timeoutMs: 10000);
        Assert.Equal(payload, reply.Payload);
        Assert.True(harness.Forwarder.GetSnapshot().UdpForwarded >= 1);
        Assert.True(harness.Plane.GetSnapshot().L3Vpn.Active);
    }

    [Fact]
    public async Task DisallowedDestination_IsRejectedByGateway_WithoutReachingForwarder_AndSessionSurvives()
    {
        await using L3VpnE2EHarness harness = await L3VpnE2EHarness.StartAsync();
        byte[] blocked = Encoding.UTF8.GetBytes("not-allowlisted");
        harness.Device.Enqueue(IpPacketWriter.BuildUdp(
            IpVersion.IPv4,
            L3VpnTunPackets.ToIp(L3VpnTunPackets.ClientV4), 40004,
            L3VpnTunPackets.ToIp(IPAddress.Parse("198.51.100.9")), 53,
            blocked));

        await TestWait.UntilAsync(() => harness.Gateway.GetSnapshot().RejectedPackets == 1, "the gateway destination rejection");
        await Task.Delay(100);
        Assert.Equal(0, harness.Forwarder.GetSnapshot().PacketsIn);
        Assert.Equal(0, harness.Forwarder.DisallowedPackets);
        Assert.Equal(0, harness.Gateway.GetSnapshot().DroppedPackets);
        Assert.Equal(1, harness.Gateway.GetSnapshot().RejectedPackets);
        Assert.False(harness.Device.TryReadWritten(out _));
        Assert.True(harness.Plane.GetSnapshot().L3Vpn.Active);

        await using var server = new LoopbackUdpEchoServer(IPAddress.Loopback);
        byte[] payload = Encoding.UTF8.GetBytes("allowed-after-reject");
        harness.Device.Enqueue(IpPacketWriter.BuildUdp(
            IpVersion.IPv4,
            L3VpnTunPackets.ToIp(L3VpnTunPackets.ClientV4), 40005,
            L3VpnTunPackets.ToIp(IPAddress.Loopback), server.Port,
            payload));
        UdpObservation reply = await TestWire.ReadUdpAsync(harness.Device, observation =>
            observation.Udp.SourcePort == server.Port
            && observation.Udp.DestinationPort == 40005
            && observation.Payload.AsSpan().SequenceEqual(payload), timeoutMs: 10000);
        Assert.Equal(payload, reply.Payload);
        Assert.Equal(1, harness.Gateway.GetSnapshot().RejectedPackets);
        Assert.Equal(1, harness.Gateway.GetSnapshot().ActiveSessions);
    }

    [Fact]
    public async Task OversizeTunPacket_IsDroppedByLocalCapBeforeRelay_AndSessionContinues()
    {
        await using L3VpnE2EHarness harness = await L3VpnE2EHarness.StartAsync(
            clientMtu: 1000, gatewayMtu: 1000, maxPacketBytes: 65575, tunnelMaxPacketBytes: 1200);
        L3VpnTunnelSnapshot initial = harness.Plane.GetSnapshot().L3Vpn;
        Assert.Equal(1000, initial.NegotiatedMtu);
        Assert.Equal(1200, initial.MaxPacketBytes);

        await using var server = new LoopbackUdpEchoServer(IPAddress.Loopback);
        byte[] oversized = IpPacketWriter.BuildUdp(
            IpVersion.IPv4,
            L3VpnTunPackets.ToIp(L3VpnTunPackets.ClientV4), 40006,
            L3VpnTunPackets.ToIp(IPAddress.Loopback), server.Port,
            new byte[1300]);
        Assert.True(oversized.Length > 1200);
        harness.Device.Enqueue(oversized);
        await TestWait.UntilAsync(() => harness.Plane.GetSnapshot().L3Vpn.LocalDrops == 1, "the oversize TUN packet to be dropped locally");
        await Task.Delay(100);
        Assert.Equal(0, harness.Gateway.GetSnapshot().PacketsIn);
        Assert.Equal(0, harness.Forwarder.GetSnapshot().PacketsIn);
        Assert.Equal(0, harness.Plane.GetSnapshot().L3Vpn.PacketsToRelay);
        Assert.False(harness.Device.TryReadWritten(out _));

        byte[] payload = Encoding.UTF8.GetBytes("small-after-oversize");
        harness.Device.Enqueue(IpPacketWriter.BuildUdp(
            IpVersion.IPv4,
            L3VpnTunPackets.ToIp(L3VpnTunPackets.ClientV4), 40007,
            L3VpnTunPackets.ToIp(IPAddress.Loopback), server.Port,
            payload));
        UdpObservation reply = await TestWire.ReadUdpAsync(harness.Device, observation =>
            observation.Udp.SourcePort == server.Port
            && observation.Udp.DestinationPort == 40007
            && observation.Payload.AsSpan().SequenceEqual(payload), timeoutMs: 10000);
        Assert.Equal(payload, reply.Payload);
        L3VpnTunnelSnapshot tunnel = await WaitForReceivedPacketsAsync(harness, 1);
        Assert.Equal(1, tunnel.LocalDrops);
        Assert.Equal(1, tunnel.PacketsToRelay);
        Assert.Equal(1, tunnel.PacketsFromRelay);
        Assert.True(tunnel.Active);
    }

    [Fact]
    public async Task SpoofedSource_IsDroppedLocallyByClientSession_AndSessionContinues()
    {
        await using L3VpnE2EHarness harness = await L3VpnE2EHarness.StartAsync();
        await using var server = new LoopbackUdpEchoServer(IPAddress.Loopback);

        byte[] spoofed = IpPacketWriter.BuildUdp(
            IpVersion.IPv4,
            L3VpnTunPackets.ToIp(IPAddress.Parse("10.0.0.3")), 40008,
            L3VpnTunPackets.ToIp(IPAddress.Loopback), server.Port,
            Encoding.UTF8.GetBytes("spoofed-source"));
        harness.Device.Enqueue(spoofed);
        await TestWait.UntilAsync(() => harness.Plane.GetSnapshot().L3Vpn.LocalDrops == 1, "the spoofed source to be rejected locally");
        await Task.Delay(100);
        Assert.Equal(0, harness.Gateway.GetSnapshot().PacketsIn);
        Assert.Equal(0, harness.Forwarder.GetSnapshot().PacketsIn);
        Assert.False(harness.Device.TryReadWritten(out _));

        byte[] payload = Encoding.UTF8.GetBytes("valid-source-after-spoof");
        harness.Device.Enqueue(IpPacketWriter.BuildUdp(
            IpVersion.IPv4,
            L3VpnTunPackets.ToIp(L3VpnTunPackets.ClientV4), 40009,
            L3VpnTunPackets.ToIp(IPAddress.Loopback), server.Port,
            payload));
        UdpObservation reply = await TestWire.ReadUdpAsync(harness.Device, observation =>
            observation.Udp.SourcePort == server.Port
            && observation.Udp.DestinationPort == 40009
            && observation.Payload.AsSpan().SequenceEqual(payload), timeoutMs: 10000);
        Assert.Equal(payload, reply.Payload);
        L3VpnTunnelSnapshot tunnel = await WaitForReceivedPacketsAsync(harness, 1);
        Assert.Equal(1, tunnel.LocalDrops);
        Assert.Equal(1, tunnel.PacketsToRelay);
        Assert.Equal(1, tunnel.PacketsFromRelay);
        Assert.True(tunnel.Active);
    }

    [Fact]
    public async Task LargeUdpPacket_IsReliablyReframedAcrossRelayStreamChunks_AndEchoed()
    {
        await using L3VpnE2EHarness harness = await L3VpnE2EHarness.StartAsync();
        await using var server = new LoopbackUdpEchoServer(IPAddress.Loopback);
        byte[] payload = new byte[12000];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i * 31 + 7);
        byte[] packet = IpPacketWriter.BuildUdp(
            IpVersion.IPv4,
            L3VpnTunPackets.ToIp(L3VpnTunPackets.ClientV4), 40010,
            L3VpnTunPackets.ToIp(IPAddress.Loopback), server.Port,
            payload);
        Assert.True(packet.Length > 1143);
        harness.Device.Enqueue(packet);
        UdpObservation reply = await TestWire.ReadUdpAsync(harness.Device, observation =>
            observation.Udp.SourcePort == server.Port
            && observation.Udp.DestinationPort == 40010
            && observation.Payload.AsSpan().SequenceEqual(payload), timeoutMs: 15000);
        Assert.Equal(payload, reply.Payload);
        Assert.Equal(packet.Length, reply.Packet.Length);
        L3VpnTunnelSnapshot tunnel = await WaitForReceivedPacketsAsync(harness, 1);
        Assert.Equal(1, tunnel.PacketsToRelay);
        Assert.Equal(1, tunnel.PacketsFromRelay);
        Assert.True(tunnel.BytesToRelay >= packet.Length);
        Assert.True(tunnel.BytesFromRelay >= packet.Length);
        Assert.True(harness.Gateway.GetSnapshot().PacketsIn >= 1);
        Assert.True(harness.Forwarder.GetSnapshot().UdpForwarded >= 1);
        Assert.True(tunnel.Active);
    }

    private static async Task<L3VpnTunnelSnapshot> WaitForReceivedPacketsAsync(L3VpnE2EHarness harness, long expected)
    {
        // The receive pump increments the counter after the device write wakes a reader. Wait for
        // that bookkeeping rather than sampling the snapshot while the pump is still between the two.
        await TestWait.UntilAsync(
            () => harness.Plane.GetSnapshot().L3Vpn.PacketsFromRelay == expected,
            $"{expected} relay packet(s) to be recorded as received");
        return harness.Plane.GetSnapshot().L3Vpn;
    }
}
