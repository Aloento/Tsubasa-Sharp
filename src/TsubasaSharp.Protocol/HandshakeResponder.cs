using System.Buffers.Binary;
using System.Security.Cryptography;
using TsubasaSharp.Crypto;

namespace TsubasaSharp.Protocol;

/// <summary>
/// Responder-side handshake state. It authenticates inits, rejects timestamp skew beyond
/// 120 seconds, remembers each accepted ephC for 240 seconds, negotiates the highest common
/// version and emits an authenticated sid=0 refusal when no version overlaps.
/// </summary>
public sealed class HandshakeResponder
{
    private readonly record struct EphemeralKey(ulong A, ulong B, ulong C, ulong D);

    private readonly byte[] _psk;
    private readonly byte _minVersion;
    private readonly byte _maxVersion;
    private readonly ulong _capabilities;
    private readonly TimeProvider _timeProvider;
    private readonly PostQuantumPolicy _postQuantumPolicy;
    private readonly Dictionary<EphemeralKey, long> _seen = new();
    private readonly object _seenGate = new();

    public HandshakeResponder(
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
        _minVersion = minVersion;
        _maxVersion = maxVersion;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public byte MinVersion => _minVersion;
    public byte MaxVersion => _maxVersion;
    public ulong Capabilities => _capabilities;
    public PostQuantumPolicy PostQuantumPolicy => _postQuantumPolicy;
    public int ReplayCacheCount { get { lock (_seenGate) return _seen.Count; } }

    public HandshakeAcceptResult Accept(ReadOnlySpan<byte> init, long? nowSeconds = null, HandshakeResponsePlan? plan = null)
    {
        long now = nowSeconds ?? _timeProvider.GetUtcNow().ToUnixTimeSeconds();
        var error = HandshakeCodec.TryParseInit(init, _psk, out var message);
        if (error != HandshakeError.None || message == null)
            return HandshakeAcceptResult.Failure(error == HandshakeError.None ? HandshakeError.Malformed : error, 0, 0, _minVersion, _maxVersion);

        if (!HandshakeCodec.IsTimestampWithinSkew(message.TimestampSeconds, now))
            return HandshakeAcceptResult.Failure(HandshakeError.StaleTimestamp, message.MinVersion, message.MaxVersion, _minVersion, _maxVersion);

        var key = new EphemeralKey(
            BinaryPrimitives.ReadUInt64LittleEndian(message.EphemeralClientPublic.AsSpan(0)),
            BinaryPrimitives.ReadUInt64LittleEndian(message.EphemeralClientPublic.AsSpan(8)),
            BinaryPrimitives.ReadUInt64LittleEndian(message.EphemeralClientPublic.AsSpan(16)),
            BinaryPrimitives.ReadUInt64LittleEndian(message.EphemeralClientPublic.AsSpan(24)));
        lock (_seenGate)
        {
            PruneSeen(now);
            if (_seen.ContainsKey(key))
                return HandshakeAcceptResult.Failure(HandshakeError.Replay, message.MinVersion, message.MaxVersion, _minVersion, _maxVersion);
            _seen[key] = now;
        }

        byte chosen = Math.Min(message.MaxVersion, _maxVersion);
        if (chosen < message.MinVersion || chosen < _minVersion)
        {
            byte[] refusalEph = plan?.RefusalEphemeralPublic ?? RandomBytes(32);
            if (refusalEph.Length != 32) throw new ArgumentException("RefusalEphemeralPublic must be 32 bytes", nameof(plan));
            byte[] nonce = ResolveNonce(plan);
            long timestamp = plan?.TimestampSeconds ?? now;
            int length = plan?.Length ?? RandomHandshakeLength();
            byte[] extra = plan?.ExtraFields ?? Array.Empty<byte>();
            byte[] refusal = HandshakeCodec.BuildRefusal(
                _psk, message.EphemeralClientPublic, refusalEph, nonce, timestamp,
                _minVersion, _maxVersion, _capabilities, length, extra);
            return HandshakeAcceptResult.Refusal(refusal, message.MinVersion, message.MaxVersion, _minVersion, _maxVersion);
        }

        if (_postQuantumPolicy == PostQuantumPolicy.Required && (message.Capabilities & ProtocolV2.CapPq) == 0)
            return HandshakeAcceptResult.Failure(HandshakeError.PostQuantumRequired, message.MinVersion, message.MaxVersion, _minVersion, _maxVersion);

        byte[] serverPrivate;
        byte[] serverPublic;
        if (plan?.ServerEphemeralPrivateKey != null)
        {
            serverPrivate = plan.ServerEphemeralPrivateKey.ToArray();
            if (serverPrivate.Length != 32) throw new ArgumentException("ServerEphemeralPrivateKey must be 32 bytes", nameof(plan));
            serverPublic = X25519KeyUtility.DerivePublicKey(serverPrivate);
        }
        else
        {
            serverPrivate = new byte[32];
            serverPublic = new byte[32];
            X25519Agreement.GenerateKeyPair(serverPrivate, serverPublic);
        }

        if (!X25519KeyUtility.TryDeriveSharedSecret(serverPrivate, message.EphemeralClientPublic, out byte[] dh))
            return HandshakeAcceptResult.Failure(HandshakeError.InvalidEphemeralKey, message.MinVersion, message.MaxVersion, _minVersion, _maxVersion);

        uint sessionId = plan?.SessionId ?? RandomSessionId();
        if (sessionId == 0) throw new ArgumentException("a normal response requires a non-zero SessionId", nameof(plan));
        byte[] responseNonce = ResolveNonce(plan);
        long responseTimestamp = plan?.TimestampSeconds ?? now;
        int responseLength = plan?.Length ?? RandomHandshakeLength();
        ulong shared = _capabilities & message.Capabilities;
        InitialKeyMaterial keys;
        try
        {
            keys = SessionKeySchedule.DeriveInitial(_psk, dh, message.EphemeralClientPublic, serverPublic, chosen, shared);
        }
        catch (CryptographicException)
        {
            return HandshakeAcceptResult.Failure(HandshakeError.InvalidEphemeralKey, message.MinVersion, message.MaxVersion, _minVersion, _maxVersion);
        }

        byte[] extraFields = plan?.ExtraFields ?? Array.Empty<byte>();
        byte[] response = HandshakeCodec.BuildResponse(
            _psk, message.EphemeralClientPublic, serverPublic, responseNonce, responseTimestamp,
            sessionId, chosen, _capabilities, responseLength, extraFields);
        var session = Session.CreateFromKeys(
            sessionId, initiator: false, chosen, _capabilities, message.Capabilities, keys.ClientToServer, keys.ServerToClient, keys.Chain);
        return HandshakeAcceptResult.Success(response, session, message.MinVersion, message.MaxVersion, _minVersion, _maxVersion);
    }

    private void PruneSeen(long now)
    {
        if (_seen.Count == 0) return;
        var expired = new List<EphemeralKey>();
        foreach (var pair in _seen)
        {
            if (now - pair.Value > ProtocolConstants.HandshakeReplayLifetimeSeconds) expired.Add(pair.Key);
        }
        foreach (var k in expired) _seen.Remove(k);
    }

    private static byte[] ResolveNonce(HandshakeResponsePlan? plan)
    {
        byte[] nonce = plan?.Nonce ?? RandomBytes(ProtocolConstants.NonceSize);
        if (nonce.Length != ProtocolConstants.NonceSize) throw new ArgumentException("Nonce must be 12 bytes", nameof(plan));
        return nonce.ToArray();
    }

    private static byte[] RandomBytes(int length)
    {
        var b = new byte[length];
        RandomNumberGenerator.Fill(b);
        return b;
    }

    private static int RandomHandshakeLength() =>
        RandomNumberGenerator.GetInt32(ProtocolConstants.HandshakeMinSize, ProtocolConstants.HandshakeMaxSendSize + 1);

    private static uint RandomSessionId()
    {
        Span<byte> b = stackalloc byte[4];
        while (true)
        {
            RandomNumberGenerator.Fill(b);
            uint sid = BinaryPrimitives.ReadUInt32BigEndian(b);
            if (sid != 0) return sid;
        }
    }
}
