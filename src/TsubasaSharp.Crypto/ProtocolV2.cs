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

    public const ulong BaselineCapabilities = CapPq | CapStream | CapDatagram;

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
