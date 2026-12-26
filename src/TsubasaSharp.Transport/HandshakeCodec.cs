using System.Buffers.Binary;
using System.Security.Cryptography;
using TsubasaSharp.Crypto;

namespace TsubasaSharp.Transport;

internal enum HandshakeError
{
    None,
    TooShort,
    NotHandshakeInit,
    AuthFailed,
    Malformed,
}

internal sealed record HandshakeInitMessage(byte[] Ephemeral, long TimestampSeconds, byte MinVersion, byte MaxVersion, ulong Capabilities);
internal sealed record HandshakeResponseMessage(byte[] Ephemeral, long TimestampSeconds, uint SessionId, byte[] Versions, ulong Capabilities);

/// <summary>
/// Latest v2 plain-UDP handshake (PROTOCOL.md section 3). Sender datagrams are 128..280 bytes;
/// a receiver accepts any authenticated datagram of at least 72 bytes (upstream hsInitMin/hsRespMin). Capability bytes are
/// little-endian u64. No legacy handshake or field is understood by this codec.
/// </summary>
internal static class HandshakeCodec
{
    public const int NonceSize = 12;
    public const int TagSize = 16;
    public const int MinDatagram = 72;
    public const int PreferredMinDatagram = 128;
    public const int MaxDatagram = 280;
    public const int InitHeaderSize = 4 + 32 + 12;
    public const int ResponseHeaderSize = 32 + 12;
    public const int MinInitPlaintext = 8;
    public const int MinResponsePlaintext = 12;
    private static ReadOnlySpan<byte> Label => "tsubasa-handshake-v1|"u8;

    private static byte[] ExpandKey(ReadOnlySpan<byte> psk, ReadOnlySpan<byte> bind)
    {
        if (psk.Length != 32) throw new ArgumentException("PSK must be 32 bytes", nameof(psk));
        var info = new byte[Label.Length + bind.Length];
        Label.CopyTo(info);
        bind.CopyTo(info.AsSpan(Label.Length));
        return HKDF.Expand(HashAlgorithmName.SHA256, psk.ToArray(), 32, info);
    }

    public static byte[] BuildInit(ReadOnlySpan<byte> psk, ReadOnlySpan<byte> ephC, long timestampSeconds, byte minVersion, byte maxVersion, ulong capabilities, ReadOnlySpan<byte> extraFields = default, int totalLength = 0)
    {
        if (minVersion > maxVersion) throw new ArgumentException("minimum version exceeds maximum version");
        if (timestampSeconds < 0) throw new ArgumentOutOfRangeException(nameof(timestampSeconds));
        var fields = BuildFields(new byte[] { minVersion, maxVersion }, capabilities, extraFields);
        if (totalLength == 0) totalLength = PickLength(InitHeaderSize + TagSize + 8 + fields.Length);
        if (totalLength < MinDatagram || totalLength > 65535) throw new ArgumentOutOfRangeException(nameof(totalLength));
        int plaintextLength = totalLength - InitHeaderSize - TagSize;
        if (plaintextLength < MinInitPlaintext || fields.Length > plaintextLength - 8) throw new ArgumentException("handshake fields do not fit in the datagram length");
        var plaintext = new byte[plaintextLength];
        BinaryPrimitives.WriteUInt64BigEndian(plaintext, (ulong)timestampSeconds);
        fields.CopyTo(plaintext.AsSpan(8));
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var wire = new byte[totalLength];
        ephC.CopyTo(wire.AsSpan(4));
        nonce.CopyTo(wire.AsSpan(36));
        byte[] key = ExpandKey(psk, ephC);
        using var aes = new Aes256GcmKey(key);
        aes.Seal(nonce, plaintext, wire.AsSpan(48, plaintextLength), wire.AsSpan(48 + plaintextLength, TagSize), ephC);
        return wire;
    }

    public static byte[] BuildResponse(ReadOnlySpan<byte> psk, ReadOnlySpan<byte> ephC, ReadOnlySpan<byte> ephS, long timestampSeconds, uint sessionId, byte chosenVersion, ulong capabilities, ReadOnlySpan<byte> extraFields = default, int totalLength = 0)
    {
        if (sessionId == 0) throw new ArgumentOutOfRangeException(nameof(sessionId), "a normal response carries a non-zero session id");
        if (timestampSeconds < 0) throw new ArgumentOutOfRangeException(nameof(timestampSeconds));
        var fields = BuildFields(new byte[] { chosenVersion }, capabilities, extraFields);
        if (totalLength == 0) totalLength = PickLength(ResponseHeaderSize + TagSize + 12 + fields.Length);
        if (totalLength < MinDatagram || totalLength > 65535) throw new ArgumentOutOfRangeException(nameof(totalLength));
        int plaintextLength = totalLength - ResponseHeaderSize - TagSize;
        if (plaintextLength < MinResponsePlaintext || fields.Length > plaintextLength - 12) throw new ArgumentException("handshake fields do not fit in the datagram length");
        var plaintext = new byte[plaintextLength];
        BinaryPrimitives.WriteUInt64BigEndian(plaintext, (ulong)timestampSeconds);
        BinaryPrimitives.WriteUInt32BigEndian(plaintext.AsSpan(8), sessionId);
        fields.CopyTo(plaintext.AsSpan(12));
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var bind = new byte[64];
        ephC.CopyTo(bind);
        ephS.CopyTo(bind.AsSpan(32));
        var wire = new byte[totalLength];
        ephS.CopyTo(wire);
        nonce.CopyTo(wire.AsSpan(32));
        byte[] key = ExpandKey(psk, bind);
        using var aes = new Aes256GcmKey(key);
        aes.Seal(nonce, plaintext, wire.AsSpan(44, plaintextLength), wire.AsSpan(44 + plaintextLength, TagSize), ephS);
        return wire;
    }

    public static byte[] BuildRefusal(ReadOnlySpan<byte> psk, ReadOnlySpan<byte> ephC, long timestampSeconds, byte minVersion, byte maxVersion, ulong capabilities, ReadOnlySpan<byte> extraFields = default, int totalLength = 0)
    {
        var ephS = RandomNumberGenerator.GetBytes(32);
        var fields = BuildFields(new byte[] { minVersion, maxVersion }, capabilities, extraFields);
        if (totalLength == 0) totalLength = PickLength(ResponseHeaderSize + TagSize + 12 + fields.Length);
        if (totalLength < MinDatagram || totalLength > 65535) throw new ArgumentOutOfRangeException(nameof(totalLength));
        int plaintextLength = totalLength - ResponseHeaderSize - TagSize;
        if (plaintextLength < MinResponsePlaintext || fields.Length > plaintextLength - 12) throw new ArgumentException("handshake fields do not fit in the datagram length");
        var plaintext = new byte[plaintextLength];
        BinaryPrimitives.WriteUInt64BigEndian(plaintext, (ulong)timestampSeconds);
        fields.CopyTo(plaintext.AsSpan(12));
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var bind = new byte[64];
        ephC.CopyTo(bind);
        ephS.CopyTo(bind.AsSpan(32));
        var wire = new byte[totalLength];
        ephS.CopyTo(wire);
        nonce.CopyTo(wire.AsSpan(32));
        byte[] key = ExpandKey(psk, bind);
        using var aes = new Aes256GcmKey(key);
        aes.Seal(nonce, plaintext, wire.AsSpan(44, plaintextLength), wire.AsSpan(44 + plaintextLength, TagSize), ephS);
        return wire;
    }

    private static int PickLength(int required)
    {
        int minimum = Math.Max(PreferredMinDatagram, required);
        if (minimum > MaxDatagram) throw new ArgumentException("handshake fields do not fit in a standard 128..280 byte datagram; pass an explicit totalLength");
        return RandomNumberGenerator.GetInt32(minimum, MaxDatagram + 1);
    }

    private static byte[] BuildFields(ReadOnlySpan<byte> versions, ulong capabilities, ReadOnlySpan<byte> extraFields)
    {
        if (versions.Length > 255) throw new ArgumentException("versions field too long");
        var fields = new byte[2 + versions.Length + 2 + 8 + extraFields.Length];
        fields[0] = 1;
        fields[1] = (byte)versions.Length;
        versions.CopyTo(fields.AsSpan(2));
        int p = 2 + versions.Length;
        fields[p++] = 2;
        fields[p++] = 8;
        BinaryPrimitives.WriteUInt64LittleEndian(fields.AsSpan(p), capabilities);
        p += 8;
        extraFields.CopyTo(fields.AsSpan(p));
        return fields;
    }

    private static bool TryParseFields(ReadOnlySpan<byte> fields, out byte[] versions, out ulong capabilities)
    {
        versions = Array.Empty<byte>();
        capabilities = 0;
        Span<byte> cap = stackalloc byte[8];
        while (fields.Length >= 2 && fields[0] != 0)
        {
            byte type = fields[0];
            int length = fields[1];
            if (2 + length > fields.Length) return false;
            ReadOnlySpan<byte> value = fields.Slice(2, length);
            if (type == 1) versions = value.ToArray();
            else if (type == 2)
            {
                cap.Clear();
                value[..Math.Min(8, value.Length)].CopyTo(cap);
                capabilities = BinaryPrimitives.ReadUInt64LittleEndian(cap);
            }
            fields = fields[(2 + length)..];
        }
        return true;
    }

    public static HandshakeError TryParseInit(ReadOnlySpan<byte> datagram, ReadOnlySpan<byte> psk, out HandshakeInitMessage? message)
    {
        message = null;
        if (datagram.Length < MinDatagram) return HandshakeError.TooShort;
        if (BinaryPrimitives.ReadUInt32BigEndian(datagram) != 0) return HandshakeError.NotHandshakeInit;
        byte[] ephC = datagram.Slice(4, 32).ToArray();
        var nonce = datagram.Slice(36, NonceSize);
        var ciphertext = datagram.Slice(48, datagram.Length - 48 - TagSize);
        var tag = datagram[^TagSize..];
        var plaintext = new byte[ciphertext.Length];
        byte[] key = ExpandKey(psk, ephC);
        try
        {
            using var aes = new Aes256GcmKey(key);
            aes.Open(nonce, ciphertext, tag, plaintext, ephC);
        }
        catch (CryptographicException)
        {
            return HandshakeError.AuthFailed;
        }
        if (plaintext.Length < MinInitPlaintext) return HandshakeError.Malformed;
        ulong timestamp = BinaryPrimitives.ReadUInt64BigEndian(plaintext);
        if (!TryParseFields(plaintext.AsSpan(8), out byte[] versions, out ulong caps)) return HandshakeError.Malformed;
        if (versions.Length != 2 || versions[0] > versions[1]) return HandshakeError.Malformed;
        message = new HandshakeInitMessage(ephC, unchecked((long)timestamp), versions[0], versions[1], caps);
        return HandshakeError.None;
    }

    public static HandshakeError TryParseResponse(ReadOnlySpan<byte> datagram, ReadOnlySpan<byte> psk, ReadOnlySpan<byte> ephC, out HandshakeResponseMessage? message)
    {
        message = null;
        if (datagram.Length < MinDatagram) return HandshakeError.TooShort;
        byte[] ephS = datagram[..32].ToArray();
        var nonce = datagram.Slice(32, NonceSize);
        var ciphertext = datagram.Slice(44, datagram.Length - 44 - TagSize);
        var tag = datagram[^TagSize..];
        var bind = new byte[64];
        ephC.CopyTo(bind);
        ephS.CopyTo(bind.AsSpan(32));
        var plaintext = new byte[ciphertext.Length];
        byte[] key = ExpandKey(psk, bind);
        try
        {
            using var aes = new Aes256GcmKey(key);
            aes.Open(nonce, ciphertext, tag, plaintext, ephS);
        }
        catch (CryptographicException)
        {
            return HandshakeError.AuthFailed;
        }
        if (plaintext.Length < MinResponsePlaintext) return HandshakeError.Malformed;
        ulong timestamp = BinaryPrimitives.ReadUInt64BigEndian(plaintext);
        uint sessionId = BinaryPrimitives.ReadUInt32BigEndian(plaintext.AsSpan(8));
        if (!TryParseFields(plaintext.AsSpan(12), out byte[] versions, out ulong caps)) return HandshakeError.Malformed;
        message = new HandshakeResponseMessage(ephS, unchecked((long)timestamp), sessionId, versions, caps);
        return HandshakeError.None;
    }
}
