using System.Buffers.Binary;
using System.Text;
using System.Text.Unicode;

namespace TsubasaSharp.Streams;

internal readonly struct AckRange
{
    public AckRange(ulong start, ulong end)
    {
        Start = start;
        End = end;
    }

    public ulong Start { get; }
    public ulong End { get; }
}

internal static class StreamProtocol
{
    public const int HeaderSize = 14;
    public const int DataHeaderSize = HeaderSize + 8;
    public const int OpenHeaderAndPort = HeaderSize + 3;
    public const int AckFixedBody = 17;
    public const int AckRangeSize = 16;
    public const int MaxPacketBytes = 1143;
    public const int MinPacketBytes = OpenHeaderAndPort + MaxTargetHostBytes;
    public const int MaxTargetHostBytes = 255;
    public const int MaxAckRanges = 32;
    public const int MaxWireAckRanges = (MaxPacketBytes - HeaderSize - AckFixedBody) / AckRangeSize;
    public const byte Version = 1;
    public const byte TypeOpen = 1;
    public const byte TypeOpenAck = 2;
    public const byte TypeOpenReject = 3;
    public const byte TypeData = 4;
    public const byte TypeAck = 5;
    public const byte TypeReset = 6;
    public const byte FlagFin = 1;
    public const ulong SequenceLimit = ulong.MaxValue - 1024;
    public const int HistoryLimit = 256;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static ReadOnlySpan<byte> Magic => "TSMS"u8;

    public static int ChunkPayloadBytes(int maxPacketBytes) => maxPacketBytes - DataHeaderSize;

    public static bool HasMagic(ReadOnlySpan<byte> packet) =>
        packet.Length >= 4 && packet[..4].SequenceEqual(Magic);

    public static bool TryValidateHost(string? host)
    {
        if (string.IsNullOrEmpty(host) || host.Length > MaxTargetHostBytes) return false;
        foreach (char c in host)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c)) return false;
        }
        try
        {
            int byteCount = StrictUtf8.GetByteCount(host);
            return byteCount is > 0 and <= MaxTargetHostBytes;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    public static void ValidateTarget(string? host, int port)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (!TryValidateHost(host))
        {
            throw new ArgumentException(
                "Host must be 1..255 UTF-8 bytes of valid text without control or whitespace characters.",
                nameof(host));
        }
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), port, "Port must be between 1 and 65535.");
    }

    public static byte[] EncodeHost(string host) => StrictUtf8.GetBytes(host);

    public static bool TryDecodeHost(ReadOnlySpan<byte> bytes, out string host)
    {
        host = string.Empty;
        if (bytes.Length is < 1 or > MaxTargetHostBytes || !Utf8.IsValid(bytes)) return false;
        string decoded;
        try
        {
            decoded = StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
        if (!TryValidateHost(decoded)) return false;
        host = decoded;
        return true;
    }

    public static bool IsValidRejectReason(StreamRejectReason reason) =>
        reason is StreamRejectReason.Refused or StreamRejectReason.HostUnreachable or
            StreamRejectReason.ServerBusy or StreamRejectReason.TooManyStreams or
            StreamRejectReason.InvalidTarget or StreamRejectReason.UnknownStream or
            StreamRejectReason.Other;

    public static bool IsValidResetReason(StreamResetReason reason) =>
        reason is StreamResetReason.Cancelled or StreamResetReason.Disposed or
            StreamResetReason.ProtocolError or StreamResetReason.UnknownStream or
            StreamResetReason.ReceiveWindowExceeded or StreamResetReason.InternalError or
            StreamResetReason.Other;

    public static StreamRejectReason DecodeRejectReason(byte raw) => raw switch
    {
        1 => StreamRejectReason.Refused,
        2 => StreamRejectReason.HostUnreachable,
        3 => StreamRejectReason.ServerBusy,
        4 => StreamRejectReason.TooManyStreams,
        5 => StreamRejectReason.InvalidTarget,
        254 => StreamRejectReason.UnknownStream,
        _ => StreamRejectReason.Other,
    };

    public static StreamResetReason DecodeResetReason(byte raw) => raw switch
    {
        1 => StreamResetReason.Cancelled,
        2 => StreamResetReason.Disposed,
        3 => StreamResetReason.ProtocolError,
        4 => StreamResetReason.UnknownStream,
        5 => StreamResetReason.ReceiveWindowExceeded,
        6 => StreamResetReason.InternalError,
        _ => StreamResetReason.Other,
    };

    private static byte[] CreatePacket(byte type, byte flags, uint streamId, int bodyLength)
    {
        byte[] packet = new byte[HeaderSize + bodyLength];
        Magic.CopyTo(packet);
        packet[4] = Version;
        packet[5] = type;
        packet[6] = flags;
        packet[7] = 0;
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8, 4), streamId);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(12, 2), checked((ushort)bodyLength));
        return packet;
    }

    public static byte[] BuildOpen(uint streamId, string host, int port)
    {
        byte[] hostBytes = EncodeHost(host);
        byte[] packet = CreatePacket(TypeOpen, 0, streamId, 3 + hostBytes.Length);
        Span<byte> body = packet.AsSpan(HeaderSize);
        BinaryPrimitives.WriteUInt16BigEndian(body, checked((ushort)port));
        body[2] = checked((byte)hostBytes.Length);
        hostBytes.CopyTo(body[3..]);
        return packet;
    }

    public static byte[] BuildOpenAck(uint streamId) => CreatePacket(TypeOpenAck, 0, streamId, 0);

    public static byte[] BuildOpenReject(uint streamId, StreamRejectReason reason)
    {
        byte[] packet = CreatePacket(TypeOpenReject, 0, streamId, 1);
        packet[HeaderSize] = (byte)reason;
        return packet;
    }

    public static byte[] BuildData(uint streamId, ulong seq, bool fin, ReadOnlySpan<byte> payload)
    {
        byte[] packet = CreatePacket(TypeData, fin ? FlagFin : (byte)0, streamId, 8 + payload.Length);
        Span<byte> body = packet.AsSpan(HeaderSize);
        BinaryPrimitives.WriteUInt64BigEndian(body, seq);
        payload.CopyTo(body[8..]);
        return packet;
    }

    public static byte[] BuildAck(uint streamId, ulong ackSeq, ulong releasedSeq, ReadOnlySpan<AckRange> ranges)
    {
        int count = Math.Min(ranges.Length, MaxAckRanges);
        byte[] packet = CreatePacket(TypeAck, 0, streamId, AckFixedBody + count * AckRangeSize);
        Span<byte> body = packet.AsSpan(HeaderSize);
        BinaryPrimitives.WriteUInt64BigEndian(body, ackSeq);
        BinaryPrimitives.WriteUInt64BigEndian(body[8..], releasedSeq);
        body[16] = (byte)count;
        for (int i = 0; i < count; i++)
        {
            BinaryPrimitives.WriteUInt64BigEndian(body.Slice(17 + i * AckRangeSize, 8), ranges[i].Start);
            BinaryPrimitives.WriteUInt64BigEndian(body.Slice(25 + i * AckRangeSize, 8), ranges[i].End);
        }
        return packet;
    }

    public static byte[] BuildReset(uint streamId, StreamResetReason reason)
    {
        byte[] packet = CreatePacket(TypeReset, 0, streamId, 1);
        packet[HeaderSize] = (byte)reason;
        return packet;
    }
}
