using TsubasaSharp.Carrier;
using TsubasaSharp.Crypto;
using TsubasaSharp.L3Vpn;
using TsubasaSharp.Protocol;
using Xunit;

namespace TsubasaSharp.Client.Relay.Tests;

public sealed class RelayCarrierCapabilityTests
{
    [Fact]
    public void FakeTcp_DefaultOptions_OfferUpstreamStreamsAndNeverTsmOrL3()
    {
        var options = new RelayStreamClientOptions { Carrier = CarrierSelectionMode.FakeTcp };
        ulong offered = RelayStreamClient.OfferedCapabilities(options, CarrierKind.FakeTcp);
        Assert.Equal(ProtocolV2.CapStream, RelayStreamClient.RequiredCapabilities(options, CarrierKind.FakeTcp));
        Assert.NotEqual(0UL, offered & ProtocolV2.CapStream);
        Assert.Equal(0UL, offered & ProtocolV2.CapTsm);
        Assert.Equal(0UL, offered & L3VpnProtocol.Capability);
        Assert.Equal(0UL, offered & TunnelDatagramProtocol.Capability);
    }

    [Fact]
    public void FakeTcp_L3OptIn_OffersTsmWithPrivateDatagramsAndL3StreamOnly()
    {
        var options = new RelayStreamClientOptions
        {
            Carrier = CarrierSelectionMode.FakeTcp,
            L3Datagrams = new TunnelDatagramRailOptions(),
        };
        ulong offered = RelayStreamClient.OfferedCapabilities(options, CarrierKind.FakeTcp);
        Assert.Equal(ProtocolV2.CapTsm, RelayStreamClient.RequiredCapabilities(options, CarrierKind.FakeTcp));
        Assert.NotEqual(0UL, offered & ProtocolV2.CapTsm);
        Assert.NotEqual(0UL, offered & L3VpnProtocol.Capability);
        Assert.NotEqual(0UL, offered & TunnelDatagramProtocol.Capability);
        Assert.Equal(0UL, offered & ProtocolV2.CapStream);
    }

    [Fact]
    public void Udp_DefaultAndOptIn_PreserveExistingTsmSelectionAndAddOnlyDatagramBitOnOptIn()
    {
        var regular = new RelayStreamClientOptions();
        ulong regularOffered = RelayStreamClient.OfferedCapabilities(regular, CarrierKind.Udp);
        Assert.Equal(ProtocolV2.CapTsm, RelayStreamClient.RequiredCapabilities(regular, CarrierKind.Udp));
        Assert.NotEqual(0UL, regularOffered & ProtocolV2.CapTsm);
        Assert.NotEqual(0UL, regularOffered & L3VpnProtocol.Capability);
        Assert.Equal(0UL, regularOffered & TunnelDatagramProtocol.Capability);
        Assert.Equal(0UL, regularOffered & ProtocolV2.CapStream);

        var l3 = new RelayStreamClientOptions { L3Datagrams = new TunnelDatagramRailOptions() };
        ulong l3Offered = RelayStreamClient.OfferedCapabilities(l3, CarrierKind.Udp);
        Assert.Equal(ProtocolV2.CapTsm, RelayStreamClient.RequiredCapabilities(l3, CarrierKind.Udp));
        Assert.NotEqual(0UL, l3Offered & ProtocolV2.CapTsm);
        Assert.NotEqual(0UL, l3Offered & L3VpnProtocol.Capability);
        Assert.NotEqual(0UL, l3Offered & TunnelDatagramProtocol.Capability);
        Assert.Equal(0UL, l3Offered & ProtocolV2.CapStream);
    }

    [Fact]
    public void UdpAndFakeTcp_UseUpstreamStreams_OfferCapStreamWithoutL3()
    {
        var options = new RelayStreamClientOptions { UseUpstreamStreams = true };
        foreach (CarrierKind carrier in new[] { CarrierKind.Udp, CarrierKind.FakeTcp })
        {
            ulong offered = RelayStreamClient.OfferedCapabilities(options, carrier);
            Assert.Equal(ProtocolV2.CapStream, RelayStreamClient.RequiredCapabilities(options, carrier));
            Assert.NotEqual(0UL, offered & ProtocolV2.CapStream);
            Assert.Equal(0UL, offered & ProtocolV2.CapTsm);
            Assert.Equal(0UL, offered & L3VpnProtocol.Capability);
            Assert.Equal(0UL, offered & TunnelDatagramProtocol.Capability);
        }
    }
}