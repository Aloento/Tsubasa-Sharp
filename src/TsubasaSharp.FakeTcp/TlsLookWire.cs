using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace TsubasaSharp.FakeTcp;

internal sealed class TlsLookExtension
{
    public TlsLookExtension(ushort type, byte[] data) { Type = type; Data = data; }
    public ushort Type { get; }
    public byte[] Data { get; }
}

internal sealed class TlsLookClientHello
{
    public ushort LegacyVersion { get; init; }
    public byte[] Random { get; init; } = [];
    public byte[] SessionId { get; init; } = [];
    public List<ushort> CipherSuites { get; } = [];
    public List<TlsLookExtension> Extensions { get; } = [];
}

internal sealed class TlsLookServerHello
{
    public byte[] Random { get; init; } = [];
    public byte[] SessionId { get; init; } = [];
    public ushort Suite { get; init; }
    public List<TlsLookExtension> Extensions { get; } = [];
}

internal ref struct TlsLookReader
{
    private ReadOnlySpan<byte> _remaining;
    public bool Bad;

    public TlsLookReader(ReadOnlySpan<byte> bytes) { _remaining = bytes; }
    public readonly int Remaining => _remaining.Length;

    public ReadOnlySpan<byte> Take(int count)
    {
        if (Bad || count < 0 || count > _remaining.Length)
        {
            Bad = true;
            return default;
        }
        ReadOnlySpan<byte> value = _remaining[..count];
        _remaining = _remaining[count..];
        return value;
    }

    public readonly byte PeekByte() => _remaining.Length > 0 ? _remaining[0] : (byte)0;
    public byte U8() { ReadOnlySpan<byte> v = Take(1); return v.IsEmpty ? (byte)0 : v[0]; }
    public ushort U16() { ReadOnlySpan<byte> v = Take(2); return v.Length == 2 ? BinaryPrimitives.ReadUInt16BigEndian(v) : (ushort)0; }
    public uint U24()
    {
        ReadOnlySpan<byte> v = Take(3);
        return v.Length == 3 ? (uint)((v[0] << 16) | (v[1] << 8) | v[2]) : 0;
    }
    public ReadOnlySpan<byte> Vec8() => Take(U8());
    public ReadOnlySpan<byte> Vec16() => Take(U16());
}

internal sealed class TlsLookWriter
{
    private readonly List<byte> _bytes = new();
    public int Length => _bytes.Count;
    public void U8(byte value) => _bytes.Add(value);
    public void U16(ushort value) { _bytes.Add((byte)(value >> 8)); _bytes.Add((byte)value); }
    public void U24(uint value) { _bytes.Add((byte)(value >> 16)); _bytes.Add((byte)(value >> 8)); _bytes.Add((byte)value); }
    public void U32(uint value) { _bytes.Add((byte)(value >> 24)); _bytes.Add((byte)(value >> 16)); _bytes.Add((byte)(value >> 8)); _bytes.Add((byte)value); }
    public void Bytes(ReadOnlySpan<byte> data) { foreach (byte value in data) _bytes.Add(value); }
    public void Vec8(ReadOnlySpan<byte> data) { if (data.Length > byte.MaxValue) throw new ArgumentOutOfRangeException(nameof(data)); U8((byte)data.Length); Bytes(data); }
    public void Vec16(ReadOnlySpan<byte> data) { if (data.Length > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(data)); U16((ushort)data.Length); Bytes(data); }
    public void U32LengthBytes(ReadOnlySpan<byte> data) { U32((uint)data.Length); U16((ushort)data.Length); Bytes(data); }
    public byte[] ToArray() => _bytes.ToArray();
}

internal static class TlsLookWire
{
    public const byte ContentTypeChangeCipherSpec = 20;
    public const byte ContentTypeHandshake = 22;
    public const byte ContentTypeApplicationData = 23;
    public const int RecordHeaderLength = 5;
    public const int SegmentLength = 1400;
    public const int RecordMaxCipher = (1 << 14) + 256;
    public const int NonceLength = 12;
    public const int TagLength = 16;
    public const int HybridKemKeySize = 1184;
    public const int HybridKemCipherSize = 1088;
    public const int HybridClientShareLength = HybridKemKeySize + 32;
    public const int HybridServerShareLength = HybridKemCipherSize + 32;
    public const int HybridInitMin = 40;
    public const int HybridReplyMin = 44;
    public const int ReplyMin = NonceLength + HybridReplyMin;
    public const ushort GroupX25519 = 0x001d;
    public const ushort GroupX25519MlKem768 = 0x11ec;
    public const ushort Tls13 = 0x0304;
    public const ushort SuiteAes128GcmSha256 = 0x1301;
    public const ushort SuiteAes256GcmSha384 = 0x1302;
    public const ushort SuiteChaCha20Poly1305Sha256 = 0x1303;
    public const ushort ExtensionServerName = 0;
    public const ushort ExtensionSupportedGroups = 10;
    public const ushort ExtensionSignatureAlgorithms = 13;
    public const ushort ExtensionAlpn = 16;
    public const ushort ExtensionPreSharedKey = 41;
    public const ushort ExtensionSupportedVersions = 43;
    public const ushort ExtensionPskKeyExchangeModes = 45;
    public const ushort ExtensionKeyShare = 51;
    public const ushort ExtensionEncryptedClientHello = 0xfe0d;
    public const int TlsFlightMin = 2400;
    public const int TlsFlightMax = 4400;
    public const int TlsAgainMin = 72;
    public const int TlsAgainMax = 96;

    private static readonly byte[] HelloRetryRequestRandom =
    [
        0xcf, 0x21, 0xad, 0x74, 0xe5, 0x9a, 0x61, 0x11, 0xbe, 0x1d, 0x8c, 0x02, 0x1e, 0x65, 0xb8, 0x91,
        0xc2, 0xa2, 0x11, 0x16, 0x7a, 0xbb, 0x8c, 0x5e, 0x07, 0x9e, 0x09, 0xe2, 0xc8, 0xa8, 0x33, 0x9c,
    ];

    public static bool IsTls13Suite(ushort suite) =>
        suite is SuiteAes128GcmSha256 or SuiteAes256GcmSha384 or SuiteChaCha20Poly1305Sha256;

    public static int FinishedLength(ushort suite) => suite == SuiteAes256GcmSha384 ? 69 : 53;

    public static byte[] Expand(ReadOnlySpan<byte> prk, ReadOnlySpan<byte> info, int length) =>
        HKDF.Expand(HashAlgorithmName.SHA256, prk.ToArray(), length, info.ToArray());

    public static byte[] HandshakeKey(ReadOnlySpan<byte> psk, ReadOnlySpan<byte> label, ReadOnlySpan<byte> transcript)
    {
        byte[] info = new byte[label.Length + transcript.Length];
        label.CopyTo(info);
        transcript.CopyTo(info.AsSpan(label.Length));
        return Expand(psk, info, 32);
    }

    public static byte[] Concat(params byte[][] parts)
    {
        int length = 0;
        foreach (byte[] part in parts) length += part.Length;
        byte[] result = new byte[length];
        int offset = 0;
        foreach (byte[] part in parts) { part.CopyTo(result, offset); offset += part.Length; }
        return result;
    }

    public static byte[] BuildRecord(byte type, ushort version, ReadOnlySpan<byte> body)
    {
        if (body.Length > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(body));
        byte[] record = new byte[RecordHeaderLength + body.Length];
        record[0] = type;
        BinaryPrimitives.WriteUInt16BigEndian(record.AsSpan(1), version);
        BinaryPrimitives.WriteUInt16BigEndian(record.AsSpan(3), (ushort)body.Length);
        body.CopyTo(record.AsSpan(RecordHeaderLength));
        return record;
    }

    public static bool TryCutRecord(ReadOnlySpan<byte> bytes, out byte type, out ReadOnlySpan<byte> body, out ReadOnlySpan<byte> rest)
    {
        type = 0; body = default; rest = default;
        if (bytes.Length < RecordHeaderLength || bytes[1] != 3) return false;
        int length = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(3, 2));
        if (length == 0 || RecordHeaderLength + length > bytes.Length) return false;
        type = bytes[0];
        body = bytes.Slice(RecordHeaderLength, length);
        rest = bytes[(RecordHeaderLength + length)..];
        return true;
    }

    public static byte[] BuildHandshakeMessage(byte handshakeType, ReadOnlySpan<byte> body)
    {
        if (body.Length > 0xffffff) throw new ArgumentOutOfRangeException(nameof(body));
        byte[] message = new byte[4 + body.Length];
        message[0] = handshakeType;
        message[1] = (byte)(body.Length >> 16);
        message[2] = (byte)(body.Length >> 8);
        message[3] = (byte)body.Length;
        body.CopyTo(message.AsSpan(4));
        return message;
    }

    public static bool TryParseClientHello(ReadOnlySpan<byte> message, out TlsLookClientHello? hello)
    {
        hello = null;
        if (message.Length < 4 || message[0] != 1) return false;
        int length = (message[1] << 16) | (message[2] << 8) | message[3];
        if (4 + length != message.Length) return false;
        TlsLookReader reader = new(message[4..]);
        TlsLookClientHello parsed = new() { LegacyVersion = reader.U16() };
        parsed = new TlsLookClientHello
        {
            LegacyVersion = parsed.LegacyVersion,
            Random = reader.Take(32).ToArray(),
            SessionId = reader.Vec8().ToArray(),
        };
        ReadOnlySpan<byte> suites = reader.Vec16();
        if (reader.Bad || suites.Length % 2 != 0) return false;
        for (int i = 0; i < suites.Length; i += 2)
            parsed.CipherSuites.Add(BinaryPrimitives.ReadUInt16BigEndian(suites.Slice(i, 2)));
        reader.Vec8();
        ReadOnlySpan<byte> extensions = reader.Vec16();
        if (reader.Bad || reader.Remaining != 0) return false;
        TlsLookReader extReader = new(extensions);
        while (extReader.Remaining > 0)
        {
            ushort type = extReader.U16();
            byte[] data = extReader.Vec16().ToArray();
            if (extReader.Bad) return false;
            parsed.Extensions.Add(new TlsLookExtension(type, data));
        }
        if (extReader.Bad) return false;
        hello = parsed;
        return true;
    }

    public static bool TryParseServerHello(ReadOnlySpan<byte> message, out TlsLookServerHello? hello)
    {
        hello = null;
        if (message.Length < 4 || message[0] != 2) return false;
        int length = (message[1] << 16) | (message[2] << 8) | message[3];
        if (4 + length != message.Length) return false;
        TlsLookReader reader = new(message[4..]);
        ushort legacyVersion = reader.U16();
        byte[] random = reader.Take(32).ToArray();
        byte[] sessionId = reader.Vec8().ToArray();
        ushort suite = reader.U16();
        byte compression = reader.U8();
        ReadOnlySpan<byte> extensions = reader.Vec16();
        if (reader.Bad || reader.Remaining != 0 || legacyVersion != 0x0303 || compression != 0) return false;
        if (random.AsSpan().SequenceEqual(HelloRetryRequestRandom)) return false;
        TlsLookServerHello parsed = new() { Random = random, SessionId = sessionId, Suite = suite };
        TlsLookReader extReader = new(extensions);
        while (extReader.Remaining > 0)
        {
            ushort type = extReader.U16();
            byte[] data = extReader.Vec16().ToArray();
            if (extReader.Bad) return false;
            parsed.Extensions.Add(new TlsLookExtension(type, data));
        }
        if (extReader.Bad) return false;
        hello = parsed;
        return true;
    }

    public static byte[]? ExtensionData(TlsLookClientHello hello, ushort type)
    {
        foreach (TlsLookExtension extension in hello.Extensions)
            if (extension.Type == type) return extension.Data;
        return null;
    }

    public static byte[]? ExtensionData(TlsLookServerHello hello, ushort type)
    {
        foreach (TlsLookExtension extension in hello.Extensions)
            if (extension.Type == type) return extension.Data;
        return null;
    }

    public static List<ushort> SupportedVersions(TlsLookClientHello hello)
    {
        List<ushort> versions = new();
        byte[]? data = ExtensionData(hello, ExtensionSupportedVersions);
        if (data is null || data.Length == 0 || data[0] != data.Length - 1 || (data.Length - 1) % 2 != 0) return versions;
        for (int i = 1; i < data.Length; i += 2)
            versions.Add(BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(i, 2)));
        return versions;
    }

    public static string ServerName(TlsLookClientHello hello)
    {
        byte[]? data = ExtensionData(hello, ExtensionServerName);
        if (data is null) return "";
        TlsLookReader r = new(data);
        ReadOnlySpan<byte> listBytes = r.Vec16();
        if (r.Bad) return "";
        TlsLookReader list = new(listBytes);
        while (list.Remaining > 0 && !list.Bad)
        {
            byte kind = list.U8();
            ReadOnlySpan<byte> name = list.Vec16();
            if (kind == 0 && !list.Bad) return Encoding.UTF8.GetString(name);
        }
        return "";
    }

    public static List<(ushort Group, byte[] Key)> KeyShares(TlsLookClientHello hello)
    {
        List<(ushort, byte[])> result = new();
        byte[]? data = ExtensionData(hello, ExtensionKeyShare);
        if (data is null) return result;
        TlsLookReader r = new(data);
        ReadOnlySpan<byte> listBytes = r.Vec16();
        if (r.Bad) return result;
        TlsLookReader list = new(listBytes);
        while (list.Remaining > 0)
        {
            ushort group = list.U16();
            byte[] key = list.Vec16().ToArray();
            if (list.Bad) return new();
            result.Add((group, key));
        }
        return result;
    }

    public static bool TryParseEchPayload(byte[] data, out byte[]? payload)
    {
        payload = null;
        TlsLookReader r = new(data);
        if (r.U8() != 0) return false;
        r.U16(); // ECH version
        r.U16(); // ECH TLS extension marker; no public name bytes follow it
        r.U8(); // config id
        r.Vec16(); // encapsulated key
        ReadOnlySpan<byte> value = r.Vec16();
        if (r.Bad || r.Remaining != 0) return false;
        if (value.Length is not (144 or 176 or 208 or 240)) return false;
        payload = value.ToArray();
        return true;
    }

    public static bool TryExtractHybridInit(TlsLookClientHello hello, out byte[] x25519, out byte[] kemKey, out byte[] nonce, out byte[] sealedBytes)
    {
        x25519 = []; kemKey = []; nonce = []; sealedBytes = [];
        List<(ushort Group, byte[] Key)> shares = KeyShares(hello);
        byte[]? hybrid = null;
        byte[]? x = null;
        foreach ((ushort group, byte[] key) in shares)
        {
            if (group == GroupX25519MlKem768 && key.Length == HybridClientShareLength && hybrid is null) hybrid = key;
            if (group == GroupX25519 && key.Length == 32 && x is null) x = key;
        }
        if (hybrid is null || x is null || !hybrid.AsSpan(HybridKemKeySize).SequenceEqual(x)) return false;
        byte[]? ech = ExtensionData(hello, ExtensionEncryptedClientHello);
        if (ech is null || !TryParseEchPayload(ech, out byte[]? payload) || payload is null || payload.Length < NonceLength + HybridInitMin) return false;
        x25519 = x;
        kemKey = hybrid[..HybridKemKeySize];
        nonce = payload[..NonceLength];
        sealedBytes = payload[NonceLength..];
        return true;
    }

    public static bool TryParseFields(ReadOnlySpan<byte> bytes, out byte[]? versions, out ulong capabilities)
    {
        versions = null;
        capabilities = 0;
        int offset = 0;
        while (bytes.Length - offset >= 2 && bytes[offset] != 0)
        {
            byte type = bytes[offset];
            int length = bytes[offset + 1];
            if (offset + 2 + length > bytes.Length) return false;
            ReadOnlySpan<byte> value = bytes.Slice(offset + 2, length);
            if (type == 1) versions = value.ToArray();
            else if (type == 2)
            {
                ulong parsed = 0;
                for (int i = 0; i < Math.Min(8, value.Length); i++) parsed |= (ulong)value[i] << (8 * i);
                capabilities = parsed;
            }
            offset += 2 + length;
        }
        return true;
    }

    public static byte[]? FindField(ReadOnlySpan<byte> bytes, byte wanted)
    {
        int offset = 0;
        while (bytes.Length - offset >= 2 && bytes[offset] != 0)
        {
            byte type = bytes[offset];
            int length = bytes[offset + 1];
            if (offset + 2 + length > bytes.Length) return null;
            ReadOnlySpan<byte> value = bytes.Slice(offset + 2, length);
            if (type == wanted) return value.ToArray();
            offset += 2 + length;
        }
        return null;
    }

    public static void WriteFields(Span<byte> destination, ReadOnlySpan<byte> versions, ulong capabilities)
    {
        if (versions.Length > byte.MaxValue) throw new ArgumentOutOfRangeException(nameof(versions));
        int required = 4 + versions.Length + 8;
        if (destination.Length < required) throw new ArgumentException("fields do not fit", nameof(destination));
        destination[0] = 1;
        destination[1] = (byte)versions.Length;
        versions.CopyTo(destination[2..]);
        int at = 2 + versions.Length;
        destination[at] = 2;
        destination[at + 1] = 8;
        BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(at + 2, 8), capabilities);
    }

    public static void WritePathField(Span<byte> destination, TlsLookPathJoin path)
    {
        int required = path.Back ? 8 : 7;
        if (destination.Length < required) throw new ArgumentException("path field does not fit", nameof(destination));
        destination[0] = 3;
        destination[1] = (byte)(path.Back ? 6 : 5);
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(2, 4), path.SessionId);
        destination[6] = path.Path;
        if (path.Back) destination[7] = 1;
    }

    public static TlsLookPathJoin? ReadPathField(ReadOnlySpan<byte> fields)
    {
        byte[]? value = FindField(fields, 3);
        if (value is null) return null;
        bool back = value.Length == 6 && value[5] == 1;
        if (value.Length != 5 && !back) return null;
        return new TlsLookPathJoin(BinaryPrimitives.ReadUInt32BigEndian(value), value[4], back);
    }

    public static byte[] BuildServerHelloMessage(byte[] random, byte[] sessionId, ushort suite, byte[] keyExchange, bool ticket)
    {
        if (!IsTls13Suite(suite) || keyExchange.Length != HybridServerShareLength) throw new ArgumentException("invalid server hello fields");
        TlsLookWriter body = new();
        body.U16(0x0303);
        body.Bytes(random);
        body.Vec8(sessionId);
        body.U16(suite);
        body.U8(0);
        TlsLookWriter exts = new();
        exts.U16(ExtensionSupportedVersions);
        exts.U16(2);
        exts.U16(Tls13);
        exts.U16(ExtensionKeyShare);
        exts.U16((ushort)(4 + keyExchange.Length));
        exts.U16(GroupX25519MlKem768);
        exts.U16((ushort)keyExchange.Length);
        exts.Bytes(keyExchange);
        if (ticket)
        {
            exts.U16(ExtensionPreSharedKey);
            exts.U16(2);
            exts.U16(0); // selected identity 0
        }
        body.Vec16(exts.ToArray());
        return BuildHandshakeMessage(2, body.ToArray());
    }

    public static byte[] BuildServerHelloRecord(byte[] message) => BuildRecord(ContentTypeHandshake, 0x0303, message);

    public static List<byte[]> CutSegments(byte[] stream)
    {
        List<byte[]> segments = new();
        for (int offset = 0; offset < stream.Length; offset += SegmentLength)
        {
            int length = Math.Min(SegmentLength, stream.Length - offset);
            segments.Add(stream.AsSpan(offset, length).ToArray());
        }
        return segments;
    }
}
