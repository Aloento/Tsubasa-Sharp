using TsubasaSharp.Carrier;
using System.Net;
using TsubasaSharp.Crypto;
using TsubasaSharp.L3Vpn;
using TsubasaSharp.Streams;
using Xunit;

namespace TsubasaSharp.Client.Relay.Tests;

public sealed class L3VpnRelayStreamTests
{
    private static L3VpnGateway CreateGateway() => new(new L3VpnGatewayOptions
    {
        ClientNetworks = [L3VpnCidr.Parse("10.10.0.0/24")],
        AllowedNetworks = [L3VpnCidr.Parse("10.10.0.0/24")],
        LocalAddresses = [IPAddress.Parse("10.10.0.254")],
        MaxSessions = 4,
    });

    [Fact]
    public async Task OpenL3VpnAsync_WhenCapabilityWasNotNegotiated_ThrowsWithoutOpeningAStream()
    {
        byte[] psk = RelayTestData.NewPsk();
        await using var relay = new LoopbackRelay(psk);
        await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, psk);

        Assert.False(client.SupportsL3Vpn);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.OpenL3VpnAsync().AsTask());
        Assert.Empty(relay.AcceptedTargets);
    }

    [Fact]
    public async Task OpenL3VpnAsync_WithNegotiatedCapability_OpensReservedStreamAndCompletesGatewayHandshake()
    {
        byte[] psk = RelayTestData.NewPsk();
        await using L3VpnGateway gateway = CreateGateway();
        await using var relay = new LoopbackRelay(
            psk,
            capabilities: ProtocolV2.CapTsm | L3VpnProtocol.Capability | ProtocolV2.Cap312,
            handler: async (stream, ct) =>
            {
                stream.AcceptOpen();
                await gateway.RunSessionAsync(stream, ct).ConfigureAwait(false);
            });
        // Legacy stream VPN is explicit fixed-carrier TSMS/1; auto proxy sessions negotiate
        // upstream streams and live carrier migration instead.
        await using RelayStreamClient client = await RelayStreamClient.ConnectAsync(
            relay.EndPoint, psk, options: new RelayStreamClientOptions { Carrier = CarrierSelectionMode.Udp });

        Assert.True(client.SupportsL3Vpn);
        Assert.True((client.NegotiatedCapabilities & L3VpnProtocol.Capability) == L3VpnProtocol.Capability);

        await using MuxStream stream = await client.OpenL3VpnAsync();
        Assert.Equal(L3VpnProtocol.StreamHost, stream.TargetHost);
        Assert.Equal(L3VpnProtocol.StreamPort, stream.TargetPort);
        L3VpnClientSession session = await L3VpnClientSession.ConnectAsync(stream, new L3VpnClientOptions
        {
            IPv4Address = IPAddress.Parse("10.10.0.2"),
            Mtu = 1400,
        });
        Assert.Equal(1400, session.Mtu);
        Assert.Equal(L3VpnProtocol.MaxPacketBytes, session.MaxPacketBytes);
        Assert.Equal(1, gateway.GetSnapshot().ActiveSessions);
        Assert.Equal(1, gateway.GetSnapshot().TotalSessions);
        Assert.Contains((L3VpnProtocol.StreamHost, L3VpnProtocol.StreamPort), relay.AcceptedTargets);

        await session.CloseAsync();
        await RelayTestData.UntilAsync(() => gateway.GetSnapshot().ActiveSessions == 0, "gateway session to close");
        Assert.True(client.IsAlive);
    }
}
