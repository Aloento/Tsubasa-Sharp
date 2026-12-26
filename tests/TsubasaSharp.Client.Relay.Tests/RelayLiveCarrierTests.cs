using TsubasaSharp.Carrier;
using TsubasaSharp.Crypto;
using TsubasaSharp.L3Vpn;
using TsubasaSharp.Protocol;
using Xunit;

namespace TsubasaSharp.Client.Relay.Tests;

public sealed class RelayLiveCarrierTests
{
    private const long Ms = 1_000_000;

    [Fact]
    public void LiveControlFrame_RoundTrips_AndIsPrivateBit36()
    {
        Assert.Equal(1UL << 36, RelayLiveCarrierProtocol.Capability);
        Assert.Equal(0UL, RelayLiveCarrierProtocol.Capability & 0xffffUL);
        Assert.Equal(0UL, RelayLiveCarrierProtocol.Capability & (ProtocolV2.CapTsm | ProtocolV2.CapStream | L3VpnProtocol.Capability | RelayDatagramProtocol.Capability | TunnelDatagramProtocol.Capability));
        foreach (byte kind in new[] { RelayLiveCarrierProtocol.SwitchRequest, RelayLiveCarrierProtocol.SwitchAck, RelayLiveCarrierProtocol.PingRequest, RelayLiveCarrierProtocol.PingReply })
        {
            byte[] frame = RelayLiveCarrierProtocol.Build(kind, 0x12345678);
            Assert.True(RelayLiveCarrierProtocol.TryParse(frame, out byte parsedKind, out uint parsedSequence));
            Assert.Equal(kind, parsedKind);
            Assert.Equal(0x12345678u, parsedSequence);
        }
        Assert.False(RelayLiveCarrierProtocol.TryParse(new byte[] { RelayLiveCarrierProtocol.FrameType, 99, 0, 0, 0, 0 }, out _, out _));
    }

    [Fact]
    public void AutoMode_KeepsTsmStreamOffer_AndOnlyAutoOffersLiveCarrier()
    {
        var auto = new RelayStreamClientOptions();
        ulong offered = RelayStreamClient.OfferedCapabilities(auto, CarrierKind.Udp, autoSelection: true);
        Assert.Equal(0UL, offered & ProtocolV2.CapStream);
        Assert.NotEqual(0UL, offered & ProtocolV2.CapTsm);
        Assert.NotEqual(0UL, offered & RelayLiveCarrierProtocol.Capability);
        Assert.NotEqual(0UL, offered & L3VpnProtocol.Capability);
        Assert.Equal(0UL, offered & TunnelDatagramProtocol.Capability);

        var fixedUdp = new RelayStreamClientOptions { Carrier = CarrierSelectionMode.Udp };
        ulong udp = RelayStreamClient.OfferedCapabilities(fixedUdp, CarrierKind.Udp, autoSelection: false);
        Assert.NotEqual(0UL, udp & ProtocolV2.CapTsm);
        Assert.Equal(0UL, udp & ProtocolV2.CapStream);
        Assert.Equal(0UL, udp & RelayLiveCarrierProtocol.Capability);
        Assert.NotEqual(0UL, udp & L3VpnProtocol.Capability);

        var l3 = new RelayStreamClientOptions { L3Datagrams = new TunnelDatagramRailOptions() };
        ulong l3Offered = RelayStreamClient.OfferedCapabilities(l3, CarrierKind.Udp, autoSelection: true);
        Assert.NotEqual(0UL, l3Offered & ProtocolV2.CapTsm);
        Assert.Equal(0UL, l3Offered & ProtocolV2.CapStream);
        Assert.NotEqual(0UL, l3Offered & TunnelDatagramProtocol.Capability);
        Assert.NotEqual(0UL, l3Offered & RelayLiveCarrierProtocol.Capability);
    }

    [Fact]
    public async Task Controller_LossyUdp_TrialsFakeTcp_Confirms_AndKeepsItOnTheSameSession()
    {
        var switchCalls = new List<CarrierKind>();
        var probeCalls = 0;
        await using var controller = new RelayLiveCarrierController(
            switchCarrier: (target, _) =>
            {
                switchCalls.Add(target);
                return ValueTask.FromResult(true);
            },
            measure: (carrier, _) => ValueTask.FromResult(carrier == CarrierKind.FakeTcp
                ? new RelayCarrierPingResult(5 * Ms, Lossy: false, Silent: false)
                : new RelayCarrierPingResult(20 * Ms, Lossy: true, Silent: false)),
            probe: async _ => { await Task.Yield(); Interlocked.Increment(ref probeCalls); return true; },
            takeDelivered: carrier => (ulong)(carrier == CarrierKind.FakeTcp ? 2000 : 1000),
            timeProvider: TimeProvider.System,
            fakeTcpSupported: true);

        await controller.StartAsync();
        Assert.Equal(CarrierKind.Udp, controller.Snapshot.ActiveCarrier);
        Assert.Equal(new[] { CarrierKind.Udp }, switchCalls);
        for (int i = 0; i < 4; i++) await controller.TickAsync();
        Assert.Equal(CarrierStage.Steady, controller.Snapshot.Stage);
        await controller.TickAsync();
        Assert.Equal(CarrierStage.Probing, controller.Snapshot.Stage);
        await Task.Delay(50);
        Assert.Equal(1, Volatile.Read(ref probeCalls));

        await controller.TickAsync(); // probe up -> switch to fake-TCP, Trial
        Assert.Equal(CarrierStage.Trial, controller.Snapshot.Stage);
        Assert.Equal(CarrierKind.FakeTcp, controller.Snapshot.ActiveCarrier);
        await controller.TickAsync(); // fresh
        for (int i = 0; i < 3; i++) await controller.TickAsync();
        Assert.Equal(CarrierStage.Trial, controller.Snapshot.Stage);
        await controller.TickAsync(); // fourth better tick -> back to UDP for confirmation
        Assert.Equal(CarrierStage.Confirm, controller.Snapshot.Stage);
        Assert.Equal(CarrierKind.Udp, controller.Snapshot.ActiveCarrier);
        for (int i = 0; i < 3; i++) await controller.TickAsync();
        Assert.Equal(CarrierStage.Steady, controller.Snapshot.Stage);
        Assert.Equal(CarrierKind.FakeTcp, controller.Snapshot.ActiveCarrier);
        Assert.Equal(new[] { CarrierKind.Udp, CarrierKind.FakeTcp, CarrierKind.Udp, CarrierKind.FakeTcp }, switchCalls);
    }

    [Fact]
    public async Task Controller_NoLoss_StaysOnUdp_AndDoesNotProbe()
    {
        var switchCalls = new List<CarrierKind>();
        int probeCalls = 0;
        await using var controller = new RelayLiveCarrierController(
            (target, _) => { switchCalls.Add(target); return ValueTask.FromResult(true); },
            (carrier, _) => ValueTask.FromResult(new RelayCarrierPingResult(10 * Ms, Lossy: false, Silent: false)),
            _ => { Interlocked.Increment(ref probeCalls); return ValueTask.FromResult(true); },
            _ => 1000,
            TimeProvider.System,
            true);
        await controller.StartAsync();
        for (int i = 0; i < 20; i++) await controller.TickAsync();
        Assert.Equal(CarrierKind.Udp, controller.Snapshot.ActiveCarrier);
        Assert.Equal(CarrierStage.Steady, controller.Snapshot.Stage);
        Assert.Equal(new[] { CarrierKind.Udp }, switchCalls);
        Assert.Equal(0, Volatile.Read(ref probeCalls));
    }
}
