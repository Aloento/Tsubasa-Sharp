using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace TsubasaSharp.L3Vpn;

/// <summary>Version-1 Layer 3 VPN stream framing constants and negotiated capability.</summary>
/// <remarks>
/// TSLV/1 runs inside an authenticated TSMS/1 stream opened to the reserved host
/// <see cref="StreamHost"/>. Every frame is a 12-byte big-endian header (ASCII magic, version,
/// type, zero reserved bits, payload length) followed by one complete payload.
/// </remarks>
public static class L3VpnProtocol
{
    public const byte Version = 1;

    /// <summary>Relay capability advertised by both peers when an Layer 3 VPN gateway is available.</summary>
    public const ulong Capability = 1UL << 34;

    /// <summary>Reserved stream target that selects the gateway instead of an outbound TCP dial.</summary>
    public const string StreamHost = "l3-vpn.tsubasa.invalid";
    public const int StreamPort = 1;
    public const int HeaderBytes = 12;
    public const int MaxControlPayload = 512;
    public const int MinPacketBytes = 576;
    public const int MaxPacketBytes = 65575;
    public const int DefaultMtu = 1400;
    public const int MinMtu = 576;
    public const int MaxMtu = 65535;
    internal const uint Magic = 0x54534C56; // TSLV
}

public enum L3VpnFrameType : byte
{
    Hello = 1,
    HelloAck = 2,
    Reject = 3,
    Packet = 4,
    Bye = 5,
}

public enum L3VpnRejectCode : byte
{
    InvalidHandshake = 0,
    UnsupportedVersion = 1,
    AddressNotAllowed = 2,
    AddressInUse = 3,
    ServerBusy = 4,
    PacketTooLarge = 5,
    ProtocolError = 6,
}

/// <summary>Framing or stream-level protocol failure.</summary>
public class L3VpnProtocolException : Exception
{
    public L3VpnProtocolException(L3VpnRejectCode code, string message) : base(message) => Code = code;

    public L3VpnRejectCode Code { get; }
}

/// <summary>The gateway refused the session; the message is diagnostic text, never a peer instruction.</summary>
public sealed class L3VpnRejectedException : L3VpnProtocolException
{
    public L3VpnRejectedException(L3VpnRejectCode code, string message) : base(code, message) { }
}

internal readonly record struct L3VpnFrame(L3VpnFrameType Type, byte[] Payload);

internal sealed class L3VpnFrameReader
{
    private readonly Stream _stream;

    public L3VpnFrameReader(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        _stream = stream;
    }

    /// <summary>Returns null only for a clean end of stream at a frame boundary.</summary>
    public async ValueTask<L3VpnFrame?> ReadAsync(int maxPacketBytes, CancellationToken cancellationToken = default)
    {
        // Before negotiation callers pass the protocol ceiling; only the upper bound is meaningful.
        maxPacketBytes = Math.Min(maxPacketBytes, L3VpnProtocol.MaxPacketBytes);
        if (maxPacketBytes < L3VpnProtocol.MinPacketBytes)
            throw new ArgumentOutOfRangeException(nameof(maxPacketBytes));

        byte[] header = new byte[L3VpnProtocol.HeaderBytes];
        if (!await FillAsync(header, allowCleanEof: true, cancellationToken).ConfigureAwait(false))
            return null;

        uint magic = BinaryPrimitives.ReadUInt32BigEndian(header);
        if (magic != L3VpnProtocol.Magic)
            throw new L3VpnProtocolException(L3VpnRejectCode.ProtocolError, "The frame magic is invalid.");
        if (header[4] != L3VpnProtocol.Version)
            throw new L3VpnProtocolException(L3VpnRejectCode.UnsupportedVersion, "The Layer 3 VPN frame version is not supported.");
        byte typeByte = header[5];
        if (typeByte is < (byte)L3VpnFrameType.Hello or > (byte)L3VpnFrameType.Bye)
            throw new L3VpnProtocolException(L3VpnRejectCode.ProtocolError, "The frame type is unknown.");
        if (BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(6)) != 0)
            throw new L3VpnProtocolException(L3VpnRejectCode.ProtocolError, "Reserved frame header bits must be zero.");

        uint length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8));
        var type = (L3VpnFrameType)typeByte;
        if (type == L3VpnFrameType.Packet)
        {
            if (length == 0)
                throw new L3VpnProtocolException(L3VpnRejectCode.ProtocolError, "An Layer 3 VPN packet frame cannot be empty.");
            if (length > (uint)maxPacketBytes)
                throw new L3VpnProtocolException(L3VpnRejectCode.PacketTooLarge, "The packet frame exceeds the negotiated packet limit.");
        }
        else
        {
            if (length > L3VpnProtocol.MaxControlPayload)
                throw new L3VpnProtocolException(L3VpnRejectCode.PacketTooLarge, "The control frame exceeds the control payload limit.");
            bool validLength = type switch
            {
                L3VpnFrameType.Hello => length == L3VpnWire.HelloPayloadBytes,
                L3VpnFrameType.HelloAck => length == L3VpnWire.HelloAckPayloadBytes,
                L3VpnFrameType.Reject => length >= L3VpnWire.RejectHeaderBytes,
                L3VpnFrameType.Bye => length == 0,
                _ => false,
            };
            if (!validLength)
                throw new L3VpnProtocolException(L3VpnRejectCode.ProtocolError, "The control frame length is invalid.");
        }

        byte[] payload = new byte[(int)length];
        if (payload.Length > 0 && !await FillAsync(payload, allowCleanEof: false, cancellationToken).ConfigureAwait(false))
            throw new L3VpnProtocolException(L3VpnRejectCode.ProtocolError, "The frame payload was truncated.");
        return new L3VpnFrame(type, payload);
    }

    private async ValueTask<bool> FillAsync(byte[] buffer, bool allowCleanEof, CancellationToken cancellationToken)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await _stream.ReadAsync(buffer.AsMemory(offset), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                if (offset == 0 && allowCleanEof) return false;
                throw new L3VpnProtocolException(L3VpnRejectCode.ProtocolError, "The stream ended inside a frame.");
            }
            if (read < 0 || read > buffer.Length - offset)
                throw new L3VpnProtocolException(L3VpnRejectCode.ProtocolError, "The stream returned an invalid byte count.");
            offset += read;
        }
        return true;
    }
}

/// <summary>Serializes frames onto one stream; writes from multiple packet producers are atomic per frame.</summary>
internal sealed class L3VpnFrameWriter
{
    private readonly Stream _stream;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public L3VpnFrameWriter(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        _stream = stream;
    }

    public async ValueTask WriteAsync(L3VpnFrameType type, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        if (type != L3VpnFrameType.Packet && payload.Length > L3VpnProtocol.MaxControlPayload)
            throw new ArgumentOutOfRangeException(nameof(payload), "Control payload exceeds the protocol limit.");
        if (type == L3VpnFrameType.Packet && (payload.Length == 0 || payload.Length > L3VpnProtocol.MaxPacketBytes))
            throw new ArgumentOutOfRangeException(nameof(payload), "Packet payload is outside the protocol limit.");
        if (payload.Length > int.MaxValue - L3VpnProtocol.HeaderBytes)
            throw new ArgumentOutOfRangeException(nameof(payload));

        byte[] frame = new byte[L3VpnProtocol.HeaderBytes + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame, L3VpnProtocol.Magic);
        frame[4] = L3VpnProtocol.Version;
        frame[5] = (byte)type;
        frame[6] = 0;
        frame[7] = 0;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(8), (uint)payload.Length);
        payload.Span.CopyTo(frame.AsSpan(L3VpnProtocol.HeaderBytes));

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }
}

internal readonly record struct L3VpnHello(IPAddress IPv4, IPAddress? IPv6, int Mtu, bool Ipv6Optional);
