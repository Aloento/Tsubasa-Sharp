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
    public void PrivateCapabilities_StayAboveUpstream312Bits_InEveryCarrierMode()
    {
        const ulong upstreamLowBits = 0xffffUL;
        Assert.Equal(0UL, (ProtocolV2.CapTsm | RelayDatagramProtocol.Capability | L3VpnProtocol.Capability | TunnelDatagramProtocol.Capability | RelayLiveCarrierProtocol.Capability) & upstreamLowBits);
        var modes = new[]
        {
            new RelayStreamClientOptions(),
            new RelayStreamClientOptions { UseUpstreamStreams = true },
            new RelayStreamClientOptions { L3Datagrams = new TunnelDatagramRailOptions() },
        };
        foreach (RelayStreamClientOptions options in modes)
        {
            foreach (CarrierKind carrier in new[] { CarrierKind.Udp, CarrierKind.FakeTcp })
            {
                bool upstream = RelayStreamClient.RequiredCapabilities(options, carrier) == ProtocolV2.CapStream;
                ulong expectedPublic = ProtocolV2.CapPq | (upstream ? ProtocolV2.CapStream : 0UL);
                Assert.Equal(expectedPublic, RelayStreamClient.OfferedCapabilities(options, carrier) & upstreamLowBits);
                ulong autoOffered = RelayStreamClient.OfferedCapabilities(options, carrier, autoSelection: options.Carrier == CarrierSelectionMode.Auto);
                Assert.Equal(expectedPublic, autoOffered & upstreamLowBits);
                Assert.Equal(0UL, autoOffered & ~upstreamLowBits & ~(RelayLiveCarrierProtocol.Capability | ProtocolV2.CapTsm | RelayDatagramProtocol.Capability | L3VpnProtocol.Capability | TunnelDatagramProtocol.Capability));
            }
        }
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
            Assert.Equal(0UL, offered & RelayDatagramProtocol.Capability);
            Assert.Equal(0UL, offered & L3VpnProtocol.Capability);
            Assert.Equal(0UL, offered & TunnelDatagramProtocol.Capability);
            Assert.Equal(ProtocolV2.CapStream | ProtocolV2.CapPq, offered);
        }
    }

    [Fact]
    public void UseCap312_IsOptIn_AndAddsOnlyTheUnmasked312Bit()
    {
        var defaultOptions = new RelayStreamClientOptions();
        var optedIn = new RelayStreamClientOptions { UseCap312 = true };
        foreach (CarrierKind carrier in new[] { CarrierKind.Udp, CarrierKind.FakeTcp })
        {
            foreach (bool auto in new[] { false, true })
            {
                ulong baseline = RelayStreamClient.OfferedCapabilities(defaultOptions, carrier, auto);
                ulong with312 = RelayStreamClient.OfferedCapabilities(optedIn, carrier, auto);
                Assert.Equal(0UL, baseline & ProtocolV2.Cap312);
                Assert.Equal(baseline | ProtocolV2.Cap312, with312);
                Assert.Equal(0UL, (with312 & ProtocolV2.Cap312) & TsubasaSharp.Crypto.ProtocolV2.PrivateCapabilitiesMask);
                Assert.Equal(RelayStreamClient.RequiredCapabilities(defaultOptions, carrier), RelayStreamClient.RequiredCapabilities(optedIn, carrier));
            }
        }
        Assert.False(defaultOptions.UseCap312);
        Assert.False(new RelayStreamClientOptions { UseUpstreamStreams = true }.UseCap312);
    }
}
