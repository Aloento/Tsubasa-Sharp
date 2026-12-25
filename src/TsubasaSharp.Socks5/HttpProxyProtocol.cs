using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TsubasaSharp.Socks5;

internal enum HttpHeadReadStatus
{
    Ok,
    Eof,
    Malformed,
    TooLarge,
}

internal readonly record struct HttpHeadRead(HttpHeadReadStatus Status, byte[] Head, byte[] Remainder);

internal enum HttpRequestParseStatus
{
    Ok,
    BadRequest,
    MethodNotAllowed,
}

internal sealed class HttpProxyRequest
{
    public required string Method { get; init; }

    public required bool IsConnect { get; init; }

    public required Socks5Target Target { get; init; }

    /// <summary>Rewritten origin-form request head (only for non-CONNECT requests); empty for CONNECT.</summary>
    public required byte[] ForwardHead { get; init; }

    /// <summary>True when the request carries a framed body (non-zero Content-Length or chunked Transfer-Encoding).</summary>
    public bool HasRequestBody { get; init; }
}

/// <summary>HTTP/1.x proxy wire parsing, request rewriting, and error responses. No request data is logged.</summary>
internal static class HttpProxyProtocol
{
    internal const int DefaultMaxHeaderBytes = 32 * 1024;
    internal const string AllowedMethods = "GET, HEAD, POST, PUT, DELETE, OPTIONS, PATCH, CONNECT";

    internal static ReadOnlyMemory<byte> ConnectionEstablishedResponse { get; } =
        Encoding.Latin1.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n");

    internal static ReadOnlyMemory<byte> BadRequestResponse { get; } = CreateErrorResponse("400 Bad Request");

    internal static ReadOnlyMemory<byte> MethodNotAllowedResponse { get; } =
        CreateErrorResponse("405 Method Not Allowed", "Allow: " + AllowedMethods);

    internal static ReadOnlyMemory<byte> RequestTimeoutResponse { get; } = CreateErrorResponse("408 Request Timeout");

    internal static ReadOnlyMemory<byte> BadGatewayResponse { get; } = CreateErrorResponse("502 Bad Gateway");

    internal static ReadOnlyMemory<byte> GatewayTimeoutResponse { get; } = CreateErrorResponse("504 Gateway Timeout");

    private static readonly HashSet<string> SupportedMethods = new(StringComparer.Ordinal)
    {
        "GET", "HEAD", "POST", "PUT", "DELETE", "OPTIONS", "PATCH", "CONNECT",
    };

    private static readonly HashSet<string> HopByHopHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "connection",
        "proxy-connection",
        "keep-alive",
        "proxy-authenticate",
        "proxy-authorization",
        "te",
        "trailer",
        "upgrade",
    };

    private static ReadOnlyMemory<byte> CreateErrorResponse(string statusLine, string? extraHeader = null)
    {
        var builder = new StringBuilder(128);
        builder.Append("HTTP/1.1 ").Append(statusLine).Append("\r\n");
        if (extraHeader is not null)
        {
            builder.Append(extraHeader).Append("\r\n");
        }

        builder.Append("Content-Length: 0\r\nConnection: close\r\n\r\n");
        return Encoding.Latin1.GetBytes(builder.ToString());
    }

    internal static async ValueTask<HttpHeadRead> ReadHeadAsync(ISocks5Connection connection, int maxHeaderBytes, CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(maxHeaderBytes);
        try
        {
            int capacity = Math.Min(maxHeaderBytes, buffer.Length);
            int total = 0;
            while (true)
            {
                if (total >= capacity)
                {
                    return new HttpHeadRead(HttpHeadReadStatus.TooLarge, [], []);
                }

                int read = await connection.ReadAsync(buffer.AsMemory(total, capacity - total), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    return total == 0
                        ? new HttpHeadRead(HttpHeadReadStatus.Eof, [], [])
                        : new HttpHeadRead(HttpHeadReadStatus.Malformed, [], []);
                }

                if (read < 0 || read > capacity - total)
                {
                    throw new IOException("The proxy connection returned an invalid byte count.");
                }

                int previousTotal = total;
                total += read;
                int end = FindHeadEnd(buffer.AsSpan(0, total), Math.Max(0, previousTotal - 3));
                if (end >= 0)
                {
                    byte[] head = buffer.AsSpan(0, end).ToArray();
                    byte[] remainder = buffer.AsSpan(end, total - end).ToArray();
                    return new HttpHeadRead(HttpHeadReadStatus.Ok, head, remainder);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static int FindHeadEnd(ReadOnlySpan<byte> data, int start)
    {
        for (int i = start; i + 4 <= data.Length; i++)
        {
            if (data[i] == (byte)'\r' && data[i + 1] == (byte)'\n' && data[i + 2] == (byte)'\r' && data[i + 3] == (byte)'\n')
            {
                return i + 4;
            }
        }

        return -1;
    }

    internal static HttpRequestParseStatus TryParse(byte[] head, out HttpProxyRequest? request)
    {
        request = null;
        if (head.Length < 4 ||
            head[^4] != (byte)'\r' || head[^3] != (byte)'\n' || head[^2] != (byte)'\r' || head[^1] != (byte)'\n')
        {
            return HttpRequestParseStatus.BadRequest;
        }

        string text = Encoding.Latin1.GetString(head, 0, head.Length - 4);
        string[] lines = text.Split("\r\n");
        if (lines.Length == 0)
        {
            return HttpRequestParseStatus.BadRequest;
        }

        string requestLine = lines[0];
        int firstSpace = requestLine.IndexOf(' ');
        if (firstSpace <= 0)
        {
            return HttpRequestParseStatus.BadRequest;
        }

        int secondSpace = requestLine.IndexOf(' ', firstSpace + 1);
        if (secondSpace <= firstSpace + 1 || secondSpace == requestLine.Length - 1 ||
            requestLine.IndexOf(' ', secondSpace + 1) >= 0)
        {
            return HttpRequestParseStatus.BadRequest;
        }

        string method = requestLine[..firstSpace];
        string target = requestLine[(firstSpace + 1)..secondSpace];
        string version = requestLine[(secondSpace + 1)..];
        if (!IsToken(method) || (version != "HTTP/1.1" && version != "HTTP/1.0"))
        {
            return HttpRequestParseStatus.BadRequest;
        }

        if (!SupportedMethods.Contains(method))
        {
            return HttpRequestParseStatus.MethodNotAllowed;
        }

        var headers = new List<(string Name, string Value)>(lines.Length - 1);
        var connectionTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int contentLengthCount = 0;
        long contentLength = 0;
        bool hasTransferEncoding = false;
        string? transferEncoding = null;
        int hostCount = 0;
        for (int i = 1; i < lines.Length; i++)
        {
            string line = lines[i];
            if (line.Length == 0 || line[0] == ' ' || line[0] == '\t')
            {
                return HttpRequestParseStatus.BadRequest;
            }

            int colon = line.IndexOf(':');
            if (colon <= 0)
            {
                return HttpRequestParseStatus.BadRequest;
            }

            string name = line[..colon];
            if (!IsToken(name))
            {
                return HttpRequestParseStatus.BadRequest;
            }

            string value = TrimOptionalWhitespace(line[(colon + 1)..]);
            if (!IsValidHeaderValue(value))
            {
                return HttpRequestParseStatus.BadRequest;
            }

            if (name.Equals("connection", StringComparison.OrdinalIgnoreCase))
            {
                foreach (string token in value.Split(','))
                {
                    string trimmed = token.Trim(' ', '\t');
                    if (trimmed.Length > 0)
                    {
                        connectionTokens.Add(trimmed);
                    }
                }
            }
            else if (name.Equals("content-length", StringComparison.OrdinalIgnoreCase))
            {
                if (value.Length == 0 || !TryParseContentLength(value, out long parsed))
                {
                    return HttpRequestParseStatus.BadRequest;
                }

                if (contentLengthCount > 0 && parsed != contentLength)
                {
                    return HttpRequestParseStatus.BadRequest;
                }

                contentLength = parsed;
                contentLengthCount++;
            }
            else if (name.Equals("transfer-encoding", StringComparison.OrdinalIgnoreCase))
            {
                hasTransferEncoding = true;
                transferEncoding = transferEncoding is null ? value : transferEncoding + "," + value;
            }
            else if (name.Equals("host", StringComparison.OrdinalIgnoreCase))
            {
                hostCount++;
            }

            headers.Add((name, value));
        }

        if (hostCount > 1)
        {
            return HttpRequestParseStatus.BadRequest;
        }

        if (contentLengthCount > 0 && hasTransferEncoding)
        {
            return HttpRequestParseStatus.BadRequest;
        }

        if (hasTransferEncoding && !EndsWithChunked(transferEncoding!))
        {
            return HttpRequestParseStatus.BadRequest;
        }

        bool hasRequestBody = (contentLengthCount > 0 && contentLength > 0) || hasTransferEncoding;

        if (method == "CONNECT")
        {
            if (!TryParseAuthority(target, requirePort: true, defaultPort: 0, out string connectHost, out int connectPort, out byte connectAddressType) ||
                !TryCreateTarget(connectAddressType, connectHost, connectPort, out Socks5Target? connectTarget))
            {
                return HttpRequestParseStatus.BadRequest;
            }

            request = new HttpProxyRequest
            {
                Method = method,
                IsConnect = true,
                Target = connectTarget!,
                ForwardHead = [],
            };
            return HttpRequestParseStatus.Ok;
        }

        if (!IsValidAbsoluteTarget(target, out string authority, out string originForm) ||
            !TryParseAuthority(authority, requirePort: false, defaultPort: 80, out string host, out int port, out byte addressType) ||
            !TryCreateTarget(addressType, host, port, out Socks5Target? targetRecord))
        {
            return HttpRequestParseStatus.BadRequest;
        }

        var builder = new StringBuilder(head.Length + 64);
        builder.Append(method).Append(' ').Append(originForm).Append(' ').Append(version).Append("\r\n");
        builder.Append("Host: ").Append(authority).Append("\r\n");
        builder.Append("Connection: close\r\n");
        foreach ((string headerName, string headerValue) in headers)
        {
            if (headerName.Equals("host", StringComparison.OrdinalIgnoreCase) ||
                HopByHopHeaders.Contains(headerName) ||
                connectionTokens.Contains(headerName))
            {
                continue;
            }

            builder.Append(headerName).Append(": ").Append(headerValue).Append("\r\n");
        }

        builder.Append("\r\n");
        request = new HttpProxyRequest
        {
            Method = method,
            IsConnect = false,
            Target = targetRecord!,
            ForwardHead = Encoding.Latin1.GetBytes(builder.ToString()),
            HasRequestBody = hasRequestBody,
        };
        return HttpRequestParseStatus.Ok;
    }

    private static bool TryParseContentLength(string value, out long length)
    {
        length = 0;
        if (value.Length == 0 || value.Length > 18)
        {
            return false;
        }

        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] is < '0' or > '9')
            {
                return false;
            }
        }

        return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out length);
    }

    private static bool EndsWithChunked(string transferEncoding)
    {
        string[] codings = transferEncoding.Split(',');
        for (int i = codings.Length - 1; i >= 0; i--)
        {
            string coding = codings[i].Trim(' ', '\t');
            if (coding.Length > 0)
            {
                return coding.Equals("chunked", StringComparison.OrdinalIgnoreCase);
            }
        }

        return false;
    }

    private static bool IsValidAbsoluteTarget(string target, out string authority, out string originForm)
    {
        authority = "";
        originForm = "";
        if (target.Length < 8 || !target.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        for (int i = 0; i < target.Length; i++)
        {
            char ch = target[i];
            if (ch <= ' ' || ch == (char)0x7F || ch == '#')
            {
                return false;
            }
        }

        string rest = target[7..];
        int pathIndex = rest.IndexOfAny('/', '?');
        authority = pathIndex < 0 ? rest : rest[..pathIndex];
        originForm = pathIndex < 0
            ? "/"
            : rest[pathIndex] == '?' ? "/" + rest[pathIndex..] : rest[pathIndex..];
        return authority.Length > 0;
    }

    private static bool TryParseAuthority(string authority, bool requirePort, int defaultPort, out string host, out int port, out byte addressType)
    {
        host = "";
        port = defaultPort;
        addressType = 0;
        if (authority.Length == 0)
        {
            return false;
        }

        string hostPart;
        string? portPart = null;
        if (authority[0] == '[')
        {
            int close = authority.IndexOf(']');
            if (close <= 1)
            {
                return false;
            }

            hostPart = authority[1..close];
            if (!IPAddress.TryParse(hostPart, out IPAddress? ipv6) || ipv6.AddressFamily != AddressFamily.InterNetworkV6)
            {
                return false;
            }

            string after = authority[(close + 1)..];
            if (after.Length > 0)
            {
                if (after[0] != ':')
                {
                    return false;
                }

                portPart = after[1..];
            }
            else if (requirePort)
            {
                return false;
            }

            host = ipv6.ToString();
            addressType = 4;
        }
        else
        {
            int colon = authority.IndexOf(':');
            if (colon >= 0)
            {
                if (authority.IndexOf(':', colon + 1) >= 0)
                {
                    return false;
                }

                hostPart = authority[..colon];
                portPart = authority[(colon + 1)..];
            }
            else
            {
                hostPart = authority;
                if (requirePort)
                {
                    return false;
                }
            }

            if (hostPart.Length == 0 || !IsValidHostName(hostPart))
            {
                return false;
            }

            if (IPAddress.TryParse(hostPart, out IPAddress? ip))
            {
                if (ip.AddressFamily != AddressFamily.InterNetwork)
                {
                    return false;
                }

                host = ip.ToString();
                addressType = 1;
            }
            else
            {
                if (hostPart.Length > 255)
                {
                    return false;
                }

                host = hostPart;
                addressType = 3;
            }
        }

        if (portPart is not null)
        {
            if (portPart.Length == 0 || portPart.Length > 5)
            {
                return false;
            }

            int value = 0;
            for (int i = 0; i < portPart.Length; i++)
            {
                char ch = portPart[i];
                if (ch is < '0' or > '9')
                {
                    return false;
                }

                value = value * 10 + (ch - '0');
            }

            if (value is < 1 or > 65535)
            {
                return false;
            }

            port = value;
        }

        return port is >= 1 and <= 65535;
    }

    private static bool TryCreateTarget(byte addressType, string host, int port, out Socks5Target? target)
    {
        target = null;
        if (addressType is not (1 or 3 or 4) || port is < 1 or > 65535 || host.Length == 0)
        {
            return false;
        }

        if (addressType == 3 && host.Length > 255)
        {
            return false;
        }

        target = new Socks5Target(addressType, host, port);
        return true;
    }

    private static bool IsValidHostName(string host)
    {
        for (int i = 0; i < host.Length; i++)
        {
            char ch = host[i];
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '.' or '_'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsValidHeaderValue(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            char ch = value[i];
            if ((ch < 0x20 && ch != '\t') || ch == 0x7F)
            {
                return false;
            }
        }

        return true;
    }

    private static string TrimOptionalWhitespace(string value)
    {
        int start = 0;
        int end = value.Length;
        while (start < end && (value[start] == ' ' || value[start] == '\t'))
        {
            start++;
        }

        while (end > start && (value[end - 1] == ' ' || value[end - 1] == '\t'))
        {
            end--;
        }

        return value[start..end];
    }

    private static bool IsToken(string value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        for (int i = 0; i < value.Length; i++)
        {
            char ch = value[i];
            if (!char.IsAsciiLetterOrDigit(ch) && "!#$%&'*+-.^_`|~".IndexOf(ch) < 0)
            {
                return false;
            }
        }

        return true;
    }
}
