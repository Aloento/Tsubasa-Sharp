namespace TsubasaSharp.Protocol;

/// <summary>
/// Private, opt-in relay carrier-migration control protocol (capability bit 36). It is negotiated only
/// when the client is in auto carrier mode and the relay has both UDP and unreliable fake-TCP listeners.
/// Fixed-carrier modes never send these frames. All frames travel inside the existing encrypted
/// <see cref="Session"/>; the relay accepts a switch request only from an authenticated peer that
/// negotiated this capability. This is not an upstream capability and no upstream compatibility is claimed.
/// </summary>
public static class RelayLiveCarrierProtocol
{
    /// <summary>Private capability bit 36 (1UL << 36); distinct from all upstream and other private bits.</summary>
    public const ulong Capability = 1UL << 36;
    /// <summary>Private tunnel frame type for carrier-migration control messages.</summary>
    public const byte FrameType = 0x3D;
    /// <summary>Client asks the relay to route replies for this authenticated session over the wire that carried this request.</summary>
    public const byte SwitchRequest = 1;
    /// <summary>Relay confirms that the session reply route now uses the requesting wire.</summary>
    public const byte SwitchAck = 2;
    /// <summary>Liveness and RTT probe request; the relay answers on the same incoming wire without moving its route.</summary>
    public const byte PingRequest = 3;
    /// <summary>Reply to <see cref="PingRequest"/>, carrying the same four-byte probe sequence.</summary>
    public const byte PingReply = 4;

    /// <summary>Builds one plaintext control frame.</summary>
    public static byte[] Build(byte kind, uint sequence = 0)
    {
        if (kind is not (SwitchRequest or SwitchAck or PingRequest or PingReply))
            throw new ArgumentOutOfRangeException(nameof(kind));
        byte[] frame = new byte[6];
        frame[0] = FrameType;
        frame[1] = kind;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(2), sequence);
        return frame;
    }

    /// <summary>Parses a plaintext control frame; returns false for any other tunnel frame.</summary>
    public static bool TryParse(ReadOnlySpan<byte> frameBytes, out byte kind, out uint sequence)
    {
        kind = 0;
        sequence = 0;
        if (frameBytes.Length < 6 || frameBytes[0] != FrameType) return false;
        kind = frameBytes[1];
        if (kind is not (SwitchRequest or SwitchAck or PingRequest or PingReply)) return false;
        sequence = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(frameBytes.Slice(2, 4));
        return true;
    }
}
