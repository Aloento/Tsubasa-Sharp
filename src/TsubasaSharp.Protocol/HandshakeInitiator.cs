using System.Security.Cryptography;
using TsubasaSharp.Crypto;

namespace TsubasaSharp.Protocol;

/// <summary>One handshake attempt from the initiator side. A fresh instance has a fresh ephemeral key.</summary>
public sealed class HandshakeInitiator
{
    private readonly byte[] _psk;
    private readonly byte[] _privateKey;
    private readonly byte[] _publicKey;
    private readonly byte[] _nonce;
    private readonly long _timestampSeconds;
    private readonly int _handshakeLength;
    private readonly byte _minVersion;
    private readonly byte _maxVersion;
    private readonly ulong _capabilities;
    private readonly TimeProvider _timeProvider;
    private readonly PostQuantumPolicy _postQuantumPolicy;

    public HandshakeInitiator(
        ReadOnlySpan<byte> psk,
        byte minVersion = ProtocolConstants.Version,
        byte maxVersion = ProtocolConstants.Version,
        ulong capabilities = 0,
        TimeProvider? timeProvider = null,
        PostQuantumPolicy postQuantumPolicy = PostQuantumPolicy.Opportunistic)
    {
        HandshakeCodec.ValidatePsk(psk);
        if (minVersion > maxVersion) throw new ArgumentException("minVersion exceeds maxVersion");
        _capabilities = PostQuantumNegotiation.AdvertisedCapabilities(capabilities, postQuantumPolicy);
        _postQuantumPolicy = postQuantumPolicy;
        _psk = psk.ToArray();
        _privateKey = new byte[32];
        _publicKey = new byte[32];
        X25519Agreement.GenerateKeyPair(_privateKey, _publicKey);
        _nonce = new byte[ProtocolConstants.NonceSize];
        RandomNumberGenerator.Fill(_nonce);
        _handshakeLength = RandomNumberGenerator.GetInt32(ProtocolConstants.HandshakeMinSize, ProtocolConstants.HandshakeMaxSendSize + 1);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _timestampSeconds = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
        _minVersion = minVersion;
        _maxVersion = maxVersion;
    }

    /// <summary>Deterministic constructor for KATs and tests: all handshake randomness is supplied by the caller.</summary>
    public HandshakeInitiator(
        ReadOnlySpan<byte> psk,
        ReadOnlySpan<byte> ephemeralPrivateKey,
        ReadOnlySpan<byte> nonce,
        long timestampSeconds,
        int handshakeLength,
        byte minVersion = ProtocolConstants.Version,
        byte maxVersion = ProtocolConstants.Version,
        ulong capabilities = 0,
        PostQuantumPolicy postQuantumPolicy = PostQuantumPolicy.Opportunistic)
    {
        HandshakeCodec.ValidatePsk(psk);
        _capabilities = PostQuantumNegotiation.AdvertisedCapabilities(capabilities, postQuantumPolicy);
        _postQuantumPolicy = postQuantumPolicy;
        if (ephemeralPrivateKey.Length != 32) throw new ArgumentException("X25519 private key must be 32 bytes", nameof(ephemeralPrivateKey));
        if (nonce.Length != ProtocolConstants.NonceSize) throw new ArgumentException("nonce must be 12 bytes", nameof(nonce));
        if (minVersion > maxVersion) throw new ArgumentException("minVersion exceeds maxVersion");
        if (timestampSeconds < 0) throw new ArgumentOutOfRangeException(nameof(timestampSeconds));
        if (handshakeLength < ProtocolConstants.HandshakeMinSize || handshakeLength > ProtocolConstants.HandshakeMaxSendSize)
            throw new ArgumentOutOfRangeException(nameof(handshakeLength), "a sent handshake must be 128..280 bytes");
        _psk = psk.ToArray();
        _privateKey = ephemeralPrivateKey.ToArray();
        _publicKey = X25519KeyUtility.DerivePublicKey(ephemeralPrivateKey);
        _nonce = nonce.ToArray();
        _timestampSeconds = timestampSeconds;
        _handshakeLength = handshakeLength;
        _minVersion = minVersion;
        _maxVersion = maxVersion;
        _timeProvider = TimeProvider.System;
    }

    public ReadOnlySpan<byte> EphemeralPublicKey => _publicKey;
    public byte MinVersion => _minVersion;
    public byte MaxVersion => _maxVersion;
    public ulong Capabilities => _capabilities;
    public PostQuantumPolicy PostQuantumPolicy => _postQuantumPolicy;

    /// <summary>Builds this attempt's init datagram. Do not resend it on retry: create a fresh initiator so ephC changes.</summary>
    public byte[] CreateInit() => HandshakeCodec.BuildInit(
        _psk, _publicKey, _nonce, _timestampSeconds, _minVersion, _maxVersion, _capabilities, _handshakeLength);

    /// <summary>Authenticates and consumes a response. nowSeconds defaults to the current UTC Unix time.</summary>
    public HandshakeInitiatorResult Finish(ReadOnlySpan<byte> response, long? nowSeconds = null)
    {
        long now = nowSeconds ?? _timeProvider.GetUtcNow().ToUnixTimeSeconds();
        var error = HandshakeCodec.TryParseResponse(response, _psk, _publicKey, out var message);
        if (error != HandshakeError.None || message == null)
            return HandshakeInitiatorResult.Failure(error == HandshakeError.None ? HandshakeError.Malformed : error, _minVersion, _maxVersion);
        if (!HandshakeCodec.IsTimestampWithinSkew(message.TimestampSeconds, now))
            return HandshakeInitiatorResult.Failure(HandshakeError.StaleTimestamp, _minVersion, _maxVersion);

        if (message.SessionId == 0)
        {
            if (message.VersionsField.Length != 2)
                return HandshakeInitiatorResult.Failure(HandshakeError.Malformed, _minVersion, _maxVersion);
            return HandshakeInitiatorResult.Refusal(message.VersionsField[0], message.VersionsField[1], _minVersion, _maxVersion);
        }

        if (message.VersionsField.Length != 1)
            return HandshakeInitiatorResult.Failure(HandshakeError.Malformed, _minVersion, _maxVersion);
        byte chosen = message.VersionsField[0];
        if (chosen < _minVersion || chosen > _maxVersion)
            return HandshakeInitiatorResult.Failure(HandshakeError.Malformed, _minVersion, _maxVersion);

        ulong shared = _capabilities & message.Capabilities;
        if (_postQuantumPolicy == PostQuantumPolicy.Required && (shared & ProtocolV2.CapPq) == 0)
            return HandshakeInitiatorResult.Failure(HandshakeError.PostQuantumRequired, _minVersion, _maxVersion);

        if (!X25519KeyUtility.TryDeriveSharedSecret(_privateKey, message.EphemeralServerPublic, out byte[] dh))
            return HandshakeInitiatorResult.Failure(HandshakeError.InvalidEphemeralKey, _minVersion, _maxVersion);

        InitialKeyMaterial keys;
        try
        {
            keys = SessionKeySchedule.DeriveInitial(_psk, dh, _publicKey, message.EphemeralServerPublic, chosen, shared);
        }
        catch (CryptographicException)
        {
            return HandshakeInitiatorResult.Failure(HandshakeError.InvalidEphemeralKey, _minVersion, _maxVersion);
        }
        var session = Session.CreateFromKeys(
            message.SessionId, initiator: true, chosen, _capabilities, message.Capabilities, keys.ClientToServer, keys.ServerToClient, keys.Chain);
        return HandshakeInitiatorResult.Success(session, _minVersion, _maxVersion);
    }
}
