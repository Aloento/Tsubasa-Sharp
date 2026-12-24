using System.Buffers.Binary;
using System.Security.Cryptography;
using TsubasaSharp.Crypto;

namespace TsubasaSharp.Protocol;

/// <summary>
/// Pure v2 plain-UDP handshake packet construction and authentication. Builders enforce the
/// 128..280 sender size range in the stateful handshake classes; raw seal helpers and the
/// Build* methods accept larger >=128 datagrams so tests can verify the receiver compatibility rule.
/// </summary>
public static class HandshakeCodec
{
    private static ReadOnlySpan<byte> HandshakeLabel => "tsubasa-handshake-v1|"u8;

    internal static void ValidatePsk(ReadOnlySpan<byte> psk)
    {
        if (psk.Length != ProtocolConstants.KeySize)
            throw new ArgumentException("PSK must be 32 bytes", nameof(psk));
    }

    internal static bool IsTimestampWithinSkew(long timestampSeconds, long nowSeconds) =>
        timestampSeconds >= nowSeconds - ProtocolConstants.MaxTimestampSkewSeconds &&
        timestampSeconds <= nowSeconds + ProtocolConstants.MaxTimestampSkewSeconds;

    internal static byte[] DeriveHandshakeKey(ReadOnlySpan<byte> psk, ReadOnlySpan<byte> bind)
    {
        ValidatePsk(psk);
        var info = new byte[HandshakeLabel.Length + bind.Length];
        HandshakeLabel.CopyTo(info);
        bind.CopyTo(info.AsSpan(HandshakeLabel.Length));
        return HKDF.Expand(HashAlgorithmName.SHA256, psk.ToArray(), ProtocolConstants.KeySize, info);
    }

    public static byte[] BuildHandshakeFields(ReadOnlySpan<byte> versions, ulong capabilities, ReadOnlySpan<byte> extraFields = default)
    {
        if (versions.Length > byte.MaxValue) throw new ArgumentException("versions field is at most 255 bytes", nameof(versions));
        var fields = new byte[2 + versions.Length + 2 + 8 + extraFields.Length];
        int p = 0;
        fields[p++] = 1;
        fields[p++] = (byte)versions.Length;
        versions.CopyTo(fields.AsSpan(p));
        p += versions.Length;
        fields[p++] = 2;
        fields[p++] = 8;
        BinaryPrimitives.WriteUInt64LittleEndian(fields.AsSpan(p), capabilities);
        p += 8;
        extraFields.CopyTo(fields.AsSpan(p));
        return fields;
    }

    /// <summary>Seals an init datagram from an already-built plaintext (at least 64 bytes).</summary>
    public static byte[] SealInitDatagram(ReadOnlySpan<byte> psk, ReadOnlySpan<byte> ephCPublic, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plaintext)
    {
        ValidatePsk(psk);
        ValidateFixed(ephCPublic, 32, nameof(ephCPublic));
        ValidateFixed(nonce, ProtocolConstants.NonceSize, nameof(nonce));
        if (plaintext.Length < ProtocolConstants.HandshakeMinPlaintextInit)
            throw new ArgumentException("init plaintext must be at least 64 bytes", nameof(plaintext));
        int total = ProtocolConstants.HandshakeInitHeaderSize + plaintext.Length + ProtocolConstants.TagSize;
        if (total > ProtocolConstants.HandshakeMaxDatagramSize) throw new ArgumentException("handshake datagram exceeds 65535 bytes", nameof(plaintext));
        var wire = new byte[total];
        // bytes 0..4 stay zero: session-id 0 marks a handshake-init
        ephCPublic.CopyTo(wire.AsSpan(4));
        nonce.CopyTo(wire.AsSpan(36));
        using var aes = new Aes256GcmKey(DeriveHandshakeKey(psk, ephCPublic));
        aes.Seal(
            nonce,
            plaintext,
            wire.AsSpan(48, plaintext.Length),
            wire.AsSpan(48 + plaintext.Length, ProtocolConstants.TagSize),
            ephCPublic);
        return wire;
    }

    /// <summary>Seals a response datagram from an already-built plaintext (at least 68 bytes). ephC is only key material.</summary>
    public static byte[] SealResponseDatagram(ReadOnlySpan<byte> psk, ReadOnlySpan<byte> ephCPublic, ReadOnlySpan<byte> ephSPublic, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plaintext)
    {
        ValidatePsk(psk);
        ValidateFixed(ephCPublic, 32, nameof(ephCPublic));
        ValidateFixed(ephSPublic, 32, nameof(ephSPublic));
        ValidateFixed(nonce, ProtocolConstants.NonceSize, nameof(nonce));
        if (plaintext.Length < ProtocolConstants.HandshakeMinPlaintextResponse)
            throw new ArgumentException("response plaintext must be at least 68 bytes", nameof(plaintext));
        int total = ProtocolConstants.HandshakeResponseHeaderSize + plaintext.Length + ProtocolConstants.TagSize;
        if (total > ProtocolConstants.HandshakeMaxDatagramSize) throw new ArgumentException("handshake datagram exceeds 65535 bytes", nameof(plaintext));
        var bind = new byte[64];
        ephCPublic.CopyTo(bind);
        ephSPublic.CopyTo(bind.AsSpan(32));
        var wire = new byte[total];
        ephSPublic.CopyTo(wire);
        nonce.CopyTo(wire.AsSpan(32));
        using var aes = new Aes256GcmKey(DeriveHandshakeKey(psk, bind));
        aes.Seal(
            nonce,
            plaintext,
            wire.AsSpan(44, plaintext.Length),
            wire.AsSpan(44 + plaintext.Length, ProtocolConstants.TagSize),
            ephSPublic);
        return wire;
    }

    public static byte[] BuildInit(
        ReadOnlySpan<byte> psk,
        ReadOnlySpan<byte> ephCPublic,
        ReadOnlySpan<byte> nonce,
        long timestampSeconds,
        byte minVersion,
        byte maxVersion,
        ulong capabilities,
        int totalLength,
        ReadOnlySpan<byte> extraFields = default)
    {
        if (minVersion > maxVersion) throw new ArgumentException("minVersion exceeds maxVersion");
        if (timestampSeconds < 0) throw new ArgumentOutOfRangeException(nameof(timestampSeconds));
        ValidateLengthForBuild(totalLength, ProtocolConstants.HandshakeInitHeaderSize, ProtocolConstants.HandshakeMinPlaintextInit);
        var fields = BuildHandshakeFields(new[] { minVersion, maxVersion }, capabilities, extraFields);
        int plaintextLength = totalLength - ProtocolConstants.HandshakeInitHeaderSize - ProtocolConstants.TagSize;
        if (fields.Length > plaintextLength) throw new ArgumentException("handshake fields do not fit in totalLength", nameof(totalLength));
        var plaintext = new byte[plaintextLength];
        BinaryPrimitives.WriteUInt64BigEndian(plaintext, (ulong)timestampSeconds);
        fields.CopyTo(plaintext.AsSpan(8));
        return SealInitDatagram(psk, ephCPublic, nonce, plaintext);
    }

    public static byte[] BuildResponse(
        ReadOnlySpan<byte> psk,
        ReadOnlySpan<byte> ephCPublic,
        ReadOnlySpan<byte> ephSPublic,
        ReadOnlySpan<byte> nonce,
        long timestampSeconds,
        uint sessionId,
        byte chosenVersion,
        ulong capabilities,
        int totalLength,
        ReadOnlySpan<byte> extraFields = default)
    {
        if (sessionId == 0) throw new ArgumentOutOfRangeException(nameof(sessionId), "normal response must have a non-zero session id");
        if (timestampSeconds < 0) throw new ArgumentOutOfRangeException(nameof(timestampSeconds));
        ValidateLengthForBuild(totalLength, ProtocolConstants.HandshakeResponseHeaderSize, ProtocolConstants.HandshakeMinPlaintextResponse);
        var fields = BuildHandshakeFields(new[] { chosenVersion }, capabilities, extraFields);
        return BuildResponsePlaintext(psk, ephCPublic, ephSPublic, nonce, timestampSeconds, sessionId, fields, totalLength);
    }

    public static byte[] BuildRefusal(
        ReadOnlySpan<byte> psk,
        ReadOnlySpan<byte> ephCPublic,
        ReadOnlySpan<byte> refusalEphemeralPublic,
        ReadOnlySpan<byte> nonce,
        long timestampSeconds,
        byte responderMinVersion,
        byte responderMaxVersion,
        ulong capabilities,
        int totalLength,
        ReadOnlySpan<byte> extraFields = default)
    {
        if (responderMinVersion > responderMaxVersion) throw new ArgumentException("responderMinVersion exceeds responderMaxVersion");
        if (timestampSeconds < 0) throw new ArgumentOutOfRangeException(nameof(timestampSeconds));
        ValidateLengthForBuild(totalLength, ProtocolConstants.HandshakeResponseHeaderSize, ProtocolConstants.HandshakeMinPlaintextResponse);
        var fields = BuildHandshakeFields(new[] { responderMinVersion, responderMaxVersion }, capabilities, extraFields);
        return BuildResponsePlaintext(psk, ephCPublic, refusalEphemeralPublic, nonce, timestampSeconds, 0, fields, totalLength);
    }

    private static byte[] BuildResponsePlaintext(
        ReadOnlySpan<byte> psk,
        ReadOnlySpan<byte> ephCPublic,
        ReadOnlySpan<byte> ephSPublic,
        ReadOnlySpan<byte> nonce,
        long timestampSeconds,
        uint sessionId,
        byte[] fields,
        int totalLength)
    {
        int plaintextLength = totalLength - ProtocolConstants.HandshakeResponseHeaderSize - ProtocolConstants.TagSize;
        if (fields.Length > plaintextLength - 12) throw new ArgumentException("handshake fields do not fit in totalLength", nameof(totalLength));
        var plaintext = new byte[plaintextLength];
        BinaryPrimitives.WriteUInt64BigEndian(plaintext, (ulong)timestampSeconds);
        BinaryPrimitives.WriteUInt32BigEndian(plaintext.AsSpan(8), sessionId);
        fields.CopyTo(plaintext.AsSpan(12));
        return SealResponseDatagram(psk, ephCPublic, ephSPublic, nonce, plaintext);
    }

    private static void ValidateLengthForBuild(int totalLength, int headerSize, int minPlaintext)
    {
        if (totalLength < ProtocolConstants.HandshakeMinSize || totalLength > ProtocolConstants.HandshakeMaxDatagramSize)
            throw new ArgumentOutOfRangeException(nameof(totalLength), "handshake length must be between 128 and 65535");
        if (totalLength - headerSize - ProtocolConstants.TagSize < minPlaintext)
            throw new ArgumentOutOfRangeException(nameof(totalLength), "handshake length is too short for its minimum plaintext");
    }

    private static void ValidateFixed(ReadOnlySpan<byte> bytes, int expected, string paramName)
    {
        if (bytes.Length != expected) throw new ArgumentException($"expected {expected} bytes, got {bytes.Length}", paramName);
    }

    public static HandshakeError TryParseInit(ReadOnlySpan<byte> datagram, ReadOnlySpan<byte> psk, out HandshakeInitMessage? message)
    {
        ValidatePsk(psk);
        message = null;
        if (datagram.Length < ProtocolConstants.HandshakeMinSize) return HandshakeError.TooShort;
        if (BinaryPrimitives.ReadUInt32BigEndian(datagram) != 0) return HandshakeError.NotHandshakeInit;

        byte[] ephC = datagram.Slice(4, 32).ToArray();
        ReadOnlySpan<byte> nonce = datagram.Slice(36, ProtocolConstants.NonceSize);
        ReadOnlySpan<byte> ciphertext = datagram[48..^ProtocolConstants.TagSize];
        ReadOnlySpan<byte> tag = datagram[^ProtocolConstants.TagSize..];
        byte[] plaintext;
        try
        {
            plaintext = new byte[ciphertext.Length];
            using var aes = new Aes256GcmKey(DeriveHandshakeKey(psk, ephC));
            aes.Open(nonce, ciphertext, tag, plaintext, ephC);
        }
        catch (CryptographicException)
        {
            return HandshakeError.AuthFailed;
        }

        ulong rawTimestamp = BinaryPrimitives.ReadUInt64BigEndian(plaintext);
        if (rawTimestamp > long.MaxValue) return HandshakeError.StaleTimestamp;
        if (!TryParseHandshakeFields(plaintext.AsSpan(8), out byte[] versions, out ulong caps)) return HandshakeError.Malformed;
        if (versions.Length != 2 || versions[0] > versions[1]) return HandshakeError.Malformed;
        message = new HandshakeInitMessage(ephC, (long)rawTimestamp, versions[0], versions[1], caps);
        return HandshakeError.None;
    }

    public static HandshakeError TryParseResponse(
        ReadOnlySpan<byte> datagram,
        ReadOnlySpan<byte> psk,
        ReadOnlySpan<byte> ephCPublic,
        out HandshakeResponseMessage? message)
    {
        ValidatePsk(psk);
        ValidateFixed(ephCPublic, 32, nameof(ephCPublic));
        message = null;
        if (datagram.Length < ProtocolConstants.HandshakeMinSize) return HandshakeError.TooShort;
        byte[] ephS = datagram[..32].ToArray();
        ReadOnlySpan<byte> nonce = datagram.Slice(32, ProtocolConstants.NonceSize);
        ReadOnlySpan<byte> ciphertext = datagram[44..^ProtocolConstants.TagSize];
        ReadOnlySpan<byte> tag = datagram[^ProtocolConstants.TagSize..];
        var bind = new byte[64];
        ephCPublic.CopyTo(bind);
        ephS.CopyTo(bind.AsSpan(32));
        byte[] plaintext;
        try
        {
            plaintext = new byte[ciphertext.Length];
            using var aes = new Aes256GcmKey(DeriveHandshakeKey(psk, bind));
            aes.Open(nonce, ciphertext, tag, plaintext, ephS);
        }
        catch (CryptographicException)
        {
            return HandshakeError.AuthFailed;
        }

        ulong rawTimestamp = BinaryPrimitives.ReadUInt64BigEndian(plaintext);
        if (rawTimestamp > long.MaxValue) return HandshakeError.StaleTimestamp;
        if (!TryParseHandshakeFields(plaintext.AsSpan(12), out byte[] versions, out ulong caps)) return HandshakeError.Malformed;
        uint sessionId = BinaryPrimitives.ReadUInt32BigEndian(plaintext.AsSpan(8));
        message = new HandshakeResponseMessage(ephS, (long)rawTimestamp, sessionId, versions, caps);
        return HandshakeError.None;
    }

    internal static bool TryParseHandshakeFields(ReadOnlySpan<byte> fields, out byte[] versions, out ulong capabilities)
    {
        versions = Array.Empty<byte>();
        capabilities = 0;
        Span<byte> capBytes = stackalloc byte[8];
        while (fields.Length >= 2 && fields[0] != 0)
        {
            byte type = fields[0];
            int length = fields[1];
            if (2 + length > fields.Length) return false;
            ReadOnlySpan<byte> value = fields.Slice(2, length);
            switch (type)
            {
                case 1:
                    versions = value.ToArray();
                    break;
                case 2:
                    capBytes.Clear();
                    value[..Math.Min(8, value.Length)].CopyTo(capBytes);
                    capabilities = BinaryPrimitives.ReadUInt64LittleEndian(capBytes);
                    break;
            }
            fields = fields[(2 + length)..];
        }
        return true;
    }
}
