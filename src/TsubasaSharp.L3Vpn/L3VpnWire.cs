using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Net.Sockets;

namespace TsubasaSharp.L3Vpn;

internal readonly record struct L3VpnHelloAck(IPAddress IPv4, IPAddress? IPv6, int Mtu, int MaxPacketBytes);

internal static class L3VpnWire
{
    internal const int HelloPayloadBytes = 28;
    internal const int HelloAckPayloadBytes = 32;
    internal const int RejectHeaderBytes = 4;
    private const byte HasIpv6Flag = 0x01;
    private const byte Ipv6OptionalFlag = 0x02;
    private const byte HelloFlagsMask = HasIpv6Flag | Ipv6OptionalFlag;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    internal static byte[] EncodeHello(IPAddress ipv4, IPAddress? ipv6, int mtu, bool ipv6Optional = false)
    {
        ArgumentNullException.ThrowIfNull(ipv4);
        if (ipv4.AddressFamily != AddressFamily.InterNetwork) throw new ArgumentException("The client IPv4 address must be IPv4.", nameof(ipv4));
        if (ipv6 is not null && ipv6.AddressFamily != AddressFamily.InterNetworkV6) throw new ArgumentException("The client IPv6 address must be IPv6.", nameof(ipv6));
        if (ipv6 is null && ipv6Optional) throw new ArgumentException("An optional IPv6 hello must carry the offered IPv6 address.", nameof(ipv6Optional));
        if (mtu is < L3VpnProtocol.MinMtu or > L3VpnProtocol.MaxMtu) throw new ArgumentOutOfRangeException(nameof(mtu));
        byte[] payload = new byte[HelloPayloadBytes];
        payload[0] = L3VpnProtocol.Version;
        payload[1] = (byte)((ipv6 is null ? 0 : HasIpv6Flag) | (ipv6 is not null && ipv6Optional ? Ipv6OptionalFlag : 0));
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(4), (ushort)mtu);
        ipv4.GetAddressBytes().CopyTo(payload, 8);
        if (ipv6 is not null) ipv6.GetAddressBytes().CopyTo(payload, 12);
        return payload;
    }

    internal static bool TryDecodeHello(ReadOnlySpan<byte> payload, out L3VpnHello hello, out string? error)
    {
        hello = default;
        error = null;
        if (payload.Length != HelloPayloadBytes) { error = "The hello payload length is invalid."; return false; }
        if (payload[0] != L3VpnProtocol.Version) { error = "The hello protocol version is not supported."; return false; }
        if ((payload[1] & ~HelloFlagsMask) != 0) { error = "The hello flags contain reserved bits."; return false; }
        bool hasIpv6 = (payload[1] & HasIpv6Flag) != 0;
        bool optional = (payload[1] & Ipv6OptionalFlag) != 0;
        if (optional && !hasIpv6) { error = "The hello cannot mark IPv6 optional without offering it."; return false; }
        if (BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(2)) != 0 || BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(6)) != 0)
        { error = "The hello reserved fields must be zero."; return false; }
        int mtu = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(4));
        if (mtu is < L3VpnProtocol.MinMtu or > L3VpnProtocol.MaxMtu) { error = "The hello MTU is outside 576..65535."; return false; }
        var ipv4 = new IPAddress(payload.Slice(8, 4));
        if (!L3VpnPacketCodec.IsUnicast(ipv4)) { error = "The hello IPv4 address is not a unicast address."; return false; }
        IPAddress? ipv6 = null;
        if ((payload[1] & HasIpv6Flag) != 0)
        {
            ipv6 = new IPAddress(payload.Slice(12, 16));
            if (!L3VpnPacketCodec.IsUnicast(ipv6)) { error = "The hello IPv6 address is not a unicast address."; return false; }
        }
        else if (!AllZero(payload.Slice(12, 16)))
        { error = "The hello IPv6 field must be zero when IPv6 is absent."; return false; }
        hello = new L3VpnHello(ipv4, ipv6, mtu, optional);
        return true;
    }

    internal static byte[] EncodeHelloAck(IPAddress ipv4, IPAddress? ipv6, int mtu, int maxPacketBytes)
    {
        ArgumentNullException.ThrowIfNull(ipv4);
        if (ipv4.AddressFamily != AddressFamily.InterNetwork) throw new ArgumentException("The client IPv4 address must be IPv4.", nameof(ipv4));
        if (ipv6 is not null && ipv6.AddressFamily != AddressFamily.InterNetworkV6) throw new ArgumentException("The client IPv6 address must be IPv6.", nameof(ipv6));
        if (mtu is < L3VpnProtocol.MinMtu or > L3VpnProtocol.MaxMtu) throw new ArgumentOutOfRangeException(nameof(mtu));
        if (maxPacketBytes is < L3VpnProtocol.MinPacketBytes or > L3VpnProtocol.MaxPacketBytes) throw new ArgumentOutOfRangeException(nameof(maxPacketBytes));
        byte[] payload = new byte[HelloAckPayloadBytes];
        payload[0] = L3VpnProtocol.Version;
        payload[1] = (byte)(ipv6 is null ? 0 : HasIpv6Flag);
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(4), (ushort)mtu);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(8), (uint)maxPacketBytes);
        ipv4.GetAddressBytes().CopyTo(payload, 12);
        if (ipv6 is not null) ipv6.GetAddressBytes().CopyTo(payload, 16);
        return payload;
    }

    internal static bool TryDecodeHelloAck(ReadOnlySpan<byte> payload, out L3VpnHelloAck ack, out string? error)
    {
        ack = default;
        error = null;
        if (payload.Length != HelloAckPayloadBytes) { error = "The hello acknowledgement length is invalid."; return false; }
        if (payload[0] != L3VpnProtocol.Version) { error = "The hello acknowledgement version is not supported."; return false; }
        if ((payload[1] & ~HasIpv6Flag) != 0) { error = "The hello acknowledgement flags contain reserved bits."; return false; }
        if (BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(2)) != 0 || BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(6)) != 0)
        { error = "The hello acknowledgement reserved fields must be zero."; return false; }
        int mtu = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(4));
        if (mtu is < L3VpnProtocol.MinMtu or > L3VpnProtocol.MaxMtu) { error = "The negotiated MTU is outside 576..65535."; return false; }
        uint maxPacket = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(8));
        if (maxPacket is < L3VpnProtocol.MinPacketBytes or > L3VpnProtocol.MaxPacketBytes) { error = "The negotiated packet limit is outside 576..65575."; return false; }
        var ipv4 = new IPAddress(payload.Slice(12, 4));
        if (!L3VpnPacketCodec.IsUnicast(ipv4)) { error = "The acknowledged IPv4 address is not a unicast address."; return false; }
        IPAddress? ipv6 = null;
        if ((payload[1] & HasIpv6Flag) != 0)
        {
            ipv6 = new IPAddress(payload.Slice(16, 16));
            if (!L3VpnPacketCodec.IsUnicast(ipv6)) { error = "The acknowledged IPv6 address is not a unicast address."; return false; }
        }
        else if (!AllZero(payload.Slice(16, 16)))
        { error = "The acknowledged IPv6 field must be zero when IPv6 is absent."; return false; }
        ack = new L3VpnHelloAck(ipv4, ipv6, mtu, (int)maxPacket);
        return true;
    }

    internal static byte[] EncodeReject(L3VpnRejectCode code, string message)
    {
        message ??= string.Empty;
        byte[] text = Encoding.UTF8.GetBytes(message);
        int take = Math.Min(text.Length, L3VpnProtocol.MaxControlPayload - RejectHeaderBytes);
        byte[] payload = new byte[RejectHeaderBytes + take];
        payload[0] = L3VpnProtocol.Version;
        payload[1] = (byte)code;
        if (take > 0) text.AsSpan(0, take).CopyTo(payload.AsSpan(RejectHeaderBytes));
        return payload;
    }

    internal static bool TryDecodeReject(ReadOnlySpan<byte> payload, out L3VpnRejectCode code, out string message, out string? error)
    {
        code = L3VpnRejectCode.ProtocolError;
        message = string.Empty;
        error = null;
        if (payload.Length < RejectHeaderBytes) { error = "The reject payload is too short."; return false; }
        if (payload[0] != L3VpnProtocol.Version) { error = "The reject version is not supported."; return false; }
        if (!Enum.IsDefined((L3VpnRejectCode)payload[1])) { error = "The reject code is unknown."; return false; }
        if (BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(2)) != 0) { error = "The reject reserved field must be zero."; return false; }
        try
        {
            message = StrictUtf8.GetString(payload.Slice(RejectHeaderBytes));
        }
        catch (DecoderFallbackException)
        {
            error = "The reject message is not valid UTF-8.";
            return false;
        }
        code = (L3VpnRejectCode)payload[1];
        return true;
    }

    private static bool AllZero(ReadOnlySpan<byte> bytes)
    {
        foreach (byte value in bytes)
            if (value != 0) return false;
        return true;
    }
}
