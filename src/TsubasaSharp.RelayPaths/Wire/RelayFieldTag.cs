namespace TsubasaSharp.RelayPaths;

/// <summary>Field tags carried behind a data frame (or alone in a type-0 plaintext).</summary>
public enum RelayFieldTag : byte
{
    PathReport = 0x01,
    SeenDeclarations = 0x02,
    WantHops = 0x03,
    Hops = 0x04,
    Fec = 0x10,
    Shape = 0x11,
    Carry = 0x12,
    Ports = 0x13,
    Addresses4 = 0x14,
    Addresses6 = 0x15,
    Place = 0x16,
    Every = 0x17,
}

public static class RelayFieldTags
{
    public const byte FirstDeclaration = (byte)RelayFieldTag.Fec;
    public const byte LastDeclaration = (byte)RelayFieldTag.Every;

    public static bool IsDeclaration(byte tag) => tag >= FirstDeclaration && tag <= LastDeclaration;
}
