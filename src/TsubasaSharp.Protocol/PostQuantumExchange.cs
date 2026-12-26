using System.Security.Cryptography;
using TsubasaSharp.Crypto;
using TsubasaSharp.Crypto.Fec;

namespace TsubasaSharp.Protocol;

/// <summary>What a caller does with a frame that opened on a post-quantum session.</summary>
public enum PostQuantumInboundAction
{
    /// <summary>The frame was part of (or is tolerated noise of) the KEM exchange; only <see cref="PostQuantumInboundResult.Replies"/> may be sent.</summary>
    Consumed,
    /// <summary>The exchange has completed and this frame belongs to the data plane (it may also confirm the upgrade).</summary>
    Data,
    /// <summary>The frame violates the exchange's key-phase rules, was malformed, or the exchange had failed; drop it and close the session.</summary>
    Rejected,
}

/// <summary>Result of feeding one opened phase-0/phase-1 plaintext to <see cref="PostQuantumExchange"/>.</summary>
public sealed class PostQuantumInboundResult
{
    internal PostQuantumInboundResult(PostQuantumInboundAction action, IReadOnlyList<byte[]> replies, string? error = null)
    {
        Action = action;
        Replies = replies;
        Error = error;
    }

    public PostQuantumInboundAction Action { get; }
    /// <summary>Sealed wire datagrams to send now; empty when there is nothing to answer.</summary>
    public IReadOnlyList<byte[]> Replies { get; }
    /// <summary>Why the frame was rejected, for the caller's log; null otherwise.</summary>
    public string? Error { get; }
    public bool IsData => Action == PostQuantumInboundAction.Data;
    public bool IsRejected => Action == PostQuantumInboundAction.Rejected;
}

/// <summary>
/// One end of the two-step post-quantum exchange (PROTOCOL.md §6) of a session
/// whose handshake negotiated CapPq. The handshake initiator is the exchange's
/// initiator: it calls <see cref="StartInitiator"/> for its first flight and
/// <see cref="Tick"/> when a wait runs out. Both ends feed every opened plaintext
/// to <see cref="Handle"/> before treating it as application data. All wire
/// datagrams returned by the exchange are already sealed: exchange frames under
/// the handshake keys, the initiator's immediate confirmation under phase-1 keys.
/// <para>
/// The exchange splits the ML-KEM-768 encapsulation key (1184 bytes) into 14
/// content symbols of 89 bytes and the ciphertext (1088 bytes) into 13, each
/// carrying a KEM 0x0E frame padded to 100..252 plaintext bytes. Every flight
/// is the sources, the same number of fountain repairs and up to four extra
/// repairs, sent round-robin so any n of the n+n+8 frames rebuild the blob.
/// The initiator's periodic count of ciphertext symbols lets the responder
/// answer with the missing symbols without its own timer.
/// </para>
/// </summary>
public sealed class PostQuantumExchange
{
    public const int FrameHeaderSize = TunnelFrameCodec.KemHeaderSize;
    public const int MinPlaintextLength = ProtocolV2.HandshakeMin - ProtocolV2.DataOverhead;
    public const int MaxPlaintextLength = ProtocolV2.HandshakeMax - ProtocolV2.DataOverhead;
    public const int SymbolSize = MinPlaintextLength - FrameHeaderSize - 2;
    public const int KeySymbolCount = (ProtocolV2.MlKem768EncapsulationKeySize + SymbolSize - 1) / SymbolSize;
    public const int CiphertextSymbolCount = (ProtocolV2.MlKem768CiphertextSize + SymbolSize - 1) / SymbolSize;
    public const int ExtraRepairs = 8;
    public const int MaxKeyFlight = KeySymbolCount * 2 + ExtraRepairs / 2;
    public const int MaxCiphertextFlight = CiphertextSymbolCount * 2 + ExtraRepairs / 2;

    private readonly object _gate = new();
    private readonly Session _session;
    private readonly bool _initiator;
    private readonly Func<int, int, int> _nextRandom;
    private readonly byte[]? _initiatorKeySeed;
    private readonly Func<byte[], MlKemEncapsulationResult>? _encapsulate;
    private MlKem768KeyPair? _keyPair;
    private byte[]? _encapsulationKey;
    private FlightSender? _outgoing;
    private SymbolReceiver? _incoming;
    private HashSet<byte>? _answeredAsks;
    private int _askCount;
    private bool _started;
    private bool _done;
    private bool _confirmed;
    private bool _failed;
    private string? _failure;

    /// <summary>
    /// Creates the exchange state for a session that negotiated CapPq. The
    /// optional arguments are deterministic-test hooks: <paramref name="random"/>
    /// draws values in [minInclusive, maxExclusive) for padding lengths, flight
    /// lengths and nothing else; <paramref name="initiatorKeySeed"/> is the
    /// 64-byte FIPS 203 seed for the initiator's ML-KEM key pair;
    /// <paramref name="encapsulate"/> replaces the responder's encapsulation.
    /// </summary>
    public PostQuantumExchange(
        Session session,
        Func<int, int, int>? random = null,
        byte[]? initiatorKeySeed = null,
        Func<byte[], MlKemEncapsulationResult>? encapsulate = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!session.Has(ProtocolV2.CapPq))
            throw new ArgumentException("the session did not negotiate post-quantum key exchange (CapPq)", nameof(session));
        if (!session.CanUpgradePostQuantum)
            throw new ArgumentException("the session has no post-quantum chain key (it was not created by a CapPq handshake or has already upgraded)", nameof(session));
        if (session.SendPhase != 0)
            throw new ArgumentException("the session already sends under phase-1 keys", nameof(session));
        if (initiatorKeySeed != null && initiatorKeySeed.Length != MlKem768.SeedSize)
            throw new ArgumentException($"the ML-KEM-768 key seed must be {MlKem768.SeedSize} bytes", nameof(initiatorKeySeed));
        _session = session;
        _initiator = session.IsInitiator;
        _nextRandom = random ?? ((min, max) => RandomNumberGenerator.GetInt32(min, max));
        _initiatorKeySeed = initiatorKeySeed?.ToArray();
        _encapsulate = encapsulate;
    }

    public bool IsInitiator => _initiator;
    /// <summary>The session has received its phase-1 keys and the exchange has finished.</summary>
    public bool IsComplete => _done;
    /// <summary>A frame under the new keys has proved that the peer also finished the exchange.</summary>
    public bool IsConfirmed => _confirmed;
    public bool IsFailed => _failed;
    public string? Failure => _failure;
    public bool IsPending => !_done && !_failed;
    /// <summary>How many Have frames the initiator has sent; carried as their Idx.</summary>
    public int AskCount { get { lock (_gate) return _askCount; } }

    /// <summary>
    /// Starts the initiator side: makes a fresh ML-KEM-768 key pair and returns
    /// the sealed first flight of key symbols (28 to 32 datagrams).
    /// </summary>
    public IReadOnlyList<byte[]> StartInitiator()
    {
        lock (_gate)
        {
            if (!_initiator) throw new InvalidOperationException("only the handshake initiator starts the post-quantum exchange");
            if (_started) throw new InvalidOperationException("the post-quantum exchange was already started");
            if (_failed) throw new InvalidOperationException("the post-quantum exchange has failed: " + _failure);
            if (!_session.CanUpgradePostQuantum || _session.SendPhase != 0)
                throw new InvalidOperationException("the session is no longer waiting for the post-quantum exchange");
            _started = true;
            _keyPair = _initiatorKeySeed != null ? MlKem768.DeriveKeyPair(_initiatorKeySeed) : MlKem768.GenerateKeyPair();
            _encapsulationKey = _keyPair.EncapsulationKey;
            _outgoing = new FlightSender(_encapsulationKey, KemFrameKinds.KeySource, KemFrameKinds.KeyRepair, NextRandom);
            _incoming = new SymbolReceiver(ProtocolV2.MlKem768CiphertextSize, KemFrameKinds.CiphertextSource, KemFrameKinds.CiphertextRepair);
            return SealInitial(_outgoing.Take(FlightLength(_outgoing)));
        }
    }

    /// <summary>
    /// The initiator's timer: returns sealed datagrams to send when a wait for the
    /// responder has run out. While no ciphertext symbol has arrived, half of the
    /// key flight goes again; every tick sends a Have frame counting held symbols.
    /// </summary>
    public IReadOnlyList<byte[]> Tick()
    {
        lock (_gate)
        {
            if (!_initiator || !_started || _done || _failed) return Array.Empty<byte[]>();
            var sender = _outgoing!;
            var receiver = _incoming!;
            var plaintexts = new List<byte[]>();
            int held = receiver.Held;
            if (held == 0)
                plaintexts.AddRange(sender.Take((sender.SourceCount + 1) / 2));
            _askCount = (_askCount + 1) & 0xFF;
            plaintexts.Add(TunnelFrameCodec.BuildKem(
                KemFrameKinds.Have, (byte)held, (byte)_askCount, 0, ReadOnlySpan<byte>.Empty, NextPad()));
            return SealInitial(plaintexts);
        }
    }

    /// <summary>
    /// Handles one authenticated plaintext opened from the session. On a CapPq
    /// session phase 0 accepts only KEM frames and phase 1 accepts anything but a
    /// KEM frame, for the whole life of the session; a violation is Rejected.
    /// Callers must send every <see cref="PostQuantumInboundResult.Replies"/>
    /// and must deliver the plaintext only when the result is Data.
    /// </summary>
    public PostQuantumInboundResult Handle(ReadOnlySpan<byte> plaintext, int phase)
    {
        lock (_gate)
        {
            if (_failed) return Reject(_failure ?? "the post-quantum exchange failed");
            if (phase != 0 && phase != 1) return Reject("invalid key phase");
            if (plaintext.Length == 0) return Reject("empty plaintext on a post-quantum session");
            byte first = plaintext[0];
            bool isKem = (byte)(first & TunnelFrameCodec.TypeBits) == (byte)TunnelFrameType.Kem;
            if (isKem != (phase == 0))
                return Reject("frame under the wrong keys for a post-quantum session");
            if (phase == 1)
            {
                if (!_done) return Reject("phase-1 frame before the post-quantum exchange completed");
                _confirmed = true;
                _outgoing = null;
                _answeredAsks = null;
                return new PostQuantumInboundResult(PostQuantumInboundAction.Data, Array.Empty<byte[]>());
            }
            var parsed = TunnelFrameCodec.ParsePlaintext(plaintext);
            if (!parsed.Success || parsed.Frame == null || parsed.Frame.Type != (byte)TunnelFrameType.Kem)
                return Reject("malformed KEM frame under the handshake keys");
            return HandleKem(parsed.Frame);
        }
    }

    private PostQuantumInboundResult HandleKem(TunnelFrame frame)
    {
        switch ((byte)frame.KemKind)
        {
            case KemFrameKinds.KeySource:
            case KemFrameKinds.KeyRepair:
                return HandleKey(frame);
            case KemFrameKinds.CiphertextSource:
            case KemFrameKinds.CiphertextRepair:
                return HandleCiphertext(frame);
            case KemFrameKinds.Have:
                return HandleHave(frame);
            default:
                return Consumed();
        }
    }

    private PostQuantumInboundResult HandleKey(TunnelFrame frame)
    {
        // The initiator has no use for key symbols, and the responder ignores
        // repeats once it has the second keys.
        if (_initiator || _done) return Consumed();
        _incoming ??= new SymbolReceiver(
            ProtocolV2.MlKem768EncapsulationKeySize, KemFrameKinds.KeySource, KemFrameKinds.KeyRepair);
        if (!_incoming.Add(frame)) return Consumed();
        byte[] encapsulationKey = _incoming.Blob();
        MlKemEncapsulationResult encapsulated;
        try
        {
            encapsulated = _encapsulate != null ? _encapsulate(encapsulationKey) : MlKem768.Encapsulate(encapsulationKey);
            if (encapsulated == null
                || encapsulated.Ciphertext.Length != ProtocolV2.MlKem768CiphertextSize
                || encapsulated.SharedSecret.Length != ProtocolV2.MlKem768SharedSecretSize)
                throw new CryptographicException("the ML-KEM-768 encapsulation result has an unexpected shape");
            _session.Upgrade(encapsulated.SharedSecret, Concat(encapsulationKey, encapsulated.Ciphertext));
        }
        catch (Exception ex) when (IsExchangeError(ex))
        {
            return Fail("the peer's ML-KEM encapsulation key could not be used: " + ex.Message);
        }
        _done = true;
        _incoming = null;
        _answeredAsks = new HashSet<byte>();
        _outgoing = new FlightSender(
            encapsulated.Ciphertext, KemFrameKinds.CiphertextSource, KemFrameKinds.CiphertextRepair, NextRandom);
        return ConsumedWithReplies(SealInitial(_outgoing.Take(FlightLength(_outgoing))));
    }

    private PostQuantumInboundResult HandleCiphertext(TunnelFrame frame)
    {
        if (!_initiator || _done) return Consumed();
        if (!_started || _incoming == null || _keyPair == null)
            return Reject("ciphertext before the initiator started the post-quantum exchange");
        if (!_incoming.Add(frame)) return Consumed();
        byte[] ciphertext = _incoming.Blob();
        try
        {
            byte[] shared = _keyPair.Decapsulate(ciphertext);
            _session.Upgrade(shared, Concat(_encapsulationKey!, ciphertext));
        }
        catch (Exception ex) when (IsExchangeError(ex))
        {
            return Fail("the peer's ML-KEM ciphertext could not be used: " + ex.Message);
        }
        _keyPair = null;
        _encapsulationKey = null;
        _incoming = null;
        _outgoing = null;
        _done = true;
        // A packet under the new keys at once: the responder learns the ciphertext
        // arrived and stops keeping it. A frame of no type is never application data.
        byte[] confirmation = _session.Send(TunnelFrameCodec.BuildNone());
        return ConsumedWithReplies(new[] { confirmation });
    }

    private PostQuantumInboundResult HandleHave(TunnelFrame frame)
    {
        if (_initiator || !_done || _outgoing == null || _answeredAsks == null) return Consumed();
        if (!_answeredAsks.Add(frame.KemIdx)) return Consumed();
        int missing = _outgoing.SourceCount - frame.KemN;
        if (missing <= 0) return Consumed();
        return ConsumedWithReplies(SealInitial(_outgoing.Take(missing + 2)));
    }

    private int FlightLength(FlightSender sender) =>
        2 * sender.SourceCount + NextRandom(0, ExtraRepairs / 2 + 1);

    private int NextPad() =>
        MinPlaintextLength + NextRandom(0, MaxPlaintextLength - MinPlaintextLength + 1);

    private int NextRandom(int minInclusive, int maxExclusive)
    {
        int value = _nextRandom(minInclusive, maxExclusive);
        if (value < minInclusive || value >= maxExclusive)
            throw new InvalidOperationException($"the post-quantum random source returned {value} outside [{minInclusive}, {maxExclusive})");
        return value;
    }

    private IReadOnlyList<byte[]> SealInitial(IReadOnlyList<byte[]> plaintexts)
    {
        var wires = new byte[plaintexts.Count][];
        for (int i = 0; i < wires.Length; i++)
            wires[i] = _session.SendInitial(plaintexts[i]);
        return wires;
    }

    private static bool IsExchangeError(Exception ex) =>
        ex is CryptographicException or ArgumentException or InvalidOperationException;

    private PostQuantumInboundResult Fail(string error)
    {
        _failed = true;
        _failure = error;
        _incoming = null;
        _outgoing = null;
        _keyPair = null;
        _encapsulationKey = null;
        return Reject(error);
    }

    private static PostQuantumInboundResult Reject(string error) =>
        new(PostQuantumInboundAction.Rejected, Array.Empty<byte[]>(), error);

    private static PostQuantumInboundResult Consumed() =>
        new(PostQuantumInboundAction.Consumed, Array.Empty<byte[]>());

    private static PostQuantumInboundResult ConsumedWithReplies(IReadOnlyList<byte[]> replies) =>
        new(PostQuantumInboundAction.Consumed, replies);

    private static byte[] Concat(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second)
    {
        var joined = new byte[first.Length + second.Length];
        first.CopyTo(joined);
        second.CopyTo(joined.AsSpan(first.Length));
        return joined;
    }

    /// <summary>One flight's plaintext frames: n sources, n repairs, and ExtraRepairs repairs.</summary>
    private sealed class FlightSender
    {
        private readonly byte[][] _frames;
        private int _next;

        public FlightSender(byte[] blob, byte sourceKind, byte repairKind, Func<int, int, int> nextRandom)
        {
            SourceCount = (blob.Length + SymbolSize - 1) / SymbolSize;
            if (SourceCount > 255) throw new InvalidOperationException("a KEM flight cannot exceed 255 symbols");
            var padded = new byte[SourceCount * SymbolSize];
            blob.CopyTo(padded, 0);
            _frames = new byte[SourceCount * 2 + ExtraRepairs][];
            var encoder = new FecStripeEncoder(SourceCount, SourceCount + ExtraRepairs, SymbolSize);
            for (int i = 0; i < SourceCount; i++)
            {
                ReadOnlySpan<byte> symbol = padded.AsSpan(i * SymbolSize, SymbolSize);
                encoder.AddSource(symbol);
                _frames[i] = TunnelFrameCodec.BuildKem(
                    sourceKind, (byte)SourceCount, (byte)i, 0, symbol, nextRandom(0, MaxPlaintextLength - MinPlaintextLength + 1) + MinPlaintextLength);
            }
            encoder.Seal(SourceCount + ExtraRepairs);
            for (int i = 0; i < SourceCount + ExtraRepairs; i++)
            {
                uint seed = FecStripeEncoder.RepairSeed(0, i);
                _frames[SourceCount + i] = TunnelFrameCodec.BuildKem(
                    repairKind, (byte)SourceCount, 0, seed, encoder.GetRepair(i),
                    nextRandom(0, MaxPlaintextLength - MinPlaintextLength + 1) + MinPlaintextLength);
            }
        }

        public int SourceCount { get; }

        public IReadOnlyList<byte[]> Take(int count)
        {
            if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
            var taken = new byte[count][];
            for (int i = 0; i < count; i++)
                taken[i] = _frames[_next++ % _frames.Length];
            return taken;
        }
    }

    /// <summary>Collects one flight's symbols until any n of them rebuild the blob.</summary>
    private sealed class SymbolReceiver
    {
        private readonly int _sourceCount;
        private readonly int _size;
        private readonly byte _sourceKind;
        private readonly byte _repairKind;
        private readonly FecStripeDecoder _decoder = new(1);
        private readonly Dictionary<int, byte[]> _symbols = new();
        private readonly HashSet<uint> _seenRepairs = new();

        public SymbolReceiver(int size, byte sourceKind, byte repairKind)
        {
            _size = size;
            _sourceKind = sourceKind;
            _repairKind = repairKind;
            _sourceCount = (size + SymbolSize - 1) / SymbolSize;
        }

        public bool IsComplete => _symbols.Count == _sourceCount;

        public int Held => IsComplete ? _sourceCount : Math.Min(_symbols.Count + _seenRepairs.Count, _sourceCount - 1);

        public bool Add(TunnelFrame frame)
        {
            if (frame.KemN != _sourceCount || IsComplete) return IsComplete;
            IReadOnlyList<FecRecoveredSymbol> recovered;
            if (frame.KemKind == _sourceKind)
            {
                if (frame.Data.Length != SymbolSize || frame.KemIdx >= _sourceCount) return false;
                if (_symbols.ContainsKey(frame.KemIdx)) return false;
                recovered = _decoder.AddSource(0, frame.KemIdx, frame.Data);
            }
            else if (frame.KemKind == _repairKind)
            {
                if (frame.Data.Length != SymbolSize + 2) return false;
                _seenRepairs.Add(frame.KemSeed);
                recovered = _decoder.AddRepair(0, _sourceCount, 0, frame.KemSeed, frame.Data);
            }
            else
            {
                return false;
            }
            foreach (var symbol in recovered)
            {
                if (symbol.SourceIndex >= 0 && symbol.SourceIndex < _sourceCount && symbol.Payload.Length == SymbolSize)
                    _symbols[symbol.SourceIndex] = symbol.Payload;
            }
            return IsComplete;
        }

        public byte[] Blob()
        {
            if (!IsComplete) throw new InvalidOperationException("the flight is not complete");
            var blob = new byte[_sourceCount * SymbolSize];
            for (int i = 0; i < _sourceCount; i++)
                _symbols[i].CopyTo(blob.AsSpan(i * SymbolSize));
            return blob.AsSpan(0, _size).ToArray();
        }
    }
}
