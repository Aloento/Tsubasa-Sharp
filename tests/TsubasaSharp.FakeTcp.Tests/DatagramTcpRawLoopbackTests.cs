using System.Net;
using System.Net.Sockets;
using TsubasaSharp.FakeTcp;
using Xunit;

namespace TsubasaSharp.FakeTcp.Tests;

/// <summary>
/// End-to-end loopback check over the real raw transport. Gated exactly like the existing
/// Windows WinDivert loopback test: it returns immediately when <see cref="FakeTcpCapabilities.Probe"/>
/// reports the platform/raw transport is unavailable (for example WinDivert without elevation).
/// </summary>
public sealed class DatagramTcpRawLoopbackTests
{
    private static ushort ReserveLoopbackPort()
    {
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return (ushort)port;
    }

    private static ushort ReserveLoopbackPortIpv6()
    {
        TcpListener listener = new(IPAddress.IPv6Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return (ushort)port;
    }

    [Fact]
    public async Task RawLoopback_DialHandshake_DatagramsBothWays_CloseRemovesPeer()
    {
        if (!FakeTcpCapabilities.Probe().Supported)
            return;

        DatagramTcpListener? listener = null;
        ushort port = 0;
        for (int attempt = 0; listener is null; attempt++)
        {
            port = ReserveLoopbackPort();
            try
            {
                listener = DatagramTcpListener.Bind(port, 0x10000000, new DatagramTcpListenerOptions(), IPAddress.Loopback);
            }
            catch (Exception ex) when (attempt < 5 && ex is IOException or SocketException)
            {
                // The just-released ephemeral port may still be claimed by the kernel; try another one.
            }
        }
        using DatagramTcpListener bound = listener!;
        Ipv4Address loopback = Ipv4Address.Parse("127.0.0.1");
        DatagramTcpConnectionOptions options = new()
        {
            LocalAddress = loopback,
        };
        Task<DatagramTcpConnection> dialing = Task.Run(() => DatagramTcpConnection.Dial(
            new Ipv4EndPoint(loopback, port),
            TimeSpan.FromSeconds(5),
            0x12345678,
            options));
        using DatagramTcpConnection client = await dialing.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(client.IsEstablished);
        Assert.Equal((ushort)port, bound.Port);
        Assert.Equal(1, bound.PeerCount);

        long clientBytes = 0;
        long serverBytes = 0;
        for (int i = 0; i < 6; i++)
        {
            byte[] payload = TestHelpers.Pattern(73 + i * 31, 50 + i);
            Assert.Equal(payload.Length, client.Send(payload));
            clientBytes += payload.Length;
            DatagramTcpDatagram received = await bound.ReceiveAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(payload, received.Payload);
            Assert.Equal(payload.Length, received.Length);
            Assert.Equal(client.LocalEndPoint, received.RemoteEndPoint);

            byte[] echo = TestHelpers.Pattern(37 + i * 19, 90 + i);
            Assert.True(bound.SendTo(received.RemoteEndPoint, echo));
            serverBytes += echo.Length;
            byte[] got = await client.ReceiveAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(echo, got);
        }

        DatagramTcpStatistics serverStats = bound.Statistics;
        Assert.Equal(6, serverStats.DatagramsReceived);
        Assert.Equal(6, serverStats.DatagramsSent);
        Assert.Equal(clientBytes, serverStats.BytesReceived);
        Assert.Equal(serverBytes, serverStats.BytesSent);
        Assert.Equal(0, serverStats.ReceiveDrops);
        DatagramTcpStatistics clientStats = client.Statistics;
        Assert.Equal(6, clientStats.DatagramsSent);
        Assert.Equal(6, clientStats.DatagramsReceived);
        Assert.Equal(clientBytes, clientStats.BytesSent);
        Assert.Equal(serverBytes, clientStats.BytesReceived);
        Assert.Equal(0, clientStats.ReceiveDrops);

        client.Close();
        Assert.True(client.IsClosed);
        bool removed = SpinWait.SpinUntil(() => bound.PeerCount == 0, TimeSpan.FromSeconds(5));
        Assert.True(removed, "the listener did not remove the peer after the client's RST");
        Assert.Equal(0, bound.QueuedDatagrams);
        Assert.Null(bound.ReceiveError);
        Assert.Null(bound.CleanupError);
    }

    [Fact]
    public async Task RawLoopbackIpv6_DialHandshake_DatagramsBothWays_CloseRemovesPeer()
    {
        if (!FakeTcpCapabilities.Probe(AddressFamily.InterNetworkV6).Supported)
            return;

        DatagramTcpListener? listener = null;
        ushort port = 0;
        for (int attempt = 0; listener is null; attempt++)
        {
            port = ReserveLoopbackPortIpv6();
            try
            {
                listener = DatagramTcpListener.Bind(port, 0x20000000, new DatagramTcpListenerOptions(), IPAddress.IPv6Loopback);
            }
            catch (Exception ex) when (attempt < 5 && ex is IOException or SocketException)
            {
                // The just-released ephemeral port may still be claimed by the kernel; try another one.
            }
        }
        using DatagramTcpListener bound = listener!;
        Ipv6Address loopback = Ipv6Address.FromIPAddress(IPAddress.IPv6Loopback);
        DatagramTcpConnectionOptions options = new()
        {
            LocalIPAddress = IPAddress.IPv6Loopback,
        };
        Task<DatagramTcpConnection> dialing = Task.Run(() => DatagramTcpConnection.Dial(
            new Ipv6EndPoint(loopback, port),
            TimeSpan.FromSeconds(5),
            0x12345678,
            options));
        using DatagramTcpConnection client = await dialing.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(client.IsEstablished);
        Assert.Equal(AddressFamily.InterNetworkV6, client.AddressFamily);
        Assert.Equal((ushort)port, bound.Port);
        Assert.Equal(1, bound.PeerCount);

        long clientBytes = 0;
        long serverBytes = 0;
        for (int i = 0; i < 6; i++)
        {
            byte[] payload = TestHelpers.Pattern(53 + i * 29, 60 + i);
            Assert.Equal(payload.Length, client.Send(payload));
            clientBytes += payload.Length;
            DatagramTcpDatagram received = await bound.ReceiveAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(AddressFamily.InterNetworkV6, received.AddressFamily);
            Assert.Equal(payload, received.Payload);
            Assert.Equal(payload.Length, received.Length);
            Assert.Equal(client.LocalIpv6EndPoint, received.RemoteIpv6EndPoint);
            Assert.Equal(client.LocalIpv6EndPoint.ToIPEndPoint(), received.RemoteIPEndPoint);

            byte[] echo = TestHelpers.Pattern(41 + i * 17, 80 + i);
            Assert.True(bound.SendTo(received.RemoteIpv6EndPoint, echo));
            serverBytes += echo.Length;
            byte[] got = await client.ReceiveAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(echo, got);
        }

        DatagramTcpStatistics serverStats = bound.Statistics;
        Assert.Equal(6, serverStats.DatagramsReceived);
        Assert.Equal(6, serverStats.DatagramsSent);
        Assert.Equal(clientBytes, serverStats.BytesReceived);
        Assert.Equal(serverBytes, serverStats.BytesSent);
        Assert.Equal(0, serverStats.ReceiveDrops);
        DatagramTcpStatistics clientStats = client.Statistics;
        Assert.Equal(6, clientStats.DatagramsSent);
        Assert.Equal(6, clientStats.DatagramsReceived);
        Assert.Equal(clientBytes, clientStats.BytesSent);
        Assert.Equal(serverBytes, clientStats.BytesReceived);
        Assert.Equal(0, clientStats.ReceiveDrops);

        client.Close();
        Assert.True(client.IsClosed);
        bool removed = SpinWait.SpinUntil(() => bound.PeerCount == 0, TimeSpan.FromSeconds(5));
        Assert.True(removed, "the IPv6 listener did not remove the peer after the client's RST");
        Assert.Equal(0, bound.QueuedDatagrams);
        Assert.Null(bound.ReceiveError);
        Assert.Null(bound.CleanupError);
    }
}
