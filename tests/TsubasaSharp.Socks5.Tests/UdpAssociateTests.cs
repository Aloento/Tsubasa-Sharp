using System.Net;
using System.Net.Sockets;

namespace TsubasaSharp.Socks5.Tests;

public sealed class UdpAssociateTests
{
    [Fact]
    public async Task Ipv4EchoRoundTripsReuseFlowsAndPreserveDatagramBoundaries()
    {
        using var timeout = TestAssertions.CreateTimeout(60);
        CancellationToken ct = timeout.Token;
        await using UdpEchoTarget echo = UdpEchoTarget.Start();
        var connector = new UdpFlowConnector();
        await using TestServer host = await TestServer.StartAsync(TestConnectors.Throw, udpConnector: connector.ConnectAsync);
        await using UdpAssociationClient client = await UdpAssociationClient.ConnectAsync(host.EndPoint, ct);
        var target = new Socks5Target(0x01, IPAddress.Loopback.ToString(), echo.EndPoint.Port);

        byte[] firstPayload = TestAssertions.CreatePayload(37, 1);
        Socks5UdpReply first = await client.RoundTripAsync(target, firstPayload, ct);
        Assert.Equal(firstPayload, first.Payload);

        byte[] secondPayload = TestAssertions.CreatePayload(4096, 2);
        Socks5UdpReply second = await client.RoundTripAsync(target, secondPayload, ct);
        Assert.Equal(secondPayload, second.Payload);

        byte[] largePayload = TestAssertions.CreatePayload(60_000, 3);
        Socks5UdpReply third = await client.RoundTripAsync(target, largePayload, ct);
        Assert.Equal(largePayload, third.Payload);
        Assert.Equal(1, connector.Calls);
        Assert.Equal(1, connector.Opens(IPAddress.Loopback.ToString(), echo.EndPoint.Port));

        var domainTarget = new Socks5Target(0x03, "localhost", echo.EndPoint.Port);
        byte[] domainPayload = TestAssertions.CreatePayload(128, 4);
        Socks5UdpReply domainReply = await client.RoundTripAsync(domainTarget, domainPayload, ct);
        Assert.Equal(domainPayload, domainReply.Payload);
        Assert.Equal(2, connector.Calls);
        await client.RoundTripAsync(domainTarget, new byte[] { 9, 8, 7 }, ct);
        Assert.Equal(2, connector.Calls);
    }

    [Fact]
    public async Task Ipv6AssociationUsesIpv6RelaySocketAndDestination()
    {
        if (!Socket.OSSupportsIPv6)
            return;
        using var timeout = TestAssertions.CreateTimeout(60);
        CancellationToken ct = timeout.Token;
        await using UdpEchoTarget echo = UdpEchoTarget.Start(AddressFamily.InterNetworkV6);
        var connector = new UdpFlowConnector();
        await using TestServer host = await TestServer.StartAsync(
            TestConnectors.Throw,
            udpConnector: connector.ConnectAsync,
            listenAddress: IPAddress.IPv6Loopback);
        await using UdpAssociationClient client = await UdpAssociationClient.ConnectAsync(host.EndPoint, ct);
        Assert.Equal(AddressFamily.InterNetworkV6, client.Relay.AddressFamily);
        Assert.Equal((byte)0x04, client.Reply.AddressType);
        Assert.Equal(IPAddress.IPv6Loopback.ToString(), client.Reply.BoundAddress);

        var target = new Socks5Target(0x04, IPAddress.IPv6Loopback.ToString(), echo.EndPoint.Port);
        byte[] payload = TestAssertions.CreatePayload(2048, 5);
        Socks5UdpReply reply = await client.RoundTripAsync(target, payload, ct);
        Assert.Equal(payload, reply.Payload);
        Assert.Equal(1, connector.Calls);
        await client.RoundTripAsync(target, payload[..100], ct);
        Assert.Equal(1, connector.Calls);
    }

    [Fact]
    public async Task SourceAddressAndFirstValidSourcePortArePinned()
    {
        using var timeout = TestAssertions.CreateTimeout(60);
        CancellationToken ct = timeout.Token;
        await using UdpEchoTarget echo = UdpEchoTarget.Start();
        var connector = new UdpFlowConnector();
        await using TestServer host = await TestServer.StartAsync(TestConnectors.Throw, udpConnector: connector.ConnectAsync);
        await using UdpAssociationClient client = await UdpAssociationClient.ConnectAsync(host.EndPoint, ct);
        var target = new Socks5Target(0x01, IPAddress.Loopback.ToString(), echo.EndPoint.Port);
        byte[] payload = TestAssertions.CreatePayload(64, 6);
        byte[] validDatagram = Socks5UdpWire.Ipv4(IPAddress.Loopback, echo.EndPoint.Port, payload);

        using Socket otherPort = CreateUdpSocket(IPAddress.Loopback);
        byte[] fragmented = (byte[])validDatagram.Clone();
        fragmented[2] = 1;
        await Socks5UdpWire.SendDatagramAsync(otherPort, fragmented, client.Relay, ct);
        Assert.Null(await Socks5UdpWire.TryReceiveDatagramAsync(client.Udp, TimeSpan.FromMilliseconds(300), ct));
        Assert.Equal(0, connector.Calls);

        using Socket? otherAddress = TryCreateUdpSocket(IPAddress.Parse("127.0.0.2"));
        if (otherAddress is not null)
        {
            await Socks5UdpWire.SendDatagramAsync(otherAddress, validDatagram, client.Relay, ct);
            Assert.Null(await Socks5UdpWire.TryReceiveDatagramAsync(client.Udp, TimeSpan.FromMilliseconds(300), ct));
            Assert.Equal(0, connector.Calls);
        }

        // Before the first valid request the source port is unknown; FRAG!=0 and a non-peer IP must not pin it.
        await client.SendAsync(fragmented, ct);
        Assert.Null(await Socks5UdpWire.TryReceiveDatagramAsync(client.Udp, TimeSpan.FromMilliseconds(300), ct));
        Assert.Equal(0, connector.Calls);

        Socks5UdpReply echoed = await client.RoundTripAsync(target, payload, ct);
        Assert.Equal(payload, echoed.Payload);
        Assert.Equal(1, connector.Calls);

        await Socks5UdpWire.SendDatagramAsync(otherPort, validDatagram, client.Relay, ct);
        Assert.Null(await Socks5UdpWire.TryReceiveDatagramAsync(client.Udp, TimeSpan.FromMilliseconds(300), ct));
        Assert.Equal(1, connector.Calls);

        if (otherAddress is not null)
        {
            await Socks5UdpWire.SendDatagramAsync(otherAddress, validDatagram, client.Relay, ct);
            Assert.Null(await Socks5UdpWire.TryReceiveDatagramAsync(client.Udp, TimeSpan.FromMilliseconds(300), ct));
            Assert.Equal(1, connector.Calls);
        }

        Socks5UdpReply stillWorking = await client.RoundTripAsync(target, payload, ct);
        Assert.Equal(payload, stillWorking.Payload);
        Assert.Equal(1, connector.Calls);
    }

    [Fact]
    public async Task MalformedHeadersAndFragmentsAreDroppedWithoutKillingAssociation()
    {
        using var timeout = TestAssertions.CreateTimeout(60);
        CancellationToken ct = timeout.Token;
        await using UdpEchoTarget echo = UdpEchoTarget.Start();
        var connector = new UdpFlowConnector();
        await using TestServer host = await TestServer.StartAsync(TestConnectors.Throw, udpConnector: connector.ConnectAsync);
        await using UdpAssociationClient client = await UdpAssociationClient.ConnectAsync(host.EndPoint, ct);
        var target = new Socks5Target(0x01, IPAddress.Loopback.ToString(), echo.EndPoint.Port);
        byte[] payload = TestAssertions.CreatePayload(32, 7);
        byte[] valid = Socks5UdpWire.Ipv4(IPAddress.Loopback, echo.EndPoint.Port, payload);

        byte[] reserved0 = (byte[])valid.Clone();
        reserved0[0] = 1;
        byte[] reserved1 = (byte[])valid.Clone();
        reserved1[1] = 1;
        byte[] fragmented = (byte[])valid.Clone();
        fragmented[2] = 1;
        byte[] unknownType = (byte[])valid.Clone();
        unknownType[3] = 0x02;
        byte[] zeroPort = Socks5UdpWire.Encode(0x01, IPAddress.Loopback.GetAddressBytes(), 0, payload);
        byte[] emptyDomain = Socks5UdpWire.Encode(0x03, new byte[] { 0 }, echo.EndPoint.Port, payload);
        byte[] nulDomain = Socks5UdpWire.Encode(0x03, new byte[] { 1, 0 }, echo.EndPoint.Port, payload);
        byte[] invalidUtf8Domain = Socks5UdpWire.Encode(0x03, new byte[] { 2, 0xC3, 0x28 }, echo.EndPoint.Port, payload);
        byte[] truncatedDomain = Socks5UdpWire.Encode(0x03, new byte[] { 3, (byte)'a' }, echo.EndPoint.Port, ReadOnlyMemory<byte>.Empty);
        byte[][] malformed =
        [
            reserved0,
            reserved1,
            fragmented,
            unknownType,
            valid[..9],
            valid[..4],
            zeroPort,
            emptyDomain,
            nulDomain,
            invalidUtf8Domain,
            truncatedDomain,
            [],
        ];
        foreach (byte[] datagram in malformed)
            await client.SendAsync(datagram, ct);

        Assert.Null(await Socks5UdpWire.TryReceiveDatagramAsync(client.Udp, TimeSpan.FromMilliseconds(500), ct));
        Assert.Equal(0, connector.Calls);

        Socks5UdpReply reply = await client.RoundTripAsync(target, payload, ct);
        Assert.Equal(payload, reply.Payload);
        Assert.Equal(1, connector.Calls);
    }

    [Fact]
    public async Task FlowOpenFailureIsDroppedAndAssociationContinues()
    {
        using var timeout = TestAssertions.CreateTimeout(60);
        CancellationToken ct = timeout.Token;
        await using UdpEchoTarget echo = UdpEchoTarget.Start();
        var connector = new UdpFlowConnector();
        await using TestServer host = await TestServer.StartAsync(TestConnectors.Throw, udpConnector: connector.ConnectAsync);
        await using UdpAssociationClient client = await UdpAssociationClient.ConnectAsync(host.EndPoint, ct);

        var failing = new Socks5Target(0x03, "open-fail.invalid", 53);
        byte[] request = Socks5UdpWire.Domain(failing.Host, failing.Port, new byte[] { 1, 2, 3 });
        await client.SendAsync(request, ct);
        Assert.Null(await Socks5UdpWire.TryReceiveDatagramAsync(client.Udp, TimeSpan.FromMilliseconds(400), ct));
        Assert.Equal(0, connector.Calls);

        var target = new Socks5Target(0x01, IPAddress.Loopback.ToString(), echo.EndPoint.Port);
        byte[] payload = TestAssertions.CreatePayload(16, 8);
        Socks5UdpReply reply = await client.RoundTripAsync(target, payload, ct);
        Assert.Equal(payload, reply.Payload);
        Assert.Equal(1, connector.Calls);
    }

    [Fact]
    public async Task FlowCacheIsBoundedAndEvictsLeastRecentlyUsedDestination()
    {
        using var timeout = TestAssertions.CreateTimeout(60);
        CancellationToken ct = timeout.Token;
        await using UdpEchoTarget echoA = UdpEchoTarget.Start();
        await using UdpEchoTarget echoB = UdpEchoTarget.Start();
        await using UdpEchoTarget echoC = UdpEchoTarget.Start();
        var connector = new UdpFlowConnector();
        await using TestServer host = await TestServer.StartAsync(
            TestConnectors.Throw,
            udpConnector: connector.ConnectAsync,
            udpMaxFlows: 2);
        await using UdpAssociationClient client = await UdpAssociationClient.ConnectAsync(host.EndPoint, ct);
        var a = new Socks5Target(0x01, IPAddress.Loopback.ToString(), echoA.EndPoint.Port);
        var b = new Socks5Target(0x01, IPAddress.Loopback.ToString(), echoB.EndPoint.Port);
        var c = new Socks5Target(0x01, IPAddress.Loopback.ToString(), echoC.EndPoint.Port);

        await client.RoundTripAsync(a, new byte[] { 1 }, ct);
        await client.RoundTripAsync(b, new byte[] { 2 }, ct);
        await client.RoundTripAsync(a, new byte[] { 3 }, ct);
        Assert.Equal(1, connector.Opens(a.Host, a.Port));
        Assert.Equal(1, connector.Opens(b.Host, b.Port));
        Assert.Equal(0, connector.Disposals(b.Host, b.Port));

        Socks5UdpReply cReply = await client.RoundTripAsync(c, new byte[] { 4 }, ct);
        Assert.Equal(new byte[] { 4 }, cReply.Payload);
        Assert.Equal(1, connector.Opens(c.Host, c.Port));
        Assert.Equal(1, connector.Disposals(b.Host, b.Port));
        Assert.Equal(0, connector.Disposals(a.Host, a.Port));
        Assert.Equal(3, connector.Calls);

        await client.RoundTripAsync(b, new byte[] { 5 }, ct);
        Assert.Equal(2, connector.Opens(b.Host, b.Port));
        Assert.Equal(1, connector.Disposals(a.Host, a.Port));
        Assert.Equal(0, connector.Disposals(c.Host, c.Port));
        Assert.Equal(4, connector.Calls);

        Socks5UdpReply aAgain = await client.RoundTripAsync(a, new byte[] { 6 }, ct);
        Assert.Equal(new byte[] { 6 }, aAgain.Payload);
        Assert.Equal(2, connector.Opens(a.Host, a.Port));
        Assert.Equal(1, connector.Disposals(c.Host, c.Port));
        Assert.Equal(5, connector.Calls);
    }

    [Fact]
    public async Task IdleFlowIsEvictedWhileControlSessionRemainsUsable()
    {
        using var timeout = TestAssertions.CreateTimeout(60);
        CancellationToken ct = timeout.Token;
        await using UdpEchoTarget echo = UdpEchoTarget.Start();
        var connector = new UdpFlowConnector();
        await using TestServer host = await TestServer.StartAsync(
            TestConnectors.Throw,
            udpConnector: connector.ConnectAsync,
            udpFlowIdleTimeout: TimeSpan.FromMilliseconds(150));
        await using UdpAssociationClient client = await UdpAssociationClient.ConnectAsync(host.EndPoint, ct);
        var target = new Socks5Target(0x01, IPAddress.Loopback.ToString(), echo.EndPoint.Port);

        Socks5UdpReply first = await client.RoundTripAsync(target, new byte[] { 10, 11 }, ct);
        Assert.Equal(new byte[] { 10, 11 }, first.Payload);
        Assert.Equal(1, connector.Calls);
        await WaitUntilAsync(() => connector.Disposals(target.Host, target.Port) == 1, TimeSpan.FromSeconds(5), ct);

        Socks5UdpReply second = await client.RoundTripAsync(target, new byte[] { 12, 13 }, ct);
        Assert.Equal(new byte[] { 12, 13 }, second.Payload);
        Assert.Equal(2, connector.Calls);
        Assert.Equal(2, connector.Opens(target.Host, target.Port));
    }

    [Fact]
    public async Task ClosingControlConnectionTearsDownRelaySocketAndFlows()
    {
        using var timeout = TestAssertions.CreateTimeout(60);
        CancellationToken ct = timeout.Token;
        await using UdpEchoTarget echo = UdpEchoTarget.Start();
        var connector = new UdpFlowConnector();
        await using TestServer host = await TestServer.StartAsync(TestConnectors.Throw, udpConnector: connector.ConnectAsync);
        await using UdpAssociationClient client = await UdpAssociationClient.ConnectAsync(host.EndPoint, ct);
        var target = new Socks5Target(0x01, IPAddress.Loopback.ToString(), echo.EndPoint.Port);
        await client.RoundTripAsync(target, new byte[] { 1, 2, 3, 4 }, ct);
        Assert.Single(connector.Flows);

        await client.Control.DisposeAsync();
        await WaitUntilAsync(() => connector.Disposals(target.Host, target.Port) == 1, TimeSpan.FromSeconds(5), ct);
        byte[] late = Socks5UdpWire.Ipv4(IPAddress.Loopback, echo.EndPoint.Port, new byte[] { 5, 6 });
        await client.SendAsync(late, ct);
        Assert.Null(await Socks5UdpWire.TryReceiveDatagramAsync(client.Udp, TimeSpan.FromMilliseconds(300), ct));
    }

    [Fact]
    public async Task DisposingServerTearsDownActiveUdpAssociationAndFlows()
    {
        using var timeout = TestAssertions.CreateTimeout(60);
        CancellationToken ct = timeout.Token;
        await using UdpEchoTarget echo = UdpEchoTarget.Start();
        var connector = new UdpFlowConnector();
        TestServer host = await TestServer.StartAsync(TestConnectors.Throw, udpConnector: connector.ConnectAsync);
        await using UdpAssociationClient client = await UdpAssociationClient.ConnectAsync(host.EndPoint, ct);
        var target = new Socks5Target(0x01, IPAddress.Loopback.ToString(), echo.EndPoint.Port);
        await client.RoundTripAsync(target, new byte[] { 7, 8, 9 }, ct);
        Assert.Single(connector.Flows);

        await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(1, connector.Disposals(target.Host, target.Port));
        byte[] late = Socks5UdpWire.Ipv4(IPAddress.Loopback, echo.EndPoint.Port, new byte[] { 10 });
        await client.SendAsync(late, ct);
        Assert.Null(await Socks5UdpWire.TryReceiveDatagramAsync(client.Udp, TimeSpan.FromMilliseconds(300), ct));
    }

    [Fact]
    public async Task MixedListenerForwardsUdpAssociateThroughConfiguredConnector()
    {
        using var timeout = TestAssertions.CreateTimeout(60);
        CancellationToken ct = timeout.Token;
        await using UdpEchoTarget echo = UdpEchoTarget.Start();
        var connector = new UdpFlowConnector();
        await using MixedTestServer host = await MixedTestServer.StartAsync(
            TestConnectors.Throw,
            udpConnector: connector.ConnectAsync);
        await using Socks5TestClient control = await Socks5TestClient.ConnectAsync(host.EndPoint, ct);
        byte[] greeting = await control.GreetAsync(new byte[] { 0x00 }, ct);
        Assert.Equal(new byte[] { 0x05, 0x00 }, greeting);
        Socks5Reply reply = await control.RequestAsync(new byte[] { 0x05, 0x03, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, ct);
        Assert.Equal(0x00, reply.ReplyCode);
        var relay = new IPEndPoint(IPAddress.Parse(reply.BoundAddress), reply.BoundPort);
        using Socket udp = CreateUdpSocket(IPAddress.Loopback);
        byte[] payload = TestAssertions.CreatePayload(100, 9);
        byte[] request = Socks5UdpWire.Ipv4(IPAddress.Loopback, echo.EndPoint.Port, payload);
        await Socks5UdpWire.SendDatagramAsync(udp, request, relay, ct);
        byte[] response = await Socks5UdpWire.ReceiveDatagramAsync(udp, ct);
        Socks5UdpReply udpReply = Socks5UdpWire.Parse(response);
        Assert.Equal(payload, udpReply.Payload);
        Assert.Equal(1, connector.Calls);
    }

    [Fact]
    public async Task AuthenticatedMixedListenerRequiresCredentialsBeforeUdpAssociate()
    {
        using var timeout = TestAssertions.CreateTimeout(60);
        CancellationToken ct = timeout.Token;
        await using UdpEchoTarget echo = UdpEchoTarget.Start();
        var connector = new UdpFlowConnector();
        await using MixedTestServer host = await MixedTestServer.StartAsync(
            TestConnectors.Throw,
            proxyUsername: "alice",
            proxyPassphrase: "correct horse",
            udpConnector: connector.ConnectAsync);
        await using (Socks5TestClient unauthenticated = await Socks5TestClient.ConnectAsync(host.EndPoint, ct))
        {
            Assert.Equal(new byte[] { 0x05, 0xFF }, await unauthenticated.GreetAsync(new byte[] { 0x00 }, ct));
            var closed = new byte[1];
            Assert.Equal(0, await unauthenticated.ReceiveAsync(closed, ct));
            Assert.Equal(0, connector.Calls);
        }

        await using UdpAssociationClient client = await UdpAssociationClient.ConnectAsync(
            host.EndPoint,
            ct,
            proxyUsername: "alice",
            proxyPassphrase: "correct horse");
        var target = new Socks5Target(0x01, IPAddress.Loopback.ToString(), echo.EndPoint.Port);
        byte[] payload = TestAssertions.CreatePayload(256, 12);
        Socks5UdpReply reply = await client.RoundTripAsync(target, payload, ct);
        Assert.Equal(payload, reply.Payload);
        Assert.Equal(1, connector.Calls);
    }

    [Fact]
    public async Task UdpAssociateWithoutConfiguredConnectorAndBindRemainRefused()
    {
        using var timeout = TestAssertions.CreateTimeout(30);
        CancellationToken ct = timeout.Token;
        await using TestServer host = await TestServer.StartAsync(TestConnectors.Throw);
        await using Socks5TestClient client = await Socks5TestClient.ConnectAsync(host.EndPoint, ct);
        byte[] greeting = await client.GreetAsync(new byte[] { 0x00 }, ct);
        Assert.Equal(new byte[] { 0x05, 0x00 }, greeting);
        Socks5Reply udpReply = await client.RequestAsync(new byte[] { 0x05, 0x03, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, ct);
        Assert.Equal(0x07, udpReply.ReplyCode);
        await using Socks5TestClient bindClient = await Socks5TestClient.ConnectAsync(host.EndPoint, ct);
        byte[] bindGreeting = await bindClient.GreetAsync(new byte[] { 0x00 }, ct);
        Assert.Equal(new byte[] { 0x05, 0x00 }, bindGreeting);
        Socks5Reply bindReply = await bindClient.RequestAsync(Socks5Wire.Ipv4Request(0x02, IPAddress.Loopback, 80), ct);
        Assert.Equal(0x07, bindReply.ReplyCode);
    }

    [Fact]
    public async Task ServerValidatesUdpLimitsAndSupportsInfiniteFlowIdleTimeout()
    {
        var invalidCount = new Socks5Server(new IPEndPoint(IPAddress.Loopback, 0), TestConnectors.Throw)
        {
            UdpMaxFlowsPerAssociation = 0,
        };
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => invalidCount.StartAsync());
        await invalidCount.DisposeAsync();

        var invalidTimeout = new Socks5Server(new IPEndPoint(IPAddress.Loopback, 0), TestConnectors.Throw)
        {
            UdpFlowIdleTimeout = TimeSpan.FromMilliseconds(9),
        };
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => invalidTimeout.StartAsync());
        await invalidTimeout.DisposeAsync();

        await using var valid = new Socks5Server(new IPEndPoint(IPAddress.Loopback, 0), TestConnectors.Throw)
        {
            UdpMaxFlowsPerAssociation = 1,
            UdpFlowIdleTimeout = Timeout.InfiniteTimeSpan,
        };
        await valid.StartAsync();
    }

    private static Socket CreateUdpSocket(IPAddress address)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.Bind(new IPEndPoint(address, 0));
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static Socket? TryCreateUdpSocket(IPAddress address)
    {
        try
        {
            return CreateUdpSocket(address);
        }
        catch (SocketException)
        {
            return null;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, CancellationToken ct)
    {
        long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (!condition())
        {
            if (Environment.TickCount64 >= deadline)
                throw new TimeoutException("The UDP association condition was not reached in time.");
            await Task.Delay(25, ct).ConfigureAwait(false);
        }
    }
}
