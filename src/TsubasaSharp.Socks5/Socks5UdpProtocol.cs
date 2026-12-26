using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TsubasaSharp.Socks5;

internal readonly record struct Socks5UdpRequest(Socks5Target Destination, ReadOnlyMemory<byte> Payload);

/// <summary>Strict RFC 1928 UDP request/reply framing. RSV must be zero, FRAG=0 is the only accepted fragment value.</summary>
internal static class Socks5UdpProtocol
{
    internal const int MaxDatagramBytes = 65507;
    private const int HeaderFixedBytes = 4;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    internal static bool TryParseRequest(ReadOnlyMemory<byte> datagram, out Socks5UdpRequest request)
    {
        request = default;
        ReadOnlySpan<byte> span = datagram.Span;
        if (span.Length < HeaderFixedBytes || span[0] != 0 || span[1] != 0 || span[2] != 0)
            return false;

        byte addressType = span[3];
        Socks5Target target;
        int headerLength;
        switch (addressType)
        {
            case Socks5Protocol.AddressTypeIPv4:
            {
                if (span.Length < 10)
                    return false;
                int port = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(8, 2));
                if (port == 0)
                    return false;
                target = new Socks5Target(addressType, new IPAddress(span.Slice(4, 4)).ToString(), port);
                headerLength = 10;
                break;
            }

            case Socks5Protocol.AddressTypeIPv6:
            {
                if (span.Length < 22)
                    return false;
                int port = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(20, 2));
                if (port == 0)
                    return false;
                target = new Socks5Target(addressType, new IPAddress(span.Slice(4, 16)).ToString(), port);
                headerLength = 22;
                break;
            }

            case Socks5Protocol.AddressTypeDomain:
            {
                if (span.Length < 7)
                    return false;
                int nameLength = span[4];
                if (nameLength == 0 || span.Length < 5 + nameLength + 2)
                    return false;
                ReadOnlySpan<byte> name = span.Slice(5, nameLength);
                if (name.IndexOf((byte)0) >= 0)
                    return false;
                string host;
                try
                {
                    host = StrictUtf8.GetString(name);
                }
                catch (DecoderFallbackException)
                {
                    return false;
                }

                int port = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(5 + nameLength, 2));
                if (port == 0)
                    return false;
                target = new Socks5Target(addressType, host, port);
                headerLength = 7 + nameLength;
                break;
            }

            default:
                return false;
        }

        request = new Socks5UdpRequest(target, datagram.Slice(headerLength));
        return true;
    }

    internal static bool TryBuildResponse(Socks5Target source, ReadOnlyMemory<byte> payload, out byte[] datagram)
    {
        datagram = [];
        if (source.Port is <= 0 or > 65535)
            return false;

        byte[] addressField;
        switch (source.AddressType)
        {
            case Socks5Protocol.AddressTypeIPv4:
            {
                if (!IPAddress.TryParse(source.Host, out IPAddress? address) || address.AddressFamily != AddressFamily.InterNetwork)
                    return false;
                addressField = address.GetAddressBytes();
                break;
            }

            case Socks5Protocol.AddressTypeIPv6:
            {
                if (!IPAddress.TryParse(source.Host, out IPAddress? address) || address.AddressFamily != AddressFamily.InterNetworkV6)
                    return false;
                addressField = address.GetAddressBytes();
                break;
            }

            case Socks5Protocol.AddressTypeDomain:
            {
                byte[] name;
                try
                {
                    name = StrictUtf8.GetBytes(source.Host);
                }
                catch (EncoderFallbackException)
                {
                    return false;
                }

                if (name.Length == 0 || name.Length > 255 || Array.IndexOf(name, (byte)0) >= 0)
                    return false;
                addressField = new byte[1 + name.Length];
                addressField[0] = (byte)name.Length;
                name.CopyTo(addressField, 1);
                break;
            }

            default:
                return false;
        }

        int headerLength = HeaderFixedBytes + addressField.Length + 2;
        long totalLength = headerLength + (long)payload.Length;
        if (totalLength > MaxDatagramBytes)
            return false;

        var response = new byte[(int)totalLength];
        response[3] = source.AddressType;
        addressField.CopyTo(response, HeaderFixedBytes);
        int portOffset = HeaderFixedBytes + addressField.Length;
        response[portOffset] = (byte)(source.Port >> 8);
        response[portOffset + 1] = (byte)source.Port;
        payload.Span.CopyTo(response.AsSpan(headerLength));
        datagram = response;
        return true;
    }
}
