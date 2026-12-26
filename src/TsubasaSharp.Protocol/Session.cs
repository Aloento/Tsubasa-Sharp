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
        ReadOnlySpan<byte> serverToClientKey)
    {
        _sessionId = sessionId;
        _initiator = initiator;
        _version = version;
        _localCapabilities = localCapabilities;
        _peerCapabilities = peerCapabilities;
        _negotiatedCapabilities = localCapabilities & peerCapabilities;
        _phaseKeys[0] = CreateDirectionKeys(initiator, clientToServerKey, serverToClientKey);
    }

    public uint SessionId => _sessionId;
    public bool IsInitiator => _initiator;
    public byte Version => _version;
    public ulong LocalCapabilities => _localCapabilities;
    public ulong PeerCapabilities => _peerCapabilities;
    public ulong NegotiatedCapabilities => _negotiatedCapabilities;
    public bool Has(ulong capabilities) => (_negotiatedCapabilities & capabilities) == capabilities;
    public bool PeerAnnounced(ulong capabilities) => (_peerCapabilities & capabilities) != 0;

    public int SendPhase
    {
        get { lock (_gate) return _sendPhase; }
    }

    /// <summary>Creates a phase-0 session directly from raw traffic keys; used by tests and advanced callers.</summary>
    public static Session CreateFromKeys(
        uint sessionId,
        bool initiator,
        byte version,
        ulong localCapabilities,
        ulong peerCapabilities,
        ReadOnlySpan<byte> clientToServerKey,
        ReadOnlySpan<byte> serverToClientKey)
    {
        if (sessionId == 0) throw new ArgumentOutOfRangeException(nameof(sessionId), "data session id must be non-zero");
        ValidateKey(clientToServerKey, nameof(clientToServerKey));
        ValidateKey(serverToClientKey, nameof(serverToClientKey));
        return new Session(sessionId, initiator, version, localCapabilities, peerCapabilities, clientToServerKey, serverToClientKey);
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
    /// phase 1. Phase-0 keys remain available for receive. This is the low-level key hook;
    /// deriving those keys from a PQ exchange is not implemented.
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
        }
    }

    public void InstallPhaseOneKeys(UpgradedKeyMaterial keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        InstallPhaseOneKeys(keys.ClientToServer, keys.ServerToClient);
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

    /// <summary>Seals one packet under the current send phase and that (phase, path) next packet number.</summary>
    public byte[] Send(ReadOnlySpan<byte> plaintext, byte path = 0)
    {
        byte[] wire = new byte[ProtocolConstants.DataOverhead + plaintext.Length];
        int written = SealInto(plaintext, wire, path);
        if (written == wire.Length) return wire;
        return wire.AsSpan(0, written).ToArray();
    }

    /// <summary>
    /// Seals one packet directly into a caller-owned wire buffer. The header, ciphertext
    /// and tag are written contiguously; no managed allocation is made. Returns the wire length.
    /// </summary>
    public int SealInto(ReadOnlySpan<byte> plaintext, Span<byte> wire, byte path = 0)
    {
        if (path >= ProtocolConstants.MaxPaths)
            throw new ArgumentOutOfRangeException(nameof(path), $"path must be below {ProtocolConstants.MaxPaths}");
        int needed = ProtocolConstants.DataOverhead + plaintext.Length;
        if (wire.Length < needed)
            throw new ArgumentException($"wire buffer must hold at least {needed} bytes", nameof(wire));
        lock (_gate)
        {
            ThrowIfDisposed();
            int phase = _sendPhase;
            var keys = _phaseKeys[phase] ?? throw new InvalidOperationException("send phase has no keys");
            ulong number = _sendNumbers[phase, path];
            if (number > DataCounter.NumberMask)
                throw new InvalidOperationException("packet numbers exhausted for this phase and path");
            ulong counter = DataCounter.Pack((byte)phase, path, number);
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
            _sendNumbers[phase, path] = number + 1;
            return needed;
        }
    }

    /// <summary>
    /// Opens one packet into caller-owned plaintext memory without allocating. The
    /// status and replay semantics are the same as <see cref="Open"/>; the destination
    /// must be at least wire.Length - 28 bytes. The span is only written on success.
    /// </summary>
    public SessionOpenStatus OpenInto(ReadOnlySpan<byte> wire, Span<byte> plaintext, out int plaintextLength, out DataPacketHeader header)
    {
        plaintextLength = 0;
        header = default;
        lock (_gate)
        {
            ThrowIfDisposed();
            if (wire.Length < ProtocolConstants.DataHeaderSize + ProtocolConstants.TagSize)
                return SessionOpenStatus.TooShort;
            uint sessionId = BinaryPrimitives.ReadUInt32BigEndian(wire);
            ulong counter = BinaryPrimitives.ReadUInt64BigEndian(wire[4..12]);
            header = DataCounter.Unpack(counter);
            if (sessionId != _sessionId)
                return SessionOpenStatus.WrongSession;
            if (!header.IsValidPath)
                return SessionOpenStatus.PathOutOfRange;
            int phase = header.Phase;
            var keys = _phaseKeys[phase];
            if (keys == null)
                return SessionOpenStatus.PhaseUnavailable;
            int ciphertextLength = wire.Length - ProtocolConstants.DataHeaderSize - ProtocolConstants.TagSize;
            if (plaintext.Length < ciphertextLength)
                throw new ArgumentException("plaintext buffer is too small", nameof(plaintext));
            if (ciphertextLength > 0 && plaintext.Overlaps(wire.Slice(ProtocolConstants.DataHeaderSize, ciphertextLength)))
                throw new ArgumentException("plaintext buffer must not overlap the ciphertext", nameof(plaintext));
            Span<byte> nonce = stackalloc byte[ProtocolConstants.NonceSize];
            BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], counter);
            try
            {
                keys.Recv.Open(
                    nonce,
                    wire.Slice(ProtocolConstants.DataHeaderSize, ciphertextLength),
                    wire.Slice(wire.Length - ProtocolConstants.TagSize, ProtocolConstants.TagSize),
                    plaintext[..ciphertextLength],
                    wire[..ProtocolConstants.DataHeaderSize]);
            }
            catch (CryptographicException)
            {
                return SessionOpenStatus.AuthFailed;
            }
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
            if (wire.Length < ProtocolConstants.DataHeaderSize + ProtocolConstants.TagSize)
                return new SessionOpenResult(SessionOpenStatus.TooShort, null, default);

            uint sessionId = BinaryPrimitives.ReadUInt32BigEndian(wire);
            ulong counter = BinaryPrimitives.ReadUInt64BigEndian(wire[4..12]);
            DataPacketHeader header = DataCounter.Unpack(counter);
            if (sessionId != _sessionId)
                return new SessionOpenResult(SessionOpenStatus.WrongSession, null, header);
            if (!header.IsValidPath)
                return new SessionOpenResult(SessionOpenStatus.PathOutOfRange, null, header);
            int phase = header.Phase;
            var keys = _phaseKeys[phase];
            if (keys == null)
                return new SessionOpenResult(SessionOpenStatus.PhaseUnavailable, null, header);

            int ciphertextLength = wire.Length - ProtocolConstants.DataHeaderSize - ProtocolConstants.TagSize;
            var plaintext = new byte[ciphertextLength];
            Span<byte> nonce = stackalloc byte[ProtocolConstants.NonceSize];
            BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], counter);
            try
            {
                keys.Recv.Open(
                    nonce,
                    wire.Slice(ProtocolConstants.DataHeaderSize, ciphertextLength),
                    wire.Slice(wire.Length - ProtocolConstants.TagSize, ProtocolConstants.TagSize),
                    plaintext,
                    wire[..ProtocolConstants.DataHeaderSize]);
            }
            catch (CryptographicException)
            {
                return new SessionOpenResult(SessionOpenStatus.AuthFailed, null, header);
            }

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
        }
    }
}
