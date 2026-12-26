using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace TsubasaSharp.Look;

/// <summary>
/// Builds a self-generated TLS 1.3 ClientHello carrying a real X25519MLKEM768
/// key share (ML-KEM-768 encapsulation key followed by an X25519 public key),
/// ALPN h3 and QUIC transport parameters. It is a synthetic Chrome-like shape,
/// not a capture-derived Chrome fingerprint template.
/// </summary>
public static class QuicHybridClientHello
{
    public const ushort GroupX25519MlKem768 = 0x11ec;
    public const ushort GroupX25519 = 0x001d;
    public const int MlKem768EncapsulationKeyLength = 1184;
    public const int X25519PublicKeyLength = 32;
    public const int HybridClientShareLength = MlKem768EncapsulationKeyLength + X25519PublicKeyLength; // 1216
    public const int MlKem768CiphertextLength = 1088;
    public const int HybridServerShareLength = MlKem768CiphertextLength + X25519PublicKeyLength; // 1120
    public const ushort SuiteAes128GcmSha256 = 0x1301;
    public const ushort SuiteAes256GcmSha384 = 0x1302;
    public const ushort SuiteChaCha20Poly1305Sha256 = 0x1303;

    public static byte[] Build(string serverName, ILookRandom? random = null)
    {
        if (!LookSiteRules.TryNormalizeHost(serverName, out string host, out string? error))
            throw new ArgumentException("Invalid SNI server name: " + (error ?? "invalid host"), nameof(serverName));
        random ??= SystemLookRandom.Shared;

        byte[] randomBytes = new byte[32];
        random.Fill(randomBytes);

        byte[] hybridShare = BuildHybridClientShare();
        var hello = new ByteBuffer(2048);
        // Handshake header (type 1, 3-byte length) is filled after the body is built.
        hello.WriteByte(0x01);
        hello.WriteUInt24(0);
        int bodyStart = hello.Length;

        hello.WriteUInt16(0x0303); // legacy_version
        hello.WriteBytes(randomBytes);
        // RFC 9001 section 8.4: QUIC does not use TLS 1.3 middlebox compatibility
        // mode. legacy_session_id is therefore empty; Google rejected a non-empty
        // value with CRYPTO_ERROR (UNEXPECTED_COMPATIBILITY_MODE).
        hello.WriteByte(0);

        // Cipher suites: AES-128-GCM-SHA256, AES-256-GCM-SHA384, ChaCha20-Poly1305-SHA256.
        hello.WriteUInt16(6);
        hello.WriteUInt16(SuiteAes128GcmSha256);
        hello.WriteUInt16(SuiteAes256GcmSha384);
        hello.WriteUInt16(SuiteChaCha20Poly1305Sha256);
        hello.WriteByte(1);
        hello.WriteByte(0); // null compression

        var extensions = new ByteBuffer(1600);
        WriteServerName(extensions, host);
        WriteSupportedGroups(extensions);
        WriteSignatureAlgorithms(extensions);
        WriteSupportedVersions(extensions);
        WritePskModes(extensions);
        WriteKeyShare(extensions, hybridShare);
        WriteAlpn(extensions);
        WriteQuicTransportParameters(extensions);

        hello.WriteUInt16((ushort)extensions.Length);
        hello.WriteBytes(extensions.WrittenSpan);

        byte[] result = hello.ToArray();
        int bodyLength = result.Length - bodyStart;
        result[1] = (byte)(bodyLength >> 16);
        result[2] = (byte)(bodyLength >> 8);
        result[3] = (byte)bodyLength;
        return result;
    }

    private static byte[] BuildHybridClientShare()
    {
        var generator = new MLKemKeyPairGenerator();
        generator.Init(new MLKemKeyGenerationParameters(new SecureRandom(), MLKemParameters.ml_kem_768));
        var pair = generator.GenerateKeyPair();
        byte[] kemPublic = ((MLKemPublicKeyParameters)pair.Public).GetEncoded();
        if (kemPublic.Length != MlKem768EncapsulationKeyLength)
            throw new InvalidOperationException($"ML-KEM-768 public key must be {MlKem768EncapsulationKeyLength} bytes, got {kemPublic.Length}.");

        byte[] x25519Public;
        using (X25519DiffieHellman? key = X25519DiffieHellman.GenerateKey())
            x25519Public = key.ExportPublicKey();
        if (x25519Public.Length != X25519PublicKeyLength)
            throw new InvalidOperationException("X25519 public key must be 32 bytes.");

        byte[] share = new byte[HybridClientShareLength];
        kemPublic.CopyTo(share, 0);
        x25519Public.CopyTo(share, MlKem768EncapsulationKeyLength);
        return share;
    }

    /// <summary>
    /// Builds the QUIC look ClientHello from pre-computed shares and an ECH envelope.
    /// <paramref name="hybridShare"/> is the ML-KEM-768 encapsulation key followed by the
    /// X25519 public key; <paramref name="x25519Share"/> must repeat that same X25519 key.
    /// <paramref name="echExtensionBody"/> is the outer ECH envelope (extension 0xfe0d body).
    /// </summary>
    public static byte[] BuildLook(
        string serverName,
        ReadOnlySpan<byte> clientRandom,
        ReadOnlySpan<byte> hybridShare,
        ReadOnlySpan<byte> x25519Share,
        ReadOnlySpan<byte> echExtensionBody)
    {
        if (!LookSiteRules.TryNormalizeHost(serverName, out string host, out string? error))
            throw new ArgumentException("Invalid SNI server name: " + (error ?? "invalid host"), nameof(serverName));
        if (clientRandom.Length != 32)
            throw new ArgumentException("ClientHello random must be 32 bytes.", nameof(clientRandom));
        if (hybridShare.Length != HybridClientShareLength)
            throw new ArgumentException($"Hybrid key share must be {HybridClientShareLength} bytes.", nameof(hybridShare));
        if (x25519Share.Length != X25519PublicKeyLength)
            throw new ArgumentException("X25519 key share must be 32 bytes.", nameof(x25519Share));
        if (!x25519Share.SequenceEqual(hybridShare[MlKem768EncapsulationKeyLength..]))
            throw new ArgumentException("The standalone X25519 share must equal the X25519 key at the end of the hybrid share.", nameof(x25519Share));
        if (!LookEch.TryExtractPayload(echExtensionBody, out _))
            throw new ArgumentException("The ECH extension body is not a valid outer envelope.", nameof(echExtensionBody));

        var hello = new ByteBuffer(2048);
        hello.WriteByte(0x01);
        hello.WriteUInt24(0);
        int bodyStart = hello.Length;
        hello.WriteUInt16(0x0303);
        hello.WriteBytes(clientRandom);
        hello.WriteByte(0);
        hello.WriteUInt16(6);
        hello.WriteUInt16(SuiteAes128GcmSha256);
        hello.WriteUInt16(SuiteAes256GcmSha384);
        hello.WriteUInt16(SuiteChaCha20Poly1305Sha256);
        hello.WriteByte(1);
        hello.WriteByte(0);

        var extensions = new ByteBuffer(1600);
        WriteServerName(extensions, host);
        WriteSupportedGroups(extensions);
        WriteSignatureAlgorithms(extensions);
        WriteSupportedVersions(extensions);
        WritePskModes(extensions);
        WriteKeyShare(extensions, hybridShare, x25519Share);
        WriteAlpn(extensions);
        WriteQuicTransportParameters(extensions);
        WriteExtension(extensions, 0xfe0d, echExtensionBody);

        hello.WriteUInt16((ushort)extensions.Length);
        hello.WriteBytes(extensions.WrittenSpan);

        byte[] result = hello.ToArray();
        int bodyLength = result.Length - bodyStart;
        result[1] = (byte)(bodyLength >> 16);
        result[2] = (byte)(bodyLength >> 8);
        result[3] = (byte)bodyLength;
        return result;
    }

    private static void WriteExtension(ByteBuffer extensions, ushort type, ReadOnlySpan<byte> body)
    {
        extensions.WriteUInt16(type);
        extensions.WriteUInt16((ushort)body.Length);
        extensions.WriteBytes(body);
    }

    private static void WriteServerName(ByteBuffer extensions, string host)
    {
        byte[] hostBytes = Encoding.ASCII.GetBytes(host);
        var body = new ByteBuffer(16 + hostBytes.Length);
        body.WriteUInt16((ushort)(1 + 2 + hostBytes.Length));
        body.WriteByte(0); // host_name
        body.WriteUInt16((ushort)hostBytes.Length);
        body.WriteBytes(hostBytes);
        WriteExtension(extensions, 0x0000, body.WrittenSpan);
    }

    private static void WriteSupportedGroups(ByteBuffer extensions)
    {
        ReadOnlySpan<ushort> groups = [GroupX25519MlKem768, GroupX25519, 0x0017, 0x0018];
        var body = new ByteBuffer(2 + groups.Length * 2);
        body.WriteUInt16((ushort)(groups.Length * 2));
        foreach (ushort group in groups)
            body.WriteUInt16(group);
        WriteExtension(extensions, 0x000a, body.WrittenSpan);
    }

    private static void WriteSignatureAlgorithms(ByteBuffer extensions)
    {
        ReadOnlySpan<ushort> schemes = [0x0403, 0x0503, 0x0603, 0x0804, 0x0805, 0x0806, 0x0401, 0x0501];
        var body = new ByteBuffer(2 + schemes.Length * 2);
        body.WriteUInt16((ushort)(schemes.Length * 2));
        foreach (ushort scheme in schemes)
            body.WriteUInt16(scheme);
        WriteExtension(extensions, 0x000d, body.WrittenSpan);
    }

    private static void WriteSupportedVersions(ByteBuffer extensions)
    {
        Span<byte> body = [0x02, 0x03, 0x04]; // vector length 2, TLS 1.3
        WriteExtension(extensions, 0x002b, body);
    }

    private static void WritePskModes(ByteBuffer extensions)
    {
        Span<byte> body = [0x01, 0x01]; // psk_dhe_ke
        WriteExtension(extensions, 0x002d, body);
    }

    private static void WriteKeyShare(ByteBuffer extensions, ReadOnlySpan<byte> hybridShare)
    {
        byte[] x25519Public;
        using (X25519DiffieHellman key = X25519DiffieHellman.GenerateKey())
            x25519Public = key.ExportPublicKey();

        WriteKeyShare(extensions, hybridShare, x25519Public);
    }

    private static void WriteKeyShare(ByteBuffer extensions, ReadOnlySpan<byte> hybridShare, ReadOnlySpan<byte> x25519Public)
    {
        var body = new ByteBuffer(4 + 4 + hybridShare.Length + 4 + x25519Public.Length);
        int listLength = (2 + 2 + hybridShare.Length) + (2 + 2 + x25519Public.Length);
        body.WriteUInt16((ushort)listLength);
        body.WriteUInt16(GroupX25519MlKem768);
        body.WriteUInt16((ushort)hybridShare.Length);
        body.WriteBytes(hybridShare);
        body.WriteUInt16(GroupX25519);
        body.WriteUInt16((ushort)x25519Public.Length);
        body.WriteBytes(x25519Public);
        WriteExtension(extensions, 0x0033, body.WrittenSpan);
    }

    private static void WriteAlpn(ByteBuffer extensions)
    {
        Span<byte> body = [0x00, 0x03, 0x02, (byte)'h', (byte)'3']; // list length 3, protocol "h3"
        WriteExtension(extensions, 0x0010, body);
    }

    private static void WriteQuicTransportParameters(ByteBuffer extensions)
    {
        var body = new ByteBuffer(96);
        WriteIntegerParameter(body, 0x01, 30000);      // max_idle_timeout
        WriteIntegerParameter(body, 0x03, 1472);       // max_udp_payload_size
        WriteIntegerParameter(body, 0x04, 15728640);   // initial_max_data
        WriteIntegerParameter(body, 0x05, 6291456);    // initial_max_stream_data_bidi_local
        WriteIntegerParameter(body, 0x06, 6291456);    // initial_max_stream_data_bidi_remote
        WriteIntegerParameter(body, 0x07, 6291456);    // initial_max_stream_data_uni
        WriteIntegerParameter(body, 0x08, 100);        // initial_max_streams_bidi
        WriteIntegerParameter(body, 0x09, 16);         // initial_max_streams_uni
        WriteIntegerParameter(body, 0x0a, 3);          // ack_delay_exponent
        WriteIntegerParameter(body, 0x0b, 25);         // max_ack_delay
        WriteEmptyParameter(body, 0x0c);               // disable_active_migration
        WriteIntegerParameter(body, 0x0e, 2);          // active_connection_id_limit
        WriteEmptyParameter(body, 0x0f);               // initial_source_connection_id == empty SCID
        WriteExtension(extensions, 0x0039, body.WrittenSpan);
    }

    private static void WriteIntegerParameter(ByteBuffer body, ulong id, ulong value)
    {
        Span<byte> encoded = stackalloc byte[8];
        int length = QuicVarInt.Write(encoded, value);
        body.WriteVarInt(id);
        body.WriteVarInt((ulong)length);
        body.WriteBytes(encoded[..length]);
    }

    private static void WriteEmptyParameter(ByteBuffer body, ulong id)
    {
        body.WriteVarInt(id);
        body.WriteVarInt(0);
    }
}
