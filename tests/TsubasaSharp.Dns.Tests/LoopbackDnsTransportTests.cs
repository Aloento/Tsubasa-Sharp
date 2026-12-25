using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Xunit;

namespace TsubasaSharp.Dns.Tests;

/// <summary>
/// Opt-in-free integration checks that exercise the real socket-backed UDP and TCP clients and the
/// real datagram wrapper against a throwaway server bound to 127.0.0.1 on an ephemeral port. No
/// external network traffic leaves the loopback interface.
/// </summary>
public sealed class LoopbackDnsTransportTests
{
    [Fact]
    public async Task RealUdpClient_ResolvesAgainstLoopbackServer()
    {
        using Socket server = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        server.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var serverEndpoint = (IPEndPoint)server.LocalEndPoint!;
        Task<DnsMessage> serverTask = Task.Run(async () =>
        {
            byte[] buffer = new byte[2048];
            SocketReceiveFromResult received = await server.ReceiveFromAsync(
                buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), CancellationToken.None);
            DnsMessage request = DnsCodec.Parse(buffer.AsSpan(0, received.ReceivedBytes));
            DnsMessage reply = DnsTestData.AResponse(request, 60, "203.0.113.71");
            byte[] payload = DnsCodec.Serialize(reply);
            await server.SendToAsync(payload, SocketFlags.None, received.RemoteEndPoint, CancellationToken.None);
            return request;
        });
        var transport = new UdpDnsTransport(new UdpDnsTransportOptions
        {
            Server = serverEndpoint,
            Timeout = TimeSpan.FromSeconds(5),
            MaxAttempts = 1,
            Tier = DnsTransportTier.Proxy,
            Name = "udp-loopback",
        });
        DnsMessage query = DnsTestData.Query("loopback-udp.example.test", DnsType.A, 0x7101);

        DnsMessage response = await transport.SendAsync(query);
        DnsMessage seen = await serverTask.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal([IPAddress.Parse("203.0.113.71")], response.GetAddresses(DnsType.A));
        Assert.Equal(0x7101, seen.Id);
        Assert.Equal("loopback-udp.example.test.", Assert.Single(seen.Questions).Name);
        Assert.NotNull(seen.FindOpt());
    }

    [Fact]
    public async Task RealTcpClient_ResolvesAgainstLoopbackServer()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task<DnsMessage> serverTask = Task.Run(async () =>
        {
            using TcpClient accepted = await listener.AcceptTcpClientAsync();
            await using NetworkStream stream = accepted.GetStream();
            byte[] prefix = new byte[2];
            await stream.ReadExactlyAsync(prefix);
            int length = BinaryPrimitives.ReadUInt16BigEndian(prefix);
            byte[] payload = new byte[length];
            await stream.ReadExactlyAsync(payload);
            DnsMessage request = DnsCodec.Parse(payload);
            DnsMessage reply = DnsTestData.AResponse(request, 30, "203.0.113.72");
            await stream.WriteAsync(Framing.Frame(reply));
            await stream.FlushAsync();
            return request;
        });
        try
        {
            var transport = new TcpDnsTransport(new TcpDnsTransportOptions
            {
                Server = new IPEndPoint(IPAddress.Loopback, port),
                Timeout = TimeSpan.FromSeconds(5),
                MaxAttempts = 1,
                Tier = DnsTransportTier.Proxy,
                Name = "tcp-loopback",
            });
            DnsMessage query = DnsTestData.Query("loopback-tcp.example.test", DnsType.A, 0x7102);

            DnsMessage response = await transport.SendAsync(query);
            DnsMessage seen = await serverTask.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal([IPAddress.Parse("203.0.113.72")], response.GetAddresses(DnsType.A));
            Assert.Equal(0x7102, seen.Id);
            Assert.Equal("loopback-tcp.example.test.", Assert.Single(seen.Questions).Name);
        }
        finally
        {
            listener.Stop();
        }
    }
}
