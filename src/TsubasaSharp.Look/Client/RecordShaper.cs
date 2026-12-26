using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace TsubasaSharp.Look;

/// <summary>
/// Gives data packets the form of TLS application-data records, one packet per record:
/// a five-byte record header followed by the packet with its leading header bytes masked
/// by AES-ECB over sixteen sealed bytes. Both ends use the same key and layout. Use
/// <see cref="Short"/> for a session that negotiated short headers.
/// </summary>
public sealed class RecordShaper
{
    public const int RecordOverhead = 5;
    public const int MaskedHeaderLength = 12;
    public const int ShortMaskedHeaderLength = 8;
    public const int SampleLength = 16;
    public const int NormalMinimumInnerLength = MaskedHeaderLength + SampleLength;
    public const int ShortMinimumInnerLength = ShortMaskedHeaderLength + SampleLength;

    private readonly byte[] _hpKey;
    private readonly int _inner;

    /// <summary>Creates a shaper for normal (twelve masked header bytes) or short (eight) session packets.</summary>
    public RecordShaper(ReadOnlySpan<byte> psk, bool shortHeaders = false)
    {
        QuicLookCrypto.RequirePsk(psk);
        _hpKey = DeriveHeaderProtectionKey(psk);
        _inner = shortHeaders ? ShortMaskedHeaderLength : MaskedHeaderLength;
    }

    private RecordShaper(byte[] hpKey, int inner)
    {
        _hpKey = hpKey;
        _inner = inner;
    }

    public bool ShortHeaders => _inner == ShortMaskedHeaderLength;
    public int HeaderMaskLength => _inner;
    public int MinimumInnerLength => _inner + SampleLength;
    public int Overhead => RecordOverhead;

    /// <summary>A shaper with the same key for short-header session packets.</summary>
    public RecordShaper Short() => new(_hpKey, ShortMaskedHeaderLength);

    /// <summary>HKDF-Expand(psk, "tsubasa tls record hp v1", 16).</summary>
    public static byte[] DeriveHeaderProtectionKey(ReadOnlySpan<byte> psk)
    {
        QuicLookCrypto.RequirePsk(psk);
        return HKDF.Expand(HashAlgorithmName.SHA256, psk.ToArray(), 16, Encoding.ASCII.GetBytes("tsubasa tls record hp v1"));
    }

    /// <summary>Wraps one session packet as a single TLS application-data record.</summary>
    public byte[] Wrap(ReadOnlySpan<byte> inner)
    {
        if (inner.Length < MinimumInnerLength)
            throw new ArgumentException($"Inner session packet must be at least {MinimumInnerLength} bytes.", nameof(inner));
        if (inner.Length > ushort.MaxValue)
            throw new ArgumentException("Inner session packet is too long for a TLS record.", nameof(inner));

        byte[] output = GC.AllocateUninitializedArray<byte>(RecordOverhead + inner.Length);
        output[0] = 0x17;
        output[1] = 0x03;
        output[2] = 0x03;
        BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(3, 2), (ushort)inner.Length);
        inner.CopyTo(output.AsSpan(RecordOverhead));
        byte[] mask = ComputeMask(inner.Slice(_inner, SampleLength));
        for (int i = 0; i < _inner; i++)
            output[RecordOverhead + i] ^= mask[i];
        return output;
    }

    /// <summary>
    /// Unwraps exactly one application-data record whose length covers the whole input.
    /// A trailing record, trailing bytes, another record type or an undersized body is rejected.
    /// </summary>
    public bool TryUnwrap(ReadOnlySpan<byte> record, out byte[] inner)
    {
        inner = [];
        if (!TryGetBody(record, out ReadOnlySpan<byte> body))
            return false;
        byte[] packet = body.ToArray();
        byte[] mask = ComputeMask(packet.AsSpan(_inner, SampleLength));
        for (int i = 0; i < _inner; i++)
            packet[i] ^= mask[i];
        inner = packet;
        return true;
    }

    /// <summary>Returns the packet's session id without changing the record.</summary>
    public bool TryPeekSessionId(ReadOnlySpan<byte> record, out uint sessionId)
    {
        sessionId = 0;
        if (!TryGetBody(record, out ReadOnlySpan<byte> body))
            return false;
        byte[] mask = ComputeMask(body.Slice(_inner, SampleLength));
        Span<byte> first = stackalloc byte[sizeof(uint)];
        for (int i = 0; i < first.Length; i++)
            first[i] = (byte)(body[i] ^ mask[i]);
        sessionId = BinaryPrimitives.ReadUInt32BigEndian(first);
        return true;
    }

    private bool TryGetBody(ReadOnlySpan<byte> record, out ReadOnlySpan<byte> body)
    {
        body = default;
        if (record.Length < RecordOverhead || record[0] != 0x17 || record[1] != 3)
            return false;
        int size = BinaryPrimitives.ReadUInt16BigEndian(record.Slice(3, 2));
        if (size <= 0 || RecordOverhead + size != record.Length || size < MinimumInnerLength)
            return false;
        body = record.Slice(RecordOverhead, size);
        return true;
    }

    private byte[] ComputeMask(ReadOnlySpan<byte> sample)
    {
        using Aes aes = Aes.Create();
        aes.Key = _hpKey;
        byte[] mask = new byte[16];
        aes.EncryptEcb(sample, mask, PaddingMode.None);
        return mask;
    }
}
