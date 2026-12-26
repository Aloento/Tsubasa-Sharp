using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TsubasaSharp.Socks5;

internal enum GreetingResult
{
    Accepted,
    CredentialsRequired,
    NoAcceptableMethods,
    Malformed,
}

internal enum RequestReadResult
{
    Parsed,
    Malformed,
    InvalidAddressType,
    InvalidTarget,
}

internal readonly record struct Socks5Request(RequestReadResult Result, byte Command, Socks5Target? Target);

internal static class Socks5Protocol
{
    internal const byte Version = 0x05;
    internal const byte MethodNoAuthentication = 0x00;
    internal const byte MethodUsernamePassphrase = 0x02;
    internal const byte MethodNoAcceptableMethods = 0xFF;
    internal const byte CommandConnect = 0x01;
    internal const byte CommandUdpAssociate = 0x03;
    internal const byte AddressTypeIPv4 = 0x01;
    internal const byte AddressTypeDomain = 0x03;
    internal const byte AddressTypeIPv6 = 0x04;

    internal const byte ReplySucceeded = 0x00;
    internal const byte ReplyGeneralFailure = 0x01;
    internal const byte ReplyNetworkUnreachable = 0x03;
    internal const byte ReplyHostUnreachable = 0x04;
    internal const byte ReplyConnectionRefused = 0x05;
    internal const byte ReplyTimedOut = 0x06;
    internal const byte ReplyCommandNotSupported = 0x07;
    internal const byte ReplyAddressTypeNotSupported = 0x08;

    internal static readonly byte[] GreetingAccepted = [Version, MethodNoAuthentication];
    internal static readonly byte[] GreetingCredentialsAccepted = [Version, MethodUsernamePassphrase];
    internal static readonly byte[] GreetingNoAcceptableMethods = [Version, MethodNoAcceptableMethods];
    internal static readonly byte[] AuthenticationSucceeded = [0x01, 0x00];
    internal static readonly byte[] AuthenticationFailed = [0x01, 0x01];

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    internal static byte[] CreateReply(byte replyCode) =>
        [Version, replyCode, 0x00, AddressTypeIPv4, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];

    /// <summary>Builds a successful reply carrying the IP address and port a UDP association is bound to.</summary>
    internal static byte[] CreateReply(IPEndPoint boundEndPoint)
    {
        ArgumentNullException.ThrowIfNull(boundEndPoint);
        IPAddress address = boundEndPoint.Address.IsIPv4MappedToIPv6
            ? boundEndPoint.Address.MapToIPv4()
            : boundEndPoint.Address;
        byte[] addressBytes = address.GetAddressBytes();
        var reply = new byte[4 + addressBytes.Length + 2];
        reply[0] = Version;
        reply[1] = ReplySucceeded;
        reply[3] = address.AddressFamily == AddressFamily.InterNetworkV6 ? AddressTypeIPv6 : AddressTypeIPv4;
        addressBytes.CopyTo(reply, 4);
        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(4 + addressBytes.Length, 2), checked((ushort)boundEndPoint.Port));
        return reply;
    }

    internal static byte MapConnectorException(Exception exception) => exception switch
    {
        SocketException { SocketErrorCode: SocketError.ConnectionRefused } => ReplyConnectionRefused,
        SocketException { SocketErrorCode: SocketError.NetworkUnreachable or SocketError.NetworkDown } => ReplyNetworkUnreachable,
        SocketException { SocketErrorCode: SocketError.HostUnreachable or SocketError.HostNotFound } => ReplyHostUnreachable,
        SocketException { SocketErrorCode: SocketError.TimedOut } => ReplyTimedOut,
        TimeoutException => ReplyTimedOut,
        _ => ReplyGeneralFailure,
    };

    internal static async ValueTask<GreetingResult> ReadGreetingAsync(ISocks5Connection client, bool requireCredentials, CancellationToken ct)
    {
        var header = new byte[2];
        await ReadExactAsync(client, header, ct).ConfigureAwait(false);
        if (header[0] != Version || header[1] == 0)
        {
            return GreetingResult.Malformed;
        }

        int methodCount = header[1];
        var methods = new byte[methodCount];
        await ReadExactAsync(client, methods, ct).ConfigureAwait(false);
        if (requireCredentials)
        {
            return Array.IndexOf(methods, MethodUsernamePassphrase) >= 0
                ? GreetingResult.CredentialsRequired
                : GreetingResult.NoAcceptableMethods;
        }

        return Array.IndexOf(methods, MethodNoAuthentication) >= 0
            ? GreetingResult.Accepted
            : GreetingResult.NoAcceptableMethods;
    }

    /// <summary>Reads and verifies one RFC 1929 username/passphrase exchange without logging either value.</summary>
    internal static async ValueTask<bool> AuthenticateAsync(
        ISocks5Connection client,
        Socks5LocalCredentials expected,
        CancellationToken ct)
    {
        var header = new byte[2];
        await ReadExactAsync(client, header, ct).ConfigureAwait(false);
        if (header[0] != 0x01 || header[1] == 0)
            return false;

        var username = new byte[header[1]];
        await ReadExactAsync(client, username, ct).ConfigureAwait(false);
        var length = new byte[1];
        await ReadExactAsync(client, length, ct).ConfigureAwait(false);
        if (length[0] == 0)
            return false;

        var passphrase = new byte[length[0]];
        await ReadExactAsync(client, passphrase, ct).ConfigureAwait(false);
        try
        {
            return expected.Matches(username, passphrase);
        }
        finally
        {
            Array.Clear(username);
            Array.Clear(passphrase);
        }
    }

    internal static async ValueTask<Socks5Request> ReadRequestAsync(ISocks5Connection client, CancellationToken ct)
    {
        var header = new byte[4];
        await ReadExactAsync(client, header, ct).ConfigureAwait(false);
        if (header[0] != Version || header[2] != 0x00)
        {
            return new Socks5Request(RequestReadResult.Malformed, 0, null);
        }

        byte command = header[1];
        byte addressType = header[3];
        string host;

        switch (addressType)
        {
            case AddressTypeIPv4:
            {
                var address = new byte[4];
                await ReadExactAsync(client, address, ct).ConfigureAwait(false);
                host = new IPAddress(address).ToString();
                break;
            }

            case AddressTypeIPv6:
            {
                var address = new byte[16];
                await ReadExactAsync(client, address, ct).ConfigureAwait(false);
                host = new IPAddress(address).ToString();
                break;
            }

            case AddressTypeDomain:
            {
                var length = new byte[1];
                await ReadExactAsync(client, length, ct).ConfigureAwait(false);
                int domainLength = length[0];
                if (domainLength == 0)
                {
                    return new Socks5Request(RequestReadResult.InvalidTarget, command, null);
                }

                var domainBytes = new byte[domainLength];
                await ReadExactAsync(client, domainBytes, ct).ConfigureAwait(false);
                if (Array.IndexOf(domainBytes, (byte)0x00) >= 0)
                {
                    return new Socks5Request(RequestReadResult.InvalidTarget, command, null);
                }

                try
                {
                    host = StrictUtf8.GetString(domainBytes);
                }
                catch (DecoderFallbackException)
                {
                    return new Socks5Request(RequestReadResult.InvalidTarget, command, null);
                }

                break;
            }

            default:
                return new Socks5Request(RequestReadResult.InvalidAddressType, command, null);
        }

        var portBytes = new byte[2];
        await ReadExactAsync(client, portBytes, ct).ConfigureAwait(false);
        int port = BinaryPrimitives.ReadUInt16BigEndian(portBytes);
        return new Socks5Request(RequestReadResult.Parsed, command, new Socks5Target(addressType, host, port));
    }

    private static async ValueTask ReadExactAsync(ISocks5Connection connection, Memory<byte> buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await connection.ReadAsync(buffer[offset..], ct).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException("The SOCKS5 peer closed the connection.");
            }

            if (read < 0 || read > buffer.Length - offset)
            {
                throw new IOException("The SOCKS5 connection returned an invalid byte count.");
            }

            offset += read;
        }
    }
}
