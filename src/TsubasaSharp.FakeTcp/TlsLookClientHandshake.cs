using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using TsubasaSharp.Crypto;
using TsubasaSharp.Protocol;

namespace TsubasaSharp.FakeTcp;

/// <summary>
/// Client side of the latest upstream TLS 1.3 shaped hybrid fake-TCP handshake.
/// The ClientHello carries a one-round-trip X25519 + ML-KEM-768 authenticated
/// init inside Boring-style ECH; the reply authenticates under the PSK before
/// any state is accepted. This is a datagram carrier look, not a TLS stack.
/// </summary>
public sealed class TlsLookClientHandshake
{
    private static readonly byte[] InitKeyLabel = Encoding.ASCII.GetBytes("tsubasa-hybrid-v1|init|");
    private static readonly byte[] ReplyKeyLabel = Encoding.ASCII.GetBytes("tsubasa-hybrid-v1|reply|");

    private readonly byte[] _psk;
    private readonly TlsLookClientOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly string _serverName;
    private readonly byte[] _x25519Private;
    private readonly byte[] _x25519Public;
    private readonly byte[] _kemKey;
    private readonly MlKem768KeyPair _kem;
    private readonly byte[][] _hello;
    private readonly HashSet<ushort> _clientExtensions;
    private readonly HashSet<ushort> _offeredGroups;
    private Session? _session;
    private ushort? _suite;
    private bool _gone;
    private bool _failed;
    private TlsLookHandshakeError _lastError;

    public TlsLookClientHandshake(ReadOnlySpan<byte> psk, string serverName, TlsLookClientOptions? options = null)
    {
        if (psk.Length != ProtocolV2.PskSize) throw new ArgumentException("PSK must be 32 bytes", nameof(psk));
        if (string.IsNullOrWhiteSpace(serverName)) throw new ArgumentException("server name is required", nameof(serverName));
        _options = options ?? new TlsLookClientOptions();
        if (_options.MinVersion < ProtocolV2.MinVersion || _options.MaxVersion < _options.MinVersion)
            throw new ArgumentOutOfRangeException(nameof(options), "invalid protocol version range");
        if (_options.EchPayloadLength is not (144 or 176 or 208 or 240))
            throw new ArgumentOutOfRangeException(nameof(options), "ECH payload length must be 144, 176, 208 or 240");
        if (_options.TicketLength is < 0 or > 60000)
            throw new ArgumentOutOfRangeException(nameof(options), "ticket length must fit a TLS extension");
        _timeProvider = _options.TimeProvider ?? TimeProvider.System;
        _serverName = serverName;
        byte[] serverNameBytes = Encoding.ASCII.GetBytes(serverName);
        if (serverNameBytes.Length > ushort.MaxValue - 3) throw new ArgumentOutOfRangeException(nameof(serverName));
        _psk = psk.ToArray();
        _x25519Private = new byte[32];
        _x25519Public = new byte[32];
        X25519Agreement.GenerateKeyPair(_x25519Private, _x25519Public);
        _kem = MlKem768.GenerateKeyPair();
        _kemKey = _kem.EncapsulationKey;
        _clientExtensions = new();
        _offeredGroups = new();
        byte[] record = BuildHelloRecord(serverNameBytes);
        _hello = TlsLookWire.CutSegments(record).ToArray();
        if (_hello.Length == 0) throw new InvalidOperationException("client hello produced no segments");
    }

    /// <summary>The ClientHello record cut at 1400 bytes per TCP segment; copies are returned.</summary>
    public IReadOnlyList<byte[]> Hello => Array.ConvertAll(_hello, static segment => segment.ToArray());

    public bool IsCompleted => _session is not null;
    public bool Gone => _gone;
    public ushort? NegotiatedSuite => _suite;
    public Session? Session => _session;

    /// <summary>
    /// Offers one segment of the server flight. A later segment, a stray, a forged
    /// reply or a non-TLS record is Ignored. An authenticated refusal, stale or
    /// malformed reply is Failed. Only a session-producing reply is Completed.
    /// </summary>
    public TlsLookClientResult Receive(ReadOnlySpan<byte> segment)
    {
        if (_session is not null) return new(TlsLookClientVerdict.Failed, null, TlsLookHandshakeError.InvalidState);
        if (_failed) return new(TlsLookClientVerdict.Failed, null, _lastError);
        if (!TlsLookWire.TryCutRecord(segment, out byte type, out ReadOnlySpan<byte> body, out ReadOnlySpan<byte> rest) ||
            type != TlsLookWire.ContentTypeHandshake)
            return Ignore(TlsLookHandshakeError.None);
        if (!TlsLookWire.TryParseServerHello(body, out TlsLookServerHello? hello) || hello is null)
            return Ignore(TlsLookHandshakeError.NotOurs);
        if (!CheckServerHello(hello)) return Ignore(TlsLookHandshakeError.NotOurs);
        if (!TryGetHybridShare(hello, out byte[] serverShare)) return Ignore(TlsLookHandshakeError.NotOurs);
        byte[] kemCipher = serverShare[..TlsLookWire.HybridKemCipherSize];
        byte[] ephServer = serverShare[TlsLookWire.HybridKemCipherSize..];
        while (rest.Length > TlsLookWire.RecordHeaderLength)
        {
            byte recordType = rest[0];
            if (rest[1] != 3) return Ignore(TlsLookHandshakeError.NotOurs);
            int recordLength = BinaryPrimitives.ReadUInt16BigEndian(rest.Slice(3, 2));
            if (recordLength == 0) return Ignore(TlsLookHandshakeError.NotOurs);
            int bodyLength = Math.Min(rest.Length - TlsLookWire.RecordHeaderLength, recordLength);
            ReadOnlySpan<byte> appBody = rest.Slice(TlsLookWire.RecordHeaderLength, bodyLength);
            rest = rest[(TlsLookWire.RecordHeaderLength + bodyLength)..];
            if (recordType != TlsLookWire.ContentTypeApplicationData || bodyLength < TlsLookWire.ReplyMin) continue;
            TlsLookHandshakeError error = FinishReply(hello, ephServer, kemCipher, appBody);
            if (error == TlsLookHandshakeError.None)
                return new(TlsLookClientVerdict.Completed, _session, TlsLookHandshakeError.None);
            if (error is TlsLookHandshakeError.AuthFailed or TlsLookHandshakeError.ShortPacket) continue;
            _failed = true;
            _lastError = error;
            return new(TlsLookClientVerdict.Failed, null, error);
        }
        return Ignore(TlsLookHandshakeError.None);
    }

    private TlsLookClientResult Ignore(TlsLookHandshakeError error) =>
        new(TlsLookClientVerdict.Ignored, null, error);

    /// <summary>Client post-handshake CCS and Finished-sized application-data record (one segment).</summary>
    public byte[] Finished()
    {
        if (_session is null || _suite is null) throw new InvalidOperationException("the handshake has not completed");
        byte[] ccs = TlsLookWire.BuildRecord(TlsLookWire.ContentTypeChangeCipherSpec, 0x0303, [1]);
        byte[] finished = new byte[TlsLookWire.FinishedLength(_suite.Value)];
        RandomNumberGenerator.Fill(finished);
        byte[] record = TlsLookWire.BuildRecord(TlsLookWire.ContentTypeApplicationData, 0x0303, finished);
        return TlsLookWire.Concat(ccs, record);
    }

    private byte[] BuildHelloRecord(byte[] serverNameBytes)
    {
        byte[] random = RandomBytes(32);
        byte[] sessionId = RandomBytes(32);
        _offeredSessionId = sessionId;
        byte[] enc = RandomBytes(32);
        byte[] nonce = RandomBytes(TlsLookWire.NonceLength);
        int payloadLength = _options.EchPayloadLength;
        int sealedLength = payloadLength - TlsLookWire.NonceLength;
        int plaintextLength = sealedLength - TlsLookWire.TagLength;
        byte[] plaintext = new byte[plaintextLength];
        BinaryPrimitives.WriteUInt64BigEndian(plaintext, (ulong)_timeProvider.GetUtcNow().ToUnixTimeSeconds());
        ReadOnlySpan<byte> versions = [_options.MinVersion, _options.MaxVersion];
        TlsLookWire.WriteFields(plaintext.AsSpan(8), versions, _options.Capabilities);
        if (_options.Path is not null) TlsLookWire.WritePathField(plaintext.AsSpan(22), _options.Path);
        byte[] initKey = TlsLookWire.HandshakeKey(_psk, InitKeyLabel, _x25519Public);
        byte[] sealedBytes = new byte[sealedLength];
        try
        {
            using AesGcm aes = new(initKey, TlsLookWire.TagLength);
            aes.Encrypt(nonce, plaintext, sealedBytes.AsSpan(0, plaintextLength),
                sealedBytes.AsSpan(plaintextLength, TlsLookWire.TagLength), TlsLookWire.Concat(_x25519Public, _kemKey));
        }
        finally { CryptographicOperations.ZeroMemory(initKey); CryptographicOperations.ZeroMemory(plaintext); }
        byte[] echPayload = TlsLookWire.Concat(nonce, sealedBytes);
        byte[] ech = BuildEchExtension(RandomBytes(1)[0], enc, echPayload);
        List<TlsLookExtension> extensions = new();
        Add(extensions, TlsLookWire.ExtensionServerName, BuildServerName(serverNameBytes));
        Add(extensions, 23, []); // extended_master_secret
        Add(extensions, 0xff01, [0]); // renegotiation_info
        TlsLookWriter groups = new();
        groups.Vec16([0x11, 0xec, 0x00, 0x1d, 0x00, 0x17, 0x00, 0x18]);
        Add(extensions, TlsLookWire.ExtensionSupportedGroups, groups.ToArray());
        Add(extensions, 11, [1, 0]); // ec_point_formats uncompressed
        TlsLookWriter shares = new();
        TlsLookWriter shareEntries = new();
        shareEntries.U16(TlsLookWire.GroupX25519MlKem768);
        shareEntries.Vec16(TlsLookWire.Concat(_kemKey, _x25519Public));
        shareEntries.U16(TlsLookWire.GroupX25519);
        shareEntries.Vec16(_x25519Public);
        shares.Vec16(shareEntries.ToArray());
        Add(extensions, TlsLookWire.ExtensionKeyShare, shares.ToArray());
        _offeredGroups.Add(TlsLookWire.GroupX25519MlKem768);
        _offeredGroups.Add(TlsLookWire.GroupX25519);
        Add(extensions, 35, []); // session_ticket
        Add(extensions, TlsLookWire.ExtensionSupportedVersions, [4, 0x03, 0x04, 0x03, 0x03]);
        Add(extensions, TlsLookWire.ExtensionPskKeyExchangeModes, [1, 1]);
        byte[] signatures = new byte[]
        {
            0x04, 0x03, 0x08, 0x04, 0x04, 0x01, 0x05, 0x03,
            0x08, 0x05, 0x05, 0x01, 0x08, 0x06, 0x06, 0x01,
        };
        TlsLookWriter sigWriter = new();
        sigWriter.Vec16(signatures);
        Add(extensions, TlsLookWire.ExtensionSignatureAlgorithms, sigWriter.ToArray());
        TlsLookWriter alpn = new();
        alpn.Vec8("h2"u8);
        alpn.Vec8("http/1.1"u8);
        TlsLookWriter alpnList = new();
        alpnList.Vec16(alpn.ToArray());
        Add(extensions, TlsLookWire.ExtensionAlpn, alpnList.ToArray());
        Add(extensions, 5, [1, 0, 0, 0, 0]); // status_request
        Add(extensions, 18, []); // signed_certificate_timestamp
        Add(extensions, TlsLookWire.ExtensionEncryptedClientHello, ech);
        if (_options.TicketLength is int ticketLength)
        {
            byte[] ticket = RandomBytes(ticketLength);
            TlsLookWriter pskData = new();
            pskData.U16((ushort)(2 + ticket.Length + 4));
            pskData.U16((ushort)ticket.Length);
            pskData.Bytes(ticket);
            pskData.Bytes(RandomBytes(4)); // obfuscated_ticket_age
            pskData.U16(1 + 32);
            pskData.U8(32);
            pskData.Bytes(RandomBytes(32)); // binder is an opaque random placeholder
            Add(extensions, TlsLookWire.ExtensionPreSharedKey, pskData.ToArray());
        }
        TlsLookWriter body = new();
        body.U16(0x0303);
        body.Bytes(random);
        body.Vec8(sessionId);
        TlsLookWriter suites = new();
        suites.U16(TlsLookWire.SuiteAes128GcmSha256);
        suites.U16(TlsLookWire.SuiteAes256GcmSha384);
        suites.U16(TlsLookWire.SuiteChaCha20Poly1305Sha256);
        suites.U16(0xc02b); suites.U16(0xc02f); suites.U16(0xc02c); suites.U16(0xc030);
        suites.U16(0xcca9); suites.U16(0xcca8); suites.U16(0xc013); suites.U16(0xc014);
        suites.U16(0x009c); suites.U16(0x009d); suites.U16(0x002f); suites.U16(0x0035);
        body.Vec16(suites.ToArray());
        body.Vec8([0]);
        TlsLookWriter extBytes = new();
        foreach (TlsLookExtension extension in extensions)
        {
            extBytes.U16(extension.Type);
            extBytes.Vec16(extension.Data);
            _clientExtensions.Add(extension.Type);
        }
        body.Vec16(extBytes.ToArray());
        byte[] hello = TlsLookWire.BuildHandshakeMessage(1, body.ToArray());
        return TlsLookWire.BuildRecord(TlsLookWire.ContentTypeHandshake, 0x0301, hello);
    }

    private static void Add(List<TlsLookExtension> extensions, ushort type, byte[] data) =>
        extensions.Add(new TlsLookExtension(type, data));

    private static byte[] BuildServerName(byte[] name)
    {
        TlsLookWriter list = new();
        list.U8(0);
        list.Vec16(name);
        TlsLookWriter data = new();
        data.Vec16(list.ToArray());
        return data.ToArray();
    }

    private static byte[] BuildEchExtension(byte configId, byte[] enc, byte[] payload)
    {
        TlsLookWriter writer = new();
        writer.U8(0);
        writer.U16(0x0001); // ECH version
        writer.U16(0x0001); // marker; upstream writes no public-name bytes after it
        writer.U8(configId);
        writer.Vec16(enc);
        writer.Vec16(payload);
        return writer.ToArray();
    }

    private static byte[] RandomBytes(int length)
    {
        byte[] bytes = new byte[length];
        if (length > 0) RandomNumberGenerator.Fill(bytes);
        return bytes;
    }

    private bool CheckServerHello(TlsLookServerHello hello)
    {
        if (!hello.SessionId.AsSpan().SequenceEqual(_offeredSessionId)) return false;
        if (hello.Suite is not (TlsLookWire.SuiteAes128GcmSha256 or TlsLookWire.SuiteAes256GcmSha384 or TlsLookWire.SuiteChaCha20Poly1305Sha256)) return false;
        byte[]? selectedVersion = TlsLookWire.ExtensionData(hello, TlsLookWire.ExtensionSupportedVersions);
        if (selectedVersion is null || selectedVersion.Length != 2 || BinaryPrimitives.ReadUInt16BigEndian(selectedVersion) != TlsLookWire.Tls13) return false;
        if (!TryGetServerShare(hello, out _, out ushort group) || group != TlsLookWire.GroupX25519MlKem768) return false;
        if (!_offeredGroups.Contains(group)) return false;
        HashSet<ushort> seen = new();
        foreach (TlsLookExtension extension in hello.Extensions)
        {
            if (!seen.Add(extension.Type) || !_clientExtensions.Contains(extension.Type)) return false;
        }
        return true;
    }

    private byte[] _offeredSessionId = [];

    private static bool TryGetServerShare(TlsLookServerHello hello, out byte[]? key, out ushort group)
    {
        key = null; group = 0;
        byte[]? data = TlsLookWire.ExtensionData(hello, TlsLookWire.ExtensionKeyShare);
        if (data is null || data.Length < 4) return false;
        int length = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(2, 2));
        if (length != data.Length - 4) return false;
        group = BinaryPrimitives.ReadUInt16BigEndian(data);
        key = data[4..];
        return true;
    }

    private bool TryGetHybridShare(TlsLookServerHello hello, out byte[] share)
    {
        share = [];
        if (!TryGetServerShare(hello, out byte[]? key, out ushort group) || key is null ||
            group != TlsLookWire.GroupX25519MlKem768 || key.Length != TlsLookWire.HybridServerShareLength) return false;
        share = key;
        return true;
    }

    private TlsLookHandshakeError FinishReply(TlsLookServerHello hello, byte[] ephServer, byte[] kemCipher, ReadOnlySpan<byte> body)
    {
        if (body.Length < TlsLookWire.ReplyMin || ephServer.Length != 32 || kemCipher.Length != TlsLookWire.HybridKemCipherSize)
            return TlsLookHandshakeError.ShortPacket;
        ReadOnlySpan<byte> nonce = body[..TlsLookWire.NonceLength];
        ReadOnlySpan<byte> sealedBytes = body[TlsLookWire.NonceLength..];
        if (sealedBytes.Length < TlsLookWire.HybridReplyMin) return TlsLookHandshakeError.ShortPacket;
        byte[] replyKey = TlsLookWire.HandshakeKey(_psk, ReplyKeyLabel, TlsLookWire.Concat(_x25519Public, ephServer));
        int cipherLength = sealedBytes.Length - TlsLookWire.TagLength;
        byte[] plaintext = new byte[cipherLength];
        bool opened = false;
        try
        {
            using AesGcm aes = new(replyKey, TlsLookWire.TagLength);
            aes.Decrypt(nonce, sealedBytes[..cipherLength], sealedBytes[cipherLength..], plaintext,
                TlsLookWire.Concat(ephServer, kemCipher));
            opened = true;
        }
        catch (CryptographicException) { }
        finally { CryptographicOperations.ZeroMemory(replyKey); }
        if (!opened) return TlsLookHandshakeError.AuthFailed;
        try
        {
            ulong rawTimestamp = BinaryPrimitives.ReadUInt64BigEndian(plaintext);
            if (rawTimestamp > long.MaxValue) return TlsLookHandshakeError.StaleTimestamp;
            long timestamp = (long)rawTimestamp;
            long now = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
            if (timestamp < now - 120 || timestamp > now + 120) return TlsLookHandshakeError.StaleTimestamp;
            uint sessionId = BinaryPrimitives.ReadUInt32BigEndian(plaintext.AsSpan(8));
            if (!TlsLookWire.TryParseFields(plaintext.AsSpan(12), out byte[]? versions, out ulong peerCaps))
                return TlsLookHandshakeError.Malformed;
            if (sessionId == 0)
                return versions?.Length == 2 ? TlsLookHandshakeError.NoCommonVersion : TlsLookHandshakeError.Malformed;
            if (versions is null || versions.Length != 1 || versions[0] < _options.MinVersion || versions[0] > _options.MaxVersion)
                return TlsLookHandshakeError.Malformed;
            bool gone = false;
            byte[]? here = TlsLookWire.FindField(plaintext.AsSpan(12), 4);
            if (here is [0]) gone = true;
            byte version = versions[0];
            byte[] dh;
            try { dh = X25519Agreement.DeriveSharedSecret(_x25519Private, ephServer); }
            catch (CryptographicException) { return TlsLookHandshakeError.CryptoFailed; }
            byte[] kemShared;
            try { kemShared = _kem.Decapsulate(kemCipher); }
            catch (CryptographicException) { return TlsLookHandshakeError.AuthFailed; }
            Session session = CreateHybridSession(_psk, dh, _x25519Public, ephServer, sessionId, initiator: true,
                version, _options.Capabilities, peerCaps, kemShared, _kemKey, kemCipher);
            CryptographicOperations.ZeroMemory(dh);
            CryptographicOperations.ZeroMemory(kemShared);
            _session = session;
            _suite = hello.Suite;
            _gone = gone;
            return TlsLookHandshakeError.None;
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    internal static Session CreateHybridSession(
        ReadOnlySpan<byte> psk, ReadOnlySpan<byte> x25519Shared, ReadOnlySpan<byte> ephClient,
        ReadOnlySpan<byte> ephServer, uint sessionId, bool initiator, byte version,
        ulong mine, ulong peer, ReadOnlySpan<byte> mlKemShared, ReadOnlySpan<byte> kemKey, ReadOnlySpan<byte> kemCipher)
    {
        ulong localCaps = mine | ProtocolV2.CapPq;
        ulong peerCaps = peer | ProtocolV2.CapPq;
        ulong shared = localCaps & peerCaps;
        InitialKeyMaterial keys = SessionKeySchedule.DeriveInitial(
            psk, x25519Shared, ephClient, ephServer, version, shared);
        if (keys.Chain is null) throw new CryptographicException("hybrid session has no PQ chain key");
        Session session = Session.CreateFromKeys(sessionId, initiator, version, localCaps, peerCaps,
            keys.ClientToServer, keys.ServerToClient, keys.Chain);
        try
        {
            UpgradedKeyMaterial upgraded = SessionKeySchedule.DeriveHybridUpgraded(
                keys.Chain, mlKemShared, kemKey, kemCipher);
            session.InstallPhaseOneKeys(upgraded);
            session.DiscardPhaseZeroKeys();
            CryptographicOperations.ZeroMemory(upgraded.ClientToServer);
            CryptographicOperations.ZeroMemory(upgraded.ServerToClient);
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }
}
