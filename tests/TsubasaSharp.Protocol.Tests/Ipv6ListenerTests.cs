using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using TsubasaSharp.Cli;
using TsubasaSharp.Client.Core;
using TsubasaSharp.Share;
using TsubasaSharp.Socks5;

namespace TsubasaSharp.Protocol.Tests;

public sealed class Ipv6ListenerTests
{
    private static bool SupportsIpv6Loopback()
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
            socket.Bind(new IPEndPoint(IPAddress.IPv6Loopback, 0));
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static ValueTask<ISocks5Connection> UnusedConnector(Socks5Target target, CancellationToken ct) =>
        throw new InvalidOperationException("The greeting test must not dial an upstream.");

    private static async Task AssertSocksGreetingOverBothFamiliesAsync(int port)
    {
        foreach (IPAddress address in new[] { IPAddress.Loopback, IPAddress.IPv6Loopback })
        {
            using var client = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            await client.ConnectAsync(new IPEndPoint(address, port), CancellationToken.None);
            await client.SendAsync(new byte[] { 5, 1, 0 }, SocketFlags.None);
            byte[] response = new byte[2];
            int offset = 0;
            while (offset < response.Length)
            {
                int read = await client.ReceiveAsync(response.AsMemory(offset), SocketFlags.None);
                Assert.True(read > 0, "The proxy closed before completing the SOCKS5 greeting.");
                offset += read;
            }
            Assert.Equal(new byte[] { 5, 0 }, response);
        }
    }

    [Fact]
    public async Task UdpWildcard_IsDualModeAndExchangesDatagramsWithIpv4AndIpv6Clients()
    {
        if (!SupportsIpv6Loopback()) return;

        using var server = UdpSupport.Bind(new IPEndPoint(IPAddress.IPv6Any, 0));
        Assert.True(server.DualMode);
        var bound = (IPEndPoint)server.LocalEndPoint!;
        Assert.Equal(AddressFamily.InterNetworkV6, bound.AddressFamily);
        using var client4 = UdpSupport.Connect(new IPEndPoint(IPAddress.Loopback, bound.Port));
        using var client6 = UdpSupport.Connect(new IPEndPoint(IPAddress.IPv6Loopback, bound.Port));

        byte[] request4 = Encoding.ASCII.GetBytes("ping-v4");
        await client4.SendAsync(request4, SocketFlags.None);
        byte[] buffer = new byte[64];
        SocketReceiveFromResult received4 = await server.ReceiveFromAsync(buffer, UdpSupport.AnyEndPoint(bound), default);
        Assert.Equal(request4, buffer[..received4.ReceivedBytes]);
        Assert.Equal(AddressFamily.InterNetworkV6, received4.RemoteEndPoint.AddressFamily);
        Assert.True(((IPEndPoint)received4.RemoteEndPoint).Address.IsIPv4MappedToIPv6);
        byte[] reply4 = Encoding.ASCII.GetBytes("pong-v4");
        await server.SendToAsync(reply4, SocketFlags.None, received4.RemoteEndPoint);
        byte[] echoed4 = new byte[reply4.Length];
        int count4 = await client4.ReceiveAsync(echoed4, SocketFlags.None);
        Assert.Equal(reply4, echoed4[..count4]);

        byte[] request6 = Encoding.ASCII.GetBytes("ping-v6");
        await client6.SendAsync(request6, SocketFlags.None);
        SocketReceiveFromResult received6 = await server.ReceiveFromAsync(buffer, UdpSupport.AnyEndPoint(bound), default);
        Assert.Equal(request6, buffer[..received6.ReceivedBytes]);
        Assert.True(((IPEndPoint)received6.RemoteEndPoint).Address.Equals(IPAddress.IPv6Loopback));
        byte[] reply6 = Encoding.ASCII.GetBytes("pong-v6");
        await server.SendToAsync(reply6, SocketFlags.None, received6.RemoteEndPoint);
        byte[] echoed6 = new byte[reply6.Length];
        int count6 = await client6.ReceiveAsync(echoed6, SocketFlags.None);
        Assert.Equal(reply6, echoed6[..count6]);
    }

    [Fact]
    public async Task Socks5AndMixedWildcardListeners_AcceptIpv4AndIpv6Clients()
    {
        if (!SupportsIpv6Loopback()) return;

        await using (var socks = new Socks5Server(new IPEndPoint(IPAddress.IPv6Any, 0), UnusedConnector))
        {
            await socks.StartAsync();
            Assert.Equal(AddressFamily.InterNetworkV6, socks.BoundEndPoint.AddressFamily);
            Assert.True(socks.BoundEndPoint.Address.Equals(IPAddress.IPv6Any));
            await AssertSocksGreetingOverBothFamiliesAsync(socks.BoundEndPoint.Port);
        }
        await using (var mixed = new MixedProxyServer(new IPEndPoint(IPAddress.IPv6Any, 0), UnusedConnector))
        {
            await mixed.StartAsync();
            Assert.Equal(AddressFamily.InterNetworkV6, mixed.BoundEndPoint.AddressFamily);
            Assert.True(mixed.BoundEndPoint.Address.Equals(IPAddress.IPv6Any));
            await AssertSocksGreetingOverBothFamiliesAsync(mixed.BoundEndPoint.Port);
        }
    }

    [Fact]
    public void CommandLineAndConfigParsers_MapWildcardToDualStackAndAcceptBracketedIpv6()
    {
        foreach (IPEndPoint endpoint in new[]
        {
            CommandLine.ParseEndpoint("*:443", "--listen"),
            CommandLine.ParseEndpoint("[::]:443", "--listen"),
            ServerConfigFile.ParseListenEndpoint("*:443"),
            ServerConfigFile.ParseListenEndpoint("[::]:443"),
        })
        {
            Assert.Equal(IPAddress.IPv6Any, endpoint.Address);
            Assert.Equal(443, endpoint.Port);
        }

        IPEndPoint literal6 = CommandLine.ParseEndpoint("[2001:db8::20]:8443", "--listen");
        Assert.Equal(IPAddress.Parse("2001:db8::20"), literal6.Address);
        Assert.Equal(8443, literal6.Port);
        Assert.Equal(literal6, ServerConfigFile.ParseListenEndpoint("[2001:db8::20]:8443"));
        Assert.Equal(0, CommandLine.ParseEndpoint("[fd00::1]:0", "--listen", allowPortZero: true).Port);
        Assert.Throws<CommandLineException>(() => CommandLine.ParseEndpoint("2001:db8::20:8443", "--listen"));
        Assert.Throws<CliOperationException>(() => ServerConfigFile.ParseListenEndpoint("2001:db8::20:8443"));
        Assert.Equal("[2001:db8::20]:8443", ServerConfigFile.FormatEndpoint(literal6));
    }

    [Fact]
    public async Task ServerConfig_RoundTripsIpv6LiteralAndWildcardListenersWithIpv6AdvertiseHost()
    {
        string directory = Path.Combine(Path.GetTempPath(), "tsubasa-ipv6-listener-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var profile = new ShareProfile
            {
                Name = "ipv6-listener",
                ServerHost = "2001:db8::20",
                ServerPort = 8443,
                FecGeneration = 16,
                FecRepairs = 0,
                Harq = false,
                Reorder = false,
                ObfsPrefix = ObfsPrefix.Off,
                Password = SharePassword.Generate(32),
            };
            string path = Path.Combine(directory, "server.json");
            foreach (IPEndPoint listen in new[]
            {
                new IPEndPoint(IPAddress.Parse("2001:db8::20"), 8443),
                new IPEndPoint(IPAddress.IPv6Any, 443),
                new IPEndPoint(IPAddress.Loopback, 9443),
            })
            {
                ServerConfigFile.Create(profile, listen).Save(path, overwrite: true);
                ServerConfigFile loaded = ServerConfigFile.Load(path);
                Assert.Equal(listen, loaded.ListenEndpoint);
                Assert.Equal(ServerConfigFile.FormatEndpoint(listen), loaded.ListenText);
                Assert.Equal("2001:db8::20", loaded.Profile.ServerHost);
                Assert.Equal(8443, loaded.Profile.ServerPort);
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Doctor_WildcardListen_ChecksDualStackHostAndReportsIpv6Endpoint()
    {
        if (!SupportsIpv6Loopback()) return;

        int port;
        using (var probe = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp) { DualMode = true })
        {
            if (OperatingSystem.IsWindows()) probe.ExclusiveAddressUse = true;
            probe.Bind(new IPEndPoint(IPAddress.IPv6Any, 0));
            port = ((IPEndPoint)probe.LocalEndPoint!).Port;
        }

        using var output = new StringWriter();
        int exitCode = DoctorCommand.Run(new[]
        {
            "--json", "--check", "--listen", $"*:{port}", "--transport", "udp",
        }, output);
        Assert.Equal(0, exitCode);
        using JsonDocument document = JsonDocument.Parse(output.ToString());
        JsonElement listen = document.RootElement.GetProperty("checks").EnumerateArray()
            .Single(check => check.GetProperty("id").GetString() == "listen");
        Assert.Equal("pass", listen.GetProperty("status").GetString());
        Assert.Equal("E_DOCTOR_OK", listen.GetProperty("code").GetString());
        Assert.Equal($"[::]:{port}", listen.GetProperty("data").GetProperty("endpoint").GetString());
        Assert.Equal("udp", listen.GetProperty("data").GetProperty("transport").GetString());
    }
}
