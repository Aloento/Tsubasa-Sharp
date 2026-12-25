using System.Net;

namespace TsubasaSharp.Update;

internal enum UpdateFetchError
{
    InsecureUri,
    RedirectRejected,
    HttpError,
    NetworkError,
    TooLarge,
    IoError,
}

internal sealed class UpdateFetchException : Exception
{
    public UpdateFetchException(UpdateFetchError error, string message, int? statusCode = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Error = error;
        StatusCode = statusCode;
    }

    public UpdateFetchError Error { get; }
    public int? StatusCode { get; }
}

/// <summary>Bounded HTTP(S) transfer helpers with manual redirect validation. No cookies or decompression are used.</summary>
internal static class UpdateHttpFetcher
{
    public const string FeedAccept = "application/json";
    private const int ChunkSize = 81920;

    /// <summary>Creates the owned client used when the caller does not supply one. Timeout is controlled by callers.</summary>
    public static HttpClient CreateOwnedClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        return new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>
    /// Sends a GET and follows only manual, policy-checked redirects (301/302/303/307/308). A caller-supplied client
    /// that automatically follows redirects is detected and rejected. The returned response is owned by the caller.
    /// </summary>
    public static async Task<(HttpResponseMessage Response, Uri FinalUri)> SendAsync(
        HttpClient client,
        Uri initialUri,
        bool allowInsecureLoopbackForTests,
        int maxRedirects,
        string? accept,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(initialUri);
        if (!UpdateUriPolicy.IsAllowedFetchUri(initialUri, allowInsecureLoopbackForTests, previousUri: null))
            throw new UpdateFetchException(UpdateFetchError.InsecureUri, "The update URL must use HTTPS. Plain HTTP is allowed only for loopback tests when explicitly enabled.");

        Uri current = initialUri;
        for (int redirects = 0; ; )
        {
            HttpResponseMessage? response = null;
            bool returnResponse = false;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, current);
                if (accept is not null) request.Headers.Accept.ParseAdd(accept);
                try
                {
                    response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                }
                catch (HttpRequestException ex)
                {
                    throw new UpdateFetchException(UpdateFetchError.NetworkError, "The update server could not be reached.", null, ex);
                }
                catch (IOException ex)
                {
                    throw new UpdateFetchException(UpdateFetchError.NetworkError, "The update server could not be reached.", null, ex);
                }

                Uri? requestedUri = response.RequestMessage?.RequestUri;
                if (requestedUri is not null && !string.Equals(requestedUri.AbsoluteUri, current.AbsoluteUri, StringComparison.Ordinal))
                {
                    throw new UpdateFetchException(UpdateFetchError.RedirectRejected,
                        "The HTTP client followed a redirect automatically; automatic redirects must be disabled.");
                }

                int statusCode = (int)response.StatusCode;
                if (statusCode is 301 or 302 or 303 or 307 or 308)
                {
                    Uri? location = response.Headers.Location;
                    if (location is null)
                        throw new UpdateFetchException(UpdateFetchError.RedirectRejected, "The update server returned a redirect without a Location header.", statusCode);
                    if (redirects >= maxRedirects)
                        throw new UpdateFetchException(UpdateFetchError.RedirectRejected, "The update request exceeded the maximum number of redirects.", statusCode);
                    Uri next;
                    try
                    {
                        next = location.IsAbsoluteUri ? location : new Uri(current, location);
                    }
                    catch (UriFormatException)
                    {
                        throw new UpdateFetchException(UpdateFetchError.RedirectRejected, "The update server returned an invalid redirect location.", statusCode);
                    }
                    if (!UpdateUriPolicy.IsAllowedFetchUri(next, allowInsecureLoopbackForTests, previousUri: current))
                        throw new UpdateFetchException(UpdateFetchError.RedirectRejected, "The update redirect was rejected because it is not an allowed HTTPS location.", statusCode);
                    current = next;
                    redirects++;
                    continue;
                }

                if (response.StatusCode == HttpStatusCode.OK)
                {
                    returnResponse = true;
                    return (response, current);
                }
                throw new UpdateFetchException(UpdateFetchError.HttpError, $"The update server returned HTTP status {statusCode}.", statusCode);
            }
            finally
            {
                if (response is not null && !returnResponse) response.Dispose();
            }
        }
    }

    /// <summary>Reads a feed response with a hard byte cap. The cap is enforced both on Content-Length and while reading.</summary>
    public static async Task<byte[]> ReadBoundedBytesAsync(HttpResponseMessage response, long maxBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (maxBytes < 0 || maxBytes > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        long? declaredLength = response.Content.Headers.ContentLength;
        if (declaredLength.HasValue && declaredLength.Value > maxBytes)
            throw new UpdateFetchException(UpdateFetchError.TooLarge, "The update feed exceeds the allowed size limit.");

        var buffer = new MemoryStream((int)Math.Min(maxBytes, 64 * 1024));
        byte[] chunk = new byte[ChunkSize];
        try
        {
            await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            while (true)
            {
                int read = await stream.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                if (buffer.Length + read > maxBytes)
                    throw new UpdateFetchException(UpdateFetchError.TooLarge, "The update feed exceeds the allowed size limit.");
                buffer.Write(chunk, 0, read);
            }
        }
        catch (IOException ex)
        {
            throw new UpdateFetchException(UpdateFetchError.NetworkError, "The update feed could not be downloaded.", null, ex);
        }
        return buffer.ToArray();
    }
}
