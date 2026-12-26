using System.Buffers.Binary;
using TsubasaSharp.Protocol;

namespace TsubasaSharp.Look;

/// <summary>State of a look client handshake after one received datagram.</summary>
public enum QuicLookHandshakeStatus { Incomplete, Completed, Failed }

/// <summary>
/// Client-side QUIC look handshake: a single ClientHello spread over padded
/// Initial packets, a partial-ServerHello reconstruction using the 64-byte reply
/// tail, and the hybrid reply opened under the server's handshake protection key.
/// The instance is single-use: after completion it also remembers the material
/// needed for the optional post-handshake cover flight.
/// </summary>
public sealed class QuicLookClientHandshake : IDisposable
{
    public const int DefaultDatagramSize = 1250;
    public const int ConnectionIdLength = 8;
    public const int MinDatagramSize = LookShapeLimits.MinClientDatagramSize;
    public const int MaxDatagramSize = 16384;
    public const int MaxHeldInitialPackets = 8;
    public const int MaxHeldHandshakePackets = 16;
    public const int MaxClientHelloLength = 8192;

    /// <summary>Resend delays after the first flight, in order, for a 5 second retry budget.</summary>
    public static readonly IReadOnlyList<int> ResendDelaysMilliseconds = [300, 600, 1200, 2400];

    private readonly byte[] _psk;
    private readonly ulong _advertisedCapabilities;
    private readonly TimeProvider _timeProvider;
    private readonly ILookRandom _random;
    private readonly int _datagramSize;
    private readonly byte[] _dcid = new byte[ConnectionIdLength];
    private readonly byte[] _scid = [];
    private readonly QuicInitialKeys _serverInitialKeys;
    private readonly QuicLookHybridInit _init;
    private readonly ushort[] _offeredSuites;
    private readonly ushort[] _offeredGroups;
    private readonly ushort[] _offeredExtensions;
    private readonly QuicCryptoStream _cryptoStream = new();
    private readonly List<byte[]> _heldInitialPackets = [];
    private readonly List<byte[]> _heldHandshakePackets = [];
    private readonly HashSet<string> _seenInitialPackets = [];

    private int _nextPacketNumber;
    private long _serverLargestPacketNumber = -1;
    private byte[]? _serverConnectionId;
    private byte[]? _serverHello;
    private byte[]? _handshakeProtectionKey;
    private ushort _cipherSuite;

    /// <summary>Creates one look handshake for the given pre-shared key and SNI server name.</summary>
    public QuicLookClientHandshake(
        ReadOnlySpan<byte> psk,
        string serverName,
        ulong advertisedCapabilities,
        int datagramSize = DefaultDatagramSize,
        ILookRandom? random = null,
        TimeProvider? timeProvider = null)
    {
        QuicLookCrypto.RequirePsk(psk);
        if (datagramSize < MinDatagramSize || datagramSize > MaxDatagramSize)
            throw new ArgumentOutOfRangeException(nameof(datagramSize), datagramSize, $"Look datagram size must be {MinDatagramSize}..{MaxDatagramSize}.");
        _psk = psk.ToArray();
        _advertisedCapabilities = advertisedCapabilities;
        _datagramSize = datagramSize;
        _random = random ?? SystemLookRandom.Shared;
        _timeProvider = timeProvider ?? TimeProvider.System;
        long now = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
        int echPayloadLength = LookEch.PayloadLengths[_random.NextInt(LookEch.PayloadLengths.Length)];
        _init = QuicLookHybridInit.Create(_psk, serverName, advertisedCapabilities, echPayloadLength, _random, now);
        _random.Fill(_dcid);

        if (!LookClientHelloParser.TryParse(_init.ClientHello, out LookParsedClientHello? parsed, out string? parseError) || parsed == null)
            throw new InvalidOperationException("Generated look ClientHello does not parse: " + parseError);
        _offeredSuites = parsed.CipherSuites;
        _offeredGroups = parsed.SupportedGroups.ToArray();
        _offeredExtensions = parsed.ExtensionTypes.ToArray();
        (_, _serverInitialKeys) = QuicInitialKeys.Derive(_dcid);
    }

    public byte[] ClientHello => _init.ClientHello;
    public ReadOnlySpan<byte> DestinationConnectionId => _dcid;
    public ReadOnlySpan<byte> SourceConnectionId => _scid;
    public int DatagramSize => _datagramSize;
    public int EchPayloadLength => _init.EchPayload.Length;
    public byte[] EchPayload => _init.EchPayload.ToArray();
    public ReadOnlySpan<byte> EphemeralClientPublicKey => _init.ClientEphemeralPublicKey;
    /// <summary>Next Initial packet number to be used by the next <see cref="Resend"/>.</summary>
    public int NextPacketNumber => _nextPacketNumber;
    public bool IsCompleted { get; private set; }
    public bool IsFailed { get; private set; }
    public QuicLookHandshakeError Error { get; private set; }
    public string? ErrorMessage { get; private set; }
    public Session? Session { get; private set; }
    public uint SessionId { get; private set; }
    public ulong LocalCapabilities { get; private set; }
    public ulong PeerCapabilities { get; private set; }
    public ushort CipherSuite => _cipherSuite;
    public ReadOnlySpan<byte> ServerHello => _serverHello ?? [];
    public ReadOnlySpan<byte> ServerSourceConnectionId => _serverConnectionId ?? [];
    public ReadOnlySpan<byte> HandshakeProtectionKey => _handshakeProtectionKey ?? [];
    public ulong ServerLargestPacketNumber => _serverLargestPacketNumber < 0 ? 0 : (ulong)_serverLargestPacketNumber;

    /// <summary>Builds the next Initial flight for the same ClientHello with fresh packet numbers.</summary>
    public byte[][] Resend()
    {
        ThrowIfStateMutationDisallowed();
        if (_nextPacketNumber + MaxHeldInitialPackets > byte.MaxValue + 1)
        {
            Fail(QuicLookHandshakeError.InvalidState, "Client Initial packet number space is exhausted.");
            throw new InvalidOperationException("Client Initial packet number space is exhausted.");
        }
        byte[][] flight;
        try
        {
            flight = QuicClientInitial.Assemble(_init.ClientHello, _dcid, _scid, _datagramSize, _nextPacketNumber);
        }
        catch (InvalidOperationException ex)
        {
            Fail(QuicLookHandshakeError.InvalidState, ex.Message);
            throw;
        }
        _nextPacketNumber += flight.Length;
        return flight;
    }

    /// <summary>Consumes one received datagram. Non-look and malformed packets are ignored while the handshake is pending.</summary>
    public QuicLookHandshakeStatus Receive(ReadOnlySpan<byte> datagram)
    {
        if (IsCompleted) return QuicLookHandshakeStatus.Completed;
        if (IsFailed) return QuicLookHandshakeStatus.Failed;
        int offset = 0;
        while (offset < datagram.Length)
        {
            if (!QuicLookWire.TryParseLongHeader(datagram, offset, out QuicLongHeaderInfo? header) || header == null)
                break;
            byte[] packet = datagram.Slice(header.Offset, header.PacketLength).ToArray();
            offset = header.Offset + header.PacketLength;
            if (header.Version != 1) continue;
            if (header.IsInitial)
            {
                HandleInitialPacket(packet, header);
            }
            else if (header.IsHandshake)
            {
                RememberHandshakePacket(packet);
            }
            if (IsCompleted || IsFailed) break;
        }

        if (!IsCompleted && !IsFailed) TryComplete();
        if (IsCompleted) return QuicLookHandshakeStatus.Completed;
        if (IsFailed) return QuicLookHandshakeStatus.Failed;
        return QuicLookHandshakeStatus.Incomplete;
    }

    /// <summary>Builds the optional post-handshake cover flight for the completed handshake.</summary>
    public IReadOnlyList<byte[]> BuildSecondFlight()
    {
        if (!IsCompleted || Session == null || _serverConnectionId == null || _handshakeProtectionKey == null)
            throw new InvalidOperationException("The look handshake has not completed.");
        var context = new LookCoverFlightContext
        {
            OriginalDestinationConnectionId = _dcid.ToArray(),
            ServerSourceConnectionId = _serverConnectionId.ToArray(),
            HandshakeProtectionKey = _handshakeProtectionKey.ToArray(),
            CipherSuite = _cipherSuite,
            AcknowledgedServerPacketNumber = ServerLargestPacketNumber,
            ClientPacketNumber = (ulong)_nextPacketNumber,
            DatagramSize = _datagramSize,
        };
        return QuicCoverFlight.Build(context, _random);
    }

    /// <summary>
    /// Transfers ownership of the established session to the caller. The handshake object no longer
    /// disposes it, so it can be handed to a transport that owns its session for its lifetime.
    /// </summary>
    public Session DetachSession()
    {
        Session session = Session ?? throw new InvalidOperationException("The look handshake has not completed.");
        Session = null;
        return session;
    }

    /// <summary>Releases the session when the caller abandons a completed handshake.</summary>
    public void Dispose()
    {
        Session?.Dispose();
        Session = null;
    }

    private void ThrowIfStateMutationDisallowed()
    {
        if (IsCompleted || IsFailed)
            throw new InvalidOperationException("The look handshake has already finished.");
    }

    private void HandleInitialPacket(byte[] packet, QuicLongHeaderInfo header)
    {
        string key = QuicLookWire.ToHex(packet);
        if (!_seenInitialPackets.Add(key)) return;
        if (_heldInitialPackets.Count >= MaxHeldInitialPackets)
        {
            _heldInitialPackets.RemoveAt(0);
        }
        _heldInitialPackets.Add(packet);

        long largest = -1;
        if (!_serverInitialKeys.TryOpen(packet, header.PacketNumberOffset, ref largest, out byte[] payload, out _))
            return;

        var ranges = new List<CryptoRange>();
        var cryptoData = new List<(int Offset, byte[] Data)>();
        if (!QuicFrameParser.TryParse(payload, ranges, cryptoData, out _)) return;
        long largestPacketNumber = _serverLargestPacketNumber;
        if (largest > largestPacketNumber) _serverLargestPacketNumber = largest;
        foreach ((int cryptoOffset, byte[] data) in cryptoData)
            _cryptoStream.Add(cryptoOffset, data);

        // The source connection id of the server's Initial flight is the DCID the
        // client uses for its post-handshake packets.
        _serverConnectionId = header.SourceConnectionId;
    }

    private void RememberHandshakePacket(byte[] packet)
    {
        foreach (byte[] existing in _heldHandshakePackets)
            if (existing.AsSpan().SequenceEqual(packet)) return;
        if (_heldHandshakePackets.Count >= MaxHeldHandshakePackets)
            _heldHandshakePackets.RemoveAt(0);
        _heldHandshakePackets.Add(packet);
    }

    private void TryComplete()
    {
        byte[] stream = _cryptoStream.Contiguous();
        if (stream.Length < 4 || stream[0] != 0x02) return;
        int bodyLength = (stream[1] << 16) | (stream[2] << 8) | stream[3];
        if (bodyLength < 38) return;
        int need = 4 + bodyLength;
        if (need > MaxClientHelloLength || stream.Length > need) return;
        int missing = need - stream.Length;
        if (missing < 0 || missing > QuicLookCrypto.TailLength) return;
        if (_heldHandshakePackets.Count == 0) return;

        byte[] mask = QuicLookCrypto.DeriveTailMask(_psk, _init.ClientEphemeralPublicKey);
        var candidates = new List<byte[]>();
        var candidateKeys = new HashSet<string>();
        foreach (byte[] handshakePacket in _heldHandshakePackets)
        {
            if (handshakePacket.Length < QuicLookCrypto.TailLength) continue;
            byte[] candidate = new byte[need];
            stream.CopyTo(candidate, 0);
            for (int i = 0; i < missing; i++)
                candidate[stream.Length + i] = (byte)(handshakePacket[handshakePacket.Length - QuicLookCrypto.TailLength + i] ^ mask[i]);
            if (candidateKeys.Add(QuicLookWire.ToHex(candidate))) candidates.Add(candidate);
        }

        foreach (byte[] candidate in candidates)
        {
            if (!LookServerHelloBuilder.TryParseStrict(candidate, [], _offeredSuites, _offeredGroups, _offeredExtensions, out LookParsedServerHello? hello, out _) || hello == null)
                continue;
            byte[] serverEphemeral = hello.KeyShare[QuicHybridClientHello.MlKem768CiphertextLength..];
            byte[] kemCiphertext = hello.KeyShare[..QuicHybridClientHello.MlKem768CiphertextLength];
            byte[] hp = QuicLookCrypto.DeriveHandshakeProtectionKey(_psk, _init.ClientEphemeralPublicKey, serverEphemeral);
            foreach (byte[] handshakePacket in _heldHandshakePackets)
            {
                if (!QuicHandshakePacket.TryOpen(hp, handshakePacket, out uint packetNumber, out byte[] body) || packetNumber != 0)
                    continue;
                if (body.Length < 12 + QuicLookCrypto.MinReplySealedLength + QuicLookCrypto.TailLength)
                    continue;
                if (!QuicLookWire.TryParseLongHeader(handshakePacket, 0, out QuicLongHeaderInfo? hsInfo) || hsInfo == null || hsInfo.Version != 1 || !hsInfo.IsHandshake)
                    continue;
                int hsHeaderLength = QuicPacketLayout.HandshakeHeaderLength(hsInfo.DestinationConnectionId.Length, hsInfo.SourceConnectionId.Length);
                int sealedLength = handshakePacket.Length - hsHeaderLength - QuicLookCrypto.TailLength - 12;
                if (sealedLength < QuicLookCrypto.MinReplySealedLength)
                    continue;
                byte[] nonce = body.AsSpan(0, 12).ToArray();
                byte[] sealedReply = body.AsSpan(12, sealedLength).ToArray();
                long now = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
                bool accepted = _init.TryFinish(
                    _psk, serverEphemeral, kemCiphertext, nonce, sealedReply, now, _advertisedCapabilities,
                    out Session? session, out uint sessionId, out ulong localCaps, out ulong peerCaps, out QuicLookHandshakeError error, out string? message);
                if (accepted && session != null)
                {
                    Session = session;
                    SessionId = sessionId;
                    LocalCapabilities = localCaps;
                    PeerCapabilities = peerCaps;
                    _cipherSuite = hello.CipherSuite;
                    _serverHello = candidate;
                    _handshakeProtectionKey = hp;
                    if (_serverConnectionId == null)
                    {
                        Session.Dispose();
                        Session = null;
                        Fail(QuicLookHandshakeError.InvalidHandshake, "Server Initial did not provide a source connection id.");
                        return;
                    }
                    IsCompleted = true;
                    Error = QuicLookHandshakeError.None;
                    ErrorMessage = null;
                    return;
                }
                if (error == QuicLookHandshakeError.NoCommonVersion || error == QuicLookHandshakeError.StaleTimestamp)
                {
                    Fail(error, message);
                    return;
                }
            }
        }
    }

    private void Fail(QuicLookHandshakeError error, string? message)
    {
        Error = error;
        ErrorMessage = message;
        IsFailed = true;
    }
}
