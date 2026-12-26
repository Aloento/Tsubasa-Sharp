using System.Text;
using TsubasaSharp.Client.Relay;
using TsubasaSharp.Dns;
using TsubasaSharp.Protocol;
using TsubasaSharp.Rules;
using TsubasaSharp.Routing;

namespace TsubasaSharp.Tun.Runtime.Tests;

public sealed class TunDataPlaneFakeIpUdpTests
{
    private static readonly byte[] Psk = RelayTestData.NewPsk();
    private const string HostName = "localhost";

    private static RuleEngine CompileRules(string source)
    {
        RuleCompileResult result = RuleEngine.Compile(source);
        Assert.True(result.Success, "Rule compile failed: " + string.Join(" | ", result.Diagnostics.Select(static d => d.ToString())));
        return result.Engine!;
    }

    // OPEN retries reuse one flow until its ACK arrives, so repeated attempts are valid; every attempt must name the intended target.
    private static void AssertOnlyOpenTarget(UdpTestRelay relay, string host, int port)
    {
        Assert.Equal((host, port), Assert.Single(relay.UdpOpenTargets.Distinct()));
    }

    private static async Task<UpstreamDatagram> ReceiveTestAsync(RelayProxyUdpTransport transport, int timeoutMs = 5000)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(timeoutMs));
        UpstreamDatagram? datagram = await transport.ReceiveAsync(timeout.Token);
        Assert.True(datagram.HasValue, "Expected a relay UDP reply within the timeout");
        return datagram.GetValueOrDefault();
    }

    private static FakeIpAllocator NewAllocator(FakeClock clock, out IPAddress fakeIp, TimeSpan? ttl = null)
    {
        var allocator = new FakeIpAllocator(new FakeIpOptions
        {
            Ttl = ttl ?? TimeSpan.FromSeconds(30),
            GracePeriod = TimeSpan.Zero,
            MaxEntries = 8,
        }, () => clock.NowMilliseconds);
        using (FakeIpLease seed = allocator.Acquire(HostName))
        {
            fakeIp = seed.Address;
        }
        return allocator;
    }

    [Fact]
    public async Task RelayProxyUdpTransport_FakeIpDestination_OpensRelayWithOriginalHostname_AndPinsLease()
    {
        var clock = new FakeClock();
        FakeIpAllocator allocator = NewAllocator(clock, out IPAddress fakeIp);
        Assert.Equal(0, allocator.ReferenceCount(HostName));
        var lookup = new FakeIpDomainLookup(allocator);
        await using var echo = new DualLoopbackUdpEchoServer();
        await using var relay = new UdpTestRelay();
        RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, Psk);
        await using var transport = new RelayProxyUdpTransport(client, new RelayProxyUdpTransportOptions
        {
            OpenTimeout = TimeSpan.FromSeconds(5),
            FakeIpLookup = lookup,
        });
        var remote = new DatagramEndpoint(IpAddress.Parse(fakeIp.ToString()), echo.Port);

        await transport.SendAsync(51001, remote, Encoding.UTF8.GetBytes("host-one"));
        UpstreamDatagram first = await ReceiveTestAsync(transport);
        Assert.Equal(51001, first.LocalPort);
        Assert.Equal(remote, first.Remote);
        Assert.Equal(DatagramStatus.Data, first.Status);
        Assert.Equal("host-one", Encoding.UTF8.GetString(first.Payload.Span));
        AssertOnlyOpenTarget(relay, HostName, echo.Port);
        Assert.DoesNotContain(relay.UdpOpenTargets, target => target.Host == fakeIp.ToString());
        Assert.Equal(1, allocator.ReferenceCount(HostName));
        Assert.Equal(1, transport.GetSnapshot().FakeIpHostBindings);
        Assert.Equal(1, transport.GetSnapshot().ActiveFlows);

        // The lease pins the mapping across the DNS TTL while the UDP binding is alive.
        clock.AdvanceMs(60_000);
        Assert.True(allocator.TryGetDomain(fakeIp, out string pinnedDomain));
        Assert.Equal(HostName, pinnedDomain);
        Assert.Equal(1, allocator.ReferenceCount(HostName));

        await transport.SendAsync(51001, remote, Encoding.UTF8.GetBytes("host-two"));
        UpstreamDatagram second = await ReceiveTestAsync(transport);
        Assert.Equal("host-two", Encoding.UTF8.GetString(second.Payload.Span));
        AssertOnlyOpenTarget(relay, HostName, echo.Port);
        Assert.Equal(1, transport.GetSnapshot().FlowsOpened);
        Assert.Equal(2, echo.Received);

        // Binding identity is still the exact remote endpoint, not the recovered hostname.
        var otherRemote = new DatagramEndpoint(remote.Address, remote.Port == 9 ? 10 : 9);
        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await transport.SendAsync(51001, otherRemote, Encoding.UTF8.GetBytes("conflict")));
        Assert.Equal(1, allocator.ReferenceCount(HostName));
        Assert.Equal(1, transport.GetSnapshot().SendFailures);

        // Explicit release closes the relay flow and drops the fake-IP lease immediately.
        transport.Release(51001);
        await TestWait.UntilAsync(() => transport.GetSnapshot().ActiveFlows == 0, "explicit release to close the relay UDP flow");
        Assert.Equal(0, allocator.ReferenceCount(HostName));
        Assert.Equal(1, transport.GetSnapshot().FlowsClosed);
        transport.Release(51001);
        Assert.Equal(0, allocator.ReferenceCount(HostName));

        await transport.DisposeAsync();
        Assert.Equal(0, allocator.ReferenceCount(HostName));
        Assert.Equal(0, transport.GetSnapshot().ActiveFlows);
        Assert.Equal(0, allocator.Count);
    }

    [Fact]
    public async Task RelayProxyUdpTransport_LiteralRemote_WithFakeIpLookup_SendsLiteralAddress_AndAcquiresNoLease()
    {
        var clock = new FakeClock();
        var allocator = new FakeIpAllocator(new FakeIpOptions
        {
            Ttl = TimeSpan.FromMinutes(1),
            GracePeriod = TimeSpan.Zero,
        }, () => clock.NowMilliseconds);
        IPAddress unrelatedAddress;
        using (FakeIpLease seed = allocator.Acquire("unrelated.example.test"))
        {
            unrelatedAddress = seed.Address;
        }
        Assert.Equal(0, allocator.ReferenceCount("unrelated.example.test"));
        Assert.True(allocator.TryGetAddress("unrelated.example.test", out IPAddress found));
        Assert.Equal(unrelatedAddress, found);
        var lookup = new FakeIpDomainLookup(allocator);
        await using var echo = new LoopbackUdpEchoServer();
        await using var relay = new UdpTestRelay();
        RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, Psk);
        await using var transport = new RelayProxyUdpTransport(client, new RelayProxyUdpTransportOptions
        {
            OpenTimeout = TimeSpan.FromSeconds(5),
            FakeIpLookup = lookup,
        });
        var remote = new DatagramEndpoint(IpAddress.IPv4Loopback, echo.Port);

        await transport.SendAsync(51002, remote, Encoding.UTF8.GetBytes("literal"));
        UpstreamDatagram reply = await ReceiveTestAsync(transport);
        Assert.Equal("literal", Encoding.UTF8.GetString(reply.Payload.Span));
        AssertOnlyOpenTarget(relay, IPAddress.Loopback.ToString(), echo.Port);
        Assert.Equal(0, allocator.ReferenceCount("unrelated.example.test"));
        Assert.Equal(0, transport.GetSnapshot().FakeIpHostBindings);
        Assert.Equal(1, transport.GetSnapshot().ActiveFlows);

        await transport.DisposeAsync();
        Assert.Equal(0, allocator.ReferenceCount("unrelated.example.test"));
        Assert.Equal(0, transport.GetSnapshot().ActiveFlows);
    }

    [Fact]
    public async Task RelayProxyUdpTransport_FakeIpDestination_OpenTimeout_ReleasesLease_AndRetryUsesHostname()
    {
        var clock = new FakeClock();
        FakeIpAllocator allocator = NewAllocator(clock, out IPAddress fakeIp, TimeSpan.FromMinutes(1));
        var lookup = new FakeIpDomainLookup(allocator);
        await using var echo = new DualLoopbackUdpEchoServer();
        await using var relay = new UdpTestRelay(dropUdpOpens: true);
        RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, Psk);
        await using var transport = new RelayProxyUdpTransport(client, new RelayProxyUdpTransportOptions
        {
            OpenTimeout = TimeSpan.FromMilliseconds(300),
            FakeIpLookup = lookup,
        });
        var remote = new DatagramEndpoint(IpAddress.Parse(fakeIp.ToString()), echo.Port);

        await Assert.ThrowsAsync<TimeoutException>(
            async () => await transport.SendAsync(51003, remote, Encoding.UTF8.GetBytes("timeout")));
        RelayProxyUdpTransportSnapshot failed = transport.GetSnapshot();
        Assert.Equal(0, failed.ActiveFlows);
        Assert.Equal(0, failed.FlowsOpened);
        Assert.Equal(1, failed.OpenFailures);
        Assert.Equal(1, failed.SendFailures);
        Assert.Equal(1, failed.FakeIpHostBindings);
        Assert.Equal(0, allocator.ReferenceCount(HostName));
        Assert.NotEmpty(relay.UdpOpenTargets);
        Assert.All(relay.UdpOpenTargets, target => Assert.Equal((HostName, echo.Port), target));
        Assert.Equal(0, echo.Received);

        relay.DropUdpOpens = false;
        await transport.SendAsync(51003, remote, Encoding.UTF8.GetBytes("retry"));
        UpstreamDatagram reply = await ReceiveTestAsync(transport);
        Assert.Equal("retry", Encoding.UTF8.GetString(reply.Payload.Span));
        Assert.Equal(1, transport.GetSnapshot().ActiveFlows);
        Assert.Equal(1, transport.GetSnapshot().OpenFailures);
        Assert.Equal(1, transport.GetSnapshot().FlowsOpened);
        Assert.Equal(1, allocator.ReferenceCount(HostName));
        Assert.True(relay.UdpOpenTargets.Length >= 2, "The timed-out attempt and the retry should both have sent OPEN.");
        Assert.All(relay.UdpOpenTargets, target => Assert.Equal((HostName, echo.Port), target));

        await transport.DisposeAsync();
        Assert.Equal(0, allocator.ReferenceCount(HostName));
    }

    [Fact]
    public async Task RelayProxyUdpTransport_FakeIpDestination_OpenError_ReleasesLease_AndReportsHostname()
    {
        var clock = new FakeClock();
        FakeIpAllocator allocator = NewAllocator(clock, out IPAddress fakeIp, TimeSpan.FromMinutes(1));
        var lookup = new FakeIpDomainLookup(allocator);
        await using var echo = new DualLoopbackUdpEchoServer();
        await using var relay = new UdpTestRelay(allowLoopbackTargets: false);
        RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, Psk);
        await using var transport = new RelayProxyUdpTransport(client, new RelayProxyUdpTransportOptions
        {
            OpenTimeout = TimeSpan.FromSeconds(5),
            FakeIpLookup = lookup,
        });
        var remote = new DatagramEndpoint(IpAddress.Parse(fakeIp.ToString()), echo.Port);

        RelayUdpOpenException error = await Assert.ThrowsAsync<RelayUdpOpenException>(
            async () => await transport.SendAsync(51004, remote, Encoding.UTF8.GetBytes("denied")));
        Assert.Equal(RelayDatagramOpenError.TargetNotAllowed, error.Error);
        Assert.Equal(HostName, error.TargetHost);
        Assert.Equal(echo.Port, error.TargetPort);
        RelayProxyUdpTransportSnapshot failed = transport.GetSnapshot();
        Assert.Equal(0, failed.ActiveFlows);
        Assert.Equal(0, failed.FlowsOpened);
        Assert.Equal(1, failed.OpenFailures);
        Assert.Equal(1, failed.SendFailures);
        Assert.Equal(0, failed.FakeIpLookupFailures);
        Assert.Equal(0, allocator.ReferenceCount(HostName));
        AssertOnlyOpenTarget(relay, HostName, echo.Port);
        Assert.Equal(0, echo.Received);

        await transport.DisposeAsync();
        Assert.Equal(0, allocator.ReferenceCount(HostName));
    }

    [Fact]
    public async Task RelayProxyUdpTransport_FakeIpDestination_FlowLimitAndBindingIdentity_PreserveLease()
    {
        var clock = new FakeClock();
        FakeIpAllocator allocator = NewAllocator(clock, out IPAddress fakeIp, TimeSpan.FromMinutes(1));
        var lookup = new FakeIpDomainLookup(allocator);
        await using var echo = new DualLoopbackUdpEchoServer();
        await using var relay = new UdpTestRelay();
        RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, Psk);
        await using var transport = new RelayProxyUdpTransport(client, new RelayProxyUdpTransportOptions
        {
            MaxFlows = 1,
            OpenTimeout = TimeSpan.FromSeconds(5),
            FakeIpLookup = lookup,
        });
        var remote = new DatagramEndpoint(IpAddress.Parse(fakeIp.ToString()), echo.Port);

        await transport.SendAsync(51005, remote, Encoding.UTF8.GetBytes("one"));
        UpstreamDatagram first = await ReceiveTestAsync(transport);
        Assert.Equal("one", Encoding.UTF8.GetString(first.Payload.Span));
        Assert.Equal(1, allocator.ReferenceCount(HostName));

        InvalidOperationException limit = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await transport.SendAsync(51006, remote, Encoding.UTF8.GetBytes("limit")));
        Assert.Contains("limit", limit.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, transport.GetSnapshot().FlowsRejected);
        Assert.Equal(1, transport.GetSnapshot().SendFailures);
        Assert.Equal(1, allocator.ReferenceCount(HostName));
        AssertOnlyOpenTarget(relay, HostName, echo.Port);

        var otherRemote = new DatagramEndpoint(remote.Address, remote.Port == 9 ? 10 : 9);
        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await transport.SendAsync(51005, otherRemote, Encoding.UTF8.GetBytes("conflict")));
        Assert.Equal(2, transport.GetSnapshot().SendFailures);
        Assert.Equal(1, allocator.ReferenceCount(HostName));
        AssertOnlyOpenTarget(relay, HostName, echo.Port);

        await transport.SendAsync(51005, remote, Encoding.UTF8.GetBytes("still"));
        UpstreamDatagram second = await ReceiveTestAsync(transport);
        Assert.Equal("still", Encoding.UTF8.GetString(second.Payload.Span));
        Assert.Equal(1, allocator.ReferenceCount(HostName));

        await transport.DisposeAsync();
        Assert.Equal(0, allocator.ReferenceCount(HostName));
        Assert.Equal(0, transport.GetSnapshot().ActiveFlows);
    }

    [Fact]
    public async Task RelayProxyUdpTransport_FakeIpDestination_RemoteIdleClose_ReleasesLease_AndReopensWithHostname()
    {
        var clock = new FakeClock();
        FakeIpAllocator allocator = NewAllocator(clock, out IPAddress fakeIp, TimeSpan.FromMinutes(5));
        var lookup = new FakeIpDomainLookup(allocator);
        await using var echo = new DualLoopbackUdpEchoServer();
        await using var relay = new UdpTestRelay(flowIdleTimeout: TimeSpan.FromMilliseconds(250));
        RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, Psk);
        await using var transport = new RelayProxyUdpTransport(client, new RelayProxyUdpTransportOptions
        {
            OpenTimeout = TimeSpan.FromSeconds(5),
            FakeIpLookup = lookup,
        });
        var remote = new DatagramEndpoint(IpAddress.Parse(fakeIp.ToString()), echo.Port);

        await transport.SendAsync(51007, remote, Encoding.UTF8.GetBytes("idle-one"));
        UpstreamDatagram first = await ReceiveTestAsync(transport);
        Assert.Equal("idle-one", Encoding.UTF8.GetString(first.Payload.Span));
        Assert.Equal(1, allocator.ReferenceCount(HostName));
        await TestWait.UntilAsync(
            () => transport.GetSnapshot().ActiveFlows == 0 && relay.UdpSnapshot.ActiveFlows == 0,
            "the relay idle timeout to close the UDP flow and release the binding lease");
        Assert.Equal(0, allocator.ReferenceCount(HostName));
        Assert.Equal(1, transport.GetSnapshot().FlowsClosed);

        await transport.SendAsync(51007, remote, Encoding.UTF8.GetBytes("idle-two"));
        UpstreamDatagram second = await ReceiveTestAsync(transport);
        Assert.Equal("idle-two", Encoding.UTF8.GetString(second.Payload.Span));
        Assert.Equal(2, transport.GetSnapshot().FlowsOpened);
        Assert.True(relay.UdpOpenTargets.Length >= 2, "The two flows should each have sent OPEN.");
        Assert.All(relay.UdpOpenTargets, target => Assert.Equal((HostName, echo.Port), target));
        Assert.Equal(1, allocator.ReferenceCount(HostName));

        await transport.DisposeAsync();
        Assert.Equal(0, allocator.ReferenceCount(HostName));
    }

    [Fact]
    public async Task RelayProxyUdpTransport_FakeIpLookupException_FailsClosed_WithoutOpeningRelay()
    {
        await using var relay = new UdpTestRelay();
        RelayStreamClient client = await RelayStreamClient.ConnectAsync(relay.EndPoint, Psk);
        var lookup = new ThrowingFakeIpLookup();
        await using var transport = new RelayProxyUdpTransport(client, new RelayProxyUdpTransportOptions
        {
            OpenTimeout = TimeSpan.FromSeconds(5),
            FakeIpLookup = lookup,
        });
        var remote = new DatagramEndpoint(IpAddress.Parse("198.18.77.77"), 9999);

        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await transport.SendAsync(51008, remote, new byte[] { 1, 2, 3 }));
        RelayProxyUdpTransportSnapshot state = transport.GetSnapshot();
        Assert.Equal(1, lookup.Calls);
        Assert.Equal(0, state.ActiveFlows);
        Assert.Equal(0, state.FlowsOpened);
        Assert.Equal(1, state.SendFailures);
        Assert.Equal(1, state.FakeIpLookupFailures);
        Assert.Empty(relay.UdpOpenTargets);

        await transport.DisposeAsync();
        Assert.Equal(0, transport.GetSnapshot().ActiveFlows);
        Assert.Empty(relay.UdpOpenTargets);
    }

    [Fact]
    public async Task Pipeline_UdpProxy_FakeIpDestination_AutoAttachesLookup_AndOpensRelayWithHostname()
    {
        var resolver = new DnsResolver(new DnsResolverOptions
        {
            FakeIpEnabled = true,
            DefaultPolicyAction = DnsPolicyAction.Proxy,
            MaxQueryLogEntries = 0,
        });
        await using var echo = new DualLoopbackUdpEchoServer();
        await using var relay = new UdpTestRelay();
        var transport = RelayProxyUdpTransport.FromRelayClient(
            async ct => await RelayStreamClient.ConnectAsync(
                relay.EndPoint,
                Psk,
                options: new RelayStreamClientOptions { UdpOptions = new RelayUdpOptions { OpenTimeout = TimeSpan.FromSeconds(5) } },
                ct: ct),
            new RelayProxyUdpTransportOptions { OpenTimeout = TimeSpan.FromSeconds(5) });
        var device = new FakeTunDevice();
        RuleEngine engine = CompileRules(
            "GROUP proxy type=manual nodes=node-a selected=node-a\n" +
            "RULE IP-CIDR,198.18.0.0/16,PROXY(proxy),no-resolve\n" +
            "RULE MATCH,REJECT");
        await using var plane = new TunDataPlane(new TunDataPlaneOptions
        {
            Device = device,
            RuleEngine = engine,
            DnsResolver = resolver,
            ProxyUdpTransport = transport,
            EnableDirectUdpTransport = false,
            EnableDirectTcp = false,
        });
        await plane.StartAsync();

        byte[] query = DnsCodec.Serialize(DnsMessage.CreateQuery(HostName, DnsType.A, id: 0x3344));
        device.Enqueue(Packets.Udp(Packets.Client, 53002, Packets.DnsServer, 53, query));
        UdpObservation dnsReply = await TestWire.ReadUdpAsync(device, o => o.Udp.SourcePort == 53 && o.Udp.DestinationPort == 53002);
        DnsMessage answer = DnsCodec.Parse(dnsReply.Payload);
        Assert.Equal(DnsRCode.NoError, answer.RCode);
        IPAddress fakeIp = Assert.Single(answer.GetAddresses(DnsType.A));
        Assert.Equal(198, fakeIp.GetAddressBytes()[0]);
        Assert.Equal(18, fakeIp.GetAddressBytes()[1]);
        Assert.Equal(0, resolver.Allocator.ReferenceCount(HostName));
        await TestWait.UntilAsync(() => plane.GetSnapshot().Pipeline.DnsReplied == 1, "the fake-IP DNS reply through the pipeline");

        IpAddress fakeDestination = IpAddress.Parse(fakeIp.ToString());
        byte[] payload = Encoding.UTF8.GetBytes("pipeline fake-ip udp");
        device.Enqueue(Packets.Udp(Packets.Client, 51009, fakeDestination, echo.Port, payload));
        await TestWait.UntilAsync(() => transport.GetSnapshot().SendSuccesses >= 1, "the UDP NAT to send through the relay UDP transport");
        UdpObservation reply = await TestWire.ReadUdpAsync(device, o => o.Udp.SourcePort == echo.Port && o.Udp.DestinationPort == 51009);
        Assert.Equal(payload, reply.Payload);
        Assert.Equal(fakeDestination, reply.Ip.Source);
        Assert.Equal(Packets.Client, reply.Ip.Destination);
        AssertOnlyOpenTarget(relay, HostName, echo.Port);
        Assert.DoesNotContain(relay.UdpOpenTargets, target => target.Host == fakeIp.ToString());
        Assert.Equal(1, resolver.Allocator.ReferenceCount(HostName));
        Assert.Equal(1, transport.GetSnapshot().FakeIpHostBindings);

        await TestWait.UntilAsync(() => plane.GetSnapshot().Pipeline.UdpForwarded >= 1, "the proxy UDP forwarded counter");
        TunDataPlaneSnapshot state = plane.GetSnapshot();
        Assert.Equal(0, state.Pipeline.NoTransport);
        Assert.Equal(0, state.Pipeline.Dropped);
        Assert.Equal(0, state.Pipeline.RouteRejected);
        Assert.Equal(0, state.RunFailures);
        Assert.Equal(1, echo.Received);

        device.Close();
        await plane.Completion.WithTimeout(what: "fake-IP UDP proxy data plane completion");
        await plane.DisposeAsync();
        RelayProxyUdpTransportSnapshot closed = transport.GetSnapshot();
        Assert.Equal(0, closed.ActiveFlows);
        Assert.Equal(closed.FlowsOpened, closed.FlowsClosed);
        Assert.Equal(1, closed.FlowsOpened);
        Assert.Equal(0, closed.SendFailures);
        Assert.Equal(0, closed.ReceiveErrors);
        Assert.Equal(0, resolver.Allocator.ReferenceCount(HostName));
        Assert.Equal(0, plane.GetSnapshot().CleanupFailures);
    }

    private sealed class ThrowingFakeIpLookup : IFakeIpDomainLookup
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        public bool TryGetDomain(IpAddress address, out string domain)
        {
            Interlocked.Increment(ref _calls);
            domain = string.Empty;
            throw new InvalidOperationException("simulated fake-IP lookup failure");
        }
    }
}

/// <summary>Loopback UDP echo bound on 127.0.0.1 and ::1 on one port, so a relay-side resolution of "localhost" reaches it on either address family.</summary>
internal sealed class DualLoopbackUdpEchoServer : IAsyncDisposable
{
    private readonly UdpClient _ipv4;
    private readonly UdpClient? _ipv6;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private readonly object _disposeGate = new();
    private Task? _disposeTask;
    private int _received;

    public DualLoopbackUdpEchoServer()
    {
        UdpClient? ipv4 = null;
        UdpClient? ipv6 = null;
        int port = 0;
        for (int attempt = 0; attempt < 16 && ipv4 is null; attempt++)
        {
            var candidate4 = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            int candidatePort = ((IPEndPoint)candidate4.Client.LocalEndPoint!).Port;
            try
            {
                var candidate6 = new UdpClient(new IPEndPoint(IPAddress.IPv6Loopback, candidatePort));
                ipv4 = candidate4;
                ipv6 = candidate6;
                port = candidatePort;
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressFamilyNotSupported or SocketError.ProtocolNotSupported or SocketError.OperationNotSupported)
            {
                candidate4.Dispose();
                break;
            }
            catch (SocketException)
            {
                candidate4.Dispose();
            }
        }
        if (ipv4 is null)
        {
            ipv4 = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            port = ((IPEndPoint)ipv4.Client.LocalEndPoint!).Port;
            ipv6 = null;
        }
        _ipv4 = ipv4;
        _ipv6 = ipv6;
        Port = port;
        _loop = Task.WhenAll(LoopAsync(_ipv4), _ipv6 is null ? Task.CompletedTask : LoopAsync(_ipv6));
    }

    public int Port { get; }
    public int Received => Volatile.Read(ref _received);

    private async Task LoopAsync(UdpClient client)
    {
        while (!_cts.IsCancellationRequested)
        {
            UdpReceiveResult received;
            try
            {
                received = await client.ReceiveAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { break; }
            catch (ObjectDisposedException) when (_cts.IsCancellationRequested) { break; }
            catch (SocketException) when (_cts.IsCancellationRequested) { break; }
            Interlocked.Increment(ref _received);
            try
            {
                await client.SendAsync(received.Buffer, received.RemoteEndPoint, _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { break; }
            catch (ObjectDisposedException) when (_cts.IsCancellationRequested) { break; }
            catch (SocketException) when (_cts.IsCancellationRequested) { break; }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
            _disposeTask ??= DisposeCoreAsync();
        return new ValueTask(_disposeTask);
    }

    private async Task DisposeCoreAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        _ipv4.Dispose();
        _ipv6?.Dispose();
        try { await _loop.ConfigureAwait(false); } catch (Exception) { }
        _cts.Dispose();
    }
}
