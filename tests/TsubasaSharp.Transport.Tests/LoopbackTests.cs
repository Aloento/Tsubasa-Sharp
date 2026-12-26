using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Xunit;

namespace TsubasaSharp.Transport.Tests;

public sealed class LoopbackTests
{
    [Fact]
    public async Task UdpClientServer_EchoesRawIpv4_AndNegotiatesLatestCapabilities()
    {
        var serverOptions = new TransportOptions { Psk = TestSupport.Psk, ReorderHold = TimeSpan.FromMilliseconds(10) };
        await using var server = new UdpTransportServer(new IPEndPoint(IPAddress.Loopback, 0), serverOptions);
        var gateway = new ConcurrentQueue<ServerDatagram>();
        server.DatagramReceived += d =>
        {
            gateway.Enqueue(d);
            _ = server.SendAsync(d.SessionId, d.Datagram.Payload);
        };
        await server.StartAsync();
        var clientOptions = new TransportOptions
        {
            Psk = TestSupport.Psk,
            InnerPrefixes = new[] { new InnerPrefix(IPAddress.Parse("192.0.2.10"), 32) },
            ReorderHold = TimeSpan.FromMilliseconds(10),
        };
        await using var client = new UdpTransportClient(server.LocalEndPoint, clientOptions);
        var echoed = new TaskCompletionSource<RawIpDatagram>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.DatagramReceived += d => echoed.TrySetResult(d);
        using var startCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await client.StartAsync(startCts.Token);

        Assert.True(client.IsEstablished);
        Assert.NotEqual(0u, client.SessionId);
        Assert.Equal(server.LocalEndPoint, client.ServerEndPoint);
        await TestSupport.WaitUntilAsync(() => server.Sessions.Count == 1, TimeSpan.FromSeconds(5), "server session");
        ServerSessionInfo info = server.Sessions[0];
        Assert.True(info.IsEstablished);
        Assert.Equal(client.SessionId, info.SessionId);
        await TestSupport.WaitUntilAsync(() => server.Sessions[0].ClientPrefixes.Count == 1, TimeSpan.FromSeconds(5), "declared prefix");
        Assert.Contains(new InnerPrefix(IPAddress.Parse("192.0.2.10"), 32), server.Sessions[0].ClientPrefixes);

        byte[] packet = TestSupport.V4("192.0.2.10", "198.51.100.7", 100);
        await client.SendAsync(packet);
        RawIpDatagram datagram = await TestSupport.WithTimeout(echoed.Task);
        Assert.Equal(packet, datagram.Payload);
        Assert.Equal(IPAddress.Parse("192.0.2.10"), datagram.Source);
        Assert.Equal(IPAddress.Parse("198.51.100.7"), datagram.Destination);
        ServerDatagram delivered = Assert.Single(gateway);
        Assert.Equal(client.SessionId, delivered.SessionId);
        Assert.Equal(packet, delivered.Datagram.Payload);

        TransportCounters clientCounters = client.Statistics;
        Assert.True(clientCounters.DataFramesSent >= 1);
        Assert.True(clientCounters.DataFramesReceived >= 1);
        Assert.Equal(1, clientCounters.HandshakesCompleted);
        Assert.True(clientCounters.HandshakeInitiations >= 1);
        TransportCounters serverCounters = server.Statistics;
        Assert.True(serverCounters.DatagramsReceived >= 3);
        Assert.True(serverCounters.SessionsAccepted >= 1);
        Assert.True(serverCounters.HandshakesCompleted >= 1);
        Assert.Equal(0, clientCounters.FecSourcesSent);
    }

    [Fact]
    public async Task UdpClientServer_EchoesRawIpv6()
    {
        if (!Socket.OSSupportsIPv6) return;
        var serverOptions = new TransportOptions { Psk = TestSupport.Psk, ReorderHold = TimeSpan.FromMilliseconds(10) };
        await using var server = new UdpTransportServer(new IPEndPoint(IPAddress.IPv6Loopback, 0), serverOptions);
        server.DatagramReceived += d => _ = server.SendAsync(d.SessionId, d.Datagram.Payload);
        await server.StartAsync();
        var clientOptions = new TransportOptions
        {
            Psk = TestSupport.Psk,
            InnerPrefixes = new[] { new InnerPrefix(IPAddress.Parse("2001:db8::10"), 128) },
            ReorderHold = TimeSpan.FromMilliseconds(10),
        };
        await using var client = new UdpTransportClient(server.LocalEndPoint, clientOptions);
        var echoed = new TaskCompletionSource<RawIpDatagram>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.DatagramReceived += d => echoed.TrySetResult(d);
        using var startCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await client.StartAsync(startCts.Token);
        await TestSupport.WaitUntilAsync(() => server.Sessions.Count == 1 && server.Sessions[0].ClientPrefixes.Count == 1, TimeSpan.FromSeconds(5), "IPv6 declaration");
        Assert.Contains(new InnerPrefix(IPAddress.Parse("2001:db8::10"), 128), server.Sessions[0].ClientPrefixes);

        byte[] packet = TestSupport.V6("2001:db8::10", "2001:db8::99", 64);
        await client.SendAsync(packet);
        RawIpDatagram datagram = await TestSupport.WithTimeout(echoed.Task);
        Assert.Equal(packet, datagram.Payload);
        Assert.Equal(IPAddress.Parse("2001:db8::10"), datagram.Source);
        Assert.Equal(IPAddress.Parse("2001:db8::99"), datagram.Destination);
    }

    [Fact]
    public async Task Server_AcceptsMultipleClients_AppliesPrefixPolicy_AndRoutesClientToClient()
    {
        var allowed = new[]
        {
            new InnerPrefix(IPAddress.Parse("10.0.0.0"), 24),
            new InnerPrefix(IPAddress.Parse("2001:db8:1::"), 48),
        };
        var serverOptions = new TransportOptions
        {
            Psk = TestSupport.Psk,
            AllowedClientPrefixes = allowed,
            ClientToClient = true,
            RequireDeclaredSource = true,
            ReorderHold = TimeSpan.FromMilliseconds(5),
        };
        await using var server = new UdpTransportServer(new IPEndPoint(IPAddress.Loopback, 0), serverOptions);
        var gateway = new ConcurrentQueue<ServerDatagram>();
        server.DatagramReceived += d => gateway.Enqueue(d);
        await server.StartAsync();

        await using var a = new UdpTransportClient(server.LocalEndPoint, new TransportOptions
        {
            Psk = TestSupport.Psk,
            InnerPrefixes = new[] { new InnerPrefix(IPAddress.Parse("10.0.0.2"), 32) },
            ReorderHold = TimeSpan.FromMilliseconds(5),
        });
        await using var b = new UdpTransportClient(server.LocalEndPoint, new TransportOptions
        {
            Psk = TestSupport.Psk,
            InnerPrefixes = new[] { new InnerPrefix(IPAddress.Parse("10.0.0.3"), 32) },
            ReorderHold = TimeSpan.FromMilliseconds(5),
        });
        await using var c = new UdpTransportClient(server.LocalEndPoint, new TransportOptions
        {
            Psk = TestSupport.Psk,
            InnerPrefixes = new[] { new InnerPrefix(IPAddress.Parse("10.0.1.2"), 32) },
            ReorderHold = TimeSpan.FromMilliseconds(5),
        });
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
        {
            await Task.WhenAll(a.StartAsync(cts.Token), b.StartAsync(cts.Token), c.StartAsync(cts.Token));
        }
        Assert.True(a.IsEstablished && b.IsEstablished && c.IsEstablished);
        await TestSupport.WaitUntilAsync(() => server.Sessions.Count == 3, TimeSpan.FromSeconds(5), "three sessions");
        await TestSupport.WaitUntilAsync(() => server.FindSessionByInnerAddress(IPAddress.Parse("10.0.0.2")) == a.SessionId
            && server.FindSessionByInnerAddress(IPAddress.Parse("10.0.0.3")) == b.SessionId, TimeSpan.FromSeconds(5), "declared addresses");
        Assert.Null(server.FindSessionByInnerAddress(IPAddress.Parse("10.0.1.2")));

        var bReceived = new TaskCompletionSource<RawIpDatagram>(TaskCreationOptions.RunContinuationsAsynchronously);
        b.DatagramReceived += d => bReceived.TrySetResult(d);
        byte[] toB = TestSupport.V4("10.0.0.2", "10.0.0.3", 48);
        await a.SendAsync(toB);
        RawIpDatagram gotByB = await TestSupport.WithTimeout(bReceived.Task);
        Assert.Equal(toB, gotByB.Payload);
        Assert.DoesNotContain(gateway, d => d.Datagram.Payload.SequenceEqual(toB));

        var gatewayPacket = new TaskCompletionSource<ServerDatagram>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.DatagramReceived += d => { if (d.Datagram.Payload.Length == 76 && d.Datagram.Source.Equals(IPAddress.Parse("10.0.0.2"))) gatewayPacket.TrySetResult(d); };
        byte[] toInternet = TestSupport.V4("10.0.0.2", "198.51.100.9", 56);
        await a.SendAsync(toInternet);
        ServerDatagram delivered = await TestSupport.WithTimeout(gatewayPacket.Task);
        Assert.Equal(a.SessionId, delivered.SessionId);
        Assert.Equal(toInternet, delivered.Datagram.Payload);

        byte[] rogue = TestSupport.V4("10.0.1.2", "198.51.100.9", 32);
        await c.SendAsync(rogue);
        await TestSupport.WaitUntilAsync(() => server.Statistics.PolicyDropped >= 1, TimeSpan.FromSeconds(5), "policy drop");
        await Task.Delay(150);
        Assert.DoesNotContain(gateway, d => d.Datagram.Payload.SequenceEqual(rogue));
        Assert.True(server.Statistics.PolicyDropped >= 1);
        Assert.DoesNotContain(server.Sessions, s => s.ClientPrefixes.Count != 0 && s.ClientPrefixes.Any(p => p.Contains(IPAddress.Parse("10.0.1.2"))));
    }

    [Fact]
    public async Task UdpClientServer_FecShortInnerEchoesIpv4Ipv6AndFragmentedIpv4()
    {
        var serverOptions = new TransportOptions
        {
            Psk = TestSupport.Psk,
            ReorderHold = TimeSpan.FromMilliseconds(10),
            FecEnabled = true,
            FecRepairs = 2,
            FecFlushInterval = TimeSpan.FromMilliseconds(10),
            HarqEnabled = true,
        };
        await using var server = new UdpTransportServer(new IPEndPoint(IPAddress.Loopback, 0), serverOptions);
        server.DatagramReceived += d => _ = server.SendAsync(d.SessionId, d.Datagram.Payload);
        await server.StartAsync();
        var clientOptions = new TransportOptions
        {
            Psk = TestSupport.Psk,
            InnerPrefixes = new[]
            {
                new InnerPrefix(IPAddress.Parse("192.0.2.10"), 32),
                new InnerPrefix(IPAddress.Parse("2001:db8::10"), 128),
            },
            ReorderHold = TimeSpan.FromMilliseconds(10),
            FecEnabled = true,
            FecRepairs = 2,
            FecFlushInterval = TimeSpan.FromMilliseconds(10),
            HarqEnabled = true,
        };
        await using var client = new UdpTransportClient(server.LocalEndPoint, clientOptions);
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
            await client.StartAsync(cts.Token);
        Assert.True(client.IsEstablished);

        byte[][] packets =
        {
            TestSupport.V4("192.0.2.10", "198.51.100.7", 100),
            TestSupport.V6("2001:db8::10", "2001:db8::99", 80),
            TestSupport.V4("192.0.2.10", "198.51.100.7", 2600),
        };
        foreach (byte[] packet in packets)
        {
            var echo = new TaskCompletionSource<RawIpDatagram>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnDatagram(RawIpDatagram d)
            {
                if (d.Payload.Length == packet.Length && d.Payload.AsSpan().SequenceEqual(packet)) echo.TrySetResult(d);
            }
            client.DatagramReceived += OnDatagram;
            try
            {
                await client.SendAsync(packet);
                RawIpDatagram datagram = await TestSupport.WithTimeout(echo.Task);
                Assert.Equal(packet, datagram.Payload);
            }
            finally
            {
                client.DatagramReceived -= OnDatagram;
            }
        }

        Assert.True(client.Statistics.FecSourcesSent >= 4);
        Assert.True(client.Statistics.FecSourcesReceived >= 4);
        Assert.True(server.Statistics.FecSourcesSent >= 4);
        Assert.True(server.Statistics.FecSourcesReceived >= 4);
        Assert.Equal(1, client.Statistics.FragsReassembled);
        Assert.Equal(0, client.Statistics.MalformedFrames);
        Assert.Equal(0, server.Statistics.MalformedFrames);
    }
}
