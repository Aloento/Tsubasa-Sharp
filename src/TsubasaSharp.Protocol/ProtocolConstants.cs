namespace TsubasaSharp.Protocol;

/// <summary>Wire sizes, limits, and timing rules of the v2 UDP protocol.</summary>
public static class ProtocolConstants
{
    public const byte Version = 2;
    public const int HandshakeInitHeaderSize = 4 + 32 + 12;
    public const int HandshakeResponseHeaderSize = 32 + 12;
    public const int HandshakeMinPlaintextInit = 64;
    public const int HandshakeMinPlaintextResponse = 68;
    public const int HandshakeMinSize = 128;
    public const int HandshakeMaxSendSize = 280;
    public const int HandshakeMaxDatagramSize = 65535;
    public const int MaxTimestampSkewSeconds = 120;
    public const int HandshakeReplayLifetimeSeconds = 240;

    public const int KeySize = 32;
    public const int NonceSize = 12;
    public const int TagSize = 16;
    public const int DataHeaderSize = 12;
    public const int DataOverhead = DataHeaderSize + TagSize;
    public const int ReplayWindowSize = 8128;
    public const int MaxPaths = 16;
    public const int MaxFramePayload = 65535;
}
