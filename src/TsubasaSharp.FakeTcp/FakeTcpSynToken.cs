using System.Buffers.Binary;
using System.Security.Cryptography;
using TsubasaSharp.Crypto;

namespace TsubasaSharp.FakeTcp;

/// <summary>
/// Password-authenticated fake-TCP initial sequence numbers. The 32-bit value is a
/// 16-bit nonce in its high half and the first 16 bits of an HMAC-SHA256 tag in its
/// low half. Clients and servers use the same address-family-neutral value.
/// </summary>
public static class FakeTcpSynToken
{
    public const int KeySize = 32;
    public const int NonceSize = 2;
    public const int SkewMinutes = 2;

    private static ReadOnlySpan<byte> Label => "tsubasa fake-TCP SYN"u8;

    /// <summary>Derives the token key from the session pre-shared key.</summary>
    public static byte[] DeriveKey(ReadOnlySpan<byte> psk)
    {
        if (psk.Length != ProtocolV2.PskSize)
            throw new ArgumentException($"pre-shared key must be {ProtocolV2.PskSize} bytes", nameof(psk));
        byte[] key = new byte[KeySize];
        HKDF.Expand(HashAlgorithmName.SHA256, psk, key, Label);
        return key;
    }

    /// <summary>Computes the initial sequence number for a Unix minute and nonce under <paramref name="key"/>.</summary>
    public static uint Compute(ReadOnlySpan<byte> key, long unixMinute, ushort nonce)
    {
        if (key.Length != KeySize)
            throw new ArgumentException($"SYN token key must be {KeySize} bytes", nameof(key));
        Span<byte> input = stackalloc byte[10];
        BinaryPrimitives.WriteInt64BigEndian(input, unixMinute);
        BinaryPrimitives.WriteUInt16BigEndian(input[8..], nonce);
        Span<byte> mac = stackalloc byte[32];
        HMACSHA256.HashData(key, input, mac);
        return ((uint)nonce << 16) | BinaryPrimitives.ReadUInt16BigEndian(mac);
    }

    /// <summary>Creates a client initial sequence number for the current or supplied time.</summary>
    public static uint CreateInitialSequenceNumber(ReadOnlySpan<byte> psk, DateTimeOffset? now = null, ushort? nonce = null)
    {
        byte[] key = DeriveKey(psk);
        try
        {
            long minute = (now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds() / 60;
            ushort selected;
            if (nonce is ushort fixedNonce)
            {
                selected = fixedNonce;
            }
            else
            {
                Span<byte> bytes = stackalloc byte[NonceSize];
                RandomNumberGenerator.Fill(bytes);
                selected = BinaryPrimitives.ReadUInt16BigEndian(bytes);
            }
            return Compute(key, minute, selected);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>True when the value carries a valid token for one of the minutes within <paramref name="skewMinutes"/>.</summary>
    public static bool Validate(ReadOnlySpan<byte> key, uint initialSequenceNumber, DateTimeOffset now, int skewMinutes = SkewMinutes)
    {
        if (skewMinutes < 0)
            throw new ArgumentOutOfRangeException(nameof(skewMinutes), "clock skew cannot be negative");
        long minute = now.ToUnixTimeSeconds() / 60;
        ushort nonce = (ushort)(initialSequenceNumber >> 16);
        bool valid = false;
        for (int delta = -skewMinutes; delta <= skewMinutes; delta++)
            valid |= Compute(key, minute + delta, nonce) == initialSequenceNumber;
        return valid;
    }
}
