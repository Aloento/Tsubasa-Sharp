namespace TsubasaSharp.Crypto;

/// <summary>Wire-visible constants of Tsubasa v2 (protocol version 2, generation 310).</summary>
public static class ProtocolV2
{
    public const byte Version = 2;
    public const byte MinVersion = 2;

    public const ulong CapPq = 1UL << 0;
    public const ulong CapStream = 1UL << 3;
    public const ulong CapDatagram = 1UL << 4;
    public const ulong CapCarry = 1UL << 5;
    public const ulong CapHops = 1UL << 6;
    /// <summary>Upstream Cap310: bit 7 (reports for every stripe, including generations above 32) and bit 8 (datagram stripes 0x10–0x12). Both bits are one suite and must be set together. Recognized only; TsubasaSharp does not implement or advertise it.</summary>
    public const ulong Cap310 = (1UL << 7) | (1UL << 8);
    /// <summary>Upstream CapBack: flows that come back under the QUIC look. Recognized only; not implemented or advertised.</summary>
    public const ulong CapBack = 1UL << 12;
    /// <summary>Upstream Cap312: short headers on every packet of a session with simultaneous bit 15, short frame forms 0x13–0x16, and the related stream-layer behavior. Recognized only; TsubasaSharp must not advertise it until the short wire path is fully interoperable.</summary>
    public const ulong Cap312 = 1UL << 15;

    /// <summary>Upstream bits that were given up and must never be reused: 1, 2 (v1 streams) and 9, 10, 11, 13, 14 (pre-release forms of 312).</summary>
    public const ulong GivenUpCapabilities = (1UL << 1) | (1UL << 2) | (1UL << 9) | (1UL << 10) | (1UL << 11) | (1UL << 13) | (1UL << 14);

    /// <summary>Every bit in the upstream-defined 16-bit capability space, including given-up bits. No bit here is free for a TsubasaSharp extension.</summary>
    public const ulong UpstreamDefinedCapabilities =
        CapPq | GivenUpCapabilities | CapStream | CapDatagram | CapCarry | CapHops | Cap310 | CapBack | Cap312;

    /// <summary>Upstream capability positions this implementation implements end-to-end and may advertise by default. The Cap312 wire foundation is dormant and is deliberately excluded.</summary>
    public const ulong UpstreamImplementedCapabilities = CapPq | CapStream;

    /// <summary>Upstream-defined, non-given-up capability bits recognized but not implemented here; none may appear in default advertisements.</summary>
    public const ulong UnimplementedUpstreamCapabilities =
        UpstreamDefinedCapabilities & ~GivenUpCapabilities & ~UpstreamImplementedCapabilities;

    /// <summary>Low 16 bits are the upstream capability space; extensions live only in private bits 32–63.</summary>
    public const ulong UpstreamCapabilitySpaceMask = 0xFFFFUL;

    /// <summary>
    /// TsubasaSharp TSMS/1 multiplexing carried in stream frames (0x0F). This is a separate,
    /// TsubasaSharp-defined capability (private bit 32), not upstream Tsubasa's reliable stream layer:
    /// CapStream (0x08) keeps its upstream meaning and is not claimed for TSMS/1.
    /// </summary>
    public const ulong CapTsm = 1UL << 32;
    /// <summary>TsubasaSharp-private relay UDP datagram extension (owned by RelayDatagramProtocol).</summary>
    public const ulong CapRelayDatagram = 1UL << 33;
    /// <summary>TsubasaSharp-private Layer-3 VPN stream extension (owned by L3VpnProtocol).</summary>
    public const ulong CapL3Vpn = 1UL << 34;
    /// <summary>TsubasaSharp-private resilient tunnel datagram extension (owned by TunnelDatagramProtocol).</summary>
    public const ulong CapTunnelDatagram = 1UL << 35;

    /// <summary>All private capability positions. Extensions must use bits 32–63, never bits 16–31 or the upstream low 16 bits.</summary>
    public const ulong PrivateCapabilitiesMask = 0xFFFF_FFFF_0000_0000UL;

    /// <summary>The private positions this repository has assigned so far (bits 32–35).</summary>
    public const ulong LocalPrivateCapabilities = CapTsm | CapRelayDatagram | CapL3Vpn | CapTunnelDatagram;

    /// <summary>Private positions that are still unassigned and must not be advertised.</summary>
    public const ulong ReservedPrivateCapabilitiesMask = PrivateCapabilitiesMask & ~LocalPrivateCapabilities;

    /// <summary>Bits with a defined meaning on this wire: upstream defined (including given-up) plus our assigned private bits.</summary>
    public const ulong RecognizedCapabilitiesMask = UpstreamDefinedCapabilities | LocalPrivateCapabilities;

    /// <summary>Smallest implemented v2 feature set. Datagram-on-streams, Cap310, CapBack, Cap312, CapCarry and CapHops are not part of it.</summary>
    public const ulong BaselineCapabilities = CapPq | CapStream;

    public const int PskSize = 32;
    public const int KeySize = 32;
    public const int NonceSize = 12;
    public const int TagSize = 16;
    public const int DataHeaderSize = 4 + 8;
    public const int DataOverhead = DataHeaderSize + TagSize;
    public const int HandshakeMin = 128;
    public const int HandshakeMax = 280;
    public const int MlKem768EncapsulationKeySize = 1184;
    public const int MlKem768CiphertextSize = 1088;
    public const int MlKem768SharedSecretSize = 32;
}
