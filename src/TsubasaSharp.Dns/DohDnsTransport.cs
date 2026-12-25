using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;

namespace TsubasaSharp.Dns;

public sealed record DohDnsTransportOptions
{
    /// <summary>HTTPS URL of the DoH endpoint (RFC 8484 POST target). The scheme must be https.</summary>
    public required Uri Endpoint { get; init; }
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(5);
    public int MaxAttempts { get; init; } = 2;
    public int MaxResponseBytes { get; init; } = 65535;
    public DnsTransportTier Tier { get; init; } = DnsTransportTier.Proxy;
    public string Name { get; init; } = "doh";

    /// <summary>
    /// Optional address pin for the endpoint host. Only honoured by the built-in SocketsHttpHandler
    /// (its ConnectCallback dials this IP while TLS SNI/certificate validation still uses the URL
    /// host). An injected handler/transport owns connection setup entirely. No bootstrap resolver is
    /// built in: without a pin the OS resolver is used for the DoH host.
    /// </summary>
    public IPAddress? PinnedAddress { get; init; }
}

/// <summary>
/// DNS-over-HTTPS client (RFC 8484): HTTP POST, Content-Type/Accept application/dns-message, a
/// 2xx response must be 200 with Content-Type application/dns-message. Built on an injectable
/// HttpMessageHandler so status/header/body handling is unit-testable offline. Each attempt is
/// bounded by Timeout via a linked cancellation token; attempts are bounded by MaxAttempts. Only
/// timeouts, connection errors, IO errors, HTTP 429 and 5xx responses are retried; HTTP 4xx/3xx,
/// wrong content type, oversized bodies and malformed responses fail fast. Redirects are not
/// followed. The response body is read with a hard MaxResponseBytes bound.
/// </summary>
public sealed class DohDnsTransport : IDnsTransport, IDisposable
{
    private readonly DohDnsTransportOptions _options;
    private readonly HttpClient _httpClient;

    public DohDnsTransport(DohDnsTransportOptions options, HttpMessageHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Endpoint);
        DnsTransportValidator.ValidateCommonOptions(options.Timeout, options.MaxAttempts, nameof(options));
        if (!options.Endpoint.IsAbsoluteUri || !string.Equals(options.Endpoint.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrEmpty(options.Endpoint.Host))
            throw new ArgumentException("The DoH endpoint must be an absolute https URL.", nameof(options));
        if (options.MaxResponseBytes is < 12 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxResponseBytes must be between 12 and 65535.");
        if (string.IsNullOrWhiteSpace(options.Name))
            throw new ArgumentException("Transport Name is required.", nameof(options));
        _options = options;
        bool ownsHandler = handler is null;
        HttpMessageHandler effectiveHandler = handler ?? CreateDefaultHandler(options);
        _httpClient = new HttpClient(effectiveHandler, disposeHandler: ownsHandler)
        {
            Timeout = System.Threading.Timeout.InfiniteTimeSpan,
        };
    }

    public string Name => _options.Name;
    public DnsTransportTier Tier => _options.Tier;
    public DnsTransportProtocol Protocol => DnsTransportProtocol.DnsOverHttp;

    public async ValueTask<DnsMessage> SendAsync(DnsMessage query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        byte[] payload = DnsCodec.Serialize(query);
        DnsTransportException? last = null;

        for (int attempt = 0; attempt < _options.MaxAttempts; attempt++)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(_options.Timeout);
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, _options.Endpoint)
                {
                    Content = new ByteArrayContent(payload),
                };
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/dns-message");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/dns-message"));
                using HttpResponseMessage response = await _httpClient
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                    .ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.OK)
                {
                    int status = (int)response.StatusCode;
                    var failure = new DnsTransportException(DnsTransportError.HttpStatus, "DoH server returned HTTP " + status + ".", status);
                    if (IsRetryableStatus(status))
                    {
                        last = failure;
                        continue;
                    }
                    throw failure;
                }
                MediaTypeHeaderValue? contentType = response.Content.Headers.ContentType;
                if (contentType is null || !string.Equals(contentType.MediaType, "application/dns-message", StringComparison.OrdinalIgnoreCase))
                    throw new DnsTransportException(DnsTransportError.Protocol, "DoH response Content-Type is not application/dns-message.");
                byte[] responsePayload = await ReadBoundedAsync(response.Content, _options.MaxResponseBytes, timeoutCts.Token).ConfigureAwait(false);
                return DnsTransportValidator.ParseResponse(responsePayload, query);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                last = new DnsTransportException(DnsTransportError.Timeout, "The DoH query timed out.");
            }
            catch (HttpRequestException ex)
            {
                last = new DnsTransportException(DnsTransportError.ConnectionFailed, "DoH HTTP connection failed: " + ex.HttpRequestError + ".", innerException: ex);
            }
            catch (IOException ex)
            {
                last = new DnsTransportException(DnsTransportError.Io, "DoH response I/O failure.", innerException: ex);
            }
            catch (DnsTransportException ex) when (ex.Error is DnsTransportError.Timeout or DnsTransportError.ConnectionFailed or DnsTransportError.Io
                || (ex.Error == DnsTransportError.HttpStatus && ex.HttpStatusCode is int code && IsRetryableStatus(code)))
            {
                last = ex;
            }
        }

        throw last ?? new DnsTransportException(DnsTransportError.Timeout, "The DoH query timed out.");
    }

    private static bool IsRetryableStatus(int status) => status == 429 || status is >= 500 and <= 599;

    private static async ValueTask<byte[]> ReadBoundedAsync(HttpContent content, int maxBytes, CancellationToken cancellationToken)
    {
        using Stream stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var collected = new MemoryStream();
        byte[] buffer = new byte[8192];
        while (true)
        {
            int read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
                break;
            if (collected.Length + read > maxBytes)
                throw new DnsTransportException(DnsTransportError.Protocol, "DoH response body exceeds the configured size limit.");
            collected.Write(buffer, 0, read);
        }
        if (collected.Length == 0)
            throw new DnsTransportException(DnsTransportError.Protocol, "DoH response body is empty.");
        return collected.ToArray();
    }

    private static HttpMessageHandler CreateDefaultHandler(DohDnsTransportOptions options)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = options.Timeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        };
        if (options.PinnedAddress is IPAddress pinned)
        {
            handler.ConnectCallback = async (context, cancellationToken) =>
            {
                var socket = new Socket(pinned.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(pinned, context.DnsEndPoint.Port), cancellationToken).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };
        }
        return handler;
    }

    public void Dispose() => _httpClient.Dispose();
}
