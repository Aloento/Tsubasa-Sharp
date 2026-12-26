using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using TsubasaSharp.Crypto;
using TsubasaSharp.Protocol;

namespace TsubasaSharp.FakeTcp;

/// <summary>
/// Responder for the TLS 1.3 shaped hybrid fake-TCP handshake. It authenticates
/// the PSK-bound hybrid init, rejects stale timestamps and replayed ephemerals,
/// and returns a TLS flight whose first application-data record carries the
/// PSK-authenticated hybrid reply. No TLS library or record keys are involved.
/// </summary>
public sealed class TlsLookServer
{
    private static readonly byte[] InitKeyLabel = Encoding.ASCII.GetBytes("tsubasa-hybrid-v1|init|");
    private static readonly byte[] ReplyKeyLabel = Encoding.ASCII.GetBytes("tsubasa-hybrid-v1|reply|");
    private const int ServerHelloRecordLength = 1215;
    private const int TicketExtensionLength = 6;
    private const int MaxReplayAgeSeconds = 240;
    private const int MaxClockSkewSeconds = 120;

    private readonly object _gate = new();
    private readonly byte[][] _keys;
    private readonly ulong _capabilities;
    private readonly byte _minVersion;
    private readonly byte _maxVersion;
    private readonly Func<int, bool>? _refuseKey;
    private readonly Func<uint, bool>? _here;
    private readonly TimeProvider _timeProvider;
    private readonly Dictionary<string, List<TlsLookFlight>> _flights = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _seen = new(StringComparer.Ordinal);

    public TlsLookServer(TlsLookServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.PreSharedKeys);
        if (options.MinVersion < ProtocolV2.MinVersion || options.MaxVersion < options.MinVersion)
            throw new ArgumentOutOfRangeException(nameof(options), "invalid protocol version range");
        _keys = new byte[options.PreSharedKeys.Count][];
        for (int i = 0; i < _keys.Length; i++)
        {
            byte[]? key = options.PreSharedKeys[i];
            if (key is null || key.Length != ProtocolV2.PskSize)
                throw new ArgumentException("every PSK must be 32 bytes", nameof(options));
            _keys[i] = key.ToArray();
        }
        _capabilities = options.Capabilities;
        _minVersion = options.MinVersion;
        _maxVersion = options.MaxVersion;
        _refuseKey = options.RefuseKey;
        _here = options.Here;
        _timeProvider = options.TimeProvider ?? TimeProvider.System;
    }

    public TimeProvider TimeProvider => _timeProvider;

    /// <summary>Installs, replaces or (with null/empty) removes a site answer shape.</summary>
    public void SetFlights(string name, IReadOnlyList<TlsLookFlight>? flights)
    {
        ArgumentNullException.ThrowIfNull(name);
        List<TlsLookFlight>? copy = null;
        if (flights is not null && flights.Count > 0)
        {
            copy = new List<TlsLookFlight>(flights.Count);
            foreach (TlsLookFlight? flight in flights)
            {
                if (flight is null || flight.Records is null || flight.Records.Count == 0)
                    throw new ArgumentException("every flight shape needs at least one record", nameof(flights));
                int[] recordSizes = new int[flight.Records.Count];
                for (int i = 0; i < recordSizes.Length; i++)
                {
                    int size = flight.Records[i];
                    if (size <= 0 || size > TlsLookWire.RecordMaxCipher)
                        throw new ArgumentOutOfRangeException(nameof(flights), "record size is outside the TLS record bound");
                    recordSizes[i] = size;
                }
                copy.Add(new TlsLookFlight(flight.Suite, recordSizes));
            }
        }
        lock (_gate)
        {
            if (copy is null) _flights.Remove(name);
            else _flights[name] = copy;
        }
    }

    /// <summary>
    /// Offers exactly one complete ClientHello record. Ignored means no reply is
    /// safe (not ours, invalid authentication, stale, replay, malformed hybrid key).
    /// Answered may carry a NoCommonVersion error in the authenticated reply or a
    /// session for its key. Refused means a configured key gets no reply.
    /// </summary>
    public TlsLookServerResult AcceptClientHello(ReadOnlySpan<byte> clientHelloRecord)
    {
        lock (_gate) return AcceptClientHelloLocked(clientHelloRecord);
    }

    private TlsLookServerResult AcceptClientHelloLocked(ReadOnlySpan<byte> record)
    {
        if (!TlsLookWire.TryCutRecord(record, out byte recordType, out ReadOnlySpan<byte> body, out ReadOnlySpan<byte> trailing) ||
            recordType != TlsLookWire.ContentTypeHandshake || trailing.Length != 0)
            return Ignored(TlsLookHandshakeError.NotOurs);
        if (body.Length < 4 || body[0] != 1) return Ignored(TlsLookHandshakeError.NotOurs);
        int messageLength = (body[1] << 16) | (body[2] << 8) | body[3];
        if (4 + messageLength != body.Length) return Ignored(TlsLookHandshakeError.NotOurs);
        if (!TlsLookWire.TryParseClientHello(body, out TlsLookClientHello? hello) || hello is null)
            return Ignored(TlsLookHandshakeError.NotOurs);
        if (hello.SessionId.Length != 32) return Ignored(TlsLookHandshakeError.NotOurs);
        if (!TlsLookWire.TryExtractHybridInit(hello, out byte[] ephClient, out byte[] kemKey, out byte[] nonce, out byte[] sealedBytes))
            return Ignored(TlsLookHandshakeError.NotOurs);
        ushort suite = ChooseSuite(hello.CipherSuites);
        if (suite == 0) return Ignored(TlsLookHandshakeError.NotOurs);
        string serverName = TlsLookWire.ServerName(hello);
        bool returns = TlsLookWire.ExtensionData(hello, TlsLookWire.ExtensionPreSharedKey) is not null;
        int helloLength = ServerHelloRecordLength + (returns ? TicketExtensionLength : 0);
        int frontLength = helloLength + TlsLookWire.RecordHeaderLength + 1;
        List<int> sizes = new() { RandomNumberGenerator.GetInt32(TlsLookWire.TlsFlightMin, TlsLookWire.TlsFlightMax + 1) };
        int replyRecordIndex = 0;
        int replyRoom = 0;
        if (returns)
        {
            sizes =
            [
                RandomNumberGenerator.GetInt32(TlsLookWire.TlsAgainMin, TlsLookWire.TlsAgainMax + 1),
                TlsLookWire.FinishedLength(suite),
            ];
        }
        else if (_flights.TryGetValue(serverName, out List<TlsLookFlight>? shapes) && shapes.Count > 0)
        {
            TlsLookFlight shape = shapes[0];
            if (TlsLookWire.IsTls13Suite(shape.Suite) && hello.CipherSuites.Contains(shape.Suite)) suite = shape.Suite;
            int offset = frontLength;
            for (int i = 0; i < shape.Records.Count; i++)
            {
                int size = shape.Records[i];
                offset += TlsLookWire.RecordHeaderLength;
                int room = Math.Min(size, TlsLookWire.SegmentLength - offset);
                if (room >= TlsLookWire.ReplyMin)
                {
                    sizes = new List<int>(shape.Records);
                    replyRecordIndex = i;
                    replyRoom = room;
                    break;
                }
                offset += size;
            }
        }
        if (replyRoom == 0)
            replyRoom = Math.Min(sizes[0], TlsLookWire.SegmentLength - frontLength - TlsLookWire.RecordHeaderLength);
        int replySealedLength = replyRoom - TlsLookWire.NonceLength;
        if (replySealedLength < TlsLookWire.HybridReplyMin) return Ignored(TlsLookHandshakeError.ShortPacket);

        byte[] associatedData = TlsLookWire.Concat(ephClient, kemKey);
        byte[]? plaintext = null;
        int keyIndex = -1;
        for (int i = 0; i < _keys.Length; i++)
        {
            byte[] initKey = TlsLookWire.HandshakeKey(_keys[i], InitKeyLabel, ephClient);
            try
            {
                int cipherLength = sealedBytes.Length - TlsLookWire.TagLength;
                byte[] candidate = new byte[cipherLength];
                using AesGcm aes = new(initKey, TlsLookWire.TagLength);
                aes.Decrypt(nonce, sealedBytes.AsSpan(0, cipherLength), sealedBytes.AsSpan(cipherLength), candidate, associatedData);
                plaintext = candidate;
                keyIndex = i;
                break;
            }
            catch (CryptographicException) { }
            finally { CryptographicOperations.ZeroMemory(initKey); }
        }
        if (plaintext is null || keyIndex < 0) return Ignored(TlsLookHandshakeError.AuthFailed);
        try
        {
            byte[] psk = _keys[keyIndex];
            if (plaintext.Length < 8) return Ignored(TlsLookHandshakeError.Malformed);
            ulong rawTimestamp = BinaryPrimitives.ReadUInt64BigEndian(plaintext);
            if (rawTimestamp > long.MaxValue) return Ignored(TlsLookHandshakeError.StaleTimestamp);
            long timestamp = (long)rawTimestamp;
            long now = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
            if (timestamp < now - MaxClockSkewSeconds || timestamp > now + MaxClockSkewSeconds)
                return Ignored(TlsLookHandshakeError.StaleTimestamp);
            if (!TlsLookWire.TryParseFields(plaintext.AsSpan(8), out byte[]? versions, out ulong peerCapabilities) ||
                versions is null || versions.Length != 2 || versions[0] > versions[1])
                return Ignored(TlsLookHandshakeError.Malformed);
            string replayKey = Convert.ToHexString(ephClient.AsSpan(0, 32));
            List<string>? expired = null;
            foreach (KeyValuePair<string, long> pair in _seen)
                if (now - pair.Value > MaxReplayAgeSeconds) (expired ??= new()).Add(pair.Key);
            if (expired is not null) foreach (string key in expired) _seen.Remove(key);
            if (_seen.ContainsKey(replayKey)) return Ignored(TlsLookHandshakeError.Replay);
            _seen[replayKey] = now;
            byte version = (byte)Math.Min(versions[1], _maxVersion);
            if (version < versions[0] || version < _minVersion)
            {
                byte[] randomServer = RandomBytes(32);
                byte[] randomCipher = RandomBytes(TlsLookWire.HybridKemCipherSize);
                (byte[] nonce0, byte[] sealed0) = BuildReply(psk, ephClient, randomServer, randomCipher, now,
                    0, [_minVersion, _maxVersion], null, replySealedLength);
                if (_refuseKey?.Invoke(keyIndex) == true) return Refused(keyIndex);
                List<byte[]> refusalSegments = BuildFlight(hello.SessionId, suite, randomCipher, randomServer, returns,
                    sizes, replyRecordIndex, nonce0, sealed0, helloLength);
                TlsLookServerAnswer answer = new(refusalSegments, null, keyIndex, null, serverName, TlsLookHandshakeError.NoCommonVersion);
                return new(TlsLookServerVerdict.Answered, answer, TlsLookHandshakeError.NoCommonVersion, keyIndex);
            }

            MlKemEncapsulationResult kem;
            try { kem = MlKem768.Encapsulate(kemKey); }
            catch (CryptographicException) { return Ignored(TlsLookHandshakeError.Malformed); }
            byte[] serverPrivate = new byte[32];
            byte[] ephServer = new byte[32];
            X25519Agreement.GenerateKeyPair(serverPrivate, ephServer);
            byte[] dh;
            try { dh = X25519Agreement.DeriveSharedSecret(serverPrivate, ephClient); }
            catch (CryptographicException) { return Ignored(TlsLookHandshakeError.CryptoFailed); }
            uint sessionId = RandomSessionId();
            Session? session = null;
            try
            {
                session = TlsLookClientHandshake.CreateHybridSession(psk, dh, ephClient, ephServer, sessionId,
                    initiator: false, version, _capabilities, peerCapabilities, kem.SharedSecret, kemKey, kem.Ciphertext);
            }
            catch (CryptographicException) { return Ignored(TlsLookHandshakeError.CryptoFailed); }
            finally { CryptographicOperations.ZeroMemory(dh); CryptographicOperations.ZeroMemory(serverPrivate); }
            TlsLookPathJoin? path = TlsLookWire.ReadPathField(plaintext.AsSpan(8));
            byte[]? here = null;
            if (path is not null && path.Back)
            {
                bool exists = _here is null || _here(sessionId);
                here = [(byte)(exists ? 1 : 0)];
            }
            (byte[] replyNonce, byte[] replySealed) = BuildReply(psk, ephClient, ephServer, kem.Ciphertext, now,
                sessionId, [version], here, replySealedLength);
            if (_refuseKey?.Invoke(keyIndex) == true)
            {
                session.Dispose();
                return Refused(keyIndex);
            }
            List<byte[]> segments;
            try
            {
                segments = BuildFlight(hello.SessionId, suite, kem.Ciphertext, ephServer, returns,
                    sizes, replyRecordIndex, replyNonce, replySealed, helloLength);
            }
            catch
            {
                session.Dispose();
                throw;
            }
            TlsLookServerAnswer success = new(segments, session, keyIndex, path, serverName, TlsLookHandshakeError.None);
            return new(TlsLookServerVerdict.Answered, success, TlsLookHandshakeError.None, keyIndex);
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    private static ushort ChooseSuite(List<ushort> offered)
    {
        if (offered.Contains(TlsLookWire.SuiteAes128GcmSha256)) return TlsLookWire.SuiteAes128GcmSha256;
        if (offered.Contains(TlsLookWire.SuiteAes256GcmSha384)) return TlsLookWire.SuiteAes256GcmSha384;
        if (offered.Contains(TlsLookWire.SuiteChaCha20Poly1305Sha256)) return TlsLookWire.SuiteChaCha20Poly1305Sha256;
        return 0;
    }

    private (byte[] Nonce, byte[] Sealed) BuildReply(
        byte[] psk, byte[] ephClient, byte[] ephServer, byte[] kemCipher, long now,
        uint sessionId, ReadOnlySpan<byte> versions, byte[]? here, int sealedLength)
    {
        int plaintextLength = sealedLength - TlsLookWire.TagLength;
        if (plaintextLength < 28) throw new ArgumentException("reply is too short", nameof(sealedLength));
        byte[] plaintext = new byte[plaintextLength];
        BinaryPrimitives.WriteUInt64BigEndian(plaintext, (ulong)now);
        BinaryPrimitives.WriteUInt32BigEndian(plaintext.AsSpan(8), sessionId);
        TlsLookWire.WriteFields(plaintext.AsSpan(12), versions, _capabilities);
        int hereOffset = 12 + 2 + versions.Length + 2 + 8;
        if (here is not null && plaintextLength >= hereOffset + 3)
        {
            plaintext[hereOffset] = 4;
            plaintext[hereOffset + 1] = 1;
            plaintext[hereOffset + 2] = here[0];
        }
        byte[] nonce = RandomBytes(TlsLookWire.NonceLength);
        byte[] sealedBytes = new byte[sealedLength];
        byte[] replyKey = TlsLookWire.HandshakeKey(psk, ReplyKeyLabel, TlsLookWire.Concat(ephClient, ephServer));
        try
        {
            using AesGcm aes = new(replyKey, TlsLookWire.TagLength);
            aes.Encrypt(nonce, plaintext, sealedBytes.AsSpan(0, plaintextLength),
                sealedBytes.AsSpan(plaintextLength, TlsLookWire.TagLength), TlsLookWire.Concat(ephServer, kemCipher));
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); CryptographicOperations.ZeroMemory(replyKey); }
        return (nonce, sealedBytes);
    }

    private static List<byte[]> BuildFlight(
        byte[] clientSessionId, ushort suite, byte[] kemCipher, byte[] ephServer, bool returns,
        IReadOnlyList<int> sizes, int replyRecordIndex, byte[] replyNonce, byte[] replySealed, int expectedHelloLength)
    {
        byte[] keyExchange = TlsLookWire.Concat(kemCipher, ephServer);
        byte[] serverHello = TlsLookWire.BuildServerHelloMessage(RandomBytes(32), clientSessionId, suite, keyExchange, returns);
        byte[] serverHelloRecord = TlsLookWire.BuildServerHelloRecord(serverHello);
        if (serverHelloRecord.Length != expectedHelloLength) throw new InvalidOperationException("ServerHello layout mismatch");
        List<byte[]> records = new()
        {
            serverHelloRecord,
            TlsLookWire.BuildRecord(TlsLookWire.ContentTypeChangeCipherSpec, 0x0303, [1]),
        };
        for (int i = 0; i < sizes.Count; i++)
        {
            byte[] recordBody = RandomBytes(sizes[i]);
            if (i == replyRecordIndex)
            {
                if (replyNonce.Length + replySealed.Length > recordBody.Length)
                    throw new InvalidOperationException("reply does not fit its record");
                replyNonce.CopyTo(recordBody, 0);
                replySealed.CopyTo(recordBody, replyNonce.Length);
            }
            records.Add(TlsLookWire.BuildRecord(TlsLookWire.ContentTypeApplicationData, 0x0303, recordBody));
        }
        return TlsLookWire.CutSegments(TlsLookWire.Concat(records.ToArray()));
    }

    private static byte[] RandomBytes(int length)
    {
        byte[] bytes = new byte[length];
        RandomNumberGenerator.Fill(bytes);
        return bytes;
    }

    private static uint RandomSessionId()
    {
        Span<byte> value = stackalloc byte[4];
        uint sessionId;
        do
        {
            RandomNumberGenerator.Fill(value);
            sessionId = BinaryPrimitives.ReadUInt32BigEndian(value);
        } while (sessionId == 0);
        return sessionId;
    }

    private static TlsLookServerResult Ignored(TlsLookHandshakeError error) =>
        new(TlsLookServerVerdict.Ignored, null, error, -1);

    private static TlsLookServerResult Refused(int keyIndex) =>
        new(TlsLookServerVerdict.Refused, null, TlsLookHandshakeError.RefusedKey, keyIndex);
}
