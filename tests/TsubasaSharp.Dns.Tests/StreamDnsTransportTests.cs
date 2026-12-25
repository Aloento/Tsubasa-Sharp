using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using Xunit;

namespace TsubasaSharp.Dns.Tests;

public sealed class TcpDnsTransportTests
{
    private static readonly IPEndPoint Server = new(IPAddress.Parse("127.0.0.1"), 53);

    private static TcpDnsTransportOptions Options() => new()
    {
        Server = Server,
        Timeout = TimeSpan.FromSeconds(1),
        MaxAttempts = 1,
    };

    [Fact]
    public async Task Tcp_SendsFramedQueryAndReadsFragmentedFramedResponse()
    {
        DnsMessage query = DnsTestData.Query("tcp.example.test", DnsType.A, 0x3301);
        DnsMessage expected = DnsTestData.AResponse(query, 45, "203.0.113.31");
        byte[] framed = Framing.Frame(expected);
        var streams = new List<ScriptedDuplexStream>();
        IPEndPoint? endpointSeen = null;
        TcpDnsTransportOptions options = Options();
        var transport = new TcpDnsTransport(options, (endpoint, _) =>
        {
            endpointSeen = endpoint;
            var stream = new ScriptedDuplexStream(framed, maxReadChunk: 1);
            streams.Add(stream);
            return ValueTask.FromResult<Stream>(stream);
        });

        DnsMessage response = await transport.SendAsync(query);

        Assert.Equal([IPAddress.Parse("203.0.113.31")], response.GetAddresses(DnsType.A));
        Assert.Equal(Server, endpointSeen);
        ScriptedDuplexStream stream = Assert.Single(streams);
        Assert.True(stream.Disposed);
        Assert.Equal(DnsCodec.Serialize(query), Framing.Unframe(stream.Written));
        Assert.Equal("tcp", transport.Name);
        Assert.Equal(DnsTransportTier.Direct, transport.Tier);
        Assert.Equal(DnsTransportProtocol.Tcp, transport.Protocol);
    }

    [Fact]
    public async Task Tcp_ZeroLengthFrameIsProtocolErrorWithoutRetry()
    {
        DnsMessage query = DnsTestData.Query("zero.example.test", DnsType.A, 0x3302);
        var streams = new List<ScriptedDuplexStream>();
        var transport = new TcpDnsTransport(Options() with { MaxAttempts = 3 }, (_, _) =>
        {
            var stream = new ScriptedDuplexStream([0x00, 0x00]);
            streams.Add(stream);
            return ValueTask.FromResult<Stream>(stream);
        });

        DnsTransportException error = await Assert.ThrowsAsync<DnsTransportException>(() => transport.SendAsync(query).AsTask());

        Assert.Equal(DnsTransportError.Protocol, error.Error);
        Assert.True(Assert.Single(streams).Disposed);
    }

    [Fact]
    public async Task Tcp_MalformedDnsPayloadIsProtocolErrorWithoutRetry()
    {
        DnsMessage query = DnsTestData.Query("bad.example.test", DnsType.A, 0x3303);
        var streams = new List<ScriptedDuplexStream>();
        var transport = new TcpDnsTransport(Options() with { MaxAttempts = 3 }, (_, _) =>
        {
            var stream = new ScriptedDuplexStream(Framing.Frame([0x01, 0x02, 0x03, 0x04]));
            streams.Add(stream);
            return ValueTask.FromResult<Stream>(stream);
        });

        DnsTransportException error = await Assert.ThrowsAsync<DnsTransportException>(() => transport.SendAsync(query).AsTask());

        Assert.Equal(DnsTransportError.Protocol, error.Error);
        Assert.True(Assert.Single(streams).Disposed);
    }

    [Fact]
    public async Task Tcp_MismatchedIdIsProtocolErrorWithoutRetry()
    {
        DnsMessage query = DnsTestData.Query("mismatch.example.test", DnsType.A, 0x3304);
        DnsMessage expected = DnsTestData.AResponse(DnsTestData.Query("mismatch.example.test", DnsType.A, 0x3305), 60, "203.0.113.32");
        int calls = 0;
        var transport = new TcpDnsTransport(Options() with { MaxAttempts = 3 }, (_, _) =>
        {
            calls++;
            return ValueTask.FromResult<Stream>(new ScriptedDuplexStream(Framing.Frame(expected)));
        });

        DnsTransportException error = await Assert.ThrowsAsync<DnsTransportException>(() => transport.SendAsync(query).AsTask());

        Assert.Equal(DnsTransportError.Protocol, error.Error);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Tcp_TruncatedFrameBodyIsIoErrorRetriedThenSucceeds()
    {
        DnsMessage query = DnsTestData.Query("retry-tcp.example.test", DnsType.A, 0x3306);
        DnsMessage expected = DnsTestData.AResponse(query, 45, "203.0.113.33");
        var streams = new List<ScriptedDuplexStream>();
        var transport = new TcpDnsTransport(Options() with { MaxAttempts = 2 }, (_, _) =>
        {
            var stream = streams.Count == 0
                ? new ScriptedDuplexStream([0x00, 0x14, 0x01, 0x02, 0x03])
                : new ScriptedDuplexStream(Framing.Frame(expected));
            streams.Add(stream);
            return ValueTask.FromResult<Stream>(stream);
        });

        DnsMessage response = await transport.SendAsync(query);

        Assert.Equal([IPAddress.Parse("203.0.113.33")], response.GetAddresses(DnsType.A));
        Assert.Equal(2, streams.Count);
        Assert.All(streams, stream => Assert.True(stream.Disposed));
    }

    [Fact]
    public async Task Tcp_ConnectionClosedBeforeLengthPrefixIsIoErrorRetriedThenSucceeds()
    {
        DnsMessage query = DnsTestData.Query("close-tcp.example.test", DnsType.A, 0x3307);
        DnsMessage expected = DnsTestData.AResponse(query, 45, "203.0.113.34");
        var streams = new List<ScriptedDuplexStream>();
        var transport = new TcpDnsTransport(Options() with { MaxAttempts = 2 }, (_, _) =>
        {
            var stream = streams.Count == 0
                ? new ScriptedDuplexStream([])
                : new ScriptedDuplexStream(Framing.Frame(expected));
            streams.Add(stream);
            return ValueTask.FromResult<Stream>(stream);
        });

        DnsMessage response = await transport.SendAsync(query);

        Assert.Equal([IPAddress.Parse("203.0.113.34")], response.GetAddresses(DnsType.A));
        Assert.Equal(2, streams.Count);
    }

    [Fact]
    public async Task Tcp_WriteFailureIsRetriedThenSucceeds()
    {
        DnsMessage query = DnsTestData.Query("write-tcp.example.test", DnsType.A, 0x3308);
        DnsMessage expected = DnsTestData.AResponse(query, 45, "203.0.113.35");
        var streams = new List<ScriptedDuplexStream>();
        var transport = new TcpDnsTransport(Options() with { MaxAttempts = 2 }, (_, _) =>
        {
            var stream = streams.Count == 0
                ? new ScriptedDuplexStream(Framing.Frame(expected)) { WriteFailure = new IOException("write failed") }
                : new ScriptedDuplexStream(Framing.Frame(expected));
            streams.Add(stream);
            return ValueTask.FromResult<Stream>(stream);
        });

        DnsMessage response = await transport.SendAsync(query);

        Assert.Equal([IPAddress.Parse("203.0.113.35")], response.GetAddresses(DnsType.A));
        Assert.Equal(2, streams.Count);
        Assert.All(streams, stream => Assert.True(stream.Disposed));
    }

    [Fact]
    public async Task Tcp_TimeoutIsRetriedThenReportedAsTimeout()
    {
        DnsMessage query = DnsTestData.Query("timeout-tcp.example.test", DnsType.A, 0x3309);
        var streams = new List<ScriptedDuplexStream>();
        var transport = new TcpDnsTransport(Options() with { Timeout = TimeSpan.FromMilliseconds(20), MaxAttempts = 2 }, (_, _) =>
        {
            var stream = new ScriptedDuplexStream([]) { BlockReads = true };
            streams.Add(stream);
            return ValueTask.FromResult<Stream>(stream);
        });

        DnsTransportException error = await Assert.ThrowsAsync<DnsTransportException>(() => transport.SendAsync(query).AsTask());

        Assert.Equal(DnsTransportError.Timeout, error.Error);
        Assert.Equal(2, streams.Count);
        Assert.All(streams, stream => Assert.True(stream.Disposed));
    }

    [Fact]
    public async Task Tcp_SocketExceptionFromFactoryIsRetriedThenConnectionFailed()
    {
        DnsMessage query = DnsTestData.Query("refused-tcp.example.test", DnsType.A, 0x3310);
        int calls = 0;
        var transport = new TcpDnsTransport(Options() with { MaxAttempts = 2 }, (_, _) =>
        {
            calls++;
            return ValueTask.FromException<Stream>(new SocketException((int)SocketError.ConnectionRefused));
        });

        DnsTransportException error = await Assert.ThrowsAsync<DnsTransportException>(() => transport.SendAsync(query).AsTask());

        Assert.Equal(DnsTransportError.ConnectionFailed, error.Error);
        Assert.Equal(2, calls);
        Assert.IsType<SocketException>(error.InnerException);
    }

    [Fact]
    public async Task Tcp_CallerCancellationPropagates()
    {
        DnsMessage query = DnsTestData.Query("cancel-tcp.example.test", DnsType.A, 0x3311);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var transport = new TcpDnsTransport(Options() with { Timeout = TimeSpan.FromSeconds(10), MaxAttempts = 3 }, (_, _) =>
            ValueTask.FromResult<Stream>(new ScriptedDuplexStream([]) { BlockReads = true }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transport.SendAsync(query, cts.Token).AsTask());
    }

    [Fact]
    public void Tcp_OptionsAreValidatedAndDefaultsDocumented()
    {
        var defaults = new TcpDnsTransportOptions { Server = Server };
        Assert.Equal(TimeSpan.FromSeconds(5), defaults.Timeout);
        Assert.Equal(2, defaults.MaxAttempts);
        Assert.Equal(DnsTransportTier.Direct, defaults.Tier);
        Assert.Equal("tcp", defaults.Name);
        Assert.Equal(DnsTransportProtocol.Tcp, new TcpDnsTransport(defaults).Protocol);
        var custom = new TcpDnsTransport(defaults with { Tier = DnsTransportTier.Proxy, Name = "tcp-proxy" });
        Assert.Equal(DnsTransportTier.Proxy, custom.Tier);
        Assert.Equal("tcp-proxy", custom.Name);

        Assert.Throws<ArgumentNullException>(() => new TcpDnsTransport(null!));
        Assert.Throws<ArgumentNullException>(() => new TcpDnsTransport(defaults with { Server = null! }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TcpDnsTransport(defaults with { Timeout = TimeSpan.Zero }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TcpDnsTransport(defaults with { MaxAttempts = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TcpDnsTransport(defaults with { MaxAttempts = 17 }));
        Assert.Throws<ArgumentException>(() => new TcpDnsTransport(defaults with { Name = " " }));
        Assert.Throws<ArgumentException>(() => new TcpDnsTransport(defaults with { Name = null! }));
    }
}

public sealed class DotDnsTransportTests
{
    private static DotDnsTransportOptions Options() => new()
    {
        Host = "dns.example.test",
        Port = 853,
        ServerName = "dns.example.test",
        PinnedAddress = IPAddress.Parse("127.0.0.1"),
        Timeout = TimeSpan.FromSeconds(1),
        MaxAttempts = 1,
    };

    [Fact]
    public async Task Dot_SendsFramedQueryOverFactoryStreamAndReadsFragmentedResponse()
    {
        DnsMessage query = DnsTestData.Query("dot.example.test", DnsType.A, 0x4401);
        DnsMessage expected = DnsTestData.AResponse(query, 60, "203.0.113.41");
        DotDnsTransportOptions options = Options();
        DotDnsTransportOptions? seenOptions = null;
        var streams = new List<ScriptedDuplexStream>();
        var transport = new DotDnsTransport(options, (receivedOptions, _) =>
        {
            seenOptions = receivedOptions;
            var stream = new ScriptedDuplexStream(Framing.Frame(expected), maxReadChunk: 1);
            streams.Add(stream);
            return ValueTask.FromResult<Stream>(stream);
        });

        DnsMessage response = await transport.SendAsync(query);

        Assert.Equal([IPAddress.Parse("203.0.113.41")], response.GetAddresses(DnsType.A));
        Assert.Same(options, seenOptions);
        Assert.Equal(853, seenOptions!.Port);
        Assert.Equal(IPAddress.Parse("127.0.0.1"), seenOptions.PinnedAddress);
        Assert.Equal("dns.example.test", seenOptions.ServerName);
        ScriptedDuplexStream stream = Assert.Single(streams);
        Assert.True(stream.Disposed);
        Assert.Equal(DnsCodec.Serialize(query), Framing.Unframe(stream.Written));
        Assert.Equal("dot", transport.Name);
        Assert.Equal(DnsTransportTier.Proxy, transport.Tier);
        Assert.Equal(DnsTransportProtocol.DnsOverTls, transport.Protocol);
    }

    [Fact]
    public async Task Dot_TlsAuthenticationFailureIsNotRetried()
    {
        DnsMessage query = DnsTestData.Query("tls.example.test", DnsType.A, 0x4402);
        int calls = 0;
        var transport = new DotDnsTransport(Options() with { MaxAttempts = 3 }, (_, _) =>
        {
            calls++;
            return ValueTask.FromException<Stream>(new AuthenticationException("The remote certificate is invalid."));
        });

        DnsTransportException error = await Assert.ThrowsAsync<DnsTransportException>(() => transport.SendAsync(query).AsTask());

        Assert.Equal(DnsTransportError.TlsAuthentication, error.Error);
        Assert.Equal(1, calls);
        Assert.IsType<AuthenticationException>(error.InnerException);
        Assert.DoesNotContain("remote certificate", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Dot_MalformedFrameIsProtocolErrorWithoutRetry()
    {
        DnsMessage query = DnsTestData.Query("bad-dot.example.test", DnsType.A, 0x4403);
        var streams = new List<ScriptedDuplexStream>();
        var transport = new DotDnsTransport(Options() with { MaxAttempts = 3 }, (_, _) =>
        {
            var stream = new ScriptedDuplexStream([0x00, 0x04, 0x01, 0x02, 0x03, 0x04]);
            streams.Add(stream);
            return ValueTask.FromResult<Stream>(stream);
        });

        DnsTransportException error = await Assert.ThrowsAsync<DnsTransportException>(() => transport.SendAsync(query).AsTask());

        Assert.Equal(DnsTransportError.Protocol, error.Error);
        Assert.True(Assert.Single(streams).Disposed);
    }

    [Fact]
    public async Task Dot_ZeroLengthFrameIsProtocolErrorWithoutRetry()
    {
        DnsMessage query = DnsTestData.Query("zero-dot.example.test", DnsType.A, 0x4404);
        int calls = 0;
        var transport = new DotDnsTransport(Options() with { MaxAttempts = 3 }, (_, _) =>
        {
            calls++;
            return ValueTask.FromResult<Stream>(new ScriptedDuplexStream([0x00, 0x00]));
        });

        DnsTransportException error = await Assert.ThrowsAsync<DnsTransportException>(() => transport.SendAsync(query).AsTask());

        Assert.Equal(DnsTransportError.Protocol, error.Error);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Dot_TruncatedFrameBodyIsIoErrorRetriedThenSucceeds()
    {
        DnsMessage query = DnsTestData.Query("retry-dot.example.test", DnsType.A, 0x4405);
        DnsMessage expected = DnsTestData.AResponse(query, 60, "203.0.113.42");
        var streams = new List<ScriptedDuplexStream>();
        var transport = new DotDnsTransport(Options() with { MaxAttempts = 2 }, (_, _) =>
        {
            var stream = streams.Count == 0
                ? new ScriptedDuplexStream([0x00, 0x14, 0x01, 0x02, 0x03])
                : new ScriptedDuplexStream(Framing.Frame(expected));
            streams.Add(stream);
            return ValueTask.FromResult<Stream>(stream);
        });

        DnsMessage response = await transport.SendAsync(query);

        Assert.Equal([IPAddress.Parse("203.0.113.42")], response.GetAddresses(DnsType.A));
        Assert.Equal(2, streams.Count);
        Assert.All(streams, stream => Assert.True(stream.Disposed));
    }

    [Fact]
    public async Task Dot_IoFailureFromFactoryIsRetriedThenSucceeds()
    {
        DnsMessage query = DnsTestData.Query("io-dot.example.test", DnsType.A, 0x4406);
        DnsMessage expected = DnsTestData.AResponse(query, 60, "203.0.113.43");
        int calls = 0;
        var transport = new DotDnsTransport(Options() with { MaxAttempts = 2 }, (_, _) =>
        {
            calls++;
            return calls == 1
                ? ValueTask.FromException<Stream>(new IOException("connection reset"))
                : ValueTask.FromResult<Stream>(new ScriptedDuplexStream(Framing.Frame(expected)));
        });

        DnsMessage response = await transport.SendAsync(query);

        Assert.Equal([IPAddress.Parse("203.0.113.43")], response.GetAddresses(DnsType.A));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Dot_SocketExceptionFromFactoryIsRetriedThenConnectionFailed()
    {
        DnsMessage query = DnsTestData.Query("socket-dot.example.test", DnsType.A, 0x4407);
        int calls = 0;
        var transport = new DotDnsTransport(Options() with { MaxAttempts = 2 }, (_, _) =>
        {
            calls++;
            return ValueTask.FromException<Stream>(new SocketException((int)SocketError.ConnectionRefused));
        });

        DnsTransportException error = await Assert.ThrowsAsync<DnsTransportException>(() => transport.SendAsync(query).AsTask());

        Assert.Equal(DnsTransportError.ConnectionFailed, error.Error);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Dot_TimeoutIsRetriedThenReportedAsTimeout()
    {
        DnsMessage query = DnsTestData.Query("timeout-dot.example.test", DnsType.A, 0x4408);
        var streams = new List<ScriptedDuplexStream>();
        var transport = new DotDnsTransport(Options() with { Timeout = TimeSpan.FromMilliseconds(20), MaxAttempts = 2 }, (_, _) =>
        {
            var stream = new ScriptedDuplexStream([]) { BlockReads = true };
            streams.Add(stream);
            return ValueTask.FromResult<Stream>(stream);
        });

        DnsTransportException error = await Assert.ThrowsAsync<DnsTransportException>(() => transport.SendAsync(query).AsTask());

        Assert.Equal(DnsTransportError.Timeout, error.Error);
        Assert.Equal(2, streams.Count);
        Assert.All(streams, stream => Assert.True(stream.Disposed));
    }

    [Fact]
    public async Task Dot_MismatchedIdIsProtocolErrorWithoutRetry()
    {
        DnsMessage query = DnsTestData.Query("mismatch-dot.example.test", DnsType.A, 0x4409);
        DnsMessage expected = DnsTestData.AResponse(DnsTestData.Query("mismatch-dot.example.test", DnsType.A, 0x4410), 60, "203.0.113.44");
        int calls = 0;
        var transport = new DotDnsTransport(Options() with { MaxAttempts = 3 }, (_, _) =>
        {
            calls++;
            return ValueTask.FromResult<Stream>(new ScriptedDuplexStream(Framing.Frame(expected)));
        });

        DnsTransportException error = await Assert.ThrowsAsync<DnsTransportException>(() => transport.SendAsync(query).AsTask());

        Assert.Equal(DnsTransportError.Protocol, error.Error);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Dot_CallerCancellationPropagates()
    {
        DnsMessage query = DnsTestData.Query("cancel-dot.example.test", DnsType.A, 0x4411);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var transport = new DotDnsTransport(Options() with { Timeout = TimeSpan.FromSeconds(10), MaxAttempts = 3 }, (_, _) =>
            ValueTask.FromResult<Stream>(new ScriptedDuplexStream([]) { BlockReads = true }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transport.SendAsync(query, cts.Token).AsTask());
    }

    [Fact]
    public void Dot_OptionsAreValidatedAndDefaultsDocumented()
    {
        var defaults = new DotDnsTransportOptions { Host = "dns.example.test" };
        Assert.Equal(853, defaults.Port);
        Assert.Equal(TimeSpan.FromSeconds(5), defaults.Timeout);
        Assert.Equal(2, defaults.MaxAttempts);
        Assert.Equal(DnsTransportTier.Proxy, defaults.Tier);
        Assert.Equal("dot", defaults.Name);
        Assert.Null(defaults.ServerName);
        Assert.Null(defaults.PinnedAddress);
        var transport = new DotDnsTransport(defaults);
        Assert.Equal("dot", transport.Name);
        Assert.Equal(DnsTransportTier.Proxy, transport.Tier);
        Assert.Equal(DnsTransportProtocol.DnsOverTls, transport.Protocol);
        var direct = new DotDnsTransport(defaults with { Tier = DnsTransportTier.Direct, Name = "dot-direct", Port = 8853, ServerName = "sni.example.test" });
        Assert.Equal(DnsTransportTier.Direct, direct.Tier);
        Assert.Equal("dot-direct", direct.Name);

        Assert.Throws<ArgumentNullException>(() => new DotDnsTransport(null!));
        Assert.Throws<ArgumentException>(() => new DotDnsTransport(defaults with { Host = "" }));
        Assert.Throws<ArgumentException>(() => new DotDnsTransport(defaults with { Host = null! }));
        Assert.Throws<ArgumentException>(() => new DotDnsTransport(defaults with { Host = "   " }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DotDnsTransport(defaults with { Port = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DotDnsTransport(defaults with { Port = 65536 }));
        Assert.Throws<ArgumentException>(() => new DotDnsTransport(defaults with { ServerName = " " }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DotDnsTransport(defaults with { Timeout = TimeSpan.Zero }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DotDnsTransport(defaults with { Timeout = TimeSpan.FromDays(1) + TimeSpan.FromTicks(1) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DotDnsTransport(defaults with { MaxAttempts = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DotDnsTransport(defaults with { MaxAttempts = 17 }));
        Assert.Throws<ArgumentException>(() => new DotDnsTransport(defaults with { Name = " " }));
        Assert.Throws<ArgumentException>(() => new DotDnsTransport(defaults with { Name = null! }));
    }
}
