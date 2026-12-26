using System.Buffers.Binary;
using System.Text;

namespace TsubasaSharp.Look;

/// <summary>Decoded fields of one QUIC long-header packet inside a datagram.</summary>
internal sealed class QuicLongHeaderInfo
{
    public int Offset { get; init; }
    public int PacketLength { get; init; }
    /// <summary>Offset of the packet number field, relative to the packet start (and to <see cref="Offset"/>).</summary>
    public int PacketNumberOffset { get; init; }
    public byte FirstByte { get; init; }
    public uint Version { get; init; }
    public byte[] DestinationConnectionId { get; init; } = [];
    public byte[] SourceConnectionId { get; init; } = [];
    public int LengthFieldValue { get; init; }
    public int Type => (FirstByte >> 4) & 0x03;
    public bool IsInitial => Type == 0;
    public bool IsHandshake => Type == 2;
}

internal static class QuicLookWire
{
    /// <summary>
    /// Parses one QUIC v1 long-header packet at <paramref name="offset"/> and bounds it by
    /// its Length field, so coalesced datagrams can be walked packet by packet.
    /// </summary>
    public static bool TryParseLongHeader(ReadOnlySpan<byte> datagram, int offset, out QuicLongHeaderInfo? header)
    {
        header = null;
        if (offset < 0 || offset >= datagram.Length) return false;
        ReadOnlySpan<byte> d = datagram[offset..];
        if (d.Length < 7 || (d[0] & 0x80) == 0) return false;
        byte first = d[0];
        uint version = BinaryPrimitives.ReadUInt32BigEndian(d.Slice(1, 4));
        if (version == 0) return false;
        int type = (first >> 4) & 0x03;
        if (type == 3) return false; // Retry has no Length field.
        int p = 5;
        int dcidLength = d[p++];
        if (dcidLength > 20 || p + dcidLength + 1 > d.Length) return false;
        byte[] dcid = d.Slice(p, dcidLength).ToArray();
        p += dcidLength;
        int scidLength = d[p++];
        if (scidLength > 20 || p + scidLength > d.Length) return false;
        byte[] scid = d.Slice(p, scidLength).ToArray();
        p += scidLength;
        if (type == 0)
        {
            if (!QuicVarInt.TryRead(d[p..], out ulong tokenLength, out int tokenBytes)) return false;
            p += tokenBytes;
            if (tokenLength > (ulong)(d.Length - p)) return false;
            p += (int)tokenLength;
        }
        if (!QuicVarInt.TryRead(d[p..], out ulong length, out int lengthBytes)) return false;
        p += lengthBytes;
        if (length < 4 || length > (ulong)(d.Length - p)) return false;
        header = new QuicLongHeaderInfo
        {
            Offset = offset,
            PacketLength = p + (int)length,
            PacketNumberOffset = p,
            FirstByte = first,
            Version = version,
            DestinationConnectionId = dcid,
            SourceConnectionId = scid,
            LengthFieldValue = (int)length,
        };
        return true;
    }

    public static byte[] HandshakeHeader(ReadOnlySpan<byte> helloOrHelloResponse)
    {
        int p = 0;
        while (p + 4 <= helloOrHelloResponse.Length)
        {
            int len = (helloOrHelloResponse[p + 1] << 16) | (helloOrHelloResponse[p + 2] << 8) | helloOrHelloResponse[p + 3];
            p += 4 + len;
        }
        return helloOrHelloResponse[..p].ToArray();
    }

    public static string ToHex(ReadOnlySpan<byte> bytes) => Convert.ToHexString(bytes);
}

/// <summary>Outer ECH envelope carried by the look ClientHello (outer type 0).</summary>
internal static class LookEch
{
    public const byte OuterType = 0;
    public const ushort KdfId = 0x0001;
    public const ushort AeadId = 0x0001;
    public const byte ConfigId = 1;
    public const int EncLength = 32;
    public const int HeaderLength = 42;
    public static readonly int[] PayloadLengths = [144, 176, 208, 240];

    public static bool IsValidPayloadLength(int length) => length is 144 or 176 or 208 or 240;

    /// <summary>Builds the outer body: type 0, HKDF 1, AEAD 1, config id 1, 32-byte enc, payload vector.</summary>
    public static byte[] BuildOuter(ReadOnlySpan<byte> payload, ILookRandom random)
    {
        ArgumentNullException.ThrowIfNull(random);
        if (!IsValidPayloadLength(payload.Length))
            throw new ArgumentException("ECH payload length must be one of 144, 176, 208, 240.", nameof(payload));
        var buffer = new ByteBuffer(HeaderLength + payload.Length);
        buffer.WriteByte(OuterType);
        buffer.WriteUInt16(KdfId);
        buffer.WriteUInt16(AeadId);
        buffer.WriteByte(ConfigId);
        buffer.WriteUInt16(EncLength);
        Span<byte> enc = stackalloc byte[EncLength];
        random.Fill(enc);
        buffer.WriteBytes(enc);
        buffer.WriteUInt16((ushort)payload.Length);
        buffer.WriteBytes(payload);
        return buffer.ToArray();
    }

    public static bool TryExtractPayload(ReadOnlySpan<byte> body, out byte[] payload)
    {
        payload = [];
        if (body.Length < HeaderLength) return false;
        if (body[0] != OuterType) return false;
        if (BinaryPrimitives.ReadUInt16BigEndian(body.Slice(1, 2)) != KdfId) return false;
        if (BinaryPrimitives.ReadUInt16BigEndian(body.Slice(3, 2)) != AeadId) return false;
        if (BinaryPrimitives.ReadUInt16BigEndian(body.Slice(6, 2)) != EncLength) return false;
        int payloadLength = BinaryPrimitives.ReadUInt16BigEndian(body.Slice(40, 2));
        if (!IsValidPayloadLength(payloadLength)) return false;
        if (HeaderLength + payloadLength != body.Length) return false;
        payload = body.Slice(HeaderLength, payloadLength).ToArray();
        return true;
    }
}

internal sealed class LookParsedClientHello
{
    public required byte[] Raw { get; init; }
    public required byte[] LegacySessionId { get; init; }
    public required ushort[] CipherSuites { get; init; }
    public required List<ushort> ExtensionTypes { get; init; }
    public required Dictionary<ushort, byte[]> Extensions { get; init; }
    public required List<ushort> SupportedGroups { get; init; }
    public required List<ushort> SupportedVersions { get; init; }
    public required List<(ushort Group, byte[] Key)> KeyShares { get; init; }
    public required byte[] EchPayload { get; init; }
    public required byte[] HybridShare { get; init; }
    public required byte[] X25519Share { get; init; }
    public byte[] EphemeralClientPublicKey => HybridShare[QuicHybridClientHello.MlKem768EncapsulationKeyLength..];
    public byte[] MlKemEncapsulationKey => HybridShare[..QuicHybridClientHello.MlKem768EncapsulationKeyLength];
    public ushort SelectedSuite
    {
        get
        {
            foreach (ushort suite in CipherSuites)
                if (suite is QuicHybridClientHello.SuiteAes128GcmSha256 or QuicHybridClientHello.SuiteAes256GcmSha384 or QuicHybridClientHello.SuiteChaCha20Poly1305Sha256)
                    return suite;
            return 0;
        }
    }
}

internal static class LookClientHelloParser
{
    public static bool TryParse(ReadOnlySpan<byte> raw, out LookParsedClientHello? hello, out string? error)
    {
        hello = null;
        error = null;
        if (raw.Length < 4 || raw[0] != 0x01) { error = "not a ClientHello"; return false; }
        int bodyLength = (raw[1] << 16) | (raw[2] << 8) | raw[3];
        if (4 + bodyLength != raw.Length) { error = "ClientHello length mismatch"; return false; }
        ReadOnlySpan<byte> body = raw.Slice(4, bodyLength);
        int p = 0;
        if (p + 2 + 32 + 1 > body.Length) { error = "truncated ClientHello"; return false; }
        if (BinaryPrimitives.ReadUInt16BigEndian(body[p..]) != 0x0303) { error = "legacy_version"; return false; }
        p += 2 + 32;
        int sessionIdLength = body[p++];
        if (sessionIdLength > 32 || p + sessionIdLength > body.Length) { error = "session id"; return false; }
        byte[] sessionId = body.Slice(p, sessionIdLength).ToArray();
        p += sessionIdLength;
        if (p + 2 > body.Length) { error = "cipher suites"; return false; }
        int suitesLength = BinaryPrimitives.ReadUInt16BigEndian(body[p..]);
        p += 2;
        if (suitesLength == 0 || (suitesLength & 1) != 0 || p + suitesLength > body.Length) { error = "cipher suites"; return false; }
        var suites = new ushort[suitesLength / 2];
        for (int i = 0; i < suites.Length; i++)
            suites[i] = BinaryPrimitives.ReadUInt16BigEndian(body.Slice(p + i * 2, 2));
        p += suitesLength;
        if (p >= body.Length) { error = "compression"; return false; }
        int compressionLength = body[p++];
        if (compressionLength == 0 || p + compressionLength > body.Length) { error = "compression"; return false; }
        bool nullCompression = false;
        for (int i = 0; i < compressionLength; i++)
            if (body[p + i] == 0) nullCompression = true;
        if (!nullCompression) { error = "compression"; return false; }
        p += compressionLength;
        if (p + 2 > body.Length) { error = "extensions"; return false; }
        int extensionsLength = BinaryPrimitives.ReadUInt16BigEndian(body[p..]);
        p += 2;
        if (p + extensionsLength != body.Length) { error = "extensions length"; return false; }
        var extensionTypes = new List<ushort>();
        var extensions = new Dictionary<ushort, byte[]>();
        int extensionsEnd = p + extensionsLength;
        while (p < extensionsEnd)
        {
            if (p + 4 > extensionsEnd) { error = "truncated extension"; return false; }
            ushort type = BinaryPrimitives.ReadUInt16BigEndian(body[p..]);
            int length = BinaryPrimitives.ReadUInt16BigEndian(body.Slice(p + 2, 2));
            p += 4;
            if (p + length > extensionsEnd) { error = "truncated extension body"; return false; }
            if (extensions.ContainsKey(type)) { error = "duplicate extension"; return false; }
            extensionTypes.Add(type);
            extensions[type] = body.Slice(p, length).ToArray();
            p += length;
        }

        if (!extensions.TryGetValue(0xfe0d, out byte[]? echBody) || !LookEch.TryExtractPayload(echBody, out byte[] echPayload))
        { error = "ECH extension"; return false; }

        var supportedVersions = new List<ushort>();
        if (extensions.TryGetValue(0x002b, out byte[]? versionsBody) && versionsBody.Length >= 1 && versionsBody[0] + 1 == versionsBody.Length && (versionsBody[0] & 1) == 0)
        {
            for (int i = 1; i < versionsBody.Length; i += 2)
                supportedVersions.Add(BinaryPrimitives.ReadUInt16BigEndian(versionsBody.AsSpan(i, 2)));
        }
        if (!supportedVersions.Contains(0x0304)) { error = "TLS 1.3 is not offered"; return false; }

        var supportedGroups = new List<ushort>();
        if (!TryReadU16Vector(extensions.GetValueOrDefault((ushort)0x000a), supportedGroups)) { error = "supported_groups"; return false; }
        if (!supportedGroups.Contains(QuicHybridClientHello.GroupX25519MlKem768)) { error = "hybrid group not offered"; return false; }

        var keyShares = new List<(ushort Group, byte[] Key)>();
        if (!TryReadKeyShares(extensions.GetValueOrDefault((ushort)0x0033), keyShares)) { error = "key_share"; return false; }
        byte[]? hybridShare = null;
        byte[]? x25519Share = null;
        foreach ((ushort group, byte[] key) in keyShares)
        {
            if (group == QuicHybridClientHello.GroupX25519MlKem768) hybridShare = key;
            else if (group == QuicHybridClientHello.GroupX25519) x25519Share = key;
        }
        if (hybridShare == null || hybridShare.Length != QuicHybridClientHello.HybridClientShareLength) { error = "hybrid key share length"; return false; }
        if (x25519Share == null || x25519Share.Length != QuicHybridClientHello.X25519PublicKeyLength) { error = "X25519 key share missing"; return false; }
        if (!x25519Share.AsSpan().SequenceEqual(hybridShare.AsSpan(QuicHybridClientHello.MlKem768EncapsulationKeyLength))) { error = "X25519 key share does not match hybrid share"; return false; }

        hello = new LookParsedClientHello
        {
            Raw = raw.ToArray(),
            LegacySessionId = sessionId,
            CipherSuites = suites,
            ExtensionTypes = extensionTypes,
            Extensions = extensions,
            SupportedGroups = supportedGroups,
            SupportedVersions = supportedVersions,
            KeyShares = keyShares,
            EchPayload = echPayload,
            HybridShare = hybridShare,
            X25519Share = x25519Share,
        };
        return true;
    }

    private static bool TryReadU16Vector(byte[]? body, List<ushort> output)
    {
        if (body == null || body.Length < 2) return false;
        int length = BinaryPrimitives.ReadUInt16BigEndian(body);
        if (length == 0 || (length & 1) != 0 || 2 + length != body.Length) return false;
        for (int i = 0; i < length; i += 2)
            output.Add(BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(2 + i, 2)));
        return true;
    }

    private static bool TryReadKeyShares(byte[]? body, List<(ushort Group, byte[] Key)> output)
    {
        if (body == null || body.Length < 2) return false;
        int length = BinaryPrimitives.ReadUInt16BigEndian(body);
        if (length == 0 || 2 + length != body.Length) return false;
        int p = 2;
        int end = 2 + length;
        while (p < end)
        {
            if (p + 4 > end) return false;
            ushort group = BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(p, 2));
            int keyLength = BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(p + 2, 2));
            p += 4;
            if (p + keyLength > end) return false;
            output.Add((group, body.AsSpan(p, keyLength).ToArray()));
            p += keyLength;
        }
        return p == end;
    }
}

internal sealed class LookParsedServerHello
{
    public required byte[] Raw { get; init; }
    public required ushort CipherSuite { get; init; }
    public required ushort Group { get; init; }
    public required byte[] KeyShare { get; init; }
    public required List<ushort> ExtensionTypes { get; init; }
}

internal static class LookServerHelloBuilder
{
    private static ReadOnlySpan<byte> HelloRetryRequestRandom => [
        0xcf, 0x21, 0xad, 0x74, 0xe5, 0x9a, 0x61, 0x11, 0xbe, 0x1d, 0x8c, 0x02, 0x1e, 0x65, 0xb8, 0x91,
        0xc2, 0xa2, 0x11, 0x16, 0x7a, 0xbb, 0x8c, 0x5e, 0x07, 0x9e, 0x09, 0xe2, 0xc8, 0xa8, 0x33, 0x9c,
    ];

    /// <summary>Builds a TLS 1.3 ServerHello selecting the hybrid group and the given suite.</summary>
    public static byte[] Build(ReadOnlySpan<byte> random32, ReadOnlySpan<byte> legacySessionId, ushort suite, ReadOnlySpan<byte> keyShare)
    {
        if (random32.Length != 32) throw new ArgumentException("ServerHello random must be 32 bytes.", nameof(random32));
        if (legacySessionId.Length > 32) throw new ArgumentException("legacy_session_id is at most 32 bytes.", nameof(legacySessionId));
        if (keyShare.Length != QuicHybridClientHello.HybridServerShareLength)
            throw new ArgumentException("Hybrid server key share must be 1120 bytes.", nameof(keyShare));

        var extensions = new ByteBuffer(1200);
        extensions.WriteUInt16(0x002b);
        extensions.WriteUInt16(2);
        extensions.WriteUInt16(0x0304);
        extensions.WriteUInt16(0x0033);
        extensions.WriteUInt16((ushort)(4 + keyShare.Length));
        extensions.WriteUInt16(QuicHybridClientHello.GroupX25519MlKem768);
        extensions.WriteUInt16((ushort)keyShare.Length);
        extensions.WriteBytes(keyShare);

        var body = new ByteBuffer(64 + keyShare.Length);
        body.WriteUInt16(0x0303);
        body.WriteBytes(random32);
        body.WriteByte((byte)legacySessionId.Length);
        body.WriteBytes(legacySessionId);
        body.WriteUInt16(suite);
        body.WriteByte(0);
        body.WriteUInt16((ushort)extensions.Length);
        body.WriteBytes(extensions.WrittenSpan);

        var hello = new ByteBuffer(4 + body.Length);
        hello.WriteByte(0x02);
        hello.WriteUInt24(body.Length);
        hello.WriteBytes(body.WrittenSpan);
        return hello.ToArray();
    }

    /// <summary>Strictly parses a complete ServerHello and checks it against the client's offerings.</summary>
    public static bool TryParseStrict(
        ReadOnlySpan<byte> raw,
        ReadOnlySpan<byte> expectedSessionId,
        ReadOnlySpan<ushort> offeredSuites,
        ReadOnlySpan<ushort> offeredGroups,
        ReadOnlySpan<ushort> offeredExtensions,
        out LookParsedServerHello? hello,
        out string? error)
    {
        hello = null;
        error = null;
        if (raw.Length < 4 || raw[0] != 0x02) { error = "not a ServerHello"; return false; }
        int bodyLength = (raw[1] << 16) | (raw[2] << 8) | raw[3];
        if (bodyLength < 38 || 4 + bodyLength != raw.Length) { error = "ServerHello length mismatch"; return false; }
        ReadOnlySpan<byte> body = raw.Slice(4, bodyLength);
        int p = 0;
        if (BinaryPrimitives.ReadUInt16BigEndian(body[p..]) != 0x0303) { error = "legacy_version"; return false; }
        p += 2;
        ReadOnlySpan<byte> random = body.Slice(p, 32);
        if (random.SequenceEqual(HelloRetryRequestRandom)) { error = "HelloRetryRequest is not accepted"; return false; }
        p += 32;
        int sessionIdLength = body[p++];
        if (sessionIdLength > 32 || p + sessionIdLength + 2 + 1 + 2 > body.Length) { error = "truncated ServerHello"; return false; }
        ReadOnlySpan<byte> sessionId = body.Slice(p, sessionIdLength);
        if (!sessionId.SequenceEqual(expectedSessionId)) { error = "legacy_session_id mismatch"; return false; }
        p += sessionIdLength;
        ushort suite = BinaryPrimitives.ReadUInt16BigEndian(body[p..]);
        if (!offeredSuites.Contains(suite)) { error = "cipher suite was not offered"; return false; }
        p += 2;
        if (body[p++] != 0) { error = "compression method"; return false; }
        int extensionsLength = BinaryPrimitives.ReadUInt16BigEndian(body[p..]);
        p += 2;
        if (p + extensionsLength != body.Length) { error = "extensions length"; return false; }
        int end = p + extensionsLength;
        var seen = new HashSet<ushort>();
        var types = new List<ushort>();
        ushort? selectedVersion = null;
        ushort? selectedGroup = null;
        byte[]? share = null;
        while (p < end)
        {
            if (p + 4 > end) { error = "truncated extension"; return false; }
            ushort type = BinaryPrimitives.ReadUInt16BigEndian(body[p..]);
            int length = BinaryPrimitives.ReadUInt16BigEndian(body.Slice(p + 2, 2));
            p += 4;
            if (p + length > end) { error = "truncated extension body"; return false; }
            if (!seen.Add(type)) { error = "duplicate extension"; return false; }
            if (!offeredExtensions.Contains(type)) { error = "extension was not offered"; return false; }
            types.Add(type);
            ReadOnlySpan<byte> ext = body.Slice(p, length);
            if (type == 0x002b)
            {
                if (length != 2) { error = "supported_versions length"; return false; }
                selectedVersion = BinaryPrimitives.ReadUInt16BigEndian(ext);
            }
            else if (type == 0x0033)
            {
                if (length < 4) { error = "key_share length"; return false; }
                selectedGroup = BinaryPrimitives.ReadUInt16BigEndian(ext);
                int keyLength = BinaryPrimitives.ReadUInt16BigEndian(ext.Slice(2, 2));
                if (4 + keyLength != length) { error = "key_share length"; return false; }
                share = ext.Slice(4, keyLength).ToArray();
            }
            p += length;
        }
        if (p != end) { error = "extensions overrun"; return false; }
        if (selectedVersion != 0x0304) { error = "server did not select TLS 1.3"; return false; }
        if (selectedGroup == null || share == null) { error = "key_share missing"; return false; }
        if (!offeredGroups.Contains(selectedGroup.Value)) { error = "key share group was not offered"; return false; }
        if (selectedGroup.Value != QuicHybridClientHello.GroupX25519MlKem768) { error = "look requires the hybrid group"; return false; }
        if (share.Length != QuicHybridClientHello.HybridServerShareLength) { error = "server key share length"; return false; }
        hello = new LookParsedServerHello
        {
            Raw = raw.ToArray(),
            CipherSuite = suite,
            Group = selectedGroup.Value,
            KeyShare = share,
            ExtensionTypes = types,
        };
        return true;
    }
}
