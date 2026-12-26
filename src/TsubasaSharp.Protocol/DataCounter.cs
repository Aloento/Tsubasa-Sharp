using System.Buffers.Binary;
using TsubasaSharp.Crypto;

namespace TsubasaSharp.Protocol;

/// <summary>The three fields of a data packet counter: bit 63 phase, bits 62..56 path, bits 55..0 number.</summary>
public readonly record struct DataPacketHeader(byte Phase, byte Path, ulong Number)
{
    public bool IsUpgraded => Phase != 0;
    public bool IsValidPath => Path < DataCounter.MaxPaths;

    public ulong ToCounter() =>
        ((ulong)(Phase & 1) << 63) |
        ((ulong)(Path & 0x7F) << 56) |
        (Number & DataCounter.NumberMask);
}

public static class DataCounter
{
    public const int PathShift = 56;
    public const int PhaseShift = 63;
    public const byte MaxPaths = ProtocolConstants.MaxPaths;
    public const ulong NumberMask = (1UL << PathShift) - 1;

    /// <summary>Builds a counter for a locally valid phase, path and packet number.</summary>
    public static ulong Pack(byte phase, byte path, ulong number)
    {
        if (phase > 1) throw new ArgumentOutOfRangeException(nameof(phase), "phase must be 0 or 1");
        if (path >= MaxPaths) throw new ArgumentOutOfRangeException(nameof(path), $"path must be below {MaxPaths}");
        if (number > NumberMask) throw new ArgumentOutOfRangeException(nameof(number), "packet number exceeds 56 bits");
        return ((ulong)phase << PhaseShift) | ((ulong)path << PathShift) | number;
    }

    /// <summary>Splits a wire counter; path keeps its raw 7 bits so invalid values can be rejected by the session.</summary>
    public static DataPacketHeader Unpack(ulong counter) =>
        new((byte)(counter >> PhaseShift), (byte)((counter >> PathShift) & 0x7F), counter & NumberMask);
}

public enum SessionOpenStatus
{
    Ok = 0,
    TooShort,
    WrongSession,
    PathOutOfRange,
    PhaseUnavailable,
    AuthFailed,
    ReplayDuplicate,
    ReplayTooOld,
    /// <summary>A post-quantum session used phase-0 keys for a non-KEM frame or phase-1 keys for a KEM frame.</summary>
    PostQuantumPhaseMismatch,
}

public readonly record struct SessionOpenResult(SessionOpenStatus Status, byte[]? Plaintext, DataPacketHeader Header)
{
    public bool Success => Status == SessionOpenStatus.Ok;
}

/// <summary>Low-level data-packet sealing with the wire nonce (4 zero bytes || BE64 counter) and header AAD.</summary>
public static class SessionPacketCodec
{
    public static byte[] SealPacket(ReadOnlySpan<byte> key, uint sessionId, ulong rawCounter, ReadOnlySpan<byte> plaintext)
    {
        if (key.Length != ProtocolConstants.KeySize)
            throw new ArgumentException("AES-256-GCM key must be 32 bytes", nameof(key));
        using var aes = new Aes256GcmKey(key);
        return SealPacket(aes, sessionId, rawCounter, plaintext);
    }

    internal static byte[] SealPacket(Aes256GcmKey key, uint sessionId, ulong rawCounter, ReadOnlySpan<byte> plaintext)
    {
        var wire = new byte[ProtocolConstants.DataHeaderSize + plaintext.Length + ProtocolConstants.TagSize];
        BinaryPrimitives.WriteUInt32BigEndian(wire, sessionId);
        BinaryPrimitives.WriteUInt64BigEndian(wire.AsSpan(4, 8), rawCounter);
        Span<byte> nonce = stackalloc byte[ProtocolConstants.NonceSize];
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], rawCounter);
        key.Seal(
            nonce,
            plaintext,
            wire.AsSpan(ProtocolConstants.DataHeaderSize, plaintext.Length),
            wire.AsSpan(ProtocolConstants.DataHeaderSize + plaintext.Length, ProtocolConstants.TagSize),
            wire.AsSpan(0, ProtocolConstants.DataHeaderSize));
        return wire;
    }
}
