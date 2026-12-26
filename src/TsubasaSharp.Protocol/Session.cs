using System.Buffers.Binary;
using System.Security.Cryptography;
using TsubasaSharp.Crypto;

namespace TsubasaSharp.Protocol;

/// <summary>
/// Established v2 data-plane session. Phase 0 keys come from the handshake; optional phase 1
/// keys can be installed through InstallPhaseOneKeys. Each (phase, path) has its own send
/// counter and replay window. Open authenticates before touching its replay window.
/// </summary>
public sealed class Session : IDisposable
{
    private readonly object _gate = new();
    private readonly uint _sessionId;
    private readonly bool _initiator;
    private readonly byte _version;
    private readonly ulong _localCapabilities;
    private readonly ulong _peerCapabilities;
    private readonly ulong _negotiatedCapabilities;
    private readonly DirectionKeys?[] _phaseKeys = new DirectionKeys?[2];
    private readonly ulong[,] _sendNumbers = new ulong[2, ProtocolConstants.MaxPaths];
    private readonly ReplayWindow?[,] _windows = new ReplayWindow?[2, ProtocolConstants.MaxPaths];
    private byte[]? _postQuantumChainKey;
    private int _sendPhase;
    private bool _disposed;

    private sealed class DirectionKeys
    {
        public DirectionKeys(Aes256GcmKey send, Aes256GcmKey recv)
        {
            Send = send;
            Recv = recv;
        }

        public Aes256GcmKey Send { get; }
        public Aes256GcmKey Recv { get; }

        public void Dispose()
        {
            Send.Dispose();
            Recv.Dispose();
        }
    }

    private Session(
        uint sessionId,
        bool initiator,
        byte version,
        ulong localCapabilities,
        ulong peerCapabilities,
        ReadOnlySpan<byte> clientToServerKey,
        ReadOnlySpan<byte> serverToClientKey,
        ReadOnlySpan<byte> postQuantumChainKey)
    {
        _sessionId = sessionId;
        _initiator = initiator;
        _version = version;
        _localCapabilities = localCapabilities;
        _peerCapabilities = peerCapabilities;
        _negotiatedCapabilities = localCapabilities & peerCapabilities;
        _phaseKeys[0] = CreateDirectionKeys(initiator, clientToServerKey, serverToClientKey);
        if (!postQuantumChainKey.IsEmpty)
        {
            ValidateKey(postQuantumChainKey, nameof(postQuantumChainKey));
            _postQuantumChainKey = postQuantumChainKey.ToArray();
        }
    }

    public uint SessionId => _sessionId;
    public bool IsInitiator => _initiator;
    public byte Version => _version;
    public ulong LocalCapabilities => _localCapabilities;
    public ulong PeerCapabilities => _peerCapabilities;
    public ulong NegotiatedCapabilities => _negotiatedCapabilities;
    public bool Has(ulong capabilities) => (_negotiatedCapabilities & capabilities) == capabilities;
    public bool PeerAnnounced(ulong capabilities) => (_peerCapabilities & capabilities) != 0;

    /// <summary>True when both ends negotiated Cap312; every packet of the session then uses the 8-byte short header.</summary>
    public bool UsesShortHeaders => Has(ProtocolV2.Cap312);
    /// <summary>Cleartext header size for packets on this session: 8 bytes with Cap312, otherwise the legacy 12 bytes.</summary>
    public int HeaderSize => UsesShortHeaders ? ShortPacketCodec.HeaderSize : ProtocolConstants.DataHeaderSize;
    /// <summary>Wire overhead per packet for this session: 24 bytes with Cap312, otherwise the legacy 28 bytes.</summary>
    public int Overhead => HeaderSize + ProtocolConstants.TagSize;

    public int SendPhase
    {
        get { lock (_gate) return _sendPhase; }
    }

    /// <summary>
    /// Creates a phase-0 session directly from raw traffic keys; used by tests and
    /// advanced callers. A 32-byte post-quantum chain key is required to run
    /// <see cref="Upgrade"/>; handshakes supply it whenever CapPq was negotiated.
    /// </summary>
    public static Session CreateFromKeys(
        uint sessionId,
        bool initiator,
        byte version,
        ulong localCapabilities,
        ulong peerCapabilities,
        ReadOnlySpan<byte> clientToServerKey,
        ReadOnlySpan<byte> serverToClientKey,
        ReadOnlySpan<byte> postQuantumChainKey = default)
    {
        if (sessionId == 0) throw new ArgumentOutOfRangeException(nameof(sessionId), "data session id must be non-zero");
        ValidateKey(clientToServerKey, nameof(clientToServerKey));
        ValidateKey(serverToClientKey, nameof(serverToClientKey));
        return new Session(sessionId, initiator, version, localCapabilities, peerCapabilities, clientToServerKey, serverToClientKey, postQuantumChainKey);
    }

    /// <summary>True when the session has a post-quantum chain key that <see cref="Upgrade"/> can consume.</summary>
    public bool CanUpgradePostQuantum
    {
        get { lock (_gate) return _postQuantumChainKey != null; }
    }

    private static DirectionKeys CreateDirectionKeys(bool initiator, ReadOnlySpan<byte> c2s, ReadOnlySpan<byte> s2c)
    {
        ValidateKey(c2s, nameof(c2s));
        ValidateKey(s2c, nameof(s2c));
        Aes256GcmKey? send = null;
        try
        {
            send = new Aes256GcmKey(initiator ? c2s : s2c);
            return new DirectionKeys(send, new Aes256GcmKey(initiator ? s2c : c2s));
        }
        catch
        {
            send?.Dispose();
            throw;
        }
    }

    private static void ValidateKey(ReadOnlySpan<byte> key, string paramName)
    {
        if (key.Length != ProtocolConstants.KeySize)
            throw new ArgumentException("traffic key must be 32 bytes", paramName);
    }

    /// <summary>
    /// Installs phase-1 keys from clientToServer/serverToClient and switches new sends to
    /// phase 1. Phase-0 keys remain available for receive. This is the low-level key hook:
    /// <see cref="Upgrade"/> derives and installs those keys for a post-quantum session,
    /// and <see cref="PostQuantumExchange"/> drives the exchange that reaches it.
    /// </summary>
    public void InstallPhaseOneKeys(ReadOnlySpan<byte> clientToServerKey, ReadOnlySpan<byte> serverToClientKey)
    {
        ValidateKey(clientToServerKey, nameof(clientToServerKey));
        ValidateKey(serverToClientKey, nameof(serverToClientKey));
        var keys = CreateDirectionKeys(_initiator, clientToServerKey, serverToClientKey);
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_phaseKeys[1] != null)
            {
                keys.Dispose();
                throw new InvalidOperationException("phase-1 keys are already installed");
            }
            _phaseKeys[1] = keys;
            _sendPhase = 1;
            if (_postQuantumChainKey != null)
            {
                CryptographicOperations.ZeroMemory(_postQuantumChainKey);
                _postQuantumChainKey = null;
            }
        }
    }

    public void InstallPhaseOneKeys(UpgradedKeyMaterial keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        InstallPhaseOneKeys(keys.ClientToServer, keys.ServerToClient);
    }

    /// <summary>
    /// Runs the post-quantum upgrade (PROTOCOL.md §6): derives phase-1 keys from the
    /// stored chain key, the ML-KEM shared secret and the public transcript (ek||ct
    /// for the two-step exchange), installs them, switches new sends to phase 1 and
    /// consumes the chain key. Throws when the session has no chain key or has
    /// already upgraded.
    /// </summary>
    public void Upgrade(ReadOnlySpan<byte> sharedSecret, ReadOnlySpan<byte> transcript)
    {
        ValidateKey(sharedSecret, nameof(sharedSecret));
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_phaseKeys[1] != null)
                throw new InvalidOperationException("phase-1 keys are already installed");
            if (_postQuantumChainKey == null)
                throw new InvalidOperationException("the session has no post-quantum chain key to upgrade");
            UpgradedKeyMaterial material = SessionKeySchedule.DeriveUpgradedFromTranscript(_postQuantumChainKey, sharedSecret, transcript);
            var keys = CreateDirectionKeys(_initiator, material.ClientToServer, material.ServerToClient);
            _phaseKeys[1] = keys;
            _sendPhase = 1;
            CryptographicOperations.ZeroMemory(_postQuantumChainKey);
            _postQuantumChainKey = null;
        }
    }

    /// <summary>
    /// Drops the phase-0 receive keys after phase-1 keys are installed. A hybrid
    /// session that begins under phase 1 calls this so phase-0 packets are
    /// refused instead of accepted under superseded keys. Idempotent once phase 1
    /// is installed.
    /// </summary>
    public void DiscardPhaseZeroKeys()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_phaseKeys[1] == null)
                throw new InvalidOperationException("phase-1 keys must be installed before phase-0 keys can be discarded");
            DirectionKeys? zero = _phaseKeys[0];
            _phaseKeys[0] = null;
            zero?.Dispose();
        }
    }

    /// <summary>
    /// Seals one packet under the current send phase and that (phase, path) next packet
    /// number. On a session that negotiated CapPq this is phase 1 only: application
    /// data cannot be sealed before the KEM exchange has upgraded the session.
    /// </summary>
    public byte[] Send(ReadOnlySpan<byte> plaintext, byte path = 0)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            EnsureApplicationPhaseLocked();
            byte[] wire = new byte[checked(Overhead + plaintext.Length)];
            int written = SealLocked(_sendPhase, plaintext, wire, path, out _);
            if (written == wire.Length) return wire;
            return wire.AsSpan(0, written).ToArray();
        }
    }

    /// <summary>
    /// Seals one packet and returns the exact (phase, path, number) header that
    /// was written. Callers that schedule across paths use the header to match
    /// peer reports to the moment the packet left this end.
    /// </summary>
    public byte[] Send(ReadOnlySpan<byte> plaintext, byte path, out DataPacketHeader header)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            EnsureApplicationPhaseLocked();
            byte[] wire = new byte[checked(Overhead + plaintext.Length)];
            int written = SealLocked(_sendPhase, plaintext, wire, path, out ulong counter);
            if (written != wire.Length) wire = wire.AsSpan(0, written).ToArray();
            header = DataCounter.Unpack(counter);
            return wire;
        }
    }

    /// <summary>
    /// Seals one packet directly into a caller-owned wire buffer. The header, ciphertext
    /// and tag are written contiguously; no managed allocation is made. Returns the wire length.
    /// Throws while a post-quantum session is still on phase-0 keys; exchange frames use
    /// <see cref="SealInitialInto"/> instead.
    /// </summary>
    public int SealInto(ReadOnlySpan<byte> plaintext, Span<byte> wire, byte path = 0)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            EnsureApplicationPhaseLocked();
            return SealLocked(_sendPhase, plaintext, wire, path, out _);
        }
    }

    private void EnsureApplicationPhaseLocked()
    {
        if ((_negotiatedCapabilities & ProtocolV2.CapPq) != 0 && _sendPhase == 0)
            throw new InvalidOperationException("application data cannot be sealed under the handshake keys of a post-quantum session");
    }

    /// <summary>
    /// Seals one exchange frame under the phase-0 handshake keys whether or not the
    /// session has upgraded since. Used by the KEM exchange, which a peer that has not
    /// finished it must still be able to open.
    /// </summary>
    public byte[] SendInitial(ReadOnlySpan<byte> plaintext, byte path = 0)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            byte[] wire = new byte[checked(Overhead + plaintext.Length)];
            int written = SealLocked(0, plaintext, wire, path, out _);
            if (written == wire.Length) return wire;
            return wire.AsSpan(0, written).ToArray();
        }
    }

    /// <summary>Buffer-writing counterpart of <see cref="SendInitial"/>.</summary>
    public int SealInitialInto(ReadOnlySpan<byte> plaintext, Span<byte> wire, byte path = 0)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            return SealLocked(0, plaintext, wire, path, out _);
        }
    }

    private int SealLocked(int phase, ReadOnlySpan<byte> plaintext, Span<byte> wire, byte path, out ulong counter)
    {
        if (path >= ProtocolConstants.MaxPaths)
            throw new ArgumentOutOfRangeException(nameof(path), $"path must be below {ProtocolConstants.MaxPaths}");
        bool shortHeaders = UsesShortHeaders;
        int headerSize = shortHeaders ? ShortPacketCodec.HeaderSize : ProtocolConstants.DataHeaderSize;
        int needed = checked(headerSize + plaintext.Length + ProtocolConstants.TagSize);
        if (wire.Length < needed)
            throw new ArgumentException($"wire buffer must hold at least {needed} bytes", nameof(wire));
        var keys = _phaseKeys[phase] ?? throw new InvalidOperationException("send phase has no keys");
        ulong number = _sendNumbers[phase, path];
        if (number > DataCounter.NumberMask)
            throw new InvalidOperationException("packet numbers exhausted for this phase and path");
        counter = DataCounter.Pack((byte)phase, path, number);
        if (shortHeaders)
        {
            ShortPacketCodec.SealInto(keys.Send, _sessionId, counter, plaintext, wire);
        }
        else
        {
            Span<byte> header = wire[..ProtocolConstants.DataHeaderSize];
            BinaryPrimitives.WriteUInt32BigEndian(header, _sessionId);
            BinaryPrimitives.WriteUInt64BigEndian(header[4..], counter);
            Span<byte> nonce = stackalloc byte[ProtocolConstants.NonceSize];
            BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], counter);
            keys.Send.Seal(
                nonce,
                plaintext,
                wire.Slice(ProtocolConstants.DataHeaderSize, plaintext.Length),
                wire.Slice(ProtocolConstants.DataHeaderSize + plaintext.Length, ProtocolConstants.TagSize),
                header);
        }
        _sendNumbers[phase, path] = number + 1;
        return needed;
    }

    /// <summary>
    /// Opens one packet into caller-owned plaintext memory without allocating. The
    /// status and replay semantics are the same as <see cref="Open"/>; the destination
    /// must be at least wire.Length - <see cref="Overhead"/> bytes. On a Cap312 session
    /// the 56-bit number is first reconstructed from the window's highest accepted number
    /// and only admitted after authentication succeeds. The span is only written on success.
    /// </summary>
    public SessionOpenStatus OpenInto(ReadOnlySpan<byte> wire, Span<byte> plaintext, out int plaintextLength, out DataPacketHeader header)
    {
        plaintextLength = 0;
        header = default;
        lock (_gate)
        {
            ThrowIfDisposed();
            bool shortHeaders = UsesShortHeaders;
            int headerSize = shortHeaders ? ShortPacketCodec.HeaderSize : ProtocolConstants.DataHeaderSize;
            int overhead = headerSize + ProtocolConstants.TagSize;
            if (wire.Length < overhead)
                return SessionOpenStatus.TooShort;
            uint sessionId;
            ulong counter;
            if (shortHeaders)
            {
                if (!ShortPacketCodec.TryReadHeader(wire, out sessionId, out byte headerPhase, out byte headerPath, out uint low24))
                    return SessionOpenStatus.TooShort;
                ReplayWindow? known = headerPath < ProtocolConstants.MaxPaths ? _windows[headerPhase, headerPath] : null;
                ulong nextNumber = known is { Initialized: true } ? known.Highest + 1 : 0;
                ulong number = ShortCounterReconstruction.ReconstructNumber(nextNumber, low24);
                counter = ((ulong)wire[ShortPacketCodec.CounterByteOffset] << 56) | number;
                header = DataCounter.Unpack(counter);
            }
            else
            {
                sessionId = BinaryPrimitives.ReadUInt32BigEndian(wire);
                counter = BinaryPrimitives.ReadUInt64BigEndian(wire[4..12]);
                header = DataCounter.Unpack(counter);
            }
            if (sessionId != _sessionId)
                return SessionOpenStatus.WrongSession;
            if (!header.IsValidPath)
                return SessionOpenStatus.PathOutOfRange;
            int phase = header.Phase;
            var keys = _phaseKeys[phase];
            if (keys == null)
                return SessionOpenStatus.PhaseUnavailable;
            int ciphertextLength = wire.Length - overhead;
            if (plaintext.Length < ciphertextLength)
                throw new ArgumentException("plaintext buffer is too small", nameof(plaintext));
            if (ciphertextLength > 0 && plaintext.Overlaps(wire.Slice(headerSize, ciphertextLength)))
                throw new ArgumentException("plaintext buffer must not overlap the ciphertext", nameof(plaintext));
            if (shortHeaders)
            {
                if (!ShortPacketCodec.TryOpenInto(keys.Recv, _sessionId, counter, wire, plaintext[..ciphertextLength], out _))
                    return SessionOpenStatus.AuthFailed;
            }
            else
            {
                Span<byte> nonce = stackalloc byte[ProtocolConstants.NonceSize];
                BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], counter);
                try
                {
                    keys.Recv.Open(
                        nonce,
                        wire.Slice(headerSize, ciphertextLength),
                        wire.Slice(wire.Length - ProtocolConstants.TagSize, ProtocolConstants.TagSize),
                        plaintext[..ciphertextLength],
                        wire[..headerSize]);
                }
                catch (CryptographicException)
                {
                    return SessionOpenStatus.AuthFailed;
                }
            }
            if (!PostQuantumPhaseAllowed(phase, plaintext[..ciphertextLength]))
                return SessionOpenStatus.PostQuantumPhaseMismatch;
            var window = _windows[phase, header.Path];
            if (window == null)
            {
                window = new ReplayWindow();
                _windows[phase, header.Path] = window;
            }
            var verdict = window.Admit(header.Number);
            if (verdict == ReplayVerdict.Duplicate)
                return SessionOpenStatus.ReplayDuplicate;
            if (verdict == ReplayVerdict.TooOld)
                return SessionOpenStatus.ReplayTooOld;
            plaintextLength = ciphertextLength;
            return SessionOpenStatus.Ok;
        }
    }

    /// <summary>Authenticates, decrypts, then applies the per-(phase, path) replay window. Never throws on bad wire bytes.</summary>
    public SessionOpenResult Open(ReadOnlySpan<byte> wire)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            bool shortHeaders = UsesShortHeaders;
            int headerSize = shortHeaders ? ShortPacketCodec.HeaderSize : ProtocolConstants.DataHeaderSize;
            int overhead = headerSize + ProtocolConstants.TagSize;
            if (wire.Length < overhead)
                return new SessionOpenResult(SessionOpenStatus.TooShort, null, default);

            uint sessionId;
            ulong counter;
            DataPacketHeader header;
            if (shortHeaders)
            {
                if (!ShortPacketCodec.TryReadHeader(wire, out sessionId, out byte headerPhase, out byte headerPath, out uint low24))
                    return new SessionOpenResult(SessionOpenStatus.TooShort, null, default);
                ReplayWindow? known = headerPath < ProtocolConstants.MaxPaths ? _windows[headerPhase, headerPath] : null;
                ulong nextNumber = known is { Initialized: true } ? known.Highest + 1 : 0;
                ulong number = ShortCounterReconstruction.ReconstructNumber(nextNumber, low24);
                counter = ((ulong)wire[ShortPacketCodec.CounterByteOffset] << 56) | number;
                header = DataCounter.Unpack(counter);
            }
            else
            {
                sessionId = BinaryPrimitives.ReadUInt32BigEndian(wire);
                counter = BinaryPrimitives.ReadUInt64BigEndian(wire[4..12]);
                header = DataCounter.Unpack(counter);
            }
            if (sessionId != _sessionId)
                return new SessionOpenResult(SessionOpenStatus.WrongSession, null, header);
            if (!header.IsValidPath)
                return new SessionOpenResult(SessionOpenStatus.PathOutOfRange, null, header);
            int phase = header.Phase;
            var keys = _phaseKeys[phase];
            if (keys == null)
                return new SessionOpenResult(SessionOpenStatus.PhaseUnavailable, null, header);

            int ciphertextLength = wire.Length - overhead;
            var plaintext = new byte[ciphertextLength];
            if (shortHeaders)
            {
                if (!ShortPacketCodec.TryOpenInto(keys.Recv, _sessionId, counter, wire, plaintext, out _))
                    return new SessionOpenResult(SessionOpenStatus.AuthFailed, null, header);
            }
            else
            {
                Span<byte> nonce = stackalloc byte[ProtocolConstants.NonceSize];
                BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], counter);
                try
                {
                    keys.Recv.Open(
                        nonce,
                        wire.Slice(headerSize, ciphertextLength),
                        wire.Slice(wire.Length - ProtocolConstants.TagSize, ProtocolConstants.TagSize),
                        plaintext,
                        wire[..headerSize]);
                }
                catch (CryptographicException)
                {
                    return new SessionOpenResult(SessionOpenStatus.AuthFailed, null, header);
                }
            }
            if (!PostQuantumPhaseAllowed(phase, plaintext))
                return new SessionOpenResult(SessionOpenStatus.PostQuantumPhaseMismatch, null, header);

            var window = _windows[phase, header.Path];
            if (window == null)
            {
                window = new ReplayWindow();
                _windows[phase, header.Path] = window;
            }
            var verdict = window.Admit(header.Number);
            if (verdict == ReplayVerdict.Duplicate)
                return new SessionOpenResult(SessionOpenStatus.ReplayDuplicate, null, header);
            if (verdict == ReplayVerdict.TooOld)
                return new SessionOpenResult(SessionOpenStatus.ReplayTooOld, null, header);
            return new SessionOpenResult(SessionOpenStatus.Ok, plaintext, header);
        }
    }

    /// <summary>
    /// On a session that negotiated CapPq, phase-0 keys carry only KEM frames and
    /// phase-1 keys carry only non-KEM frames; the rule holds for the session's life.
    /// </summary>
    private bool PostQuantumPhaseAllowed(int phase, ReadOnlySpan<byte> plaintext)
    {
        if ((_negotiatedCapabilities & ProtocolV2.CapPq) == 0) return true;
        if (plaintext.IsEmpty) return false;
        bool isKem = (byte)(plaintext[0] & TunnelFrameCodec.TypeBits) == (byte)TunnelFrameType.Kem;
        return isKem == (phase == 0);
    }

    /// <summary>Sum of admitted peer packets and the highest implied number over all windows.</summary>
    public (ulong Received, ulong Of) Arrived
    {
        get
        {
            lock (_gate)
            {
                ulong received = 0, of = 0;
                for (int phase = 0; phase < 2; phase++)
                for (int path = 0; path < ProtocolConstants.MaxPaths; path++)
                {
                    var w = _windows[phase, path];
                    if (w == null || !w.Initialized) continue;
                    received += w.AcceptedCount;
                    of += w.Highest + 1;
                }
                return (received, of);
            }
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(Session));
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var keys in _phaseKeys) keys?.Dispose();
            _phaseKeys[0] = null;
            _phaseKeys[1] = null;
            if (_postQuantumChainKey != null)
            {
                CryptographicOperations.ZeroMemory(_postQuantumChainKey);
                _postQuantumChainKey = null;
            }
        }
    }
}
