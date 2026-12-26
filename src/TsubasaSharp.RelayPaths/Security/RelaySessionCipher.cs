using System.Buffers.Binary;
using System.Security.Cryptography;

namespace TsubasaSharp.RelayPaths;

public enum RelayOpenError
{
    None,
    ShortPacket,
    WrongSession,
    InvalidPath,
    KeyUnavailable,
    AuthenticationFailed,
    ReplayDuplicate,
    ReplayTooOld,
}

public sealed class OpenedRelayPacket
{
    internal OpenedRelayPacket(byte[] plaintext, RelayCounter counter)
    {
        Plaintext = plaintext;
        Counter = counter;
    }

    public byte[] Plaintext { get; }
    public RelayCounter Counter { get; }
    public int Path => Counter.Path;
    public int Phase => Counter.Phase;
}

/// <summary>
/// Latest session data-plane header/AEAD and anti-replay state without transport IO or key
/// agreement. A caller installs AES-256-GCM keys for each direction and phase. Open checks
/// header length, session id, path, phase, AEAD tag, and only then the replay window.
/// </summary>
public sealed class RelaySessionCipher : IDisposable
{
    public const int LongHeaderLength = 12;
    public const int ShortHeaderLength = 8;
    public const int TagLength = 16;

    private readonly AesGcm?[] _sendKeys = new AesGcm?[2];
    private readonly AesGcm?[] _receiveKeys = new AesGcm?[2];
    private readonly ReplayWindow?[,] _windows = new ReplayWindow?[2, RelayWireConstants.MaxPaths];
    private readonly ulong[,] _sendNumbers = new ulong[2, RelayWireConstants.MaxPaths];
    private bool _disposed;

    public RelaySessionCipher(uint sessionId)
    {
        if (sessionId == 0) throw new ArgumentOutOfRangeException(nameof(sessionId));
        SessionId = sessionId;
    }

    public uint SessionId { get; }
    public bool UsesShortHeaders { get; private set; }
    public int SendPhase { get; set; }
    public int HeaderLength => UsesShortHeaders ? ShortHeaderLength : LongHeaderLength;

    public void EnableShortHeaders() => UsesShortHeaders = true;

    public void InstallKeys(int phase, ReadOnlySpan<byte> sendKey, ReadOnlySpan<byte> receiveKey)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (phase is not (0 or 1)) throw new ArgumentOutOfRangeException(nameof(phase));
        if (sendKey.Length != 32 || receiveKey.Length != 32)
        {
            throw new ArgumentException("Latest session keys are 32-byte AES-256 keys.");
        }

        AesGcm send = new(sendKey, TagLength);
        AesGcm receive = new(receiveKey, TagLength);
        _sendKeys[phase]?.Dispose();
        _receiveKeys[phase]?.Dispose();
        _sendKeys[phase] = send;
        _receiveKeys[phase] = receive;
    }

    public byte[] Seal(int path, ReadOnlySpan<byte> plaintext)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if ((uint)path >= RelayWireConstants.MaxPaths) throw new ArgumentOutOfRangeException(nameof(path));
        if (SendPhase is not (0 or 1)) throw new InvalidOperationException("SendPhase must be zero or one.");
        AesGcm key = _sendKeys[SendPhase] ?? throw new InvalidOperationException("No send key is installed for this phase.");
        ulong number = _sendNumbers[SendPhase, path];
        if (number > RelayCounter.NumberMask)
        {
            throw new InvalidOperationException("The path's 56-bit packet number space is exhausted.");
        }

        RelayCounter counter = new(SendPhase, path, number);
        _sendNumbers[SendPhase, path] = number + 1;
        int head = HeaderLength;
        byte[] wire = new byte[head + plaintext.Length + TagLength];
        BinaryPrimitives.WriteUInt32BigEndian(wire.AsSpan(0, 4), SessionId);
        if (UsesShortHeaders)
        {
            wire[4] = (byte)(counter.Raw >> 56);
            wire[5] = (byte)(counter.Number >> 16);
            wire[6] = (byte)(counter.Number >> 8);
            wire[7] = (byte)counter.Number;
        }
        else
        {
            BinaryPrimitives.WriteUInt64BigEndian(wire.AsSpan(4, 8), counter.Raw);
        }

        Span<byte> nonce = stackalloc byte[12];
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], counter.Raw);
        key.Encrypt(nonce, plaintext, wire.AsSpan(head, plaintext.Length), wire.AsSpan(head + plaintext.Length, TagLength), wire.AsSpan(0, head));
        return wire;
    }

    public bool TryOpen(ReadOnlySpan<byte> wire, out OpenedRelayPacket? packet, out RelayOpenError error)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        packet = null;
        int head = HeaderLength;
        if (wire.Length < head + TagLength)
        {
            error = RelayOpenError.ShortPacket;
            return false;
        }

        if (BinaryPrimitives.ReadUInt32BigEndian(wire[..4]) != SessionId)
        {
            error = RelayOpenError.WrongSession;
            return false;
        }

        int path = wire[4] & 0x7f;
        if (path >= RelayWireConstants.MaxPaths)
        {
            error = RelayOpenError.InvalidPath;
            return false;
        }

        int phase = wire[4] >> 7;
        AesGcm? key = _receiveKeys[phase];
        if (key is null)
        {
            error = RelayOpenError.KeyUnavailable;
            return false;
        }

        ReplayWindow? window = _windows[phase, path];
        ulong next = window is { Initialized: true } ? window.Last + 1 : 0;
        ulong raw;
        if (UsesShortHeaders)
        {
            raw = ShortCounter.FullCounter(wire[4], wire[5], wire[6], wire[7], next);
        }
        else
        {
            raw = BinaryPrimitives.ReadUInt64BigEndian(wire.Slice(4, 8));
        }

        if (!RelayCounter.TryFromRaw(raw, out RelayCounter counter) || counter.Path != path || counter.Phase != phase)
        {
            error = RelayOpenError.InvalidPath;
            return false;
        }

        byte[] plaintext = new byte[wire.Length - head - TagLength];
        Span<byte> nonce = stackalloc byte[12];
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], raw);
        try
        {
            key.Decrypt(nonce, wire.Slice(head, plaintext.Length), wire.Slice(wire.Length - TagLength, TagLength), plaintext, wire[..head]);
        }
        catch (CryptographicException)
        {
            error = RelayOpenError.AuthenticationFailed;
            return false;
        }

        window ??= new ReplayWindow();
        _windows[phase, path] = window;
        ReplayVerdict verdict = window.Admit(counter.Number);
        if (verdict == ReplayVerdict.Duplicate)
        {
            error = RelayOpenError.ReplayDuplicate;
            return false;
        }

        if (verdict == ReplayVerdict.TooOld)
        {
            error = RelayOpenError.ReplayTooOld;
            return false;
        }

        error = RelayOpenError.None;
        packet = new OpenedRelayPacket(plaintext, counter);
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        for (int i = 0; i < 2; i++)
        {
            _sendKeys[i]?.Dispose();
            _receiveKeys[i]?.Dispose();
            _sendKeys[i] = null;
            _receiveKeys[i] = null;
        }
    }
}