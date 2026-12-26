using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using TsubasaSharp.Protocol;

namespace TsubasaSharp.Look;

/// <summary>
/// Short-header carrier for look data packets. An inner Tsubasa session packet
/// (12-byte header, ciphertext, 16-byte tag) is wrapped in a QUIC 1-RTT-shaped
/// short header: the first byte has the fixed bit set, the client adds an
/// 8-byte connection ID derived from (session id, path), and the first 12 bytes
/// are masked with AES-ECB over 16 bytes of ciphertext-derived sample material.
/// The server's packets carry no connection ID. Both directions use one
/// direction-independent header-protection key derived from the pre-shared key.
/// </summary>
public sealed class QuicLookDataShaper
{
    public const int ClientOverhead = 9;
    public const int ServerOverhead = 1;
    public const int ConnectionIdLength = 8;
    public const int MaskedHeaderLength = 12;
    public const int SampleLength = 16;
    public const int MinInnerLength = 28;

    private readonly byte[] _psk;
    private readonly byte[] _hpKey;
    private readonly bool _client;
    private readonly ILookRandom _random;

    public QuicLookDataShaper(ReadOnlySpan<byte> psk, bool client, ILookRandom? random = null)
    {
        QuicLookCrypto.RequirePsk(psk);
        _psk = psk.ToArray();
        _client = client;
        _random = random ?? SystemLookRandom.Shared;
        _hpKey = DeriveHeaderProtectionKey(psk);
    }

    public bool IsClient => _client;
    public int Overhead => _client ? ClientOverhead : ServerOverhead;

    /// <summary>HKDF-Expand(psk, "tsubasa quic data hp v1", 16).</summary>
    public static byte[] DeriveHeaderProtectionKey(ReadOnlySpan<byte> psk)
    {
        QuicLookCrypto.RequirePsk(psk);
        return HKDF.Expand(HashAlgorithmName.SHA256, psk.ToArray(), 16, Encoding.ASCII.GetBytes("tsubasa quic data hp v1"));
    }

    /// <summary>First 8 bytes of AES-ECB(cidKey, sessionId || path || zeros) with the phase bit cleared.</summary>
    public static byte[] DeriveConnectionId(ReadOnlySpan<byte> psk, uint sessionId, byte path)
    {
        QuicLookCrypto.RequirePsk(psk);
        byte[] cidKey = HKDF.Expand(HashAlgorithmName.SHA256, psk.ToArray(), 16, Encoding.ASCII.GetBytes("tsubasa quic data cid v1"));
        byte[] block = new byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(block, sessionId);
        block[4] = (byte)(path & 0x7f);
        using Aes aes = Aes.Create();
        aes.Key = cidKey;
        byte[] encrypted = new byte[16];
        aes.EncryptEcb(block, encrypted, PaddingMode.None);
        return encrypted.AsSpan(0, ConnectionIdLength).ToArray();
    }

    /// <summary>Wraps one inner Tsubasa packet as a QUIC short-header data packet.</summary>
    public byte[] Wrap(ReadOnlySpan<byte> inner)
    {
        if (inner.Length < MinInnerLength)
            throw new ArgumentException($"Inner session packet must be at least {MinInnerLength} bytes.", nameof(inner));
        int at = _client ? ClientOverhead : ServerOverhead;
        byte[] output = new byte[at + inner.Length];
        output[0] = (byte)(0x40 | _random.NextInt(0x40));
        if (_client)
        {
            uint sessionId = BinaryPrimitives.ReadUInt32BigEndian(inner);
            byte path = (byte)(inner[4] & 0x7f);
            DeriveConnectionId(_psk, sessionId, path).CopyTo(output, 1);
        }
        inner.CopyTo(output.AsSpan(at));
        byte[] mask = ComputeMask(inner.Slice(MaskedHeaderLength, SampleLength));
        for (int i = 0; i < MaskedHeaderLength; i++) output[at + i] ^= mask[i];
        return output;
    }

    /// <summary>Unmasks a short-header data packet and returns the inner session packet.</summary>
    public bool TryUnwrap(ReadOnlySpan<byte> packet, out byte[] inner)
    {
        inner = [];
        // A client reads server packets (no connection id); a server reads client packets (id present).
        int at = _client ? ServerOverhead : ClientOverhead;
        if (packet.Length < at + MinInnerLength) return false;
        if ((packet[0] & 0xc0) != 0x40) return false;
        byte[] buffer = packet[at..].ToArray();
        byte[] mask = ComputeMask(buffer.AsSpan(MaskedHeaderLength, SampleLength));
        for (int i = 0; i < MaskedHeaderLength; i++) buffer[i] ^= mask[i];
        if (!_client)
        {
            uint sessionId = BinaryPrimitives.ReadUInt32BigEndian(buffer);
            byte path = (byte)(buffer[4] & 0x7f);
            byte[] expected = DeriveConnectionId(_psk, sessionId, path);
            if (!CryptographicOperations.FixedTimeEquals(expected, packet.Slice(1, ConnectionIdLength))) return false;
        }
        inner = buffer;
        return true;
    }

    /// <summary>
    /// Server-side lookup: unmasks only the inner header, verifies the client's
    /// connection ID against the decoded (session id, path), and returns the
    /// session id without allocating the full packet.
    /// </summary>
    public bool TryPeekSessionId(ReadOnlySpan<byte> packet, out uint sessionId)
    {
        if (TryPeekSessionId(packet, out sessionId, out _)) return true;
        sessionId = 0;
        return false;
    }

    internal bool TryPeekSessionId(ReadOnlySpan<byte> packet, out uint sessionId, out byte path)
    {
        sessionId = 0;
        path = 0;
        if (_client) return false;
        if (packet.Length < ClientOverhead + MinInnerLength) return false;
        if ((packet[0] & 0xc0) != 0x40) return false;
        byte[] mask = ComputeMask(packet.Slice(ClientOverhead + MaskedHeaderLength, SampleLength));
        Span<byte> header = stackalloc byte[5];
        for (int i = 0; i < 5; i++) header[i] = (byte)(packet[ClientOverhead + i] ^ mask[i]);
        uint sid = BinaryPrimitives.ReadUInt32BigEndian(header);
        byte decodedPath = (byte)(header[4] & 0x7f);
        byte[] expected = DeriveConnectionId(_psk, sid, decodedPath);
        if (!CryptographicOperations.FixedTimeEquals(expected, packet.Slice(1, ConnectionIdLength))) return false;
        sessionId = sid;
        path = decodedPath;
        return true;
    }

    private byte[] ComputeMask(ReadOnlySpan<byte> sample)
    {
        if (sample.Length != SampleLength) throw new ArgumentException("Header-protection sample must be 16 bytes.", nameof(sample));
        using Aes aes = Aes.Create();
        aes.Key = _hpKey;
        byte[] mask = new byte[16];
        aes.EncryptEcb(sample, mask, PaddingMode.None);
        return mask;
    }
}
