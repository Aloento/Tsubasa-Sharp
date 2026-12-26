using System.Buffers.Binary;
using System.Text;

namespace TsubasaSharp.Protocol;

/// <summary>Error code carried by a relay UDP OPEN_ERROR packet.</summary>
public enum RelayDatagramOpenError : byte
{
    Refused = 1,
    HostUnreachable = 2,
    TargetNotAllowed = 3,
    Unsupported = 4,
    TooManyFlows = 5,
    ProtocolError = 6,
    InternalError = 7,
}

/// <summary>Reason carried by a relay UDP CLOSE packet.</summary>
public enum RelayDatagramCloseReason : byte
{
    Normal = 0,
    Error = 1,
    IdleTimeout = 2,
}

/// <summary>Packet kinds of the relay UDP datagram extension.</summary>
public enum RelayDatagramPacketType : byte
{
    Open = 1,
    OpenAck = 2,
    OpenError = 3,
    Data = 4,
    Close = 5,
}

/// <summary>One parsed relay UDP datagram extension packet. Payload and Host arrays are copies owned by the caller.</summary>
public readonly struct RelayDatagramPacket
{
    public RelayDatagramPacketType Type { get; init; }
    public uint FlowId { get; init; }
    public byte[] Payload { get; init; }
    public string? Host { get; init; }
    public int Port { get; init; }
    public RelayDatagramOpenError Error { get; init; }
    public RelayDatagramCloseReason CloseReason { get; init; }
}

/// <summary>
/// Capability-negotiated relay UDP datagram extension (version 1). It is carried inside the existing
/// authenticated v2 session using a dedicated outer tunnel frame type, so TCP-only peers that do not
/// negotiate <see cref="Capability"/> keep using STREAM frames unchanged.
/// </summary>
/// <remarks>
/// Outer tunnel frame layout matches STREAM: type u8 = 0x10, length u16 big-endian, token u32 big-endian = 0.
/// The inner packet is: version u8 = 1, type u8, flowId u32 big-endian (non-zero), body. Bodies:
/// Open = port u16, hostLen u8, UTF-8 host bytes; OpenAck = empty; OpenError = error u8;
/// Data = payload bytes (at most <see cref="MaxDatagramPayload"/>); Close = reason u8.
/// The outer frame is sealed by the session AEAD (Session.Send/Open); there is no unauthenticated
/// datagram path. Lengths are validated before any allocation or forwarding.
/// </remarks>
public static class RelayDatagramProtocol
{
    /// <summary>Handshake capability bit value (private bit 33) advertising relay UDP datagram extension v1.</summary>
    public const ulong Capability = TsubasaSharp.Crypto.ProtocolV2.CapRelayDatagram;

    /// <summary>Outer tunnel frame type carrying relay UDP extension packets (0x10, distinct from STREAM 0x0F).</summary>
    public const byte FrameType = 0x10;

    /// <summary>Inner packet version.</summary>
    public const byte Version = 1;

    /// <summary>Outer tunnel frame header size: type, length u16, token u32.</summary>
    public const int OuterHeaderSize = 7;

    /// <summary>Inner packet header size: version, type, flowId u32.</summary>
    public const int InnerHeaderSize = 6;

    /// <summary>Maximum UDP payload accepted in one Data packet or SendAsync call (65,000 bytes).</summary>
    public const int MaxDatagramPayload = 65000;

    /// <summary>Maximum host name or literal length in UTF-8 bytes.</summary>
    public const int MaxHostBytes = 255;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>True when the outer tunnel frame starts with the relay UDP frame type.</summary>
    public static bool IsDatagramFrame(ReadOnlySpan<byte> outerFrame) =>
        outerFrame.Length >= 1 && outerFrame[0] == FrameType;

    /// <summary>Validates and encodes a target host using the relay target rules (1..255 UTF-8 bytes, no whitespace or control characters).</summary>
    public static bool TryEncodeHost(string? host, out byte[] utf8)
    {
        utf8 = Array.Empty<byte>();
        if (host is null || host.Length is < 1 or > MaxHostBytes) return false;
        foreach (char c in host)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c)) return false;
        }
        try
        {
            byte[] bytes = StrictUtf8.GetBytes(host);
            if (bytes.Length is < 1 or > MaxHostBytes) return false;
            utf8 = bytes;
            return true;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    /// <summary>Builds an authenticated-session plaintext OPEN outer frame for <paramref name="host"/>:<paramref name="port"/>.</summary>
    public static byte[] BuildOpenFrame(uint flowId, string host, int port)
    {
        ValidateFlowId(flowId);
        if (!TryEncodeHost(host, out byte[] hostBytes))
            throw new ArgumentException("Host must be 1..255 UTF-8 bytes of valid text without control or whitespace characters.", nameof(host));
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port), port, "Port must be between 1 and 65535.");
        byte[] frame = NewFrame(flowId, RelayDatagramPacketType.Open, 3 + hostBytes.Length);
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(13, 2), (ushort)port);
        frame[15] = (byte)hostBytes.Length;
        hostBytes.CopyTo(frame, 16);
        return frame;
    }

    /// <summary>Builds an OPEN_ACK outer frame confirming the server-side association.</summary>
    public static byte[] BuildOpenAckFrame(uint flowId)
    {
        ValidateFlowId(flowId);
        return NewFrame(flowId, RelayDatagramPacketType.OpenAck, 0);
    }

    /// <summary>Builds an OPEN_ERROR outer frame rejecting an association attempt.</summary>
    public static byte[] BuildOpenErrorFrame(uint flowId, RelayDatagramOpenError error)
    {
        ValidateFlowId(flowId);
        if (!Enum.IsDefined(error)) throw new ArgumentOutOfRangeException(nameof(error));
        byte[] frame = NewFrame(flowId, RelayDatagramPacketType.OpenError, 1);
        frame[13] = (byte)error;
        return frame;
    }

    /// <summary>Builds a DATA outer frame carrying one UDP datagram payload (at most <see cref="MaxDatagramPayload"/> bytes).</summary>
    public static byte[] BuildDataFrame(uint flowId, ReadOnlySpan<byte> payload)
    {
        ValidateFlowId(flowId);
        if (payload.Length > MaxDatagramPayload)
            throw new ArgumentOutOfRangeException(nameof(payload), payload.Length, $"UDP payload exceeds the relay datagram maximum of {MaxDatagramPayload} bytes.");
        byte[] frame = NewFrame(flowId, RelayDatagramPacketType.Data, payload.Length);
        payload.CopyTo(frame.AsSpan(13));
        return frame;
    }

    /// <summary>Builds a CLOSE outer frame terminating one associated flow.</summary>
    public static byte[] BuildCloseFrame(uint flowId, RelayDatagramCloseReason reason = RelayDatagramCloseReason.Normal)
    {
        ValidateFlowId(flowId);
        if (!Enum.IsDefined(reason)) throw new ArgumentOutOfRangeException(nameof(reason));
        byte[] frame = NewFrame(flowId, RelayDatagramPacketType.Close, 1);
        frame[13] = (byte)reason;
        return frame;
    }

    /// <summary>
    /// Parses and validates a complete outer tunnel frame. Returns false on an unknown type, wrong version,
    /// flow id zero, truncated/inconsistent length, oversize payload or invalid host/error/reason bytes.
    /// On success the packet payload/host arrays are freshly allocated copies.
    /// </summary>
    public static bool TryParseFrame(ReadOnlySpan<byte> frame, out RelayDatagramPacket packet)
    {
        packet = default;
        if (frame.Length < OuterHeaderSize + InnerHeaderSize || frame[0] != FrameType) return false;
        int length = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(1, 2));
        if (length < InnerHeaderSize || length > frame.Length - OuterHeaderSize) return false;
        ReadOnlySpan<byte> inner = frame.Slice(OuterHeaderSize, length);
        if (inner[0] != Version) return false;
        uint flowId = BinaryPrimitives.ReadUInt32BigEndian(inner.Slice(2, 4));
        if (flowId == 0) return false;
        ReadOnlySpan<byte> body = inner.Slice(InnerHeaderSize);
        switch ((RelayDatagramPacketType)inner[1])
        {
            case RelayDatagramPacketType.Open:
            {
                if (body.Length < 4) return false;
                int port = BinaryPrimitives.ReadUInt16BigEndian(body.Slice(0, 2));
                int hostLength = body[2];
                if (port == 0 || hostLength < 1 || body.Length != 3 + hostLength) return false;
                ReadOnlySpan<byte> hostBytes = body.Slice(3, hostLength);
                string host;
                try
                {
                    host = StrictUtf8.GetString(hostBytes);
                }
                catch (DecoderFallbackException)
                {
                    return false;
                }
                if (host.Length == 0) return false;
                foreach (char c in host)
                {
                    if (char.IsControl(c) || char.IsWhiteSpace(c)) return false;
                }
                packet = new RelayDatagramPacket
                {
                    Type = RelayDatagramPacketType.Open,
                    FlowId = flowId,
                    Host = host,
                    Port = port,
                    Payload = Array.Empty<byte>(),
                };
                return true;
            }
            case RelayDatagramPacketType.OpenAck:
                if (body.Length != 0) return false;
                packet = new RelayDatagramPacket { Type = RelayDatagramPacketType.OpenAck, FlowId = flowId, Payload = Array.Empty<byte>() };
                return true;
            case RelayDatagramPacketType.OpenError:
                if (body.Length != 1) return false;
                var error = (RelayDatagramOpenError)body[0];
                if (!Enum.IsDefined(error)) return false;
                packet = new RelayDatagramPacket { Type = RelayDatagramPacketType.OpenError, FlowId = flowId, Error = error, Payload = Array.Empty<byte>() };
                return true;
            case RelayDatagramPacketType.Data:
                if (body.Length > MaxDatagramPayload) return false;
                packet = new RelayDatagramPacket { Type = RelayDatagramPacketType.Data, FlowId = flowId, Payload = body.ToArray() };
                return true;
            case RelayDatagramPacketType.Close:
            {
                if (body.Length != 1) return false;
                var reason = (RelayDatagramCloseReason)body[0];
                if (!Enum.IsDefined(reason)) return false;
                packet = new RelayDatagramPacket { Type = RelayDatagramPacketType.Close, FlowId = flowId, CloseReason = reason, Payload = Array.Empty<byte>() };
                return true;
            }
            default:
                return false;
        }
    }

    private static byte[] NewFrame(uint flowId, RelayDatagramPacketType type, int bodyLength)
    {
        int innerLength = InnerHeaderSize + bodyLength;
        var frame = new byte[OuterHeaderSize + innerLength];
        frame[0] = FrameType;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(1, 2), (ushort)innerLength);
        // bytes 3..6: token 0, matching the STREAM frame layout
        frame[OuterHeaderSize] = Version;
        frame[OuterHeaderSize + 1] = (byte)type;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(OuterHeaderSize + 2, 4), flowId);
        return frame;
    }

    private static void ValidateFlowId(uint flowId)
    {
        if (flowId == 0) throw new ArgumentOutOfRangeException(nameof(flowId), flowId, "Relay datagram flow id must be non-zero.");
    }
}
