using System.Buffers.Binary;
using System.Text;

namespace TsubasaSharp.Look;

internal static class QuicVarInt
{
    public static int EncodedSize(ulong value) =>
        value < (1UL << 6) ? 1 :
        value < (1UL << 14) ? 2 :
        value < (1UL << 30) ? 4 : 8;

    public static ulong MaximumForSize(int size) => size switch
    {
        1 => (1UL << 6) - 1,
        2 => (1UL << 14) - 1,
        4 => (1UL << 30) - 1,
        8 => (1UL << 62) - 1,
        _ => throw new ArgumentOutOfRangeException(nameof(size), size, "QUIC varint size must be 1, 2, 4 or 8."),
    };

    public static int Write(Span<byte> destination, ulong value, int forcedSize = 0)
    {
        int size = forcedSize != 0 ? forcedSize : EncodedSize(value);
        if (value > MaximumForSize(size))
            throw new ArgumentOutOfRangeException(nameof(value), value, "Value does not fit a QUIC varint of that size.");
        if (destination.Length < size)
            throw new ArgumentException("Destination is too small for the varint.", nameof(destination));
        int prefix = size switch { 1 => 0, 2 => 1, 4 => 2, 8 => 3, _ => throw new ArgumentOutOfRangeException(nameof(forcedSize)) };
        destination[..size].Clear();
        destination[0] = (byte)((prefix << 6) | (byte)(value >> (8 * (size - 1))));
        for (int i = 1; i < size; i++)
            destination[i] = (byte)(value >> (8 * (size - 1 - i)));
        return size;
    }

    public static bool TryRead(ReadOnlySpan<byte> source, out ulong value, out int consumed)
    {
        value = 0;
        consumed = 0;
        if (source.Length < 1)
            return false;
        int size = 1 << (source[0] >> 6);
        if (source.Length < size)
            return false;
        value = (ulong)(source[0] & 0x3f);
        for (int i = 1; i < size; i++)
            value = (value << 8) | source[i];
        consumed = size;
        return true;
    }
}

internal sealed class ByteBuffer
{
    private byte[] _buffer;
    private int _length;

    public ByteBuffer(int capacity = 256)
    {
        _buffer = new byte[Math.Max(capacity, 1)];
    }

    public int Length => _length;
    public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _length);

    public Span<byte> GetSpan(int sizeHint = 1)
    {
        Ensure(sizeHint);
        return _buffer.AsSpan(_length);
    }

    public void Advance(int count)
    {
        if (count < 0 || _length + count > _buffer.Length)
            throw new ArgumentOutOfRangeException(nameof(count));
        _length += count;
    }

    public void WriteByte(byte value)
    {
        Ensure(1);
        _buffer[_length++] = value;
    }

    public void WriteUInt16(ushort value)
    {
        BinaryPrimitives.WriteUInt16BigEndian(GetSpan(2), value);
        Advance(2);
    }

    public void WriteUInt24(int value)
    {
        Span<byte> span = GetSpan(3);
        span[0] = (byte)(value >> 16);
        span[1] = (byte)(value >> 8);
        span[2] = (byte)value;
        Advance(3);
    }

    public void WriteUInt32(uint value)
    {
        BinaryPrimitives.WriteUInt32BigEndian(GetSpan(4), value);
        Advance(4);
    }

    public void WriteBytes(ReadOnlySpan<byte> bytes)
    {
        bytes.CopyTo(GetSpan(bytes.Length));
        Advance(bytes.Length);
    }

    public void WriteVarInt(ulong value, int forcedSize = 0)
    {
        int written = QuicVarInt.Write(GetSpan(8), value, forcedSize);
        Advance(written);
    }

    public void WritePadding(int count)
    {
        Ensure(count);
        _buffer.AsSpan(_length, count).Clear();
        _length += count;
    }

    public byte[] ToArray() => WrittenSpan.ToArray();

    private void Ensure(int sizeHint)
    {
        int required = _length + Math.Max(sizeHint, 1);
        if (required <= _buffer.Length)
            return;
        int capacity = _buffer.Length;
        while (capacity < required)
            capacity = capacity > int.MaxValue / 2 ? required : capacity * 2;
        Array.Resize(ref _buffer, capacity);
    }
}

internal static class QuicPacketLayout
{
    // Both header helpers assume the fixed two-byte Length varint used by the
    // upstream look packets (and by our builders) and normal first-flight sizes.
    public static int InitialHeaderLength(int dcidLength, int scidLength) => 11 + dcidLength + scidLength;

    public static int HandshakeHeaderLength(int dcidLength, int scidLength) => 13 + dcidLength + scidLength;

    public const int MaxTwoByteLengthValue = (1 << 14) - 1;
}

internal static class QuicFrames
{
    public const byte FramePadding = 0x00;
    public const byte FramePing = 0x01;
    public const byte FrameAck = 0x02;
    public const byte FrameAckEcn = 0x03;
    public const byte FrameCrypto = 0x06;
    public const byte FrameConnectionClose = 0x1c;

    public static int AckFrameSize(ulong largestAcknowledged) => 4 + QuicVarInt.EncodedSize(largestAcknowledged);

    public static void WriteAck(ByteBuffer buffer, ulong largestAcknowledged)
    {
        buffer.WriteByte(FrameAck);
        buffer.WriteVarInt(largestAcknowledged);
        buffer.WriteVarInt(0); // ACK delay
        buffer.WriteVarInt(0); // ACK range count
        buffer.WriteVarInt(0); // first ACK range
    }

    public static int CryptoFrameSize(int offset, int length)
    {
        int lengthSize = Math.Max(2, QuicVarInt.EncodedSize((ulong)length));
        return 1 + QuicVarInt.EncodedSize((ulong)offset) + lengthSize + length;
    }

    public static void WriteCrypto(ByteBuffer buffer, int offset, ReadOnlySpan<byte> data)
    {
        int lengthSize = Math.Max(2, QuicVarInt.EncodedSize((ulong)data.Length));
        buffer.WriteByte(FrameCrypto);
        buffer.WriteVarInt((ulong)offset);
        buffer.WriteVarInt((ulong)data.Length, lengthSize);
        buffer.WriteBytes(data);
    }
}

internal static class QuicHandshakePacket
{
    /// <summary>Builds a header-protected Handshake packet whose body fills the packet.</summary>
    public static byte[] Build(ReadOnlySpan<byte> headerProtectionKey, ReadOnlySpan<byte> dcid, ReadOnlySpan<byte> scid, uint packetNumber, ReadOnlySpan<byte> body)
    {
        if (headerProtectionKey.Length != 16)
            throw new ArgumentException("Handshake protection key must be 16 bytes.", nameof(headerProtectionKey));
        if (dcid.Length > 20 || scid.Length > 20)
            throw new ArgumentException("QUIC connection IDs are at most 20 bytes.");
        if (body.Length < 16)
            throw new ArgumentException("Handshake body is too short for the header-protection sample.", nameof(body));
        if (4 + body.Length > QuicPacketLayout.MaxTwoByteLengthValue)
            throw new ArgumentOutOfRangeException(nameof(body), body.Length, "Handshake body exceeds the two-byte QUIC Length field limit.");

        int headerLength = QuicPacketLayout.HandshakeHeaderLength(dcid.Length, scid.Length);
        byte[] packet = new byte[headerLength + body.Length];
        packet[0] = 0xe3; // long header, Handshake, four-byte packet number
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(1, 4), 1);
        packet[5] = (byte)dcid.Length;
        dcid.CopyTo(packet.AsSpan(6));
        int p = 6 + dcid.Length;
        packet[p++] = (byte)scid.Length;
        scid.CopyTo(packet.AsSpan(p));
        p += scid.Length;
        QuicVarInt.Write(packet.AsSpan(p), (ulong)(4 + body.Length), 2);
        p += 2;
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(p), packetNumber);
        int packetNumberOffset = p;
        p += 4;
        body.CopyTo(packet.AsSpan(p));
        if (p + body.Length != packet.Length)
            throw new InvalidOperationException("Handshake packet header length mismatch.");

        byte[] mask = QuicHeaderProtection.Mask(headerProtectionKey, packet.AsSpan(packetNumberOffset + 4, 16));
        packet[0] ^= (byte)(mask[0] & 0x0f);
        for (int i = 0; i < 4; i++)
            packet[packetNumberOffset + i] ^= mask[1 + i];
        return packet;
    }

    /// <summary>Opens the header protection of one Handshake packet (the whole datagram).</summary>
    public static bool TryOpen(ReadOnlySpan<byte> headerProtectionKey, ReadOnlySpan<byte> packet, out uint packetNumber, out byte[] body)
    {
        packetNumber = 0;
        body = [];
        if (packet.Length < 7 || (packet[0] & 0xf0) != 0xe0 || BinaryPrimitives.ReadUInt32BigEndian(packet[1..5]) != 1)
            return false;
        int p = 5;
        int dcidLen = packet[p++];
        if (dcidLen > 20 || p + dcidLen + 1 > packet.Length)
            return false;
        p += dcidLen;
        int scidLen = packet[p++];
        if (scidLen > 20 || p + scidLen > packet.Length)
            return false;
        p += scidLen;
        if (!QuicVarInt.TryRead(packet[p..], out ulong length, out int lengthBytes))
            return false;
        p += lengthBytes;
        int packetNumberOffset = p;
        if (length > (ulong)(packet.Length - p) || p + 4 + 16 > packet.Length)
            return false;
        byte[] mask = QuicHeaderProtection.Mask(headerProtectionKey, packet.Slice(packetNumberOffset + 4, 16));
        byte first = (byte)(packet[0] ^ (mask[0] & 0x0f));
        if ((first & 0x03) != 3)
            return false;
        Span<byte> pn = stackalloc byte[4];
        for (int i = 0; i < 4; i++)
            pn[i] = (byte)(packet[packetNumberOffset + i] ^ mask[1 + i]);
        packetNumber = BinaryPrimitives.ReadUInt32BigEndian(pn);
        body = packet[(packetNumberOffset + 4)..].ToArray();
        return true;
    }
}

internal sealed class QuicCryptoStream
{
    private readonly List<(int Offset, byte[] Data)> _parts = [];

    public bool Add(int offset, ReadOnlySpan<byte> data)
    {
        if (offset < 0 || offset > LookShapeLimits.MaxCryptoStreamBytes || data.Length > LookShapeLimits.MaxCryptoStreamBytes - offset)
            return false;
        _parts.Add((offset, data.ToArray()));
        return true;
    }

    public byte[] Contiguous()
    {
        byte[] output = new byte[LookShapeLimits.MaxCryptoStreamBytes];
        int length = 0;
        foreach ((int offset, byte[] data) in _parts.OrderBy(part => part.Offset))
        {
            if (offset > length)
                break;
            int skip = length - offset;
            if (skip >= data.Length)
                continue;
            int take = data.Length - skip;
            if (take > output.Length - length)
                take = output.Length - length;
            data.AsSpan(skip, take).CopyTo(output.AsSpan(length));
            length += take;
        }
        return output.AsSpan(0, length).ToArray();
    }
}

internal static class QuicFrameParser
{
    public static bool TryParse(ReadOnlySpan<byte> payload, List<CryptoRange> ranges, List<(int Offset, byte[] Data)> cryptoData, out bool acknowledges)
    {
        acknowledges = false;
        int p = 0;
        while (p < payload.Length)
        {
            if (!QuicVarInt.TryRead(payload[p..], out ulong type, out int typeBytes))
                return false;
            p += typeBytes;
            switch (type)
            {
                case QuicFrames.FramePadding:
                    while (p < payload.Length && payload[p] == 0)
                        p++;
                    break;
                case QuicFrames.FramePing:
                    break;
                case QuicFrames.FrameAck:
                case QuicFrames.FrameAckEcn:
                {
                    acknowledges = true;
                    if (!QuicVarInt.TryRead(payload[p..], out _, out int n)) return false; p += n; // largest
                    if (!QuicVarInt.TryRead(payload[p..], out _, out n)) return false; p += n; // delay
                    if (!QuicVarInt.TryRead(payload[p..], out ulong rangeCount, out n) || rangeCount > (ulong)payload.Length) return false; p += n;
                    if (!QuicVarInt.TryRead(payload[p..], out _, out n)) return false; p += n; // first range
                    for (ulong i = 0; i < rangeCount; i++)
                    {
                        if (!QuicVarInt.TryRead(payload[p..], out _, out n)) return false; p += n;
                        if (!QuicVarInt.TryRead(payload[p..], out _, out n)) return false; p += n;
                    }
                    if (type == QuicFrames.FrameAckEcn)
                    {
                        for (int i = 0; i < 3; i++)
                        {
                            if (!QuicVarInt.TryRead(payload[p..], out _, out n)) return false;
                            p += n;
                        }
                    }
                    break;
                }
                case QuicFrames.FrameCrypto:
                {
                    if (!QuicVarInt.TryRead(payload[p..], out ulong offset, out int n)) return false; p += n;
                    if (!QuicVarInt.TryRead(payload[p..], out ulong length, out n)) return false; p += n;
                    if (length > (ulong)(payload.Length - p) || offset > int.MaxValue || length > int.MaxValue) return false;
                    int intOffset = (int)offset;
                    int intLength = (int)length;
                    if (intOffset > LookShapeLimits.MaxCryptoStreamBytes || intLength > LookShapeLimits.MaxCryptoStreamBytes - intOffset)
                        return false;
                    if (intLength > 0)
                    {
                        ranges.Add(new CryptoRange(intOffset, intLength));
                        cryptoData.Add((intOffset, payload.Slice(p, intLength).ToArray()));
                    }
                    p += intLength;
                    break;
                }
                case QuicFrames.FrameConnectionClose:
                {
                    if (!QuicVarInt.TryRead(payload[p..], out _, out int n)) return false; p += n; // error code
                    if (!QuicVarInt.TryRead(payload[p..], out _, out n)) return false; p += n; // frame type
                    if (!QuicVarInt.TryRead(payload[p..], out ulong length, out n) || length > (ulong)(payload.Length - p)) return false; p += n;
                    p += (int)length;
                    break;
                }
                default:
                    return false;
            }
        }
        return true;
    }
}

internal static class TlsServerHello
{
    // SHA-256("HelloRetryRequest") from RFC 8446 section 4.1.3.
    private static ReadOnlySpan<byte> HelloRetryRequestRandom => [
        0xcf, 0x21, 0xad, 0x74, 0xe5, 0x9a, 0x61, 0x11, 0xbe, 0x1d, 0x8c, 0x02, 0x1e, 0x65, 0xb8, 0x91,
        0xc2, 0xa2, 0x11, 0x16, 0x7a, 0xbb, 0x8c, 0x5e, 0x07, 0x9e, 0x09, 0xe2, 0xc8, 0xa8, 0x33, 0x9c,
    ];

    public static bool TryParseServerHello(ReadOnlySpan<byte> stream, out LookServerHelloInfo? info)
    {
        info = null;
        if (stream.Length < 4 || stream[0] != 0x02)
            return false;
        int bodyLength = (stream[1] << 16) | (stream[2] << 8) | stream[3];
        if (bodyLength < 38 || 4 + bodyLength > stream.Length)
            return false;
        ReadOnlySpan<byte> body = stream.Slice(4, bodyLength);
        int p = 0;
        if (BinaryPrimitives.ReadUInt16BigEndian(body[p..]) != 0x0303) return false;
        p += 2;
        if (body.Length < p + 32) return false;
        ReadOnlySpan<byte> random = body.Slice(p, 32);
        p += 32;
        bool retry = random.SequenceEqual(HelloRetryRequestRandom);
        if (retry)
        {
            info = new LookServerHelloInfo(0, 0, 0, 4 + bodyLength, IsHelloRetryRequest: true);
            return true;
        }
        if (p >= body.Length) return false;
        int sessionIdLength = body[p++];
        if (p + sessionIdLength + 2 + 1 + 2 > body.Length) return false;
        p += sessionIdLength;
        ushort suite = BinaryPrimitives.ReadUInt16BigEndian(body[p..]);
        p += 2;
        if (body[p++] != 0) return false;
        int extensionsBytes = BinaryPrimitives.ReadUInt16BigEndian(body[p..]);
        p += 2;
        if (p + extensionsBytes != body.Length)
            return false;

        ushort group = 0;
        int keyShareLength = 0;
        bool tls13 = false;
        int end = p + extensionsBytes;
        while (p < end)
        {
            if (p + 4 > end) return false;
            ushort type = BinaryPrimitives.ReadUInt16BigEndian(body[p..]);
            int length = BinaryPrimitives.ReadUInt16BigEndian(body[(p + 2)..]);
            p += 4;
            if (p + length > end) return false;
            ReadOnlySpan<byte> data = body.Slice(p, length);
            if (type == 0x002b && length == 2)
                tls13 = BinaryPrimitives.ReadUInt16BigEndian(data) == 0x0304;
            else if (type == 0x0033 && length >= 4)
            {
                group = BinaryPrimitives.ReadUInt16BigEndian(data);
                keyShareLength = BinaryPrimitives.ReadUInt16BigEndian(data[2..]);
                if (keyShareLength != length - 4) return false;
            }
            p += length;
        }
        info = new LookServerHelloInfo(suite, group, keyShareLength, 4 + bodyLength, IsHelloRetryRequest: false);
        return tls13;
    }
}
