using System.Buffers.Binary;
using System.Security.Cryptography;
using TsubasaSharp.Crypto;
using TsubasaSharp.Protocol;

namespace TsubasaSharp.FakeTcp;

/// <summary>
/// The record layer used after the TLS-shaped fake-TCP handshake. A data packet is
/// exposed as one TLS application-data record (type 23, legacy version 0x0303) whose
/// first header bytes are masked with AES-128-ECB. The record is not a substitute
/// for the session AEAD: only the data packet's clear header is hidden.
/// </summary>
public sealed class TlsLookRecordShaper
{
    public const int RecordHeaderSize = 5;
    public const int KeySize = 16;
    public const int SampleSize = 16;
    public const byte ApplicationDataRecordType = 23;

    private static ReadOnlySpan<byte> Label => "tsubasa tls record hp v1"u8;

    private readonly object _gate = new();
    private readonly Aes _aes;

    /// <summary>Creates the shaper for 12-byte headers, or 8-byte headers when <paramref name="shortHeaders"/> is true.</summary>
    public TlsLookRecordShaper(ReadOnlySpan<byte> psk, bool shortHeaders = false)
    {
        if (psk.Length != ProtocolV2.PskSize)
            throw new ArgumentException($"pre-shared key must be {ProtocolV2.PskSize} bytes", nameof(psk));
        Span<byte> key = stackalloc byte[KeySize];
        HKDF.Expand(HashAlgorithmName.SHA256, psk, key, Label);
        _aes = Aes.Create();
        _aes.Key = key.ToArray();
        _aes.Mode = CipherMode.ECB;
        _aes.Padding = PaddingMode.None;
        key.Clear();
        InnerHeaderLength = shortHeaders ? ShortPacketCodec.HeaderSize : ProtocolV2.DataHeaderSize;
    }

    /// <summary>The number of packet-header bytes hidden by the record layer (12, or 8 with Cap312).</summary>
    public int InnerHeaderLength { get; }

    /// <summary>Bytes added around each data packet.</summary>
    public int Overhead => RecordHeaderSize;

    /// <summary>True when this shaper masks the 8-byte Cap312 header rather than the 12-byte header.</summary>
    public bool ShortHeaders => InnerHeaderLength == ShortPacketCodec.HeaderSize;

    /// <summary>Wraps one data packet as one TLS application-data record.</summary>
    public byte[] Wrap(ReadOnlySpan<byte> packet)
    {
        if (!IsPacketLengthValid(packet.Length))
            throw new ArgumentException($"a wrapped packet must contain at least {InnerHeaderLength + SampleSize} bytes and fit in one TLS record", nameof(packet));
        byte[] record = new byte[RecordHeaderSize + packet.Length];
        WriteWrap(packet, record);
        return record;
    }

    /// <summary>Writes the wrapped packet to <paramref name="destination"/>; false for an invalid packet length.</summary>
    public bool TryWrap(ReadOnlySpan<byte> packet, Span<byte> destination, out int written)
    {
        if (!IsPacketLengthValid(packet.Length))
        {
            written = 0;
            return false;
        }
        int required = RecordHeaderSize + packet.Length;
        if (destination.Length < required)
            throw new ArgumentException($"destination must hold at least {required} bytes", nameof(destination));
        WriteWrap(packet, destination[..required]);
        written = required;
        return true;
    }

    private void WriteWrap(ReadOnlySpan<byte> packet, Span<byte> record)
    {
        record[0] = ApplicationDataRecordType;
        record[1] = 3;
        record[2] = 3;
        BinaryPrimitives.WriteUInt16BigEndian(record[3..], (ushort)packet.Length);
        packet.CopyTo(record[RecordHeaderSize..]);
        Turn(record[RecordHeaderSize..]);
    }

    /// <summary>
    /// Validates exactly one complete application-data record and returns its unmasked
    /// data packet, without changing the input.
    /// </summary>
    public bool TryUnwrap(ReadOnlySpan<byte> record, out byte[]? packet)
    {
        packet = null;
        if (!TryGetBody(record, out ReadOnlySpan<byte> body))
            return false;
        byte[] copy = body.ToArray();
        Turn(copy);
        packet = copy;
        return true;
    }

    /// <summary>Unwraps exactly one complete record into <paramref name="destination"/> without changing the input.</summary>
    public bool TryUnwrap(ReadOnlySpan<byte> record, Span<byte> destination, out int written)
    {
        written = 0;
        if (!TryGetBody(record, out ReadOnlySpan<byte> body))
            return false;
        if (destination.Length < body.Length)
            throw new ArgumentException($"destination must hold at least {body.Length} bytes", nameof(destination));
        body.CopyTo(destination);
        Turn(destination[..body.Length]);
        written = body.Length;
        return true;
    }

    /// <summary>
    /// Reads a record's session id by unmasking only the first four packet bytes. Does
    /// not authenticate the record; use the session layer for that.
    /// </summary>
    public bool TryPeekSessionId(ReadOnlySpan<byte> record, out uint sessionId)
    {
        sessionId = 0;
        if (!TryGetBody(record, out ReadOnlySpan<byte> body))
            return false;
        Span<byte> mask = stackalloc byte[SampleSize];
        Mask(body[InnerHeaderLength..], mask);
        Span<byte> first = stackalloc byte[4];
        for (int i = 0; i < first.Length; i++)
            first[i] = (byte)(body[i] ^ mask[i]);
        sessionId = BinaryPrimitives.ReadUInt32BigEndian(first);
        return true;
    }

    private bool TryGetBody(ReadOnlySpan<byte> record, out ReadOnlySpan<byte> body)
    {
        body = default;
        if (record.Length < RecordHeaderSize || record[0] != ApplicationDataRecordType || record[1] != 3)
            return false;
        int size = BinaryPrimitives.ReadUInt16BigEndian(record[3..]);
        if (size == 0 || RecordHeaderSize + size != record.Length || size < InnerHeaderLength + SampleSize)
            return false;
        body = record[RecordHeaderSize..];
        return true;
    }

    private bool IsPacketLengthValid(int length) => length >= InnerHeaderLength + SampleSize && length <= ushort.MaxValue;

    private void Turn(Span<byte> packet)
    {
        Span<byte> mask = stackalloc byte[SampleSize];
        Mask(packet[InnerHeaderLength..], mask);
        for (int i = 0; i < InnerHeaderLength; i++)
            packet[i] ^= mask[i];
    }

    private void Mask(ReadOnlySpan<byte> sample, Span<byte> destination)
    {
        lock (_gate)
            _aes.EncryptEcb(sample[..SampleSize], destination, PaddingMode.None);
    }
}
