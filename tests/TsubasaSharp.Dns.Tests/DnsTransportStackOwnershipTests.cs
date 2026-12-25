using System.Net;
using System.Security.Cryptography.X509Certificates;
using TsubasaSharp.Dns;
using Xunit;

namespace TsubasaSharp.Dns.Tests;

public sealed class DnsTransportStackOwnershipTests
{
    private sealed class DisposableTransport(string name, DnsTransportTier tier, bool throwOnDispose = false) : IDnsTransport, IDisposable
    {
        private int _disposeCount;
        public string Name { get; } = name;
        public DnsTransportTier Tier { get; } = tier;
        public DnsTransportProtocol Protocol => DnsTransportProtocol.DnsOverHttp;
        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public ValueTask<DnsMessage> SendAsync(DnsMessage query, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<DnsMessage>(new InvalidOperationException("not used"));

        public void Dispose()
        {
            if (Interlocked.Increment(ref _disposeCount) == 1 && throwOnDispose)
                throw new IOException("dispose failed: " + Name);
        }
    }

    [Fact]
    public void Factory_validate_checks_tls_and_protocol_fields_without_opening_connections()
    {
        var validDoh = new DnsNameserverConfig
        {
            Protocol = DnsTransportProtocol.DnsOverHttp,
            Endpoint = new Uri("https://dns.example.test/dns-query"),
            BootstrapAddress = IPAddress.Parse("192.0.2.53"),
        };
        var validDot = new DnsNameserverConfig
        {
            Protocol = DnsTransportProtocol.DnsOverTls,
            Host = "dns.example.test",
            BootstrapAddress = IPAddress.Parse("192.0.2.53"),
        };
        var validTcp = new DnsNameserverConfig
        {
            Protocol = DnsTransportProtocol.Tcp,
            Server = new IPEndPoint(IPAddress.Parse("192.0.2.53"), 53),
        };
        DnsTransportFactory.Validate(validDoh, DnsTransportTier.Direct);
        DnsTransportFactory.Validate(validDot, DnsTransportTier.Proxy);
        DnsTransportFactory.Validate(validTcp, DnsTransportTier.Direct);

        var invalidPin = validDoh with { Tls = new DnsTlsOptions { CertificateSha256Pins = ["not-a-pin"] } };
        Assert.Throws<ArgumentException>(() => DnsTransportFactory.Validate(invalidPin, DnsTransportTier.Direct));
        var emptyRoots = validDot with { Tls = new DnsTlsOptions { TrustedRoots = new X509Certificate2Collection() } };
        Assert.Throws<ArgumentException>(() => DnsTransportFactory.Validate(emptyRoots, DnsTransportTier.Proxy));
        Assert.Throws<ArgumentException>(() => DnsTransportFactory.Validate(validDoh with { Endpoint = new Uri("http://dns.example.test/dns-query") }, DnsTransportTier.Direct));
        Assert.Throws<ArgumentException>(() => DnsTransportFactory.Validate(validDoh with { Server = new IPEndPoint(IPAddress.Loopback, 53) }, DnsTransportTier.Direct));
        Assert.Throws<ArgumentException>(() => DnsTransportFactory.Validate(validDot with { Host = "dns.example.test:853" }, DnsTransportTier.Direct));
        Assert.Throws<ArgumentException>(() => DnsTransportFactory.Validate(validTcp with { ServerName = "dns.example.test" }, DnsTransportTier.Direct));
        Assert.Throws<ArgumentException>(() => DnsTransportFactory.Validate(validTcp with { BootstrapAddress = IPAddress.Loopback }, DnsTransportTier.Direct));
        Assert.Throws<ArgumentOutOfRangeException>(() => DnsTransportFactory.Validate(validTcp, (DnsTransportTier)99));
    }

    [Fact]
    public void Stack_disposes_every_transport_once_and_keeps_disposing_after_a_failure()
    {
        var first = new DisposableTransport("direct-a", DnsTransportTier.Direct, throwOnDispose: true);
        var second = new DisposableTransport("direct-b", DnsTransportTier.Direct);
        var third = new DisposableTransport("proxy-a", DnsTransportTier.Proxy, throwOnDispose: true);
        var stack = new DnsTransportStack(new IDnsTransport[] { first, second }, new IDnsTransport[] { third });

        AggregateException error = Assert.Throws<AggregateException>(() => stack.Dispose());
        Assert.Equal(2, error.InnerExceptions.Count);
        Assert.Equal(1, first.DisposeCount);
        Assert.Equal(1, second.DisposeCount);
        Assert.Equal(1, third.DisposeCount);

        stack.Dispose();
        Assert.Equal(1, first.DisposeCount);
        Assert.Equal(1, second.DisposeCount);
        Assert.Equal(1, third.DisposeCount);
    }

    [Fact]
    public void Stack_reattaches_a_single_dispose_failure_after_disposing_the_remaining_transports()
    {
        var failing = new DisposableTransport("direct-a", DnsTransportTier.Direct, throwOnDispose: true);
        var healthy = new DisposableTransport("direct-b", DnsTransportTier.Direct);
        var stack = new DnsTransportStack(new IDnsTransport[] { failing, healthy }, Array.Empty<IDnsTransport>());

        IOException error = Assert.Throws<IOException>(() => stack.Dispose());
        Assert.Equal("dispose failed: direct-a", error.Message);
        Assert.Equal(1, failing.DisposeCount);
        Assert.Equal(1, healthy.DisposeCount);
        stack.Dispose();
        Assert.Equal(1, failing.DisposeCount);
        Assert.Equal(1, healthy.DisposeCount);
    }
}
