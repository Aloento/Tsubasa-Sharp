using System.Buffers.Binary;
using System.Net;
using TsubasaSharp.Crypto;
using TsubasaSharp.Protocol;

namespace TsubasaSharp.Look;

/// <summary>How the look front classified one received datagram.</summary>
public enum QuicLookServerVerdict
{
    /// <summary>Not a look handshake; the datagrams in <see cref="QuicLookServerAnswer.SiteDatagrams"/> belong to the fallback site.</summary>
    NotOurs,
    /// <summary>Part of a look handshake is already buffered; send nothing yet.</summary>
    Incomplete,
    /// <summary>A first reply flight was produced and must be sent now.</summary>
    Replied,
    /// <summary>The cached reply flight is resent after a repeated ClientHello.</summary>
    Repeat,
    /// <summary>An authenticated refusal flight was produced; no session exists.</summary>
    Refused,
}

public sealed class QuicLookServerAnswer
{
    public required QuicLookServerVerdict Verdict { get; init; }
    /// <summary>Look flight datagrams to send unshaped and un-obfuscated for Replied/Repeat/Refused.</summary>
    public IReadOnlyList<byte[]> Datagrams { get; init; } = [];
    /// <summary>Datagrams to hand to the fallback site for NotOurs. The current datagram is included.</summary>
    public IReadOnlyList<byte[]> SiteDatagrams { get; init; } = [];
    /// <summary>The new session on the first accepted reply; null for repeats, refusals and non-look traffic.</summary>
    public Session? Session { get; init; }
    public uint SessionId { get; init; }
    public QuicLookHandshakeError Error { get; init; }
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Server-side QUIC look handshake front. It owns unverified per-sender flights:
/// collected ClientHello Initial packets, a replay-safe hybrid responder, padded
/// server reply flight construction through the Look flight planner, 3x
/// anti-amplification accounting and the short 100 ms repeat suppression window.
/// Datagrams that are not a look handshake are returned for site fallback.
/// </summary>
public sealed class QuicLookServerFront : IDisposable
{
    public const int MaxFlights = 1024;
    public const int MaxFlightDatagrams = 8;
    public const int ResendGapMilliseconds = 100;
    public const int RememberMilliseconds = 10_000;
    public const int MaxHeldBytes = 64 * 1024;
    public const int MaxClientHelloLength = 8192;
    public const int ServerConnectionIdLength = 8;

    private sealed class Flight
    {
        public required byte[] DestinationConnectionId { get; init; }
        public byte[] ClientSourceConnectionId { get; set; } = [];
        public required AmplificationLedger Ledger { get; init; }
        public QuicCryptoStream Crypto { get; } = new();
        public long LargestClientPacketNumber { get; set; } = -1;
        public List<byte[]> HeldDatagrams { get; } = [];
        public int HeldBytes { get; set; }
        public long CreatedAtMs { get; init; }
        public long LastActivityMs { get; set; }
        public long LastReplyMs { get; set; }
        public bool Answered { get; set; }
        public bool NotOurs { get; set; }
        public byte[][]? ReplyDatagrams { get; set; }
        public uint SessionId { get; set; }
        public HashSet<string> SeenInitialPackets { get; } = [];
    }

    private readonly record struct FlightKey(IPEndPoint Sender, string DcidHex);

    private readonly object _gate = new();
    private readonly Dictionary<FlightKey, Flight> _flights = new();
    private readonly byte[] _psk;
    private readonly LookFirstFlightShape _shape;
    private readonly ILookRandom _random;
    private readonly TimeProvider _timeProvider;
    private readonly QuicLookServerHandshake _handshake;
    private readonly LookServerFlightBuilder _flightBuilder;
    private bool _disposed;

    public QuicLookServerFront(
        ReadOnlySpan<byte> psk,
        ulong advertisedCapabilities,
        ILookRandom? random = null,
        TimeProvider? timeProvider = null,
        LookFirstFlightShape? flightShape = null)
    {
        QuicLookCrypto.RequirePsk(psk);
        _psk = psk.ToArray();
        _random = random ?? SystemLookRandom.Shared;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _shape = flightShape ?? QuicLookServerShapes.Default;
        _handshake = new QuicLookServerHandshake(_psk, advertisedCapabilities, _random);
        _flightBuilder = new LookServerFlightBuilder(_random);
        ValidateShape();
    }

    public LookFirstFlightShape Shape => _shape;
    public int ActiveFlights
    {
        get { lock (_gate) return _flights.Count; }
    }

    /// <summary>Classifies one received datagram; may produce a look flight or site datagrams.</summary>
    public QuicLookServerAnswer Offer(IPEndPoint sender, ReadOnlySpan<byte> datagram)
    {
        ArgumentNullException.ThrowIfNull(sender);
        if (datagram.Length == 0) return new QuicLookServerAnswer { Verdict = QuicLookServerVerdict.NotOurs };
        long nowMs = NowMs();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            PruneLocked(nowMs);
            if ((datagram[0] & 0x80) == 0 || !TryReadFirstInitialDestinationConnectionId(datagram, out byte[] dcid))
                return SiteOnly(datagram);
            var key = new FlightKey(sender, Convert.ToHexString(dcid));
            if (!_flights.TryGetValue(key, out Flight? flight))
            {
                if (_flights.Count >= MaxFlights)
                    return SiteOnly(datagram);
                flight = new Flight
                {
                    DestinationConnectionId = dcid,
                    Ledger = new AmplificationLedger(),
                    CreatedAtMs = nowMs,
                    LastActivityMs = nowMs,
                };
                _flights.Add(key, flight);
            }
            return OfferLocked(flight, datagram, nowMs);
        }
    }

    /// <summary>Forgets flights for a peer, e.g. after receiving a non-look short-header packet from it.</summary>
    public void Forget(IPEndPoint sender)
    {
        ArgumentNullException.ThrowIfNull(sender);
        lock (_gate)
            foreach (FlightKey key in _flights.Keys.Where(k => k.Sender.Equals(sender)).ToArray())
                _flights.Remove(key);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _flights.Clear();
        }
    }

    private QuicLookServerAnswer OfferLocked(Flight flight, ReadOnlySpan<byte> datagram, long nowMs)
    {
        flight.Ledger.AccountReceived(datagram.Length);
        flight.LastActivityMs = nowMs;
        if (flight.NotOurs)
            return SiteOnly(datagram);
        if (flight.Answered)
        {
            if (nowMs - flight.LastReplyMs < ResendGapMilliseconds)
                return new QuicLookServerAnswer { Verdict = QuicLookServerVerdict.Incomplete };
            var resend = new List<byte[]>();
            foreach (byte[] cached in flight.ReplyDatagrams!)
            {
                if (!flight.Ledger.TryAccountSend(cached.Length)) break;
                resend.Add(cached);
            }
            if (resend.Count == 0) return new QuicLookServerAnswer { Verdict = QuicLookServerVerdict.Incomplete };
            flight.LastReplyMs = nowMs;
            return new QuicLookServerAnswer { Verdict = QuicLookServerVerdict.Repeat, Datagrams = resend, SessionId = flight.SessionId };
        }

        if (flight.HeldDatagrams.Count >= MaxFlightDatagrams || flight.HeldBytes + datagram.Length > MaxHeldBytes)
            return MarkNotOurs(flight, [datagram.ToArray()]);
        byte[] copy = datagram.ToArray();
        flight.HeldDatagrams.Add(copy);
        flight.HeldBytes += copy.Length;

        if (!ProcessInitialDatagram(flight, datagram))
            return MarkNotOurs(flight, []);
        byte[] stream = flight.Crypto.Contiguous();
        if (stream.Length == 0) return Incomplete();
        if (stream[0] != 0x01) return MarkNotOurs(flight, []);
        if (stream.Length < 4) return Incomplete();
        int need = 4 + ((stream[1] << 16) | (stream[2] << 8) | stream[3]);
        if (need > MaxClientHelloLength || stream.Length > need) return MarkNotOurs(flight, []);
        if (stream.Length < need) return Incomplete();
        if (!LookClientHelloParser.TryParse(stream, out LookParsedClientHello? hello, out _) || hello == null)
            return MarkNotOurs(flight, []);
        ushort suite = hello.SelectedSuite;
        if (suite == 0) return MarkNotOurs(flight, []);

        QuicLookServerAnswer? answer;
        try
        {
            answer = BuildReplyLocked(flight, hello, suite, nowMs);
        }
        catch (LookShapeRejectedException)
        {
            answer = null;
        }
        if (answer != null) return answer;
        return MarkNotOurs(flight, []);
    }

    private QuicLookServerAnswer? BuildReplyLocked(Flight flight, LookParsedClientHello hello, ushort suite, long nowMs)
    {
        int hsHeaderLength = QuicPacketLayout.HandshakeHeaderLength(flight.ClientSourceConnectionId.Length, ServerConnectionIdLength);
        int slotSize = -1;
        foreach (LookDatagramShape datagram in _shape.Datagrams)
        {
            foreach (LookPacketShape packet in datagram.Packets)
            {
                if (packet.Class != QuicPacketClass.Handshake) continue;
                int chunk = packet.Size - hsHeaderLength - QuicLookCrypto.TailLength;
                if (chunk >= 12 + QuicLookCrypto.MinReplySealedLength)
                {
                    slotSize = packet.Size;
                    break;
                }
            }
            if (slotSize >= 0) break;
        }
        if (slotSize < 0) return null;
        int replySealedLength = slotSize - hsHeaderLength - QuicLookCrypto.TailLength - 12;
        long nowSeconds = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
        QuicLookHandshakeReply reply = _handshake.Accept(
            hello.EphemeralClientPublicKey, hello.MlKemEncapsulationKey,
            hello.EchPayload.AsSpan(0, QuicLookCrypto.EchNonceLength), hello.EchPayload.AsSpan(QuicLookCrypto.EchNonceLength),
            replySealedLength, nowSeconds);
        if (reply.Sealed.Length == 0) return null;
        Session? session = reply.Session;
        try
        {
            byte[] serverScid = new byte[ServerConnectionIdLength];
            if (session != null) serverScid = QuicLookDataShaper.DeriveConnectionId(_psk, session.SessionId, 0);
            else _random.Fill(serverScid);
            byte[] serverRandom = new byte[32];
            _random.Fill(serverRandom);
            byte[] keyShare = QuicLookCrypto.Concat(reply.KemCiphertext, reply.ServerEphemeralPublicKey);
            byte[] serverHello = LookServerHelloBuilder.Build(serverRandom, hello.LegacySessionId, suite, keyShare);
            byte[] hp = QuicLookCrypto.DeriveHandshakeProtectionKey(_psk, hello.EphemeralClientPublicKey, reply.ServerEphemeralPublicKey);
            byte[] tailMask = QuicLookCrypto.DeriveTailMask(_psk, hello.EphemeralClientPublicKey);
            byte[] replyBody = new byte[QuicLookCrypto.EchNonceLength + reply.Sealed.Length + QuicLookCrypto.TailLength];
            reply.Nonce.CopyTo(replyBody, 0);
            reply.Sealed.CopyTo(replyBody, QuicLookCrypto.EchNonceLength);
            int tailStart = QuicLookCrypto.EchNonceLength + reply.Sealed.Length;
            for (int i = 0; i < QuicLookCrypto.TailLength; i++)
                replyBody[tailStart + i] = (byte)(serverHello[serverHello.Length - QuicLookCrypto.TailLength + i] ^ tailMask[i]);
            if (replyBody.Length != slotSize - hsHeaderLength) return null;

            var material = new LookServerHandshakeMaterial
            {
                ServerHello = serverHello,
                ReplyBody = replyBody,
                ClientDestinationConnectionId = flight.DestinationConnectionId,
                ClientSourceConnectionId = flight.ClientSourceConnectionId,
                ServerSourceConnectionId = serverScid,
                HandshakeProtectionKey = hp,
                AcknowledgedPacketNumber = flight.LargestClientPacketNumber < 0 ? 0UL : (ulong)flight.LargestClientPacketNumber,
            };
            LookServerFlightResult built = _flightBuilder.Build(_shape, material, flight.Ledger);
            if (!built.ReplySent || built.Datagrams.Count == 0) return null;
            flight.ReplyDatagrams = built.Datagrams.ToArray();
            flight.SessionId = session?.SessionId ?? 0;
            flight.Answered = true;
            flight.LastReplyMs = nowMs;
            flight.HeldDatagrams.Clear();
            flight.HeldBytes = 0;
            if (session == null)
            {
                return new QuicLookServerAnswer
                {
                    Verdict = QuicLookServerVerdict.Refused,
                    Datagrams = flight.ReplyDatagrams,
                    Error = reply.Error,
                    ErrorMessage = reply.Message,
                };
            }
            return new QuicLookServerAnswer
            {
                Verdict = QuicLookServerVerdict.Replied,
                Datagrams = flight.ReplyDatagrams,
                Session = session,
                SessionId = session.SessionId,
            };
        }
        catch
        {
            session?.Dispose();
            throw;
        }
    }

    private static bool ProcessInitialDatagram(Flight flight, ReadOnlySpan<byte> datagram)
    {
        QuicInitialKeys clientKeys = QuicInitialKeys.Derive(flight.DestinationConnectionId).Client;
        bool anyOpened = false;
        int offset = 0;
        while (offset < datagram.Length)
        {
            if (!QuicLookWire.TryParseLongHeader(datagram, offset, out QuicLongHeaderInfo? header) || header == null) break;
            offset = header.Offset + header.PacketLength;
            if (header.Version != 1 || !header.IsInitial) continue;
            if (!flight.DestinationConnectionId.AsSpan().SequenceEqual(header.DestinationConnectionId)) continue;
            byte[] packet = datagram.Slice(header.Offset, header.PacketLength).ToArray();
            if (!flight.SeenInitialPackets.Add(QuicLookWire.ToHex(packet)))
            {
                anyOpened = true;
                continue;
            }
            long largest = -1;
            if (!clientKeys.TryOpen(packet, header.PacketNumberOffset, ref largest, out byte[] payload, out ulong packetNumber))
                return anyOpened;
            var ranges = new List<CryptoRange>();
            var cryptoData = new List<(int Offset, byte[] Data)>();
            if (!QuicFrameParser.TryParse(payload, ranges, cryptoData, out _))
                return anyOpened;
            anyOpened = true;
            if ((long)packetNumber > flight.LargestClientPacketNumber) flight.LargestClientPacketNumber = (long)packetNumber;
            if (flight.ClientSourceConnectionId.Length == 0 && header.SourceConnectionId.Length > 0)
                flight.ClientSourceConnectionId = header.SourceConnectionId;
            foreach ((int cryptoOffset, byte[] data) in cryptoData)
                flight.Crypto.Add(cryptoOffset, data);
        }
        return anyOpened;
    }

    private QuicLookServerAnswer MarkNotOurs(Flight flight, IReadOnlyList<byte[]> extra)
    {
        flight.NotOurs = true;
        var datagrams = new List<byte[]>(flight.HeldDatagrams);
        foreach (byte[] extraDatagram in extra) datagrams.Add(extraDatagram);
        flight.HeldDatagrams.Clear();
        flight.HeldBytes = 0;
        return new QuicLookServerAnswer { Verdict = QuicLookServerVerdict.NotOurs, SiteDatagrams = datagrams };
    }

    private static QuicLookServerAnswer SiteOnly(ReadOnlySpan<byte> datagram) => new()
    {
        Verdict = QuicLookServerVerdict.NotOurs,
        SiteDatagrams = [datagram.ToArray()],
    };

    private static QuicLookServerAnswer Incomplete() => new() { Verdict = QuicLookServerVerdict.Incomplete };

    private static bool TryReadFirstInitialDestinationConnectionId(ReadOnlySpan<byte> datagram, out byte[] dcid)
    {
        dcid = [];
        if (!QuicLookWire.TryParseLongHeader(datagram, 0, out QuicLongHeaderInfo? header) || header == null) return false;
        if (header.Version != 1 || !header.IsInitial) return false;
        if (header.DestinationConnectionId.Length is < 8 or > 20) return false;
        dcid = header.DestinationConnectionId;
        return true;
    }

    private void PruneLocked(long nowMs)
    {
        if (_flights.Count == 0) return;
        var expired = new List<FlightKey>();
        foreach (var pair in _flights)
            if (nowMs - pair.Value.LastActivityMs > RememberMilliseconds) expired.Add(pair.Key);
        foreach (FlightKey key in expired) _flights.Remove(key);
    }

    private long NowMs() => _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();

    private void ValidateShape()
    {
        // Representative: zero-length client source CID and empty legacy session id
        // as the look ClientHello sends them, plus the largest one-byte-packet-number ACK.
        byte[] serverHello = LookServerHelloBuilder.Build(new byte[32], [], 0x1301, new byte[QuicHybridClientHello.HybridServerShareLength]);
        var material = new LookServerHandshakeMaterial
        {
            ServerHello = serverHello,
            ReplyBody = new byte[12 + QuicLookCrypto.MinReplySealedLength + QuicLookCrypto.TailLength],
            ClientDestinationConnectionId = new byte[8],
            ClientSourceConnectionId = [],
            ServerSourceConnectionId = new byte[8],
            HandshakeProtectionKey = new byte[16],
            AcknowledgedPacketNumber = 0xFFFFFFFFUL,
        };
        if (!LookServerFlightPlanner.TryCreate(_shape, material, out _, out LookRejectReason reason, out string message))
            throw new ArgumentException($"The look flight shape cannot carry a reply handshake: {reason}: {message}.");
    }
}
