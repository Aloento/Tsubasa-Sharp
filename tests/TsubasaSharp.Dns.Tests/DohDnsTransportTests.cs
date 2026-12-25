using System.Net;
using System.Net.Http;
using Xunit;

namespace TsubasaSharp.Dns.Tests;

public sealed class DohDnsTransportTests
{
    private static readonly Uri Endpoint = new("https://dns.example.test/dns-query");

    private static DohDnsTransportOptions Options() => new()
    {
        Endpoint = Endpoint,
        Timeout = TimeSpan.FromSeconds(1),
        MaxAttempts = 1,
    };

    [Fact]
    public async Task Doh_PostsDnsMessageAndParsesResponse()
    {
        DnsMessage query = DnsTestData.Query("doh.example.test", DnsType.A, 0x5501);
        DnsMessage expected = DnsTestData.AResponse(query, 60, "203.0.113.51");
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(() => ScriptedHttpMessageHandler.DnsResponse(expected));
        using var transport = new DohDnsTransport(Options(), handler);

        DnsMessage response = await transport.SendAsync(query);

        Assert.Equal([IPAddress.Parse("203.0.113.51")], response.GetAddresses(DnsType.A));
        CapturedHttpRequest request = Assert.Single(handler.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal(Endpoint, request.Uri);
        Assert.Equal("application/dns-message", request.ContentType);
        Assert.Contains("application/dns-message", request.Accept, StringComparison.Ordinal);
        Assert.Equal(DnsCodec.Serialize(query), request.Body);
        Assert.Equal("doh", transport.Name);
        Assert.Equal(DnsTransportTier.Proxy, transport.Tier);
        Assert.Equal(DnsTransportProtocol.DnsOverHttp, transport.Protocol);
    }

    [Fact]
    public async Task Doh_AcceptsContentTypeWithParameters()
    {
        DnsMessage query = DnsTestData.Query("charset.example.test", DnsType.A, 0x5502);
        DnsMessage expected = DnsTestData.AResponse(query, 60, "203.0.113.52");
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(() => ScriptedHttpMessageHandler.DnsResponse(expected, contentType: "Application/DNS-Message; charset=utf-8"));
        using var transport = new DohDnsTransport(Options(), handler);

        DnsMessage response = await transport.SendAsync(query);

        Assert.Equal([IPAddress.Parse("203.0.113.52")], response.GetAddresses(DnsType.A));
    }

    [Fact]
    public async Task Doh_RetriesServerErrorsAnd429ThenSucceeds()
    {
        DnsMessage query = DnsTestData.Query("retry.example.test", DnsType.A, 0x5503);
        DnsMessage expected = DnsTestData.AResponse(query, 60, "203.0.113.53");
        var handler = new ScriptedHttpMessageHandler();
        handler.EnqueueStatus(HttpStatusCode.ServiceUnavailable);
        handler.EnqueueStatus(HttpStatusCode.TooManyRequests);
        handler.Enqueue(() => ScriptedHttpMessageHandler.DnsResponse(expected));
        using var transport = new DohDnsTransport(Options() with { MaxAttempts = 3 }, handler);

        DnsMessage response = await transport.SendAsync(query);

        Assert.Equal([IPAddress.Parse("203.0.113.53")], response.GetAddresses(DnsType.A));
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task Doh_ExhaustedRetryableStatusReportsLastHttpStatus()
    {
        DnsMessage query = DnsTestData.Query("exhausted.example.test", DnsType.A, 0x5504);
        var handler = new ScriptedHttpMessageHandler();
        handler.EnqueueStatus(HttpStatusCode.ServiceUnavailable);
        handler.EnqueueStatus(HttpStatusCode.BadGateway);
        using var transport = new DohDnsTransport(Options() with { MaxAttempts = 2 }, handler);

        DnsTransportException error = await Assert.ThrowsAsync<DnsTransportException>(() => transport.SendAsync(query).AsTask());

        Assert.Equal(DnsTransportError.HttpStatus, error.Error);
        Assert.Equal(502, error.HttpStatusCode!.Value);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task Doh_NotFoundIsNotRetried()
    {
        DnsMessage query = DnsTestData.Query("notfound.example.test", DnsType.A, 0x5505);
        var handler = new ScriptedHttpMessageHandler();
        handler.EnqueueStatus(HttpStatusCode.NotFound);
        using var transport = new DohDnsTransport(Options() with { MaxAttempts = 3 }, handler);

        DnsTransportException error = await Assert.ThrowsAsync<DnsTransportException>(() => transport.SendAsync(query).AsTask());

        Assert.Equal(DnsTransportError.HttpStatus, error.Error);
        Assert.Equal(404, error.HttpStatusCode!.Value);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Doh_RetryableStatusFollowedByProtocolErrorStopsRetrying()
    {
        DnsMessage query = DnsTestData.Query("stop.example.test", DnsType.A, 0x5506);
        DnsMessage expected = DnsTestData.AResponse(query, 60, "203.0.113.54");
        var handler = new ScriptedHttpMessageHandler();
        handler.EnqueueStatus(HttpStatusCode.ServiceUnavailable);
        handler.Enqueue(() => ScriptedHttpMessageHandler.DnsResponse(expected, contentType: "text/plain"));
        using var transport = new DohDnsTransport(Options() with { MaxAttempts = 3 }, handler);

        DnsTransportException error = await Assert.ThrowsAsync<DnsTransportException>(() => transport.SendAsync(query).AsTask());

        Assert.Equal(DnsTransportError.Protocol, error.Error);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task Doh_WrongContentTypeIsProtocolErrorWithoutRetry()
    {
        DnsMessage query = DnsTestData.Query("content-type.example.test", DnsType.A, 0x5507);
        var handler = new ScriptedHttpMessageHandler();
        handler.EnqueueStatus(HttpStatusCode.OK, "not dns", "text/plain");
        using var transport = new DohDnsTransport(Options() with { MaxAttempts = 3 }, handler);

        DnsTransportException error = await Assert.ThrowsAsync<DnsTransportException>(() => transport.SendAsync(query).AsTask());

        Assert.Equal(DnsTransportError.Protocol, error.Error);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Doh_MissingContentTypeIsProtocolError()
    {
        DnsMessage query = DnsTestData.Query("no-content-type.example.test", DnsType.A, 0x5508);
        DnsMessage expected = DnsTestData.AResponse(query, 60, "203.0.113.55");
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(DnsCodec.Serialize(expected)),
        });
        using var transport = new DohDnsTransport(Options(), handler);

        DnsTransportException error = await Assert.ThrowsAsync<DnsTransportException>(() => transport.SendAsync(query).AsTask());

        Assert.Equal(DnsTransportError.Protocol, error.Error);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Doh_MalformedAndEmptyBodiesAreProtocolErrors()
    {
        foreach (byte[] body in new byte[][] { [0x01, 0x02, 0x03, 0x04], [] })
        {
            DnsMessage query = DnsTestData.Query("body.example.test", DnsType.A, 0x5509);
            var handler = new ScriptedHttpMessageHandler();
            handler.Enqueue(() => ScriptedHttpMessageHandler.RawResponse(body));
            using var transport = new DohDnsTransport(Options() with { MaxAttempts = 3 }, handler);

            DnsTransportException error = await Assert.ThrowsAsync<DnsTransportException>(() => transport.SendAsync(query).AsTask());

            Assert.Equal(DnsTransportError.Protocol, error.Error);
            Assert.Single(handler.Requests);
        }
    }

    [Fact]
    public async Task Doh_OversizedBodyIsProtocolErrorWithoutRetry()
    {
        DnsMessage query = DnsTestData.Query("oversized.example.test", DnsType.A, 0x5510);
        DnsMessage expected = DnsTestData.AResponse(query, 60, "203.0.113.56");
        byte[] body = DnsCodec.Serialize(expected);
        Assert.True(body.Length > 32);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(() => ScriptedHttpMessageHandler.RawResponse(body));
        using var transport = new DohDnsTransport(Options() with { MaxAttempts = 3, MaxResponseBytes = 32 }, handler);

        DnsTransportException error = await Assert.ThrowsAsync<DnsTransportException>(() => transport.SendAsync(query).AsTask());

        Assert.Equal(DnsTransportError.Protocol, error.Error);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Doh_MismatchedIdIsProtocolErrorWithoutRetry()
    {
        DnsMessage query = DnsTestData.Query("mismatch.example.test", DnsType.A, 0x5511);
        DnsMessage other = DnsTestData.AResponse(DnsTestData.Query("mismatch.example.test", DnsType.A, 0x5512), 60, "203.0.113.57");
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(() => ScriptedHttpMessageHandler.DnsResponse(other));
        using var transport = new DohDnsTransport(Options() with { MaxAttempts = 3 }, handler);

        DnsTransportException error = await Assert.ThrowsAsync<DnsTransportException>(() => transport.SendAsync(query).AsTask());

        Assert.Equal(DnsTransportError.Protocol, error.Error);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Doh_HttpRequestExceptionIsRetriedThenSucceeds()
    {
        DnsMessage query = DnsTestData.Query("connection.example.test", DnsType.A, 0x5513);
        DnsMessage expected = DnsTestData.AResponse(query, 60, "203.0.113.58");
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(() => throw new HttpRequestException("connection reset"));
        handler.Enqueue(() => ScriptedHttpMessageHandler.DnsResponse(expected));
        using var transport = new DohDnsTransport(Options() with { MaxAttempts = 2 }, handler);

        DnsMessage response = await transport.SendAsync(query);

        Assert.Equal([IPAddress.Parse("203.0.113.58")], response.GetAddresses(DnsType.A));
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task Doh_ExhaustedHttpRequestExceptionsReportConnectionFailed()
    {
        DnsMessage query = DnsTestData.Query("down.example.test", DnsType.A, 0x5514);
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(() => throw new HttpRequestException("connection reset"));
        handler.Enqueue(() => throw new HttpRequestException("connection refused"));
        using var transport = new DohDnsTransport(Options() with { MaxAttempts = 2 }, handler);

        DnsTransportException error = await Assert.ThrowsAsync<DnsTransportException>(() => transport.SendAsync(query).AsTask());

        Assert.Equal(DnsTransportError.ConnectionFailed, error.Error);
        Assert.Equal(2, handler.Requests.Count);
        Assert.IsType<HttpRequestException>(error.InnerException);
    }

    [Fact]
    public async Task Doh_TimeoutIsRetriedBoundedThenReported()
    {
        DnsMessage query = DnsTestData.Query("timeout.example.test", DnsType.A, 0x5515);
        var handler = new ScriptedHttpMessageHandler();
        for (int i = 0; i < 2; i++)
        {
            handler.Enqueue(async (_, cancellationToken) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK);
            });
        }
        using var transport = new DohDnsTransport(Options() with { Timeout = TimeSpan.FromMilliseconds(20), MaxAttempts = 2 }, handler);

        DnsTransportException error = await Assert.ThrowsAsync<DnsTransportException>(() => transport.SendAsync(query).AsTask());

        Assert.Equal(DnsTransportError.Timeout, error.Error);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task Doh_CallerCancellationPropagates()
    {
        DnsMessage query = DnsTestData.Query("cancel.example.test", DnsType.A, 0x5516);
        DnsMessage expected = DnsTestData.AResponse(query, 60, "203.0.113.59");
        var handler = new ScriptedHttpMessageHandler();
        handler.Enqueue(() => ScriptedHttpMessageHandler.DnsResponse(expected));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        using var transport = new DohDnsTransport(Options() with { MaxAttempts = 3 }, handler);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transport.SendAsync(query, cts.Token).AsTask());
    }

    [Fact]
    public void Doh_OptionsAreValidatedAndDefaultsDocumented()
    {
        var defaults = new DohDnsTransportOptions { Endpoint = Endpoint };
        Assert.Equal(TimeSpan.FromSeconds(5), defaults.Timeout);
        Assert.Equal(2, defaults.MaxAttempts);
        Assert.Equal(65535, defaults.MaxResponseBytes);
        Assert.Equal(DnsTransportTier.Proxy, defaults.Tier);
        Assert.Equal("doh", defaults.Name);
        Assert.Null(defaults.PinnedAddress);
        using var transport = new DohDnsTransport(defaults);
        Assert.Equal("doh", transport.Name);
        Assert.Equal(DnsTransportTier.Proxy, transport.Tier);
        Assert.Equal(DnsTransportProtocol.DnsOverHttp, transport.Protocol);
        using var direct = new DohDnsTransport(defaults with { Tier = DnsTransportTier.Direct, Name = "doh-direct", MaxResponseBytes = 12 });
        Assert.Equal(DnsTransportTier.Direct, direct.Tier);
        Assert.Equal("doh-direct", direct.Name);
        using var pinned = new DohDnsTransport(defaults with { PinnedAddress = IPAddress.Parse("127.0.0.1") });
        Assert.Equal("doh", pinned.Name);

        Assert.Throws<ArgumentNullException>(() => new DohDnsTransport(null!));
        Assert.Throws<ArgumentNullException>(() => new DohDnsTransport(defaults with { Endpoint = null! }));
        Assert.Throws<ArgumentException>(() => new DohDnsTransport(defaults with { Endpoint = new Uri("http://dns.example.test/dns-query") }));
        Assert.Throws<ArgumentException>(() => new DohDnsTransport(defaults with { Endpoint = new Uri("/dns-query", UriKind.Relative) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DohDnsTransport(defaults with { Timeout = TimeSpan.Zero }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DohDnsTransport(defaults with { MaxAttempts = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DohDnsTransport(defaults with { MaxAttempts = 17 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DohDnsTransport(defaults with { MaxResponseBytes = 11 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DohDnsTransport(defaults with { MaxResponseBytes = 65536 }));
        Assert.Throws<ArgumentException>(() => new DohDnsTransport(defaults with { Name = " " }));
        Assert.Throws<ArgumentException>(() => new DohDnsTransport(defaults with { Name = null! }));
    }
}
