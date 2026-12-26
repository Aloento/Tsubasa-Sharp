namespace TsubasaSharp.Protocol;

public enum TunnelFrameType : byte
{
    None = 0x00,
    Data = 0x01,
    Frag = 0x02,
    Keepalive = 0x03,
    ProbeRequest = 0x04,
    Probe = 0x05,
    /// <summary>Tsubasa-Sharp private adaptive control (0x3E was unassigned); requests the peer to enable FEC on its own egress. Never sent by upstream peers.</summary>
    AdaptiveFecSignal = 0x3E,
    FecData = 0x07,
    FecRepair = 0x08,
    Nack = 0x0D,
    Kem = 0x0E,
    Stream = 0x0F,
}

public enum FrameParseError
{
    None = 0,
    Empty,
    FieldsOutOfBounds,
    TooShort,
    Bounds,
}

/// <summary>A decoded known frame, or an unsupported/unknown type kept for field-only consumption.</summary>
public sealed class TunnelFrame
{
    public byte Type { get; init; }
    public bool IsKnownType { get; init; }
    public bool WantsReport { get; init; }
    public byte[] Data { get; init; } = Array.Empty<byte>();
    public uint Seq { get; init; }
    public ushort MessageId { get; init; }
    public ushort Offset { get; init; }
    public ushort Total { get; init; }
    public bool IsKeepMoved { get; init; }
    public uint KeepaliveSessionId { get; init; }
    /// <summary>FEC generation for FECDATA/FECREPAIR.</summary>
    public uint FecGen { get; init; }
    /// <summary>Source symbol index for FECDATA.</summary>
    public ushort FecIdx { get; init; }
    /// <summary>Number of source symbols in the generation for FECREPAIR.</summary>
    public ushort FecK { get; init; }
    /// <summary>Coded repair-symbol length for FECREPAIR.</summary>
    public ushort FecE { get; init; }
    /// <summary>Coefficient seed for FECREPAIR.</summary>
    public uint FecSeed { get; init; }
    /// <summary>Parsed NACK entries in wire order; duplicates are preserved.</summary>
    public NackEntry[] Nacks { get; init; } = Array.Empty<NackEntry>();
    /// <summary>KEM frame kind (see <see cref="KemFrameKinds"/>), valid when Type is Kem.</summary>
    public byte KemKind { get; init; }
    /// <summary>KEM symbol count of the flight, or the count of ciphertext symbols held for a Have frame.</summary>
    public byte KemN { get; init; }
    /// <summary>KEM source index, or the initiator's asking counter for a Have frame.</summary>
    public byte KemIdx { get; init; }
    /// <summary>KEM repair coefficient seed; zero for sources and Have.</summary>
    public uint KemSeed { get; init; }
    /// <summary>Raw body (flags cleared) for unsupported types only; empty for known types.</summary>
    public byte[] Body { get; init; } = Array.Empty<byte>();
}

public sealed class PlaintextSplit
{
    public byte FirstByte { get; init; }
    public byte Type => (byte)(FirstByte & 0x3F);
    public bool HasFields => (FirstByte & TunnelFrameCodec.FlagFields) != 0;
    public bool WantsReport => (FirstByte & TunnelFrameCodec.FlagWant) != 0;
    /// <summary>Frame plus its zero padding, with the three high flag bits cleared from byte 0.</summary>
    public byte[] FrameBytes { get; init; } = Array.Empty<byte>();
    public byte[] FieldsBytes { get; init; } = Array.Empty<byte>();
}

public sealed class ParsedPlaintext
{
    public FrameParseError Error { get; init; }
    public PlaintextSplit? Split { get; init; }
    public TunnelFrame? Frame { get; init; }
    public bool Success => Error == FrameParseError.None && Frame != null;
}
