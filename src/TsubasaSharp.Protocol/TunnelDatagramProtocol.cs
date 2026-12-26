namespace TsubasaSharp.Protocol;

/// <summary>
/// TsubasaSharp-private capability and frame classification for loss-resilient whole raw-IP
/// datagrams carried inside the existing encrypted v2 <see cref="Session"/>. The capability
/// (private bit 35) is negotiated only between this implementation's relay and client: it is
/// distinct from <see cref="TsubasaSharp.Crypto.ProtocolV2.CapTsm"/> and from the private
/// stream Layer 3 capability (private bit 34). It is not an upstream Tsubasa capability and compatibility
/// with upstream peers must not be claimed. When negotiated, DATA/FRAG/FECDATA/FECREPAIR/NACK
/// and the adaptive probe frames of the session are delivered to a <see cref="TunnelDatagramChannel"/>
/// instead of the reliable TSMS/1 mux; STREAM (0x0F) frames keep using the mux.
/// </summary>
public static class TunnelDatagramProtocol
{
    /// <summary>Opt-in capability bit for relay-carried resilient raw-IP datagrams (private bit 35).</summary>
    public const ulong Capability = TsubasaSharp.Crypto.ProtocolV2.CapTunnelDatagram;

    /// <summary>Largest whole-IP message one call may carry: the IPv6 maximum of 65575 bytes (40-byte header + 65535-byte payload), fragmented by <see cref="TunnelDatagramSender"/>.</summary>
    public const int MaxDatagramBytes = TunnelDatagramSender.MaxMessageBytes;

    /// <summary>True for the outer tunnel frame types owned by the datagram rail.</summary>
    public static bool IsRailFrame(ReadOnlySpan<byte> frame)
    {
        if (frame.IsEmpty) return false;
        return (TunnelFrameType)(frame[0] & TunnelFrameCodec.TypeBits) is
            TunnelFrameType.Data or TunnelFrameType.Frag or TunnelFrameType.FragExtended or
            TunnelFrameType.ProbeRequest or TunnelFrameType.Probe or
            TunnelFrameType.AdaptiveFecSignal or TunnelFrameType.FecData or
            TunnelFrameType.FecRepair or TunnelFrameType.Nack;
    }
}
