using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Xunit;

namespace TsubasaSharp.Dns.Tests;

public sealed class EncryptedDnsLoopbackTests
{
    private const string ServerName = "dns.test";

    [Fact]
    public async Task Doh_FactoryTransport_ValidatesPinnedLoopbackTlsAndSniAndExchangesDns()
    {
        using ServerIdentity identity = CreateServerIdentity();
        TcpListener listener = Listen();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task server = ServeDohOnceAsync(listener, identity.ServerCertificate, "203.0.113.71");
        try
        {
            DnsNameserverConfig config = new()
            {
                Protocol = DnsTransportProtocol.DnsOverHttp,
                Endpoint = new Uri($"https://127.0.0.1:{port}/dns-query"),
                BootstrapAddress = IPAddress.Loopback,
                ServerName = ServerName,
                Tls = new DnsTlsOptions { TrustedRoots = identity.TrustedRoots },
                Timeout = TimeSpan.FromSeconds(5),
                MaxAttempts = 1,
                Name = "loopback-doh",
            };
            IDnsTransport transport = DnsTransportFactory.Create(config, DnsTransportTier.Proxy);
            using IDisposable? transportLifetime = transport as IDisposable;
            Assert.Equal(DnsTransportProtocol.DnsOverHttp, transport.Protocol);
            Assert.Equal(DnsTransportTier.Proxy, transport.Tier);
            Assert.Equal("loopback-doh", transport.Name);
            DnsMessage query = DnsTestData.Query("doh.loopback.test", DnsType.A, 0x6101);
            DnsMessage response;
            try
            {
                response = await transport.SendAsync(query).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (Exception clientError)
            {
                string serverDetail = "(server still running)";
                try
                {
                    await server.WaitAsync(TimeSpan.FromSeconds(3));
                }
                catch (Exception serverError) when (serverError is not TimeoutException)
                {
                    serverDetail = serverError.ToString();
                }
                catch (TimeoutException)
                {
                    serverDetail = "(server timed out)";
                }
                throw new Xunit.Sdk.XunitException("DoH client failed: " + clientError + "\nServer: " + serverDetail);
            }
            Assert.Equal([IPAddress.Parse("203.0.113.71")], response.GetAddresses(DnsType.A));
            await server.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task Dot_FactoryTransport_ValidatesPinnedLoopbackTlsAndSniAndExchangesDns()
    {
        using ServerIdentity identity = CreateServerIdentity();
        TcpListener listener = Listen();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task server = ServeDotOnceAsync(listener, identity.ServerCertificate, "203.0.113.72");
        try
        {
            DnsNameserverConfig config = new()
            {
                Protocol = DnsTransportProtocol.DnsOverTls,
                Host = "127.0.0.1",
                Port = port,
                BootstrapAddress = IPAddress.Loopback,
                ServerName = ServerName,
                Tls = new DnsTlsOptions { TrustedRoots = identity.TrustedRoots },
                Timeout = TimeSpan.FromSeconds(5),
                MaxAttempts = 1,
            };
            IDnsTransport transport = DnsTransportFactory.Create(config, DnsTransportTier.Direct);
            using IDisposable? transportLifetime = transport as IDisposable;
            Assert.Equal(DnsTransportProtocol.DnsOverTls, transport.Protocol);
            Assert.Equal(DnsTransportTier.Direct, transport.Tier);
            DnsMessage query = DnsTestData.Query("dot.loopback.test", DnsType.A, 0x6102);
            DnsMessage response = await transport.SendAsync(query).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal([IPAddress.Parse("203.0.113.72")], response.GetAddresses(DnsType.A));
            await server.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task Dot_UntrustedSelfSignedServer_FailsClosedWithTlsAuthentication()
    {
        using ServerIdentity identity = CreateServerIdentity();
        TcpListener listener = Listen();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task server = AcceptTlsThenFailAsync(listener, identity.ServerCertificate, dot: true);
        try
        {
            DnsNameserverConfig config = new()
            {
                Protocol = DnsTransportProtocol.DnsOverTls,
                Host = "127.0.0.1",
                Port = port,
                ServerName = ServerName,
                Timeout = TimeSpan.FromSeconds(3),
                MaxAttempts = 1,
            };
            IDnsTransport transport = DnsTransportFactory.Create(config, DnsTransportTier.Proxy);
            using IDisposable? transportLifetime = transport as IDisposable;
            DnsTransportException error = await Assert.ThrowsAsync<DnsTransportException>(
                () => transport.SendAsync(DnsTestData.Query("untrusted.dot.test", DnsType.A, 0x6103)).AsTask());
            Assert.Equal(DnsTransportError.TlsAuthentication, error.Error);
            await server.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task Doh_WrongPin_FailsClosedWithTlsAuthentication()
    {
        using ServerIdentity identity = CreateServerIdentity();
        TcpListener listener = Listen();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task server = AcceptTlsThenFailAsync(listener, identity.ServerCertificate, dot: false);
        try
        {
            DnsNameserverConfig config = new()
            {
                Protocol = DnsTransportProtocol.DnsOverHttp,
                Endpoint = new Uri($"https://127.0.0.1:{port}/dns-query"),
                BootstrapAddress = IPAddress.Loopback,
                ServerName = ServerName,
                Tls = new DnsTlsOptions
                {
                    TrustedRoots = identity.TrustedRoots,
                    CertificateSha256Pins = [new string('0', 64)],
                },
                Timeout = TimeSpan.FromSeconds(3),
                MaxAttempts = 1,
            };
            IDnsTransport transport = DnsTransportFactory.Create(config, DnsTransportTier.Proxy);
            using IDisposable? transportLifetime = transport as IDisposable;
            DnsTransportException error = await Assert.ThrowsAsync<DnsTransportException>(
                () => transport.SendAsync(DnsTestData.Query("wrong-pin.doh.test", DnsType.A, 0x6104)).AsTask());
            Assert.Equal(DnsTransportError.TlsAuthentication, error.Error);
            await server.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public void Factory_RejectsPlaintextAndMixedProtocolFields_AndBuildsDistinctTierStacks()
    {
        DnsNameserverConfig invalid = new()
        {
            Protocol = DnsTransportProtocol.DnsOverHttp,
            Endpoint = new Uri("http://127.0.0.1/dns-query"),
        };
        Assert.ThrowsAny<ArgumentException>(() => DnsTransportFactory.Create(invalid, DnsTransportTier.Proxy));
        DnsNameserverConfig mixed = new()
        {
            Protocol = DnsTransportProtocol.Udp,
            Server = new IPEndPoint(IPAddress.Loopback, 53),
            Endpoint = new Uri("https://dns.example.test/dns-query"),
        };
        Assert.ThrowsAny<ArgumentException>(() => DnsTransportFactory.Create(mixed, DnsTransportTier.Direct));

        using DnsTransportStack stack = DnsTransportFactory.CreateStack(new DnsTransportStackConfig
        {
            Direct = [new DnsNameserverConfig { Protocol = DnsTransportProtocol.Udp, Server = new IPEndPoint(IPAddress.Loopback, 53001) }],
            Proxy = [new DnsNameserverConfig { Protocol = DnsTransportProtocol.Tcp, Server = new IPEndPoint(IPAddress.Loopback, 53002) }],
        });
        Assert.Equal(DnsTransportTier.Direct, Assert.Single(stack.Direct).Tier);
        Assert.Equal(DnsTransportTier.Proxy, Assert.Single(stack.Proxy).Tier);
        Assert.Equal("direct-udp-1", stack.Direct[0].Name);
        Assert.Equal("proxy-tcp-1", stack.Proxy[0].Name);
    }

    private static TcpListener Listen()
    {
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    private static async Task AcceptTlsThenFailAsync(TcpListener listener, X509Certificate2 certificate, bool dot)
    {
        try
        {
            using TcpClient client = await listener.AcceptTcpClientAsync();
            using SslStream ssl = new(client.GetStream(), leaveInnerStreamOpen: false);
            try
            {
                await ssl.AuthenticateAsServerAsync(ServerTls(certificate));
            }
            catch (Exception ex) when (ex is AuthenticationException or IOException)
            {
                return;
            }
            if (dot)
            {
                byte[] header = new byte[2];
                await ssl.ReadExactlyAsync(header);
            }
            byte[] buffer = new byte[16];
            int read = await ssl.ReadAsync(buffer);
            if (read == 0)
                return;
            string request = Encoding.ASCII.GetString(buffer, 0, read);
            if (!dot && !request.StartsWith("POST ", StringComparison.Ordinal))
                Assert.Fail("Expected an HTTPS request, got: " + request);
            Assert.Fail("TLS authentication unexpectedly succeeded on the client side.");
        }
        catch (Exception ex) when (ex is AuthenticationException or IOException)
        {
            return;
        }
    }

    private static async Task ServeDohOnceAsync(TcpListener listener, X509Certificate2 certificate, string address)
    {
        using TcpClient client = await listener.AcceptTcpClientAsync();
        using SslStream ssl = new(client.GetStream(), leaveInnerStreamOpen: false);
        await ssl.AuthenticateAsServerAsync(ServerTls(certificate));
        byte[] headerBytes = await ReadThroughAsync(ssl, "\r\n\r\n"u8.ToArray());
        string headers = Encoding.ASCII.GetString(headerBytes);
        Assert.StartsWith("POST /dns-query HTTP/1.1\r\n", headers, StringComparison.Ordinal);
        Assert.Contains("Host: dns.test:", headers, StringComparison.OrdinalIgnoreCase);
        int contentLength = 0;
        foreach (string line in headers.Split("\r\n"))
        {
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                contentLength = int.Parse(line["Content-Length:".Length..].Trim(), System.Globalization.CultureInfo.InvariantCulture);
        }
        Assert.True(contentLength > 0);
        byte[] body = new byte[contentLength];
        await ssl.ReadExactlyAsync(body);
        DnsMessage query = DnsCodec.Parse(body);
        byte[] response = DnsCodec.Serialize(DnsTestData.AResponse(query, 60, address));
        byte[] prefix = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/dns-message\r\nContent-Length: {response.Length}\r\nConnection: close\r\n\r\n");
        await ssl.WriteAsync(prefix);
        await ssl.WriteAsync(response);
        await ssl.FlushAsync();
    }

    private static async Task ServeDotOnceAsync(TcpListener listener, X509Certificate2 certificate, string address)
    {
        using TcpClient client = await listener.AcceptTcpClientAsync();
        using SslStream ssl = new(client.GetStream(), leaveInnerStreamOpen: false);
        await ssl.AuthenticateAsServerAsync(ServerTls(certificate));
        byte[] length = new byte[2];
        await ssl.ReadExactlyAsync(length);
        int bodyLength = (length[0] << 8) | length[1];
        Assert.True(bodyLength > 0);
        byte[] body = new byte[bodyLength];
        await ssl.ReadExactlyAsync(body);
        DnsMessage query = DnsCodec.Parse(body);
        byte[] response = Framing.Frame(DnsTestData.AResponse(query, 60, address));
        await ssl.WriteAsync(response);
        await ssl.FlushAsync();
    }

    private static async Task<byte[]> ReadThroughAsync(Stream stream, byte[] terminator)
    {
        var buffer = new List<byte>();
        byte[] one = new byte[1];
        while (await stream.ReadAsync(one) == 1)
        {
            buffer.Add(one[0]);
            if (buffer.Count >= terminator.Length && buffer[^terminator.Length..].SequenceEqual(terminator))
                return buffer.ToArray();
            if (buffer.Count > 65536)
                throw new InvalidOperationException("HTTP headers too large.");
        }
        throw new EndOfStreamException("Connection closed before HTTP headers completed.");
    }

    private static SslServerAuthenticationOptions ServerTls(X509Certificate2 certificate) => new()
    {
        ServerCertificate = certificate,
        ClientCertificateRequired = false,
        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
        ApplicationProtocols = [SslApplicationProtocol.Http11],
    };

    private static ServerIdentity CreateServerIdentity()
    {
        using RSA rsa = RSA.Create(2048);
        CertificateRequest request = new($"CN={ServerName}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: true, hasPathLengthConstraint: false, pathLengthConstraint: 0, critical: true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyCertSign, critical: true));
        SubjectAlternativeNameBuilder names = new();
        names.AddDnsName(ServerName);
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using X509Certificate2 ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(1));
        const string PfxPassphraseSample = "loopback-test";
        byte[] pfx = ephemeral.Export(X509ContentType.Pfx, PfxPassphraseSample);
        X509Certificate2 serverCertificate = X509CertificateLoader.LoadPkcs12(pfx, PfxPassphraseSample, X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
        X509Certificate2 publicCertificate = X509CertificateLoader.LoadCertificate(serverCertificate.Export(X509ContentType.Cert));
        X509Certificate2Collection roots = [];
        roots.Add(publicCertificate);
        return new ServerIdentity(serverCertificate, publicCertificate, roots);
    }

    private sealed class ServerIdentity(X509Certificate2 serverCertificate, X509Certificate2 publicCertificate, X509Certificate2Collection trustedRoots) : IDisposable
    {
        public X509Certificate2 ServerCertificate { get; } = serverCertificate;
        public X509Certificate2 PublicCertificate { get; } = publicCertificate;
        public X509Certificate2Collection TrustedRoots { get; } = trustedRoots;

        public void Dispose()
        {
            ServerCertificate.Dispose();
            PublicCertificate.Dispose();
        }
    }
}
