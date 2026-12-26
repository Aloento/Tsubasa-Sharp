using System.Buffers.Binary;
using System.Security.Cryptography;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Kems;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;
using TsubasaSharp.Crypto;
using TsubasaSharp.Protocol;

namespace TsubasaSharp.Look;

/// <summary>Outcome categories for the QUIC look hybrid handshake.</summary>
public enum QuicLookHandshakeError
{
    None = 0,
    AuthFailed,
    Replay,
    StaleTimestamp,
    NoCommonVersion,
    InvalidHandshake,
    InvalidState,
}

/// <summary>
/// Wire cryptography of the QUIC look handshake: HKDF labels, one-round-trip
/// X25519 + ML-KEM-768 hybrid messages, and the 64-byte ServerHello tail mask.
/// Packet shapes are handled by the QUIC layer; this type deals only in bytes
/// already framed as hybrid messages.
/// </summary>
public static class QuicLookCrypto
{
    public const int TailLength = 64;
    public const int EchNonceLength = 12;
    public const int MinInitSealedLength = 40;
    public const int MinReplySealedLength = 44;
    public const int MaxServerHelloLength = 8192;
    public const int HandshakeProtectionKeyLength = 16;
    public const int X25519KeyLength = 32;
    public const int MlKemCiphertextLength = 1088;

    private static ReadOnlySpan<byte> HandshakeLabel => "tsubasa-handshake-v1|"u8;
    private static ReadOnlySpan<byte> InitBindLabel => "tsubasa-hybrid-v1|init|"u8;
    private static ReadOnlySpan<byte> ReplyBindLabel => "tsubasa-hybrid-v1|reply|"u8;
    private static ReadOnlySpan<byte> TailLabel => "tsubasa hello tail|"u8;
    private static ReadOnlySpan<byte> ProtectionLabel => "tsubasa handshake hp|"u8;

    /// <summary>HKDF-Expand(psk, "tsubasa-handshake-v1|" || bind, 32).</summary>
    public static byte[] DeriveHandshakeLayerKey(ReadOnlySpan<byte> psk, ReadOnlySpan<byte> bind)
    {
        RequirePsk(psk);
        byte[] info = new byte[HandshakeLabel.Length + bind.Length];
        HandshakeLabel.CopyTo(info);
        bind.CopyTo(info.AsSpan(HandshakeLabel.Length));
        return HKDF.Expand(HashAlgorithmName.SHA256, psk.ToArray(), 32, info);
    }

    /// <summary>64-byte mask for the final 64 bytes of a ServerHello carried in the reply tail.</summary>
    public static byte[] DeriveTailMask(ReadOnlySpan<byte> psk, ReadOnlySpan<byte> clientEphemeralPublic)
    {
        RequirePsk(psk);
        RequireLength(clientEphemeralPublic, X25519KeyLength, nameof(clientEphemeralPublic));
        byte[] info = Concat(TailLabel, clientEphemeralPublic);
        return HKDF.Expand(HashAlgorithmName.SHA256, psk.ToArray(), TailLength, info);
    }

    /// <summary>AES-128 key protecting QUIC Handshake packet numbers for this flight.</summary>
    public static byte[] DeriveHandshakeProtectionKey(ReadOnlySpan<byte> psk, ReadOnlySpan<byte> clientEphemeralPublic, ReadOnlySpan<byte> serverEphemeralPublic)
    {
        RequirePsk(psk);
        RequireLength(clientEphemeralPublic, X25519KeyLength, nameof(clientEphemeralPublic));
        RequireLength(serverEphemeralPublic, X25519KeyLength, nameof(serverEphemeralPublic));
        byte[] info = Concat(ProtectionLabel, clientEphemeralPublic, serverEphemeralPublic);
        return HKDF.Expand(HashAlgorithmName.SHA256, psk.ToArray(), HandshakeProtectionKeyLength, info);
    }

    /// <summary>Encodes the version and capability fields embedded in a handshake plaintext.</summary>
    public static byte[] BuildFields(ReadOnlySpan<byte> versions, ulong capabilities, ReadOnlySpan<byte> extraFields = default)
    {
        if (versions.Length > byte.MaxValue) throw new ArgumentException("Too many versions.", nameof(versions));
        byte[] fields = new byte[2 + versions.Length + 2 + 8 + extraFields.Length];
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

    /// <summary>Parses type/length/value handshake fields and returns the versions and capability bits.</summary>
    public static bool TryParseFields(ReadOnlySpan<byte> fields, out byte[] versions, out ulong capabilities)
    {
        versions = [];
        capabilities = 0;
        bool sawVersions = false;
        int p = 0;
        while (p + 2 <= fields.Length)
        {
            byte type = fields[p];
            int length = fields[p + 1];
            p += 2;
            if (type == 0) break; // zero padding to the end of the handshake plaintext.
            if (p + length > fields.Length) return false;
            if (type == 1)
            {
                versions = fields.Slice(p, length).ToArray();
                sawVersions = true;
            }
            else if (type == 2)
            {
                if (length > 8) return false;
                ulong value = 0;
                for (int i = 0; i < length; i++) value |= (ulong)fields[p + i] << (8 * i);
                capabilities = value;
            }
            p += length;
        }
        return sawVersions;
    }

    /// <summary>Whether a timestamp is within the accepted ±120 second handshake window.</summary>
    public static bool IsTimestampFresh(ulong timestampSeconds, long nowSeconds)
    {
        if (timestampSeconds > (ulong)long.MaxValue) return false;
        long timestamp = (long)timestampSeconds;
        return timestamp >= nowSeconds - ProtocolConstants.MaxTimestampSkewSeconds &&
               timestamp <= nowSeconds + ProtocolConstants.MaxTimestampSkewSeconds;
    }

    internal static byte[] SealAesGcm(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData)
    {
        RequireLength(key, 32, nameof(key));
        RequireLength(nonce, 12, nameof(nonce));
        byte[] output = new byte[plaintext.Length + 16];
        try
        {
            using var gcm = new AesGcm(key, 16);
            gcm.Encrypt(nonce, plaintext, output.AsSpan(0, plaintext.Length), output.AsSpan(plaintext.Length, 16), associatedData);
        }
        catch (CryptographicException)
        {
            throw new InvalidOperationException("AES-GCM sealing failed.");
        }
        return output;
    }

    internal static bool TryOpenAesGcm(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> sealedWithTag, ReadOnlySpan<byte> associatedData, out byte[] plaintext)
    {
        plaintext = [];
        if (key.Length != 32 || nonce.Length != 12 || sealedWithTag.Length < 16) return false;
        byte[] buffer = new byte[sealedWithTag.Length - 16];
        try
        {
            using var gcm = new AesGcm(key, 16);
            gcm.Decrypt(nonce, sealedWithTag[..^16], sealedWithTag[^16..], buffer, associatedData);
        }
        catch (CryptographicException)
        {
            return false;
        }
        plaintext = buffer;
        return true;
    }

    internal static byte[] Concat(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        byte[] result = new byte[a.Length + b.Length];
        a.CopyTo(result);
        b.CopyTo(result.AsSpan(a.Length));
        return result;
    }

    internal static byte[] Concat(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> c)
    {
        byte[] result = new byte[a.Length + b.Length + c.Length];
        a.CopyTo(result);
        b.CopyTo(result.AsSpan(a.Length));
        c.CopyTo(result.AsSpan(a.Length + b.Length));
        return result;
    }

    internal static void RequireLength(ReadOnlySpan<byte> value, int expected, string name)
    {
        if (value.Length != expected)
            throw new ArgumentException($"Expected {expected} bytes, got {value.Length}.", name);
    }

    internal static void RequirePsk(ReadOnlySpan<byte> psk)
    {
        RequireLength(psk, ProtocolV2.PskSize, nameof(psk));
    }

    internal static bool AllZero(ReadOnlySpan<byte> bytes)
    {
        foreach (byte value in bytes) if (value != 0) return false;
        return true;
    }
}

/// <summary>ML-KEM-768 key generation, encapsulation and decapsulation for the hybrid handshake.</summary>
internal static class QuicLookKem
{
    public static byte[] GenerateEncapsulationKey(ILookRandom random, out MLKemPrivateKeyParameters privateKey)
    {
        byte[] seed = new byte[64];
        random.Fill(seed);
        privateKey = MLKemPrivateKeyParameters.FromSeed(MLKemParameters.ml_kem_768, seed);
        return privateKey.GetPublicKeyEncoded();
    }

    public static byte[] Encapsulate(ReadOnlySpan<byte> encapsulationKey, out byte[] sharedSecret, SecureRandom? secureRandom = null)
    {
        var publicKey = MLKemPublicKeyParameters.FromEncoding(MLKemParameters.ml_kem_768, encapsulationKey.ToArray());
        var encapsulator = new MLKemEncapsulator(MLKemParameters.ml_kem_768);
        encapsulator.Init(new ParametersWithRandom(publicKey, secureRandom ?? new SecureRandom()));
        byte[] ciphertext = new byte[encapsulator.EncapsulationLength];
        sharedSecret = new byte[encapsulator.SecretLength];
        encapsulator.Encapsulate(ciphertext, sharedSecret);
        return ciphertext;
    }

    public static bool TryDecapsulate(MLKemPrivateKeyParameters privateKey, ReadOnlySpan<byte> ciphertext, out byte[] sharedSecret)
    {
        sharedSecret = [];
        if (ciphertext.Length != ProtocolV2.MlKem768CiphertextSize) return false;
        try
        {
            var decapsulator = new MLKemDecapsulator(MLKemParameters.ml_kem_768);
            decapsulator.Init(privateKey);
            byte[] secret = new byte[decapsulator.SecretLength];
            decapsulator.Decapsulate(ciphertext.ToArray(), secret);
            sharedSecret = secret;
            return true;
        }
        catch (CryptoException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Derives an X25519 key pair from bytes supplied by <paramref name="random"/>.</summary>
    public static (byte[] PrivateKey, byte[] PublicKey) GenerateX25519(ILookRandom random)
    {
        byte[] privateKey = new byte[32];
        random.Fill(privateKey);
        byte[] publicKey = new X25519PrivateKeyParameters(privateKey, 0).GeneratePublicKey().GetEncoded();
        return (privateKey, publicKey);
    }
}

/// <summary>
/// Client-side one-round-trip hybrid state: ECH payload, ECDH and ML-KEM keys,
/// and the SNI-bearing ClientHello built from those shares.
/// </summary>
internal sealed class QuicLookHybridInit
{
    public required byte[] ClientEphemeralPrivateKey { get; init; }
    public required byte[] ClientEphemeralPublicKey { get; init; }
    public required MLKemPrivateKeyParameters KemPrivateKey { get; init; }
    public required byte[] KemEncapsulationKey { get; init; }
    public required byte[] Nonce { get; init; }
    public required byte[] Sealed { get; init; }
    public required byte[] EchPayload { get; init; }
    public required byte[] EchOuterBody { get; init; }
    public required byte[] ClientRandom { get; init; }
    public required byte[] HybridShare { get; init; }
    public required byte[] ClientHello { get; init; }

    public static QuicLookHybridInit Create(
        ReadOnlySpan<byte> psk,
        string serverName,
        ulong advertisedCapabilities,
        int echPayloadLength,
        ILookRandom random,
        long nowSeconds,
        byte[]? versionsOverride = null)
    {
        QuicLookCrypto.RequirePsk(psk);
        if (!LookEch.IsValidPayloadLength(echPayloadLength))
            throw new ArgumentOutOfRangeException(nameof(echPayloadLength), echPayloadLength, "ECH payload length must be one of 144, 176, 208, 240.");
        ArgumentNullException.ThrowIfNull(random);

        byte[] ephPrivate = new byte[32];
        byte[] ephPublic = new byte[32];
        X25519Agreement.GenerateKeyPair(ephPrivate, ephPublic);
        byte[] ek = QuicLookKem.GenerateEncapsulationKey(random, out MLKemPrivateKeyParameters kemPrivate);
        byte[] nonce = new byte[QuicLookCrypto.EchNonceLength];
        random.Fill(nonce);

        ReadOnlySpan<byte> versions = versionsOverride is { Length: > 0 } ? versionsOverride : [ProtocolV2.Version, ProtocolV2.Version];
        byte[] fields = QuicLookCrypto.BuildFields(versions, advertisedCapabilities);
        int plaintextLength = echPayloadLength - QuicLookCrypto.EchNonceLength - 16;
        if (plaintextLength < 8 + fields.Length)
            throw new InvalidOperationException("ECH payload length leaves no room for the handshake plaintext.");
        byte[] plaintext = new byte[plaintextLength];
        BinaryPrimitives.WriteUInt64BigEndian(plaintext, (ulong)nowSeconds);
        fields.CopyTo(plaintext.AsSpan(8));

        byte[] initKey = QuicLookCrypto.DeriveHandshakeLayerKey(psk, QuicLookCrypto.Concat("tsubasa-hybrid-v1|init|"u8, ephPublic));
        byte[] aad = QuicLookCrypto.Concat(ephPublic, ek);
        byte[] sealedMessage = QuicLookCrypto.SealAesGcm(initKey, nonce, plaintext, aad);
        byte[] echPayload = QuicLookCrypto.Concat(nonce, sealedMessage);

        byte[] outer = LookEch.BuildOuter(echPayload, random);
        byte[] clientRandom = new byte[32];
        random.Fill(clientRandom);
        byte[] hybridShare = QuicLookCrypto.Concat(ek, ephPublic);
        byte[] clientHello = QuicHybridClientHello.BuildLook(serverName, clientRandom, hybridShare, ephPublic, outer);
        if (!LookClientHelloParser.TryParse(clientHello, out _, out string? parseError))
            throw new InvalidOperationException("Generated look ClientHello does not parse: " + parseError);

        return new QuicLookHybridInit
        {
            ClientEphemeralPrivateKey = ephPrivate,
            ClientEphemeralPublicKey = ephPublic,
            KemPrivateKey = kemPrivate,
            KemEncapsulationKey = ek,
            Nonce = nonce,
            Sealed = sealedMessage,
            EchPayload = echPayload,
            EchOuterBody = outer,
            ClientRandom = clientRandom,
            HybridShare = hybridShare,
            ClientHello = clientHello,
        };
    }

    /// <summary>
    /// Opens the responder's hybrid reply and derives the phase-1-only session.
    /// Authentication and timestamp errors are reported without a session.
    /// </summary>
    public bool TryFinish(
        ReadOnlySpan<byte> psk,
        ReadOnlySpan<byte> serverEphemeralPublicKey,
        ReadOnlySpan<byte> kemCiphertext,
        ReadOnlySpan<byte> serverNonce,
        ReadOnlySpan<byte> serverSealed,
        long nowSeconds,
        ulong advertisedCapabilities,
        out Session? session,
        out uint sessionId,
        out ulong localCapabilities,
        out ulong peerCapabilities,
        out QuicLookHandshakeError error,
        out string? message)
    {
        session = null;
        sessionId = 0;
        localCapabilities = 0;
        peerCapabilities = 0;
        error = QuicLookHandshakeError.None;
        message = null;

        if (serverEphemeralPublicKey.Length != 32 || kemCiphertext.Length != 1088 || serverNonce.Length != 12 || serverSealed.Length < QuicLookCrypto.MinReplySealedLength)
        {
            error = QuicLookHandshakeError.AuthFailed;
            message = "Malformed hybrid reply.";
            return false;
        }

        byte[] replyKey = QuicLookCrypto.DeriveHandshakeLayerKey(
            psk, QuicLookCrypto.Concat("tsubasa-hybrid-v1|reply|"u8, ClientEphemeralPublicKey, serverEphemeralPublicKey));
        byte[] aad = QuicLookCrypto.Concat(serverEphemeralPublicKey, kemCiphertext);
        if (!QuicLookCrypto.TryOpenAesGcm(replyKey, serverNonce, serverSealed, aad, out byte[] plaintext))
        {
            error = QuicLookHandshakeError.AuthFailed;
            message = "Hybrid reply authentication failed.";
            return false;
        }
        if (plaintext.Length < 8 + 4 + 2)
        {
            error = QuicLookHandshakeError.AuthFailed;
            message = "Hybrid reply plaintext is too short.";
            return false;
        }

        ulong timestamp = BinaryPrimitives.ReadUInt64BigEndian(plaintext);
        if (!QuicLookCrypto.IsTimestampFresh(timestamp, nowSeconds))
        {
            error = QuicLookHandshakeError.StaleTimestamp;
            message = "Hybrid reply timestamp is outside the accepted window.";
            return false;
        }
        uint sid = BinaryPrimitives.ReadUInt32BigEndian(plaintext.AsSpan(8));
        if (!QuicLookCrypto.TryParseFields(plaintext.AsSpan(12), out byte[] versions, out ulong peerAdvertisedCaps))
        {
            error = QuicLookHandshakeError.AuthFailed;
            message = "Hybrid reply carries malformed fields.";
            return false;
        }
        if (sid == 0)
        {
            if (versions.Length == 2 && versions[0] <= versions[1])
            {
                error = QuicLookHandshakeError.NoCommonVersion;
                message = "Responder refused the offered protocol version.";
            }
            else
            {
                error = QuicLookHandshakeError.AuthFailed;
                message = "Responder refusal is malformed.";
            }
            return false;
        }
        if (versions.Length != 1 || versions[0] != ProtocolV2.Version)
        {
            error = QuicLookHandshakeError.NoCommonVersion;
            message = "Responder selected an unsupported protocol version.";
            return false;
        }
        byte version = versions[0];

        byte[] dh = X25519Agreement.DeriveSharedSecret(ClientEphemeralPrivateKey, serverEphemeralPublicKey);
        if (QuicLookCrypto.AllZero(dh))
        {
            error = QuicLookHandshakeError.AuthFailed;
            message = "X25519 produced an all-zero secret.";
            return false;
        }
        if (!QuicLookKem.TryDecapsulate(KemPrivateKey, kemCiphertext, out byte[] kemShared))
        {
            error = QuicLookHandshakeError.AuthFailed;
            message = "ML-KEM decapsulation failed.";
            return false;
        }

        ulong local = advertisedCapabilities | ProtocolV2.CapPq;
        ulong peer = peerAdvertisedCaps | ProtocolV2.CapPq;
        ulong sharedCaps = local & peer;
        InitialKeyMaterial baseKeys = SessionKeySchedule.DeriveInitial(psk, dh, ClientEphemeralPublicKey, serverEphemeralPublicKey, version, sharedCaps);
        if (baseKeys.Chain == null)
        {
            error = QuicLookHandshakeError.AuthFailed;
            message = "Hybrid key schedule did not produce a chain key.";
            return false;
        }
        UpgradedKeyMaterial upgraded = SessionKeySchedule.DeriveHybridUpgraded(baseKeys.Chain, kemShared, KemEncapsulationKey, kemCiphertext);
        Session created = Session.CreateFromKeys(sid, initiator: true, version, local, peer, baseKeys.ClientToServer, baseKeys.ServerToClient);
        created.InstallPhaseOneKeys(upgraded);
        created.DiscardPhaseZeroKeys();

        session = created;
        sessionId = sid;
        localCapabilities = local;
        peerCapabilities = peer;
        return true;
    }
}

/// <summary>Authenticated output of one responder-side hybrid accept.</summary>
internal sealed class QuicLookHandshakeReply
{
    public required byte[] ServerEphemeralPublicKey { get; init; }
    public required byte[] KemCiphertext { get; init; }
    public required byte[] Nonce { get; init; }
    public required byte[] Sealed { get; init; }
    public Session? Session { get; init; }
    public uint SessionId { get; init; }
    public QuicLookHandshakeError Error { get; init; }
    public string? Message { get; init; }
}

/// <summary>
/// Responder-side hybrid handshake state, including the per-responder replay
/// memory of accepted client ephemeral keys. It authenticates the client's
/// ECH payload first; only authenticated messages can consume replay slots or
/// produce authenticated refusals.
/// </summary>
internal sealed class QuicLookServerHandshake
{
    private readonly byte[] _psk;
    private readonly ulong _advertisedCapabilities;
    private readonly ILookRandom _random;
    private readonly SecureRandom _secureRandom;
    private readonly object _gate = new();
    private readonly Dictionary<(ulong, ulong, ulong, ulong), long> _replay = new();

    public QuicLookServerHandshake(ReadOnlySpan<byte> psk, ulong advertisedCapabilities, ILookRandom? random = null, SecureRandom? secureRandom = null)
    {
        QuicLookCrypto.RequirePsk(psk);
        _psk = psk.ToArray();
        _advertisedCapabilities = advertisedCapabilities;
        _random = random ?? SystemLookRandom.Shared;
        _secureRandom = secureRandom ?? new SecureRandom();
    }

    public int ReplayCount
    {
        get { lock (_gate) return _replay.Count; }
    }

    public QuicLookHandshakeReply Accept(
        ReadOnlySpan<byte> clientEphemeralPublicKey,
        ReadOnlySpan<byte> kemEncapsulationKey,
        ReadOnlySpan<byte> initNonce,
        ReadOnlySpan<byte> initSealed,
        int replySealedLength,
        long nowSeconds)
    {
        if (clientEphemeralPublicKey.Length != 32 || kemEncapsulationKey.Length != 1184 || initNonce.Length != 12 || initSealed.Length < QuicLookCrypto.MinInitSealedLength)
            return Failure(QuicLookHandshakeError.InvalidHandshake, "Malformed hybrid init.");
        if (replySealedLength < QuicLookCrypto.MinReplySealedLength)
            return Failure(QuicLookHandshakeError.InvalidState, "The reply slot is too small for a hybrid reply.");

        byte[] initKey = QuicLookCrypto.DeriveHandshakeLayerKey(_psk, QuicLookCrypto.Concat("tsubasa-hybrid-v1|init|"u8, clientEphemeralPublicKey));
        byte[] aad = QuicLookCrypto.Concat(clientEphemeralPublicKey, kemEncapsulationKey);
        if (!QuicLookCrypto.TryOpenAesGcm(initKey, initNonce, initSealed, aad, out byte[] plaintext))
            return Failure(QuicLookHandshakeError.AuthFailed, "Hybrid init authentication failed.");
        if (plaintext.Length < 8)
            return Failure(QuicLookHandshakeError.AuthFailed, "Hybrid init plaintext is too short.");
        ulong timestamp = BinaryPrimitives.ReadUInt64BigEndian(plaintext);
        if (!QuicLookCrypto.IsTimestampFresh(timestamp, nowSeconds))
            return Failure(QuicLookHandshakeError.StaleTimestamp, "Hybrid init timestamp is outside the accepted window.");
        if (!QuicLookCrypto.TryParseFields(plaintext.AsSpan(8), out byte[] versions, out ulong peerAdvertisedCapabilities) || versions.Length != 2 || versions[0] > versions[1])
            return Failure(QuicLookHandshakeError.InvalidHandshake, "Hybrid init carries malformed version or capability fields.");
        byte peerMin = versions[0];
        byte peerMax = versions[1];

        var replayKey = (BinaryPrimitives.ReadUInt64LittleEndian(clientEphemeralPublicKey[..8]),
            BinaryPrimitives.ReadUInt64LittleEndian(clientEphemeralPublicKey.Slice(8, 8)),
            BinaryPrimitives.ReadUInt64LittleEndian(clientEphemeralPublicKey.Slice(16, 8)),
            BinaryPrimitives.ReadUInt64LittleEndian(clientEphemeralPublicKey.Slice(24, 8)));
        lock (_gate)
        {
            var expired = new List<(ulong, ulong, ulong, ulong)>();
            foreach (var pair in _replay)
                if (nowSeconds - pair.Value > ProtocolConstants.HandshakeReplayLifetimeSeconds) expired.Add(pair.Key);
            foreach (var key in expired) _replay.Remove(key);
            if (_replay.ContainsKey(replayKey))
                return Failure(QuicLookHandshakeError.Replay, "Client ephemeral key was already used.");
            _replay.Add(replayKey, nowSeconds);
        }

        byte version = (byte)Math.Min(peerMax, ProtocolV2.Version);
        if (version < peerMin || version < ProtocolV2.MinVersion)
            return Refusal(clientEphemeralPublicKey, replySealedLength, timestamp);

        byte[] serverEphemeralPrivate = new byte[32];
        byte[] serverEphemeralPublic;
        (serverEphemeralPrivate, serverEphemeralPublic) = QuicLookKem.GenerateX25519(_random);
        byte[] kemCiphertext;
        byte[] kemShared;
        try
        {
            kemCiphertext = QuicLookKem.Encapsulate(kemEncapsulationKey, out kemShared, _secureRandom);
        }
        catch (CryptoException)
        {
            return Failure(QuicLookHandshakeError.AuthFailed, "ML-KEM encapsulation failed.");
        }
        byte[] dh = X25519Agreement.DeriveSharedSecret(serverEphemeralPrivate, clientEphemeralPublicKey);
        if (QuicLookCrypto.AllZero(dh))
            return Failure(QuicLookHandshakeError.AuthFailed, "X25519 produced an all-zero secret.");

        ulong local = _advertisedCapabilities | ProtocolV2.CapPq;
        ulong peer = peerAdvertisedCapabilities | ProtocolV2.CapPq;
        ulong sharedCaps = local & peer;
        InitialKeyMaterial baseKeys = SessionKeySchedule.DeriveInitial(_psk, dh, clientEphemeralPublicKey, serverEphemeralPublic, version, sharedCaps);
        if (baseKeys.Chain == null)
            return Failure(QuicLookHandshakeError.AuthFailed, "Hybrid key schedule did not produce a chain key.");
        UpgradedKeyMaterial upgraded = SessionKeySchedule.DeriveHybridUpgraded(baseKeys.Chain, kemShared, kemEncapsulationKey, kemCiphertext);
        byte[] sidBytes = new byte[4];
        _random.Fill(sidBytes);
        uint sid = BinaryPrimitives.ReadUInt32BigEndian(sidBytes);
        if (sid == 0) sid = 1;
        Session session = Session.CreateFromKeys(sid, initiator: false, version, local, peer, baseKeys.ClientToServer, baseKeys.ServerToClient);
        session.InstallPhaseOneKeys(upgraded);
        session.DiscardPhaseZeroKeys();

        QuicLookHandshakeReply reply = BuildSealedReply(clientEphemeralPublicKey, serverEphemeralPublic, kemCiphertext, replySealedLength, timestamp, sid, [version], session);
        return reply;
    }

    private QuicLookHandshakeReply Refusal(ReadOnlySpan<byte> clientEphemeralPublic, int replySealedLength, ulong timestamp)
    {
        byte[] ephPrivate = new byte[32];
        byte[] ephPublic;
        (ephPrivate, ephPublic) = QuicLookKem.GenerateX25519(_random);
        _ = ephPrivate;
        byte[] randomCiphertext = new byte[ProtocolV2.MlKem768CiphertextSize];
        _random.Fill(randomCiphertext);
        QuicLookHandshakeReply reply = BuildSealedReply(clientEphemeralPublic, ephPublic, randomCiphertext, replySealedLength, timestamp, 0, [ProtocolV2.MinVersion, ProtocolV2.Version], null);
        return new QuicLookHandshakeReply
        {
            ServerEphemeralPublicKey = reply.ServerEphemeralPublicKey,
            KemCiphertext = reply.KemCiphertext,
            Nonce = reply.Nonce,
            Sealed = reply.Sealed,
            Session = null,
            SessionId = 0,
            Error = QuicLookHandshakeError.NoCommonVersion,
            Message = "The offered protocol version is not supported.",
        };
    }

    private QuicLookHandshakeReply BuildSealedReply(
        ReadOnlySpan<byte> clientEphemeralPublic,
        ReadOnlySpan<byte> serverEphemeralPublic,
        ReadOnlySpan<byte> kemCiphertext,
        int replySealedLength,
        ulong timestamp,
        uint sid,
        ReadOnlySpan<byte> versions,
        Session? session)
    {
        int plaintextLength = replySealedLength - 16;
        byte[] plaintext = new byte[plaintextLength];
        BinaryPrimitives.WriteUInt64BigEndian(plaintext, timestamp);
        BinaryPrimitives.WriteUInt32BigEndian(plaintext.AsSpan(8), sid);
        byte[] fields = QuicLookCrypto.BuildFields(versions, _advertisedCapabilities);
        fields.CopyTo(plaintext.AsSpan(12));
        byte[] nonce = new byte[12];
        _random.Fill(nonce);
        byte[] replyKey = QuicLookCrypto.DeriveHandshakeLayerKey(
            _psk, QuicLookCrypto.Concat("tsubasa-hybrid-v1|reply|"u8, clientEphemeralPublic, serverEphemeralPublic));
        byte[] sealedMessage = QuicLookCrypto.SealAesGcm(replyKey, nonce, plaintext, QuicLookCrypto.Concat(serverEphemeralPublic, kemCiphertext));
        return new QuicLookHandshakeReply
        {
            ServerEphemeralPublicKey = serverEphemeralPublic.ToArray(),
            KemCiphertext = kemCiphertext.ToArray(),
            Nonce = nonce,
            Sealed = sealedMessage,
            Session = session,
            SessionId = sid,
            Error = QuicLookHandshakeError.None,
            Message = null,
        };
    }

    private static QuicLookHandshakeReply Failure(QuicLookHandshakeError error, string message) => new()
    {
        ServerEphemeralPublicKey = [],
        KemCiphertext = [],
        Nonce = [],
        Sealed = [],
        Error = error,
        Message = message,
    };
}
