namespace TsubasaSharp.UpstreamStreams;

/// <summary>Frame type bytes of the upstream Tsubasa stream layer (internal/stream).</summary>
public enum StreamFrameType : byte
{
    Stream = 0x01,
    MaxData = 0x03,
    Reset = 0x04,
    Open = 0x05,
    Ping = 0x06,
    Repair = 0x07,
    AckFrequency = 0x09,
    Datagram = 0x0A,
    Member = 0x0B,
    Tally = 0x0D,
    Windows = 0x0E,
    Gone = 0x0F,
    BriefMember = 0x10,
    BriefRepair = 0x11,
    Again = 0x12,
    Ways = 0x13,
    /// <summary>WREPAIR: whole-packet FEC symbol used by the latest stream protocol.</summary>
    WholeRepair = 0x14,
    Copy = 0x15,
    /// <summary>Base of LAST, which ends a member packet with inline stream data and its member tail.</summary>
    Last = 0x18,
    /// <summary>Base of LREPAIR, the compact trailing repair form used when both ends read Cap312 stream forms.</summary>
    LastRepair = 0x1C,
    FlagBrief = 0x02,
    FlagUncut = 0x01,
}

/// <summary>Wire-visible constants from upstream internal/stream/wire.go, conn.go and frame/frame.go.</summary>
public static class StreamProtocol
{
    public const byte FlagFin = 0x01;

    /// <summary>Worst-case size of a STREAM frame header besides its payload.</summary>
    public const int StreamFrameOverhead = 1 + 1 + 10 + 10 + 10;

    /// <summary>Worst-case size of a MEMBER frame (1 + 2 + 3 bytes).</summary>
    public const int MemberRoom = 1 + 2 + 3;

    public const int MaxTallyStripesNamed = 32;
    public const int StripeMax = 256;
    public const int StripeRepairsMax = 4 * StripeMax;

    public const ulong DefaultStreamWindow = 32UL << 20;
    public const ulong DefaultConnectionWindow = 64UL << 20;
    /// <summary>310-baseline window assumed for a peer until its WINDOWS or MAXDATA says otherwise.</summary>
    public const ulong BaselineStreamWindow = 8UL << 20;
    /// <summary>310-baseline connection window assumed until MAXDATA(0) or WINDOWS says otherwise.</summary>
    public const ulong BaselineConnectionWindow = 32UL << 20;
    public const int DefaultSendBuffer = 32 << 20;
    public const int DefaultMaxPacketSize = 1200;
    public const int DefaultMaxStreams = 4096;
    public const int DefaultAckEvery = 8;
    public const int WindowStepDivisor = 8;
    public const int MaxOpenAddressBytes = 255;

    /// <summary>crypto.CapStream (crypto/crypto.go:112).</summary>
    public const ulong CapStream = 1UL << 3;

    /// <summary>Outer tunnel frame type (internal/frame/frame.go): length u16 | token u32 | packet.</summary>
    public const byte OuterStreamFrameType = 0x0F;
    public const int OuterStreamHeaderSize = 1 + 2 + 4;
}

/// <summary>Reset codes seen in upstream conn.go and relay/streams.go.</summary>
public static class StreamResetCodes
{
    public const byte DialFailed = 1;
    public const byte FlowControlViolation = 2;
    public const byte TargetFailed = 3;
    public const byte Stopped = 4;
}
