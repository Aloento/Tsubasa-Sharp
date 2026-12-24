using System.Buffers.Binary;
using System.Security.Cryptography;

namespace TsubasaSharp.Look;

/// <summary>
/// RFC 9001 QUIC v1 Initial packet protection: keys derived from the client's
/// original Destination Connection ID, AES-128-GCM packet protection and
/// AES-ECB header protection. Initial protection hides nothing from a passive
/// observer; it exists so our packets parse as real QUIC Initials.
/// </summary>
public sealed class QuicInitialKeys
{
    private static ReadOnlySpan<byte> InitialSaltV1 => [
        0x38, 0x76, 0x2c, 0xf7, 0xf5, 0x59, 0x34, 0xb3, 0x4d, 0x17,
        0x9a, 0xe6, 0xa4, 0xc8, 0x0c, 0xad, 0xcc, 0xbb, 0x7f, 0x0a,
    ];

    private readonly byte[] _key;
    private readonly byte[] _iv;
    private readonly byte[] _headerProtectionKey;

    private QuicInitialKeys(byte[] key, byte[] iv, byte[] headerProtectionKey)
    {
        _key = key;
        _iv = iv;
        _headerProtectionKey = headerProtectionKey;
    }

    public ReadOnlySpan<byte> Key => _key;
    public ReadOnlySpan<byte> Iv => _iv;
    public ReadOnlySpan<byte> HeaderProtectionKey => _headerProtectionKey;

    /// <summary>Derives the client and server Initial keys for a client's original DCID.</summary>
    public static (QuicInitialKeys Client, QuicInitialKeys Server) Derive(ReadOnlySpan<byte> clientDestinationConnectionId)
    {
        byte[] initialSecret = HKDF.Extract(HashAlgorithmName.SHA256, clientDestinationConnectionId.ToArray(), InitialSaltV1.ToArray());
        try
        {
            byte[] clientSecret = ExpandLabel(initialSecret, "client in", 32);
            byte[] serverSecret = ExpandLabel(initialSecret, "server in", 32);
            try
            {
                return (ForSecret(clientSecret), ForSecret(serverSecret));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(clientSecret);
                CryptographicOperations.ZeroMemory(serverSecret);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(initialSecret);
        }
    }

    private static QuicInitialKeys ForSecret(ReadOnlySpan<byte> secret)
    {
        byte[] key = ExpandLabel(secret, "quic key", 16);
        byte[] iv = ExpandLabel(secret, "quic iv", 12);
        byte[] hp = ExpandLabel(secret, "quic hp", 16);
        return new QuicInitialKeys(key, iv, hp);
    }

    private static byte[] ExpandLabel(ReadOnlySpan<byte> secret, string label, int length)
    {
        byte[] fullLabel = System.Text.Encoding.ASCII.GetBytes("tls13 " + label);
        byte[] info = new byte[2 + 1 + fullLabel.Length + 1];
        BinaryPrimitives.WriteUInt16BigEndian(info, (ushort)length);
        info[2] = (byte)fullLabel.Length;
        fullLabel.CopyTo(info.AsSpan(3));
        info[^1] = 0;
        return HKDF.Expand(HashAlgorithmName.SHA256, secret.ToArray(), length, info);
    }

    private byte[] Nonce(ulong packetNumber)
    {
        byte[] nonce = (byte[])_iv.Clone();
        for (int i = 0; i < 8; i++)
            nonce[nonce.Length - 1 - i] ^= (byte)(packetNumber >> (8 * i));
        return nonce;
    }

    private byte[] HeaderMask(ReadOnlySpan<byte> sample)
    {
        using Aes aes = Aes.Create();
        aes.Key = _headerProtectionKey;
        byte[] mask = new byte[16];
        aes.EncryptEcb(sample, mask, PaddingMode.None);
        return mask;
    }

    /// <summary>
    /// Protects one packet. <paramref name="header"/> is the unprotected header
    /// through the packet number (whose encoding is its last
    /// <paramref name="packetNumberLength"/> bytes); <paramref name="payload"/> is
    /// the frames. Returns header + ciphertext + tag, with header protection applied.
    /// </summary>
    public byte[] Seal(ReadOnlySpan<byte> header, int packetNumberLength, ulong packetNumber, ReadOnlySpan<byte> payload)
    {
        if (packetNumberLength is < 1 or > 4 || header.Length < 1 + packetNumberLength)
            throw new ArgumentException("Invalid packet number length or header.", nameof(packetNumberLength));
        if (packetNumberLength < 8 && packetNumber >= (1UL << (8 * packetNumberLength)))
            throw new ArgumentOutOfRangeException(nameof(packetNumber), packetNumber, "Packet number does not fit its encoded length.");
        if (packetNumberLength + payload.Length + LookShapeLimits.TagLength < 4 + 16)
            throw new ArgumentException("Packet is too short for the QUIC header-protection sample.", nameof(payload));

        int packetNumberOffset = header.Length - packetNumberLength;
        byte[] packet = new byte[header.Length + payload.Length + LookShapeLimits.TagLength];
        header.CopyTo(packet);
        byte[] nonce = Nonce(packetNumber);
        try
        {
            using var aes = new AesGcm(_key, LookShapeLimits.TagLength);
            aes.Encrypt(nonce, payload, packet.AsSpan(header.Length, payload.Length),
                packet.AsSpan(header.Length + payload.Length, LookShapeLimits.TagLength), header);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(nonce);
        }

        byte[] mask = HeaderMask(packet.AsSpan(packetNumberOffset + 4, 16));
        packet[0] ^= (byte)(mask[0] & ((packet[0] & 0x80) != 0 ? 0x0f : 0x1f));
        for (int i = 0; i < packetNumberLength; i++)
            packet[packetNumberOffset + i] ^= mask[1 + i];
        return packet;
    }

    /// <summary>
    /// Unprotects and opens one Initial packet (a slice cut at the header's Length).
    /// <paramref name="largestPacketNumber"/> is the largest number opened so far
    /// in this packet number space, or -1 for none.
    /// </summary>
    public bool TryOpen(ReadOnlySpan<byte> packet, int packetNumberOffset, ref long largestPacketNumber, out byte[] payload, out ulong packetNumber)
    {
        payload = [];
        packetNumber = 0;
        if (packetNumberOffset < 1 || packet.Length < packetNumberOffset + 4 + 16)
            return false;

        byte[] mask = HeaderMask(packet.Slice(packetNumberOffset + 4, 16));
        byte first = packet[0];
        first ^= (byte)(mask[0] & ((first & 0x80) != 0 ? 0x0f : 0x1f));
        int packetNumberLength = (first & 0x03) + 1;
        if (packet.Length < packetNumberOffset + packetNumberLength + 16)
            return false;

        byte[] header = packet[..(packetNumberOffset + packetNumberLength)].ToArray();
        header[0] = first;
        ulong truncated = 0;
        for (int i = 0; i < packetNumberLength; i++)
        {
            byte pnByte = (byte)(header[packetNumberOffset + i] ^ mask[1 + i]);
            header[packetNumberOffset + i] = pnByte;
            truncated = (truncated << 8) | pnByte;
        }

        packetNumber = DecodePacketNumber(largestPacketNumber, truncated, packetNumberLength * 8);
        int ciphertextLength = packet.Length - packetNumberOffset - packetNumberLength;
        if (ciphertextLength < 16)
            return false;
        ReadOnlySpan<byte> ciphertext = packet.Slice(packetNumberOffset + packetNumberLength, ciphertextLength - 16);
        ReadOnlySpan<byte> tag = packet.Slice(packet.Length - 16, 16);
        payload = new byte[ciphertext.Length];
        byte[] nonce = Nonce(packetNumber);
        try
        {
            using var aes = new AesGcm(_key, LookShapeLimits.TagLength);
            aes.Decrypt(nonce, ciphertext, tag, payload, header);
        }
        catch (CryptographicException)
        {
            payload = [];
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(nonce);
        }

        if ((long)packetNumber > largestPacketNumber)
            largestPacketNumber = (long)packetNumber;
        return true;
    }

    internal static ulong DecodePacketNumber(long largestPacketNumber, ulong truncated, int bits)
    {
        ulong expected = (ulong)(largestPacketNumber + 1);
        ulong window = 1UL << bits;
        ulong halfWindow = window / 2;
        ulong mask = window - 1;
        ulong candidate = (expected & ~mask) | truncated;
        if (candidate + halfWindow <= expected && candidate < (1UL << 62) - window)
            return candidate + window;
        if (candidate > expected + halfWindow && candidate >= window)
            return candidate - window;
        return candidate;
    }
}

internal static class QuicHeaderProtection
{
    public static byte[] Mask(ReadOnlySpan<byte> headerProtectionKey, ReadOnlySpan<byte> sample)
    {
        using Aes aes = Aes.Create();
        aes.Key = headerProtectionKey.ToArray();
        byte[] mask = new byte[16];
        aes.EncryptEcb(sample, mask, PaddingMode.None);
        return mask;
    }
}
