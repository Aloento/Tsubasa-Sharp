namespace TsubasaSharp.Protocol;

/// <summary>FieldFEC flag bits, as carried in the upstream-declared FieldFEC value.</summary>
[Flags]
public enum FecDeclarationFlags : byte
{
    None = 0,
    Harq = 1,
    Rest = 2,
    Keep = 4,
    Wide = 8,
}

/// <summary>
/// One decoded FieldFEC declaration: the redundancy this end asks its peer to
/// add, this end's measured loss in ppm, and the peer-facing mode bits. Rest and
/// Wide describe what the sender of the declaration has earned; Keep says the
/// sender has no counter sample yet and wants the receiver to keep what it sends
/// (unless it is already asking for at least this redundancy).
/// </summary>
public readonly record struct FecDeclaration(
    int Redundancy,
    int LossPpm,
    FecDeclarationFlags Flags,
    int Version = 1)
{
    public bool Harq => (Flags & FecDeclarationFlags.Harq) != 0;
    public bool Rest => (Flags & FecDeclarationFlags.Rest) != 0;
    public bool Keep => (Flags & FecDeclarationFlags.Keep) != 0;
    /// <summary>Upstream treats Rest as also allowing wide generations.</summary>
    public bool Wide => (Flags & (FecDeclarationFlags.Wide | FecDeclarationFlags.Rest)) != 0;
    public ushort LossQ16 => FecResidualMath.LossPpmToQ16(LossPpm);
    public byte FlagsByte => (byte)(Flags & (FecDeclarationFlags)0x0F);

    public FecDeclaration WithFlags(FecDeclarationFlags flags) => this with { Flags = flags };
    public FecDeclaration WithRedundancy(int redundancy) => this with { Redundancy = redundancy };
}
