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
    Timeout,
}

internal readonly record struct HttpHeadRead(HttpHeadReadStatus Status, byte[] Head);

internal enum HttpRequestParseStatus
{
    Ok,
    BadRequest,
}

internal enum HttpBodyFraming
{
    None,
    ContentLength,
    Chunked,
    CloseDelimited,
}

internal sealed class HttpProxyRequest
{
    public required string Method { get; init; }

    public required string Version { get; init; }

    public required bool IsConnect { get; init; }

    public required Socks5Target Target { get; init; }

    /// <summary>Rewritten origin-form request head (only for non-CONNECT requests); empty for CONNECT.</summary>
    public required byte[] ForwardHead { get; init; }

    public HttpBodyFraming RequestBodyFraming { get; init; }

    public long ContentLength { get; init; }

    /// <summary>True when the request carries a framed body (non-zero Content-Length or chunked Transfer-Encoding).</summary>
    public bool HasRequestBody => RequestBodyFraming != HttpBodyFraming.None;

    public bool ClientWantsKeepAlive { get; init; }

    public bool IsUpgradeRequested { get; init; }
}

internal sealed class HttpResponseHead
{
    public required string Version { get; init; }

    public required int StatusCode { get; init; }

    public required byte[] Raw { get; init; }

    public HttpBodyFraming BodyFraming { get; init; }

    public long ContentLength { get; init; }

    public bool RequestedClose { get; init; }

    public bool IsUpgrade { get; init; }

    public bool IsInformational => StatusCode is >= 100 and < 200 and not 101;

    public bool IsBodylessByStatus => StatusCode is >= 100 and < 200 or 204 or 205 or 304;
}

/// <summary>HTTP/1.x proxy wire parsing, request rewriting, and error responses. No request data is logged.</summary>
internal static class HttpProxyProtocol
{
    internal const int DefaultMaxHeaderBytes = 32 * 1024;
    internal const int DefaultChunkLineBytes = 8 * 1024;

    internal static ReadOnlyMemory<byte> ConnectionEstablishedResponse { get; } =
        Encoding.Latin1.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n");

    internal static ReadOnlyMemory<byte> BadRequestResponse { get; } = CreateErrorResponse("400 Bad Request");

    internal static ReadOnlyMemory<byte> RequestTimeoutResponse { get; } = CreateErrorResponse("408 Request Timeout");

    internal static ReadOnlyMemory<byte> BadGatewayResponse { get; } = CreateErrorResponse("502 Bad Gateway");

    internal static ReadOnlyMemory<byte> GatewayTimeoutResponse { get; } = CreateErrorResponse("504 Gateway Timeout");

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

    internal static HttpRequestParseStatus TryParse(byte[] head, out HttpProxyRequest? request)
    {
        request = null;
        if (!TrySplitHeadLines(head, out string[]? lines) || lines is null || lines.Length == 0)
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

        if (!TryParseHeaderFields(lines, out HttpHeaderFields? fields) || fields is null)
        {
            return HttpRequestParseStatus.BadRequest;
        }

        if (fields.HostCount > 1 || (fields.ContentLengthCount > 0 && fields.HasTransferEncoding))
        {
            return HttpRequestParseStatus.BadRequest;
        }

        HttpBodyFraming requestFraming = HttpBodyFraming.None;
        long contentLength = 0;
        if (fields.HasTransferEncoding)
        {
            if (!TryAnalyzeTransferEncoding(fields.TransferEncoding, out bool chunked) || !chunked)
            {
                return HttpRequestParseStatus.BadRequest;
            }

            requestFraming = HttpBodyFraming.Chunked;
        }
        else if (fields.ContentLengthCount > 0)
        {
            contentLength = fields.ContentLength;
            if (contentLength > 0)
            {
                requestFraming = HttpBodyFraming.ContentLength;
            }
        }

        bool clientWantsKeepAlive = version == "HTTP/1.1"
            ? !fields.ConnectionClose
            : fields.ConnectionKeepAlive && !fields.ConnectionClose;
        bool wantsUpgrade = fields.HasUpgradeHeader && fields.ConnectionTokens.Contains("upgrade");

        if (method == "CONNECT")
        {
            if (requestFraming != HttpBodyFraming.None ||
                !TryParseAuthority(target, requirePort: true, defaultPort: 0, out string connectHost, out int connectPort, out byte connectAddressType) ||
                !TryCreateTarget(connectAddressType, connectHost, connectPort, out Socks5Target? connectTarget))
            {
                return HttpRequestParseStatus.BadRequest;
            }

            request = new HttpProxyRequest
            {
                Method = method,
                Version = version,
                IsConnect = true,
                Target = connectTarget!,
                ForwardHead = [],
                ClientWantsKeepAlive = clientWantsKeepAlive,
            };
            return HttpRequestParseStatus.Ok;
        }

        string authority;
        string originForm;
        string targetHostHeader;
        if (method == "OPTIONS" && target == "*")
        {
            if (fields.HostCount != 1 || string.IsNullOrEmpty(fields.HostValue) ||
                !TryParseAuthority(fields.HostValue, requirePort: false, defaultPort: 80, out string host, out int port, out byte addressType))
            {
                return HttpRequestParseStatus.BadRequest;
            }

            authority = fields.HostValue;
            targetHostHeader = fields.HostValue;
            originForm = "*";
            if (!TryCreateTarget(addressType, host, port, out Socks5Target? targetRecord))
            {
                return HttpRequestParseStatus.BadRequest;
            }

            return BuildRequest(method, version, originForm, authority, targetHostHeader, targetRecord!, fields, requestFraming, contentLength, clientWantsKeepAlive, wantsUpgrade, out request);
        }

        if (!IsValidAbsoluteTarget(target, out authority, out originForm) ||
            !TryParseAuthority(authority, requirePort: false, defaultPort: 80, out string absoluteHost, out int absolutePort, out byte absoluteAddressType) ||
            !TryCreateTarget(absoluteAddressType, absoluteHost, absolutePort, out Socks5Target? routeTarget))
        {
            return HttpRequestParseStatus.BadRequest;
        }

        targetHostHeader = authority;
        return BuildRequest(method, version, originForm, authority, targetHostHeader, routeTarget!, fields, requestFraming, contentLength, clientWantsKeepAlive, wantsUpgrade, out request);
    }

    private static HttpRequestParseStatus BuildRequest(
        string method,
        string version,
        string originForm,
        string authority,
        string targetHostHeader,
        Socks5Target target,
        HttpHeaderFields fields,
        HttpBodyFraming requestFraming,
        long contentLength,
        bool clientWantsKeepAlive,
        bool wantsUpgrade,
        out HttpProxyRequest? request)
    {
        request = null;
        var builder = new StringBuilder(512);
        builder.Append(method).Append(' ').Append(originForm).Append(' ').Append(version).Append("\r\n");
        builder.Append("Host: ").Append(targetHostHeader).Append("\r\n");
        if (wantsUpgrade)
        {
            builder.Append("Connection: Upgrade\r\n");
        }
        else
        {
            builder.Append("Connection: close\r\n");
        }

        foreach ((string headerName, string headerValue) in fields.Headers)
        {
            if (headerName.Equals("host", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (wantsUpgrade && headerName.Equals("upgrade", StringComparison.OrdinalIgnoreCase))
            {
                builder.Append(headerName).Append(": ").Append(headerValue).Append("\r\n");
                continue;
            }

            if (HopByHopHeaders.Contains(headerName) || fields.ConnectionTokens.Contains(headerName))
            {
                continue;
            }

            builder.Append(headerName).Append(": ").Append(headerValue).Append("\r\n");
        }

        builder.Append("\r\n");
        request = new HttpProxyRequest
        {
            Method = method,
            Version = version,
            IsConnect = false,
            Target = target,
            ForwardHead = Encoding.Latin1.GetBytes(builder.ToString()),
            RequestBodyFraming = requestFraming,
            ContentLength = contentLength,
            ClientWantsKeepAlive = clientWantsKeepAlive,
            IsUpgradeRequested = wantsUpgrade,
        };
        return HttpRequestParseStatus.Ok;
    }

    internal static bool TryParseResponse(byte[] head, out HttpResponseHead? response)
    {
        response = null;
        if (!TrySplitHeadLines(head, out string[]? lines) || lines is null || lines.Length == 0)
        {
            return false;
        }

        string statusLine = lines[0];
        int firstSpace = statusLine.IndexOf(' ');
        if (firstSpace <= 0)
        {
            return false;
        }

        string version = statusLine[..firstSpace];
        if (version != "HTTP/1.1" && version != "HTTP/1.0")
        {
            return false;
        }

        int codeStart = firstSpace + 1;
        if (statusLine.Length < codeStart + 3)
        {
            return false;
        }

        ReadOnlySpan<char> codeSpan = statusLine.AsSpan(codeStart, 3);
        if (!char.IsAsciiDigit(codeSpan[0]) || !char.IsAsciiDigit(codeSpan[1]) || !char.IsAsciiDigit(codeSpan[2]))
        {
            return false;
        }

        int status = (codeSpan[0] - '0') * 100 + (codeSpan[1] - '0') * 10 + (codeSpan[2] - '0');
        if (status is < 100 or > 599)
        {
            return false;
        }

        if (statusLine.Length > codeStart + 3 && statusLine[codeStart + 3] != ' ')
        {
            return false;
        }

        if (statusLine.Length > codeStart + 4)
        {
            for (int i = codeStart + 4; i < statusLine.Length; i++)
            {
                char ch = statusLine[i];
                if ((ch < 0x20 && ch != '\t') || ch == 0x7F)
                {
                    return false;
                }
            }
        }

        if (!TryParseHeaderFields(lines, out HttpHeaderFields? fields) || fields is null)
        {
            return false;
        }

        if (fields.ContentLengthCount > 0 && fields.HasTransferEncoding)
        {
            return false;
        }

        HttpBodyFraming framing;
        long contentLength = 0;
        if (fields.HasTransferEncoding)
        {
            if (!TryAnalyzeTransferEncoding(fields.TransferEncoding, out bool chunked))
            {
                return false;
            }

            framing = chunked ? HttpBodyFraming.Chunked : HttpBodyFraming.CloseDelimited;
        }
        else if (fields.ContentLengthCount > 0)
        {
            contentLength = fields.ContentLength;
            framing = HttpBodyFraming.ContentLength;
        }
        else
        {
            framing = HttpBodyFraming.CloseDelimited;
        }

        bool isUpgrade = status == 101;
        if (isUpgrade && (version != "HTTP/1.1" || !fields.HasUpgradeHeader))
        {
            return false;
        }

        if (status is >= 100 and < 200 && !isUpgrade || status is 204 or 205 or 304)
        {
            framing = HttpBodyFraming.None;
            contentLength = 0;
        }

        response = new HttpResponseHead
        {
            Version = version,
            StatusCode = status,
            Raw = head,
            BodyFraming = framing,
            ContentLength = contentLength,
            RequestedClose = fields.ConnectionClose || (version == "HTTP/1.0" && !fields.ConnectionKeepAlive),
            IsUpgrade = isUpgrade,
        };
        return true;
    }

    private static bool TrySplitHeadLines(byte[] head, out string[]? lines)
    {
        lines = null;
        if (head.Length < 4 ||
            head[^4] != (byte)'\r' || head[^3] != (byte)'\n' || head[^2] != (byte)'\r' || head[^1] != (byte)'\n')
        {
            return false;
        }

        string text = Encoding.Latin1.GetString(head, 0, head.Length - 4);
        lines = text.Split("\r\n");
        return lines.Length > 0;
    }

    private sealed class HttpHeaderFields
    {
        public List<(string Name, string Value)> Headers { get; } = [];
        public HashSet<string> ConnectionTokens { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int ContentLengthCount;
        public long ContentLength;
        public bool HasTransferEncoding;
        public string? TransferEncoding;
        public int HostCount;
        public string? HostValue;
        public bool HasUpgradeHeader;
        public bool ConnectionClose;
        public bool ConnectionKeepAlive;
    }

    private static bool TryParseHeaderFields(string[] lines, out HttpHeaderFields? fields)
    {
        fields = null;
        var parsed = new HttpHeaderFields();
        for (int i = 1; i < lines.Length; i++)
        {
            string line = lines[i];
            if (line.Length == 0 || line[0] == ' ' || line[0] == '\t')
            {
                return false;
            }

            int colon = line.IndexOf(':');
            if (colon <= 0)
            {
                return false;
            }

            string name = line[..colon];
            if (!IsToken(name))
            {
                return false;
            }

            string value = TrimOptionalWhitespace(line[(colon + 1)..]);
            if (!IsValidHeaderValue(value))
            {
                return false;
            }

            if (name.Equals("connection", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("proxy-connection", StringComparison.OrdinalIgnoreCase))
            {
                foreach (string token in value.Split(','))
                {
                    string trimmed = token.Trim(' ', '\t');
                    if (trimmed.Length == 0)
                    {
                        continue;
                    }

                    if (!IsToken(trimmed))
                    {
                        return false;
                    }

                    parsed.ConnectionTokens.Add(trimmed);
                    if (trimmed.Equals("close", StringComparison.OrdinalIgnoreCase))
                    {
                        parsed.ConnectionClose = true;
                    }
                    else if (trimmed.Equals("keep-alive", StringComparison.OrdinalIgnoreCase))
                    {
                        parsed.ConnectionKeepAlive = true;
                    }
                }
            }
            else if (name.Equals("content-length", StringComparison.OrdinalIgnoreCase))
            {
                if (value.Length == 0 || !TryParseContentLength(value, out long parsedLength))
                {
                    return false;
                }

                if (parsed.ContentLengthCount > 0 && parsedLength != parsed.ContentLength)
                {
                    return false;
                }

                parsed.ContentLength = parsedLength;
                parsed.ContentLengthCount++;
            }
            else if (name.Equals("transfer-encoding", StringComparison.OrdinalIgnoreCase))
            {
                parsed.HasTransferEncoding = true;
                parsed.TransferEncoding = parsed.TransferEncoding is null ? value : parsed.TransferEncoding + "," + value;
            }
            else if (name.Equals("host", StringComparison.OrdinalIgnoreCase))
            {
                parsed.HostCount++;
                parsed.HostValue ??= value;
            }
            else if (name.Equals("upgrade", StringComparison.OrdinalIgnoreCase))
            {
                if (value.Length > 0)
                {
                    parsed.HasUpgradeHeader = true;
                }
            }

            parsed.Headers.Add((name, value));
        }

        fields = parsed;
        return true;
    }

    private static bool TryAnalyzeTransferEncoding(string? value, out bool chunked)
    {
        chunked = false;
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        string[] codings = value.Split(',');
        int count = 0;
        bool sawChunked = false;
        for (int i = 0; i < codings.Length; i++)
        {
            string coding = codings[i].Trim(' ', '\t');
            if (coding.Length == 0 || !IsToken(coding))
            {
                return false;
            }

            count++;
            bool isChunked = coding.Equals("chunked", StringComparison.OrdinalIgnoreCase);
            if (isChunked)
            {
                if (sawChunked || i != codings.Length - 1)
                {
                    return false;
                }

                sawChunked = true;
            }
        }

        if (count == 0)
        {
            return false;
        }

        chunked = sawChunked;
        return true;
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

    internal static bool TryParseAuthority(string authority, bool requirePort, int defaultPort, out string host, out int port, out byte addressType)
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

    internal static bool IsToken(string value)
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
