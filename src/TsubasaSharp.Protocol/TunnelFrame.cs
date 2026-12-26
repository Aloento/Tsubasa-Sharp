namespace TsubasaSharp.Protocol;

public enum TunnelFrameType : byte
{
    None = 0x00,
    Data = 0x01,
    Frag = 0x02,
    /// <summary>Tsubasa-Sharp private extended fragment (0x09); carries a whole message above 65535 bytes with 32-bit offset/total. Emitted only for the IPv6 maximum whole packet (65575 bytes); upstream peers ignore it as unknown.</summary>
    FragExtended = 0x09,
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
    /// <summary>Short-form STREAM (0x13): token low byte + stream bytes, parsed into canonical <see cref="Stream"/> with <see cref="TunnelFrame.IsShortForm"/>.</summary>
    ShortStream = 0x13,
    /// <summary>Short-form DATA (0x14): sequence low 24 bits + data, parsed into canonical <see cref="Data"/>.</summary>
    ShortData = 0x14,
    /// <summary>Short-form FECDATA (0x15): generation low 16 bits + source index + inner frame.</summary>
    ShortFecData = 0x15,
    /// <summary>Short-form FECREPAIR (0x16): generation low 16 bits + k-1 + repair ordinal + coded data.</summary>
    ShortFecRepair = 0x16,
}

public enum FrameParseError
{
    None = 0,
    Empty,
    FieldsOutOfBounds,
    TooShort,
    Bounds,
    /// <summary>Short frame form received without an enabled Cap312 peer context.</summary>
    ShortFormsUnavailable,
    /// <summary>Short STREAM received on a session that negotiated CapCarry (bit 5: tokens are channels).</summary>
    ChannelShortStreamForbidden,
    /// <summary>Short STREAM token low byte does not resolve to a non-zero token this end has sent.</summary>
    UnknownShortToken,
}

/// <summary>A decoded known frame, or an unsupported/unknown type kept for field-only consumption.</summary>
public sealed class TunnelFrame
{
    public byte Type { get; init; }
    public bool IsKnownType { get; init; }
    public bool WantsReport { get; init; }
    /// <summary>True when the frame arrived in short form 0x13–0x16 (Type is normalized to the canonical long type).</summary>
    public bool IsShortForm { get; init; }
    /// <summary>Resolved full STREAM token for <see cref="TunnelFrameType.Stream"/> short frames.</summary>
    public uint Token { get; init; }
    public byte[] Data { get; init; } = Array.Empty<byte>();
    public uint Seq { get; init; }
    public ushort MessageId { get; init; }
    public ushort Offset { get; init; }
    public ushort Total { get; init; }
    /// <summary>32-bit offset for <see cref="TunnelFrameType.FragExtended"/> (IPv6 maximum whole packet); zero for other frames.</summary>
    public uint Offset32 { get; init; }
    /// <summary>32-bit total message length for <see cref="TunnelFrameType.FragExtended"/>; zero for other frames.</summary>
    public uint Total32 { get; init; }
    public bool IsKeepMoved { get; init; }
    public uint KeepaliveSessionId { get; init; }
    /// <summary>FEC generation for FECDATA/FECREPAIR.</summary>
    public uint FecGen { get; init; }
    /// <summary>Source symbol index for FECDATA; for a short FECREPAIR this also holds the wire repair ordinal ("which"), as upstream's expanded frame does.</summary>
    public ushort FecIdx { get; init; }
    /// <summary>Number of source symbols in the generation for FECREPAIR.</summary>
    public ushort FecK { get; init; }
    /// <summary>Coded repair-symbol length for FECREPAIR.</summary>
    public ushort FecE { get; init; }
    /// <summary>Coefficient seed for FECREPAIR, or the seed derived from generation and ordinal for short FECREPAIR.</summary>
    public uint FecSeed { get; init; }
    /// <summary>Repair ordinal ("which", from 0) carried by short FECREPAIR; zero for long FECREPAIR.</summary>
    public byte FecRepairIndex { get; init; }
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
