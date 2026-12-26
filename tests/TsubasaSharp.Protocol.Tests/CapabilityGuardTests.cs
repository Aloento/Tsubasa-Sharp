using System.Reflection;
using TsubasaSharp.L3Vpn;

namespace TsubasaSharp.Protocol.Tests;

public sealed class CapabilityGuardTests
{
    private const ulong RecognitionOnlyOrUnimplemented =
        ProtocolV2.Cap310 | ProtocolV2.CapBack | ProtocolV2.Cap312 |
        ProtocolV2.CapDatagram | ProtocolV2.CapCarry | ProtocolV2.CapHops;

    [Fact]
    public void UpstreamCapabilityConstants_MatchProtocol310To312()
    {
        Assert.Equal(1UL << 0, ProtocolV2.CapPq);
        Assert.Equal(1UL << 3, ProtocolV2.CapStream);
        Assert.Equal(1UL << 4, ProtocolV2.CapDatagram);
        Assert.Equal(1UL << 5, ProtocolV2.CapCarry);
        Assert.Equal(1UL << 6, ProtocolV2.CapHops);
        Assert.Equal((1UL << 7) | (1UL << 8), ProtocolV2.Cap310);
        Assert.Equal(1UL << 12, ProtocolV2.CapBack);
        Assert.Equal(1UL << 15, ProtocolV2.Cap312);
        Assert.Equal(0x6E06UL, ProtocolV2.GivenUpCapabilities);
        Assert.Equal(0xFFFFUL, ProtocolV2.UpstreamCapabilitySpaceMask);
        Assert.Equal(0xFFFFUL, ProtocolV2.UpstreamDefinedCapabilities);
        Assert.Equal(0x91F9UL, ProtocolV2.CapPq | ProtocolV2.CapStream | ProtocolV2.CapDatagram |
            ProtocolV2.CapCarry | ProtocolV2.CapHops | ProtocolV2.Cap310 | ProtocolV2.CapBack | ProtocolV2.Cap312);
        // Cap310 is one two-bit suite: neither half alone is the suite.
        Assert.NotEqual(0UL, ProtocolV2.Cap310 & (1UL << 7));
        Assert.NotEqual(0UL, ProtocolV2.Cap310 & (1UL << 8));
    }

    [Fact]
    public void GivenUpBits_AreDisjointFromImplementedAndUnimplemented()
    {
        Assert.Equal(0UL, ProtocolV2.GivenUpCapabilities & ProtocolV2.UpstreamImplementedCapabilities);
        Assert.Equal(0UL, ProtocolV2.GivenUpCapabilities & ProtocolV2.UnimplementedUpstreamCapabilities);
        Assert.Equal(0UL, ProtocolV2.UpstreamImplementedCapabilities & ProtocolV2.UnimplementedUpstreamCapabilities);
        Assert.Equal(ProtocolV2.UpstreamDefinedCapabilities,
            ProtocolV2.GivenUpCapabilities | ProtocolV2.UpstreamImplementedCapabilities | ProtocolV2.UnimplementedUpstreamCapabilities);
        Assert.Equal(ProtocolV2.CapPq | ProtocolV2.CapStream, ProtocolV2.UpstreamImplementedCapabilities);
        Assert.Equal(0x91F0UL, ProtocolV2.UnimplementedUpstreamCapabilities);
        Assert.Equal(ProtocolV2.Cap310 | ProtocolV2.CapBack | ProtocolV2.Cap312 | ProtocolV2.CapDatagram | ProtocolV2.CapCarry | ProtocolV2.CapHops,
            ProtocolV2.UnimplementedUpstreamCapabilities);
        Assert.Equal(ProtocolV2.UpstreamImplementedCapabilities, ProtocolV2.BaselineCapabilities);
        Assert.Equal(0UL, ProtocolV2.BaselineCapabilities & RecognitionOnlyOrUnimplemented);
    }

    [Fact]
    public void PrivateCapabilitySpace_IsOnlyBits32To63_AndOwnerConstantsMatch()
    {
        Assert.Equal(0xFFFFFFFF00000000UL, ProtocolV2.PrivateCapabilitiesMask);
        Assert.Equal(0UL, ProtocolV2.PrivateCapabilitiesMask & 0x00000000FFFFFFFFUL);
        Assert.Equal(0UL, ProtocolV2.PrivateCapabilitiesMask & ProtocolV2.UpstreamDefinedCapabilities);
        Assert.Equal((1UL << 32) | (1UL << 33) | (1UL << 34) | (1UL << 35), ProtocolV2.LocalPrivateCapabilities);
        Assert.Equal(ProtocolV2.PrivateCapabilitiesMask,
            ProtocolV2.LocalPrivateCapabilities | ProtocolV2.ReservedPrivateCapabilitiesMask);
        Assert.Equal(0UL, ProtocolV2.LocalPrivateCapabilities & ProtocolV2.ReservedPrivateCapabilitiesMask);
        Assert.Equal(0UL, ProtocolV2.LocalPrivateCapabilities & ~ProtocolV2.PrivateCapabilitiesMask);
        Assert.Equal(1UL << 32, ProtocolV2.CapTsm);
        Assert.Equal(1UL << 33, ProtocolV2.CapRelayDatagram);
        Assert.Equal(1UL << 34, ProtocolV2.CapL3Vpn);
        Assert.Equal(1UL << 35, ProtocolV2.CapTunnelDatagram);
        Assert.Equal(ProtocolV2.CapRelayDatagram, RelayDatagramProtocol.Capability);
        Assert.Equal(ProtocolV2.CapL3Vpn, L3VpnProtocol.Capability);
        Assert.Equal(ProtocolV2.CapTunnelDatagram, TunnelDatagramProtocol.Capability);
        Assert.Equal(ProtocolV2.UpstreamDefinedCapabilities | ProtocolV2.LocalPrivateCapabilities,
            ProtocolV2.RecognizedCapabilitiesMask);
        Assert.Equal(0UL, ProtocolV2.RecognizedCapabilitiesMask & 0xFFFF0000UL);
    }

    [Fact]
    public void Defaults_DoNotAdvertiseRecognitionOnlyOrUnimplementedBits()
    {
        ulong defaultsChecked = 0;
        foreach (Type holder in new[] { typeof(ProtocolV2), typeof(TsubasaCapabilities) })
        {
            foreach (FieldInfo field in holder.GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                if (!field.IsLiteral || field.FieldType != typeof(ulong)) continue;
                if (!field.Name.Contains("Default", StringComparison.Ordinal) &&
                    !field.Name.StartsWith("Baseline", StringComparison.Ordinal)) continue;
                ulong value = (ulong)field.GetRawConstantValue()!;
                Assert.Equal(0UL, value & RecognitionOnlyOrUnimplemented);
                defaultsChecked++;
            }
        }
        Assert.True(defaultsChecked >= 2, "expected BaselineCapabilities and DefaultDatagram to be covered");
        Assert.Equal(ProtocolV2.BaselineCapabilities, TsubasaCapabilities.DefaultDatagram);
        Assert.Equal(ProtocolV2.CapPq | ProtocolV2.CapStream, TsubasaCapabilities.DefaultDatagram);
        Assert.Equal(ProtocolV2.CapPq, TsubasaCapabilities.PostQuantum);
        Assert.Equal(ProtocolV2.CapStream, TsubasaCapabilities.Streams);
        Assert.Equal(ProtocolV2.CapDatagram, TsubasaCapabilities.DatagramsOnStreams);
        Assert.Equal(ProtocolV2.CapCarry, TsubasaCapabilities.BareRelayCarry);
        Assert.Equal(ProtocolV2.CapHops, TsubasaCapabilities.Hops);
        // Recognition-only Cap312 is not in the implemented allow-list.
        Assert.Equal(0UL, ProtocolV2.UpstreamImplementedCapabilities & ProtocolV2.Cap312);
        Assert.Equal(0UL, ProtocolV2.UpstreamImplementedCapabilities & ProtocolV2.Cap310);
        Assert.Equal(0UL, ProtocolV2.UpstreamImplementedCapabilities & ProtocolV2.CapBack);
    }

    [Fact]
    public void BaselineNegotiation_NeverEnablesCap312OrOtherUnimplementedBits()
    {
        byte[] c2s = TestData.Fill(0x11, 32);
        byte[] s2c = TestData.Fill(0x22, 32);
        using var a = Session.CreateFromKeys(1, true, 2, ProtocolV2.BaselineCapabilities, ProtocolV2.BaselineCapabilities, c2s, s2c);
        using var b = Session.CreateFromKeys(1, false, 2, ProtocolV2.BaselineCapabilities, ProtocolV2.BaselineCapabilities, c2s, s2c);
        Assert.False(a.UsesShortHeaders);
        Assert.False(b.UsesShortHeaders);
        Assert.Equal(0UL, a.NegotiatedCapabilities & RecognitionOnlyOrUnimplemented);
        Assert.Equal(0UL, a.LocalCapabilities & (ProtocolV2.Cap310 | ProtocolV2.CapBack | ProtocolV2.Cap312));
        Assert.Equal(0UL, a.PeerCapabilities & RecognitionOnlyOrUnimplemented);
        Assert.Equal(ProtocolConstants.DataHeaderSize, a.HeaderSize);
        Assert.Equal(ProtocolConstants.DataOverhead, a.Overhead);
    }
}
