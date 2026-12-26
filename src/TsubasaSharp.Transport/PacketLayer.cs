using System.Buffers.Binary;
using System.Security.Cryptography;
using TsubasaSharp.Crypto;

namespace TsubasaSharp.Transport;

/// <summary>Replay protection for one (phase, path) counter space: a sliding 8128-bit window.</summary>
internal sealed class ReplayWindow
{
    public const int Size = 8128;
    private const int WordCount = Size / 64; // 127 words, exactly 8128 bits
    private readonly ulong[] _bits = new ulong[WordCount];
    private readonly ulong[] _temp = new ulong[WordCount];
    private bool _has;
    private ulong _max;

    public bool HasAccepted => _has;
    public ulong Next => _has ? _max + 1 : 0;
    public ulong Highest => _max;

    /// <summary>Records an authenticated counter. False means a duplicate or a counter older than the window.</summary>
    public bool Accept(ulong counter)
    {
        if (!_has)
        {
            _has = true;
            _max = counter;
            Array.Clear(_bits);
            _bits[0] = 1;
            return true;
        }
        if (counter > _max)
        {
            ulong shift = counter - _max;
            if (shift >= Size) Array.Clear(_bits);
            else
            {
                int words = (int)(shift / 64);
                int bits = (int)(shift % 64);
                for (int i = 0; i < WordCount; i++)
                {
                    int src = i - words;
                    ulong value = 0;
                    if (src >= 0)
                    {
                        value = _bits[src] << bits;
                        if (bits != 0 && src - 1 >= 0) value |= _bits[src - 1] >> (64 - bits);
                    }
                    _temp[i] = value;
                }
                Array.Copy(_temp, _bits, WordCount);
            }
            _bits[0] |= 1;
            _max = counter;
            return true;
        }
        ulong delta = _max - counter;
        if (delta >= Size) return false;
        int word = (int)(delta >> 6);
        ulong mask = 1UL << (int)(delta & 63);
        if ((_bits[word] & mask) != 0) return false;
        _bits[word] |= mask;
        return true;
    }
}

internal enum OpenResult
{
    Ok,
    NotOurs,
    AuthFailed,
    Replay,
    WrongPhase,
}

/// <summary>
/// Session-id / counter header protection for the latest v2 data packet (full 12-byte header,
/// or the 8-byte Cap312 short header). It owns phase-0 (handshake) and phase-1 (PQ) keys and the
/// replay windows of path 0 for both phases. Packet numbers restart at 0 for each phase.
/// </summary>
internal sealed class PacketLayer : IDisposable
{
    public const int FullHeaderSize = 12;
    public const int ShortHeaderSize = 8;
    public const int TagSize = 16;
    public const ulong NumberMask = (1UL << 56) - 1;
    public const uint HeaderWindow = 1u << 24;
    public const uint HeaderHalfWindow = 1u << 23;

    private readonly uint _sessionId;
    private readonly bool _short;
    private readonly bool _client;
    private readonly ReplayWindow[] _receiveWindows = { new(), new() };
    private readonly ulong[] _sendNumbers = new ulong[2];
    private Aes256GcmKey? _send0, _recv0, _send1, _recv1;
    private bool _disposed;

    public PacketLayer(uint sessionId, bool client, bool shortHeaders)
    {
        _sessionId = sessionId;
        _client = client;
        _short = shortHeaders;
    }

    public uint SessionId => _sessionId;
    public bool ShortHeaders => _short;
    public bool HasPhase1 => _send1 is not null && _recv1 is not null;
    public int FullOverhead => FullHeaderSize + TagSize;
    public int CurrentOverhead => (_short ? ShortHeaderSize : FullHeaderSize) + TagSize;
    public ReplayWindow Window(int phase) => _receiveWindows[phase];

    public void SetInitialKeys(ReadOnlySpan<byte> clientToServer, ReadOnlySpan<byte> serverToClient)
    {
        _send0?.Dispose();
        _recv0?.Dispose();
        _send0 = new Aes256GcmKey(_client ? clientToServer : serverToClient);
        _recv0 = new Aes256GcmKey(_client ? serverToClient : clientToServer);
    }

    public void SetUpgradedKeys(ReadOnlySpan<byte> clientToServer, ReadOnlySpan<byte> serverToClient)
    {
        _send1?.Dispose();
        _recv1?.Dispose();
        _send1 = new Aes256GcmKey(_client ? clientToServer : serverToClient);
        _recv1 = new Aes256GcmKey(_client ? serverToClient : clientToServer);
    }

    /// <summary>Next outgoing packet number of a phase (not yet used).</summary>
    public ulong NextSendNumber(int phase) => _sendNumbers[phase];

    public static void WriteNonce(ulong counter, Span<byte> nonce)
    {
        nonce[..4].Clear();
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..12], counter);
    }

    /// <summary>Seals plaintext under the given phase's key with path 0 and increments that phase's packet number.</summary>
    public byte[] Seal(int phase, ReadOnlySpan<byte> plaintext)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (phase is not (0 or 1)) throw new ArgumentOutOfRangeException(nameof(phase));
        Aes256GcmKey key = phase == 0 ? _send0! : _send1!;
        if (key is null) throw new InvalidOperationException("keys for phase " + phase + " are not installed");
        ulong number = _sendNumbers[phase];
        if (number > NumberMask) throw new InvalidOperationException("packet number space exhausted");
        _sendNumbers[phase] = number + 1;
        ulong counter = ((ulong)(uint)phase << 63) | number; // path 0
        int headerSize = _short ? ShortHeaderSize : FullHeaderSize;
        var wire = new byte[headerSize + plaintext.Length + TagSize];
        BinaryPrimitives.WriteUInt32BigEndian(wire, _sessionId);
        if (_short)
        {
            wire[4] = (byte)(counter >> 56);
            wire[5] = (byte)(counter >> 16);
            wire[6] = (byte)(counter >> 8);
            wire[7] = (byte)counter;
        }
        else
        {
            BinaryPrimitives.WriteUInt64BigEndian(wire.AsSpan(4), counter);
        }
        Span<byte> nonce = stackalloc byte[12];
        WriteNonce(counter, nonce);
        key.Seal(nonce, plaintext, wire.AsSpan(headerSize, plaintext.Length), wire.AsSpan(headerSize + plaintext.Length, TagSize), wire.AsSpan(0, headerSize));
        return wire;
    }

    /// <summary>Authenticates a datagram and admits its counter into the replay window only after successful AEAD open.</summary>
    public OpenResult TryOpen(ReadOnlySpan<byte> wire, out int phase, out ulong counter, out byte[]? plaintext)
    {
        phase = 0;
        counter = 0;
        plaintext = null;
        if (_disposed) return OpenResult.NotOurs;
        int headerSize = _short ? ShortHeaderSize : FullHeaderSize;
        if (wire.Length < headerSize + TagSize) return OpenResult.NotOurs;
        if (BinaryPrimitives.ReadUInt32BigEndian(wire) != _sessionId) return OpenResult.NotOurs;
        ulong number;
        if (_short)
        {
            byte counterByte = wire[4];
            phase = counterByte >> 7;
            int path = counterByte & 0x7F;
            if (path != 0) return OpenResult.NotOurs;
            uint low = ((uint)wire[5] << 16) | ((uint)wire[6] << 8) | wire[7];
            number = ReconstructNumber(_receiveWindows[phase].Next, low);
            counter = ((ulong)(uint)phase << 63) | number;
        }
        else
        {
            ulong raw = BinaryPrimitives.ReadUInt64BigEndian(wire[4..12]);
            phase = (int)(raw >> 63);
            int path = (int)((raw >> 56) & 0x7F);
            if (path != 0) return OpenResult.NotOurs;
            number = raw & NumberMask;
            counter = raw;
        }
        Aes256GcmKey? key = phase == 0 ? _recv0 : _recv1;
        if (key is null) return OpenResult.NotOurs;
        int ciphertextLength = wire.Length - headerSize - TagSize;
        var opened = new byte[ciphertextLength];
        Span<byte> nonce = stackalloc byte[12];
        WriteNonce(counter, nonce);
        try
        {
            key.Open(nonce, wire.Slice(headerSize, ciphertextLength), wire[^TagSize..], opened, wire[..headerSize]);
        }
        catch (CryptographicException)
        {
            return OpenResult.AuthFailed;
        }
        if (!_receiveWindows[phase].Accept(number)) return OpenResult.Replay;
        plaintext = opened;
        return OpenResult.Ok;
    }

    /// <summary>Reconstructs a 56-bit counter around next (the number after the highest accepted), ties ahead.</summary>
    public static ulong ReconstructNumber(ulong next, uint low24)
    {
        ulong low = low24 & 0xFFFFFFUL;
        ulong n = (next & ~0xFFFFFFUL) | low;
        unchecked
        {
            if (n + HeaderHalfWindow <= next) n += HeaderWindow;
            else if (n > next + HeaderHalfWindow && n >= HeaderWindow) n -= HeaderWindow;
        }
        return n & NumberMask;
    }

    /// <summary>Reconstructs the low bits of a short-frame number around anchor; an exact half-window tie goes behind the anchor.</summary>
    public static uint ReconstructLowBits(uint anchor, uint truncated, int bits)
    {
        if (bits != 16 && bits != 24) throw new ArgumentOutOfRangeException(nameof(bits));
        uint mask = bits == 16 ? 0xFFFFu : 0xFFFFFFu;
        uint low = truncated & mask;
        uint delta = unchecked(low - anchor) & mask;
        int signed = (int)(delta << (32 - bits)) >> (32 - bits);
        return unchecked(anchor + (uint)signed);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _send0?.Dispose();
        _recv0?.Dispose();
        _send1?.Dispose();
        _recv1?.Dispose();
        _send0 = _recv0 = _send1 = _recv1 = null;
    }
}
