using System.Buffers.Binary;
using System.Security.Cryptography;
using TsubasaSharp.Crypto;

namespace TsubasaSharp.Protocol;

/// <summary>
/// Primitives for the 8-byte short data packet header (PROTOCOL.md §4.2). The wire layout is
/// session id u32 BE | counter byte (phase bit 7, path bits 6–0) | low 24 bits of the packet
/// number BE | ciphertext | tag. The first 8 bytes are the AEAD associated data and the nonce
/// is four zero bytes followed by the full 64-bit data counter in big-endian order.
/// These functions do not apply replay protection; <see cref="Session"/> owns that.
/// </summary>
public static class ShortPacketCodec
{
    public const int HeaderSize = 8;
    public const int TagSize = ProtocolV2.TagSize;
    public const int Overhead = HeaderSize + TagSize;
    public const int CounterByteOffset = 4;
    public const int TruncatedNumberOffset = 5;
    public const int TruncatedNumberBytes = 3;

    /// <summary>Writes the 8-byte short header for a full data counter produced by <see cref="DataCounter.Pack"/>.</summary>
    public static void WriteHeader(Span<byte> header, uint sessionId, ulong counter)
    {
        if (header.Length < HeaderSize)
            throw new ArgumentException("header buffer must hold at least 8 bytes", nameof(header));
        ValidateCounter(counter);
        BinaryPrimitives.WriteUInt32BigEndian(header, sessionId);
        header[CounterByteOffset] = (byte)(counter >> 56);
        header[TruncatedNumberOffset] = (byte)(counter >> 16);
        header[TruncatedNumberOffset + 1] = (byte)(counter >> 8);
        header[TruncatedNumberOffset + 2] = (byte)counter;
    }

    /// <summary>Writes the 12-byte GCM nonce: four zero bytes then the full data counter big-endian.</summary>
    public static void WriteNonce(ulong counter, Span<byte> nonce)
    {
        if (nonce.Length < ProtocolConstants.NonceSize)
            throw new ArgumentException("nonce buffer must hold at least 12 bytes", nameof(nonce));
        nonce[..4].Clear();
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], counter);
    }

    /// <summary>
    /// Reads the cleartext short-header fields without choosing the packet number. The caller
    /// reconstructs the 56-bit number with <see cref="ShortCounterReconstruction.ReconstructNumber"/>.
    /// </summary>
    public static bool TryReadHeader(
        ReadOnlySpan<byte> wire,
        out uint sessionId,
        out byte phase,
        out byte path,
        out uint truncatedNumber)
    {
        sessionId = 0;
        phase = 0;
        path = 0;
        truncatedNumber = 0;
        if (wire.Length < HeaderSize) return false;
        sessionId = BinaryPrimitives.ReadUInt32BigEndian(wire);
        byte counterByte = wire[CounterByteOffset];
        phase = (byte)(counterByte >> 7);
        path = (byte)(counterByte & 0x7F);
        truncatedNumber = ((uint)wire[TruncatedNumberOffset] << 16) |
            ((uint)wire[TruncatedNumberOffset + 1] << 8) |
            wire[TruncatedNumberOffset + 2];
        return true;
    }

    /// <summary>Seals one packet with a short header and returns its wire length (24 + plaintext length).</summary>
    public static int SealInto(
        Aes256GcmKey key,
        uint sessionId,
        ulong counter,
        ReadOnlySpan<byte> plaintext,
        Span<byte> wire)
    {
        ArgumentNullException.ThrowIfNull(key);
        int needed = checked(Overhead + plaintext.Length);
        if (wire.Length < needed)
            throw new ArgumentException($"wire buffer must hold at least {needed} bytes", nameof(wire));
        WriteHeader(wire, sessionId, counter);
        Span<byte> nonce = stackalloc byte[ProtocolConstants.NonceSize];
        WriteNonce(counter, nonce);
        key.Seal(
            nonce,
            plaintext,
            wire.Slice(HeaderSize, plaintext.Length),
            wire.Slice(HeaderSize + plaintext.Length, TagSize),
            wire[..HeaderSize]);
        return needed;
    }

    /// <summary>Allocating counterpart of <see cref="SealInto"/> for tests and simple callers.</summary>
    public static byte[] Seal(Aes256GcmKey key, uint sessionId, ulong counter, ReadOnlySpan<byte> plaintext)
    {
        var wire = new byte[checked(Overhead + plaintext.Length)];
        SealInto(key, sessionId, counter, plaintext, wire);
        return wire;
    }

    /// <summary>
    /// Authenticates and opens a short-header packet for an explicitly chosen full counter.
    /// Returns false for a header mismatch, short input, or authentication failure. The header
    /// written must match the counter byte and low 24 number bits of <paramref name="counter"/>.
    /// Does not touch any replay window. The plaintext buffer is written only on success.
    /// </summary>
    public static bool TryOpenInto(
        Aes256GcmKey key,
        uint sessionId,
        ulong counter,
        ReadOnlySpan<byte> wire,
        Span<byte> plaintext,
        out int plaintextLength)
    {
        plaintextLength = 0;
        ArgumentNullException.ThrowIfNull(key);
        if (wire.Length < Overhead) return false;
        if (((counter >> 56) & 0x7F) >= ProtocolConstants.MaxPaths) return false;
        if (BinaryPrimitives.ReadUInt32BigEndian(wire) != sessionId) return false;
        if (wire[CounterByteOffset] != (byte)(counter >> 56)) return false;
        uint low24 = ((uint)wire[TruncatedNumberOffset] << 16) |
            ((uint)wire[TruncatedNumberOffset + 1] << 8) |
            wire[TruncatedNumberOffset + 2];
        if (low24 != ((uint)counter & 0xFFFFFFu)) return false;
        int ciphertextLength = wire.Length - Overhead;
        if (plaintext.Length < ciphertextLength)
            throw new ArgumentException("plaintext buffer is too small", nameof(plaintext));
        if (ciphertextLength > 0 && plaintext.Overlaps(wire.Slice(HeaderSize, ciphertextLength)))
            throw new ArgumentException("plaintext buffer must not overlap the ciphertext", nameof(plaintext));
        Span<byte> nonce = stackalloc byte[ProtocolConstants.NonceSize];
        WriteNonce(counter, nonce);
        try
        {
            key.Open(
                nonce,
                wire.Slice(HeaderSize, ciphertextLength),
                wire[^TagSize..],
                plaintext[..ciphertextLength],
                wire[..HeaderSize]);
        }
        catch (CryptographicException)
        {
            return false;
        }
        plaintextLength = ciphertextLength;
        return true;
    }

    /// <summary>Allocating convenience wrapper around <see cref="TryOpenInto"/>. Returns null on failure.</summary>
    public static byte[]? TryOpen(Aes256GcmKey key, uint sessionId, ulong counter, ReadOnlySpan<byte> wire)
    {
        if (wire.Length < Overhead) return null;
        var plaintext = new byte[wire.Length - Overhead];
        return TryOpenInto(key, sessionId, counter, wire, plaintext, out int length) ? plaintext : null;
    }

    private static void ValidateCounter(ulong counter)
    {
        if (((counter >> 56) & 0x7F) >= ProtocolConstants.MaxPaths)
            throw new ArgumentOutOfRangeException(nameof(counter), $"path must be below {ProtocolConstants.MaxPaths}");
    }
}

/// <summary>
/// Reconstruction of truncated counters. Header numbers resolve toward <c>next</c> (the number
/// after the highest accepted, or 0) with an exact half-window tie going ahead. Short frame
/// sequence and FEC generation numbers resolve toward an anchor with a tie going behind; the
/// two rules mirror upstream's nearest() and link.near() and are intentionally different.
/// </summary>
public static class ShortCounterReconstruction
{
    public const uint HeaderNumberWindow = 1u << 24;
    public const uint HeaderHalfWindow = 1u << 23;

    /// <summary>Reconstructs a 56-bit packet number from its low 24 bits and the number after the highest accepted.</summary>
    public static ulong ReconstructNumber(ulong nextNumber, uint low24)
    {
        uint low = low24 & 0xFFFFFFu;
        ulong n = (nextNumber & ~0xFFFFFFUL) | low;
        if (n + HeaderHalfWindow <= nextNumber) n += HeaderNumberWindow;
        else if (n > nextNumber + HeaderHalfWindow && n >= HeaderNumberWindow) n -= HeaderNumberWindow;
        return n & DataCounter.NumberMask;
    }

    /// <summary>
    /// Reconstructs the full 32-bit value of a number whose low <paramref name="bits"/> bits
    /// (16 for FEC generation, 24 for DATA sequence) were carried, nearest to <paramref name="anchor"/>.
    /// An exact half-window tie resolves behind the anchor.
    /// </summary>
    public static uint ReconstructLowBits(uint anchor, uint truncated, int bits)
    {
        if (bits != 16 && bits != 24) throw new ArgumentOutOfRangeException(nameof(bits), "bits must be 16 or 24");
        uint mask = bits == 16 ? 0xFFFFu : 0xFFFFFFu;
        uint low = truncated & mask;
        uint delta = unchecked(low - anchor) & mask;
        int signed = (int)(delta << (32 - bits)) >> (32 - bits);
        return unchecked(anchor + (uint)signed);
    }

    /// <summary>Reconstructs a 24-bit truncated DATA sequence around the next expected sequence number.</summary>
    public static uint ReconstructSequence(uint anchor, uint truncated24) => ReconstructLowBits(anchor, truncated24, 24);

    /// <summary>Reconstructs a 16-bit truncated FEC generation around the newest known generation.</summary>
    public static uint ReconstructGeneration(uint anchor, uint truncated16) => ReconstructLowBits(anchor, truncated16, 16);
}
