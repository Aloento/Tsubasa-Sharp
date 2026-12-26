using System.Buffers.Binary;
using System.Text;

namespace TsubasaSharp.Client.Net.Tests;

public class UdpNatTests
{
    private static readonly DatagramEndpoint ServerEndpoint = new(Packets.Server, Packets.EchoPort);
    private static readonly byte[] DnsLikePayload = Convert.FromHexString("000101000001000000000000076578616d706c650000010001");

    private sealed class Harness : IAsyncDisposable
    {
        public readonly FakeClock Clock = new();
        public readonly FakePacketWriter Output = new();
        public readonly FakeDatagramTransport Direct = new();
        public readonly FakeDatagramTransport Proxy = new();
        public readonly UdpNat Nat;
        private readonly CancellationTokenSource _cts = new();
        private Task _run = Task.CompletedTask;

        public Harness(int maxSessions = 8, TimeSpan? idleTimeout = null, bool withDirect = true, bool withProxy = true)
        {
            var options = new UdpNatOptions
            {
                MaxSessions = maxSessions,
                IdleTimeout = idleTimeout ?? TimeSpan.FromSeconds(30),
                FirstLocalPort = 40000,
                LastLocalPort = 40000 + Math.Max(maxSessions, 8) - 1,
            };
            Nat = new UdpNat(options, Output, withDirect ? Direct : null, withProxy ? Proxy : null, Clock);
        }

        public void Start() => _run = Nat.RunAsync(_cts.Token);

        public async Task StopAsync()
        {
            _cts.Cancel();
            await _run.WaitAsync(TimeSpan.FromSeconds(5));
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { await _run.WaitAsync(TimeSpan.FromSeconds(5)); } catch (TimeoutException) { }
            await Nat.DisposeAsync();
            _cts.Dispose();
        }
    }

    private static FlowKey UdpFlow(IpAddress source, int sourcePort, IpAddress destination, int destinationPort)
        => new(AddressFamily.InterNetwork, IpProtocol.Udp, source, sourcePort, destination, destinationPort);

    private static FlowKey V6UdpFlow(IpAddress source, int sourcePort, IpAddress destination, int destinationPort)
        => new(AddressFamily.InterNetworkV6, IpProtocol.Udp, source, sourcePort, destination, destinationPort);

    [Fact]
    public async Task TwoClientsSameDestinationGetDistinctSessionsAndRepliesRouteBack()
    {
        await using var h = new Harness();
        h.Start();
        FlowKey a = UdpFlow(Packets.ClientA, 5000, Packets.Server, Packets.EchoPort);
        FlowKey b = UdpFlow(Packets.ClientB, 5000, Packets.Server, Packets.EchoPort);
        byte[] pa = "alpha"u8.ToArray();
        byte[] pb = "bravo!"u8.ToArray();

        Assert.Equal(UdpNatSendStatus.Sent, await h.Nat.SendAsync(a, FlowAction.Proxy, pa));
        Assert.Equal(UdpNatSendStatus.Sent, await h.Nat.SendAsync(b, FlowAction.Proxy, pb));

        SentDatagram[] sent = h.Proxy.Sent;
        Assert.Equal(2, sent.Length);
        Assert.Equal(0, h.Direct.SentCount);
        Assert.NotEqual(sent[0].LocalPort, sent[1].LocalPort);
        Assert.All(sent, s => Assert.Equal(ServerEndpoint, s.Remote));
        Assert.Equal(pa, sent[0].Payload);
        Assert.Equal(pb, sent[1].Payload);
        Assert.Equal(2, h.Nat.GetSessions().Length);

        h.Proxy.PushData(sent[0].LocalPort, ServerEndpoint, "reply-to-a"u8.ToArray());
        h.Proxy.PushData(sent[1].LocalPort, ServerEndpoint, "reply-to-b"u8.ToArray());
        byte[] replyA = await h.Output.ReadAsync();
        byte[] replyB = await h.Output.ReadAsync();

        var (ipA, udpA, payloadA) = Packets.DecodeUdp(replyA);
        Assert.Equal(Packets.Server, ipA.Source);
        Assert.Equal(Packets.ClientA, ipA.Destination);
        Assert.Equal(Packets.EchoPort, udpA.SourcePort);
        Assert.Equal(5000, udpA.DestinationPort);
        Assert.Equal(IpProtocol.Udp, ipA.Protocol);
        Assert.Equal((byte)64, ipA.HopLimit);
        Assert.Equal("reply-to-a"u8.ToArray(), payloadA);

        var (ipB, udpB, payloadB) = Packets.DecodeUdp(replyB);
        Assert.Equal(Packets.Server, ipB.Source);
        Assert.Equal(Packets.ClientB, ipB.Destination);
        Assert.Equal(Packets.EchoPort, udpB.SourcePort);
        Assert.Equal(5000, udpB.DestinationPort);
        Assert.Equal("reply-to-b"u8.ToArray(), payloadB);

        await h.StopAsync();
        UdpNatSnapshot snap = h.Nat.GetSnapshot();
        Assert.Equal(2, snap.ActiveSessions);
        Assert.Equal(2, snap.PeakSessions);
        Assert.Equal(2, snap.SessionsCreated);
        Assert.Equal(2, snap.OutboundDatagrams);
        Assert.Equal(pa.Length + pb.Length, snap.OutboundBytes);
        Assert.Equal(2, snap.InboundDatagrams);
        Assert.Equal("reply-to-a".Length + "reply-to-b".Length, snap.InboundBytes);
        Assert.Equal(0, snap.RepliesUnknown);
        Assert.Equal(0, snap.RepliesDropped);
    }

    [Fact]
    public async Task SameFlowReusesSessionAndPreservesDatagramBoundaries()
    {
        await using var h = new Harness();
        h.Start();
        FlowKey flow = UdpFlow(Packets.ClientA, 5100, Packets.Server, Packets.EchoPort);
        byte[] p1 = "one"u8.ToArray();
        byte[] p2 = new byte[1200];
        p2.AsSpan().Fill(0x5C);

        Assert.Equal(UdpNatSendStatus.Sent, await h.Nat.SendAsync(flow, FlowAction.Proxy, p1));
        Assert.Equal(UdpNatSendStatus.Sent, await h.Nat.SendAsync(flow, FlowAction.Proxy, p2));
        Assert.Equal(UdpNatSendStatus.Sent, await h.Nat.SendAsync(flow, FlowAction.Proxy, ReadOnlyMemory<byte>.Empty));
        SentDatagram[] sent = h.Proxy.Sent;
        Assert.Equal(3, sent.Length);
        Assert.All(sent, s => Assert.Equal(sent[0].LocalPort, s.LocalPort));
        Assert.Equal(p1, sent[0].Payload);
        Assert.Equal(p2, sent[1].Payload);
        Assert.Empty(sent[2].Payload);
        Assert.Single(h.Nat.GetSessions());
        NatSessionSnapshot session = h.Nat.GetSessions()[0];
        Assert.Equal(flow, session.Flow);
        Assert.Equal(FlowAction.Proxy, session.Route);
        Assert.Equal(3, session.OutboundDatagrams);
        Assert.Equal(p1.Length + p2.Length, session.OutboundBytes);

        h.Proxy.PushData(sent[0].LocalPort, ServerEndpoint, ReadOnlyMemory<byte>.Empty);
        h.Proxy.PushData(sent[0].LocalPort, ServerEndpoint, p2);
        byte[] reply1 = await h.Output.ReadAsync();
        byte[] reply2 = await h.Output.ReadAsync();
        var (_, _, replyPayload1) = Packets.DecodeUdp(reply1);
        var (_, _, replyPayload2) = Packets.DecodeUdp(reply2);
        Assert.Empty(replyPayload1);
        Assert.Equal(p2, replyPayload2);
        Assert.Equal(8 + 20, reply1.Length);
        Assert.Equal(8 + p2.Length + 20, reply2.Length);

        await h.StopAsync();
        UdpNatSnapshot snap = h.Nat.GetSnapshot();
        Assert.Equal(1, snap.ActiveSessions);
        Assert.Equal(3, snap.OutboundDatagrams);
        Assert.Equal(p1.Length + p2.Length, snap.OutboundBytes);
        Assert.Equal(2, snap.InboundDatagrams);
        Assert.Equal(p2.Length, snap.InboundBytes);
        Assert.Equal(2, h.Nat.GetSessions()[0].InboundDatagrams);
    }

    [Fact]
    public async Task RepliesForWrongRemoteOrUnknownLocalPortAreDropped()
    {
        await using var h = new Harness();
        h.Start();
        FlowKey flow = UdpFlow(Packets.ClientA, 5200, Packets.Server, Packets.EchoPort);
        Assert.Equal(UdpNatSendStatus.Sent, await h.Nat.SendAsync(flow, FlowAction.Proxy, "ping"u8.ToArray()));
        SentDatagram sent = h.Proxy.Sent[0];

        h.Proxy.PushData(sent.LocalPort, new DatagramEndpoint(Packets.Server, Packets.EchoPort + 1), "wrong-port"u8.ToArray());
        h.Proxy.PushData(sent.LocalPort, new DatagramEndpoint(Packets.ClientB, Packets.EchoPort), "wrong-address"u8.ToArray());
        h.Proxy.PushData(49999, ServerEndpoint, "unknown-session"u8.ToArray());
        h.Proxy.PushData(sent.LocalPort, ServerEndpoint, "good"u8.ToArray());

        byte[] reply = await h.Output.ReadAsync();
        var (_, _, payload) = Packets.DecodeUdp(reply);
        Assert.Equal("good"u8.ToArray(), payload);
        await TestWait.UntilAsync(() => h.Nat.GetSnapshot().RepliesUnknown == 3, because: "three unknown/foreign replies");
        Assert.False(h.Output.TryRead(out _));

        await h.StopAsync();
        UdpNatSnapshot snap = h.Nat.GetSnapshot();
        Assert.Equal(3, snap.RepliesUnknown);
        Assert.Equal(0, snap.RepliesDropped);
        Assert.Equal(1, snap.InboundDatagrams);
        Assert.Equal(1, snap.ActiveSessions);
    }

    [Fact]
    public async Task DirectAndProxyRoutesUseTheirOwnTransport()
    {
        await using var h = new Harness();
        h.Start();
        FlowKey directFlow = UdpFlow(Packets.ClientA, 5300, Packets.Server, Packets.EchoPort);
        FlowKey proxyFlow = UdpFlow(Packets.ClientB, 5300, Packets.Server, Packets.EchoPort);

        Assert.Equal(UdpNatSendStatus.Sent, await h.Nat.SendAsync(directFlow, FlowAction.Direct, "direct"u8.ToArray()));
        Assert.Equal(UdpNatSendStatus.Sent, await h.Nat.SendAsync(proxyFlow, FlowAction.Proxy, "proxy"u8.ToArray()));
        Assert.Equal(1, h.Direct.SentCount);
        Assert.Equal(1, h.Proxy.SentCount);
        SentDatagram directSent = h.Direct.Sent[0];
        SentDatagram proxySent = h.Proxy.Sent[0];
        Assert.Equal("direct"u8.ToArray(), directSent.Payload);
        Assert.Equal("proxy"u8.ToArray(), proxySent.Payload);
        Assert.NotEqual(directSent.LocalPort, proxySent.LocalPort);

        NatSessionSnapshot[] sessions = h.Nat.GetSessions();
        Assert.Equal(2, sessions.Length);
        Assert.Contains(sessions, s => s.Flow == directFlow && s.Route == FlowAction.Direct);
        Assert.Contains(sessions, s => s.Flow == proxyFlow && s.Route == FlowAction.Proxy);

        // A reply arriving on the proxy transport for a Direct session must not be delivered (route mismatch).
        h.Proxy.PushData(directSent.LocalPort, ServerEndpoint, "wrong-transport"u8.ToArray());
        h.Direct.PushData(directSent.LocalPort, ServerEndpoint, "direct-reply"u8.ToArray());
        h.Proxy.PushData(proxySent.LocalPort, ServerEndpoint, "proxy-reply"u8.ToArray());

        byte[] first = await h.Output.ReadAsync();
        byte[] second = await h.Output.ReadAsync();
        var replies = new[] { Packets.DecodeUdp(first), Packets.DecodeUdp(second) };
        var replyToDirect = Assert.Single(replies, r => r.Ip.Destination == Packets.ClientA);
        Assert.Equal("direct-reply"u8.ToArray(), replyToDirect.Payload);
        var replyToProxy = Assert.Single(replies, r => r.Ip.Destination == Packets.ClientB);
        Assert.Equal("proxy-reply"u8.ToArray(), replyToProxy.Payload);

        await h.StopAsync();
        UdpNatSnapshot snap = h.Nat.GetSnapshot();
        Assert.Equal(2, snap.InboundDatagrams);
        Assert.Equal(1, snap.RepliesUnknown);
        Assert.Equal(0, snap.RepliesDropped);
    }

    [Fact]
    public async Task ProxyDecisionWithoutProxyTransportFailsClosed()
    {
        await using var h = new Harness(withProxy: false);
        FlowKey flow = UdpFlow(Packets.ClientA, 5400, Packets.Server, Packets.EchoPort);
        Assert.Equal(UdpNatSendStatus.NoTransport, await h.Nat.SendAsync(flow, FlowAction.Proxy, "must-not-leak"u8.ToArray()));
        Assert.Equal(0, h.Direct.SentCount);
        Assert.Equal(0, h.Proxy.SentCount);
        Assert.Equal(0, h.Nat.GetSnapshot().ActiveSessions);
        Assert.Empty(h.Nat.GetSessions());
        Assert.Equal(0, h.Nat.GetSnapshot().OutboundDatagrams);
        Assert.Equal(0, h.Nat.GetSnapshot().OutboundBytes);

        // The same flow with an explicit Direct decision does use the direct transport.
        Assert.Equal(UdpNatSendStatus.Sent, await h.Nat.SendAsync(flow, FlowAction.Direct, "ok"u8.ToArray()));
        Assert.Equal(1, h.Direct.SentCount);
        Assert.Equal(1, h.Nat.GetSnapshot().ActiveSessions);
        Assert.Equal(1, h.Nat.GetSnapshot().OutboundDatagrams);

        await using var h2 = new Harness(withDirect: false);
        Assert.Equal(UdpNatSendStatus.NoTransport, await h2.Nat.SendAsync(flow, FlowAction.Direct, "must-not-leak"u8.ToArray()));
        Assert.Equal(0, h2.Proxy.SentCount);
        Assert.Equal(0, h2.Nat.GetSnapshot().ActiveSessions);
    }

    [Fact]
    public async Task TransportSendFailureIsCountedAndDoesNotLeaveASessionBehind()
    {
        await using var h = new Harness(withDirect: false);
        FlowKey flow = UdpFlow(Packets.ClientA, 5500, Packets.Server, Packets.EchoPort);
        h.Proxy.SendException = new IOException("upstream down");
        Assert.Equal(UdpNatSendStatus.TransportFailed, await h.Nat.SendAsync(flow, FlowAction.Proxy, "first"u8.ToArray()));
        UdpNatSnapshot failed = h.Nat.GetSnapshot();
        Assert.Equal(1, failed.OutboundSendErrors);
        Assert.Equal(0, failed.ActiveSessions);
        Assert.Equal(0, failed.OutboundDatagrams);
        Assert.Empty(h.Nat.GetSessions());
        int[] releasedAfterFailure = h.Proxy.ReleasedPorts;
        Assert.Single(releasedAfterFailure);

        h.Proxy.SendException = null;
        Assert.Equal(UdpNatSendStatus.Sent, await h.Nat.SendAsync(flow, FlowAction.Proxy, "second"u8.ToArray()));
        Assert.Equal(1, h.Nat.GetSnapshot().ActiveSessions);
        Assert.Equal(1, h.Nat.GetSnapshot().OutboundDatagrams);
        Assert.Equal(1, h.Proxy.SentCount);
        Assert.Equal(releasedAfterFailure, h.Proxy.ReleasedPorts);
    }

    [Fact]
    public async Task IdleTimeoutExpiresSessionsDeterministically()
    {
        await using var h = new Harness(idleTimeout: TimeSpan.FromSeconds(10));
        FlowKey flow = UdpFlow(Packets.ClientA, 5600, Packets.Server, Packets.EchoPort);
        Assert.Equal(UdpNatSendStatus.Sent, await h.Nat.SendAsync(flow, FlowAction.Direct, "a"u8.ToArray()));

        h.Clock.AdvanceMs(10_000);
        Assert.Equal(0, h.Nat.SweepExpired());
        Assert.Equal(1, h.Nat.GetSnapshot().ActiveSessions);
        h.Clock.AdvanceMs(1);
        Assert.Equal(1, h.Nat.SweepExpired());
        Assert.Equal(0, h.Nat.GetSnapshot().ActiveSessions);
        Assert.Equal(1, h.Nat.GetSnapshot().SessionsEvictedIdle);
        Assert.Equal(0, h.Nat.SweepExpired());
        Assert.Empty(h.Nat.GetSessions());

        // A new datagram for the same 5-tuple creates a fresh session after expiry.
        Assert.Equal(UdpNatSendStatus.Sent, await h.Nat.SendAsync(flow, FlowAction.Direct, "b"u8.ToArray()));
        Assert.Equal(2, h.Nat.GetSnapshot().SessionsCreated);
        Assert.Equal(1, h.Nat.GetSnapshot().ActiveSessions);
        Assert.Equal(2, h.Direct.Sent.Length);

        // Expiry is also applied lazily when the flow is reused.
        h.Clock.AdvanceMs(10_001);
        Assert.Equal(UdpNatSendStatus.Sent, await h.Nat.SendAsync(flow, FlowAction.Direct, "c"u8.ToArray()));
        UdpNatSnapshot snap = h.Nat.GetSnapshot();
        Assert.Equal(2, snap.SessionsEvictedIdle);
        Assert.Equal(3, snap.SessionsCreated);
        Assert.Equal(1, snap.ActiveSessions);
        Assert.Equal(3, snap.OutboundDatagrams);
        Assert.Single(h.Nat.GetSessions());
    }

    [Fact]
    public async Task ReplyToExpiredSessionIsDroppedAndCounted()
    {
        await using var h = new Harness(idleTimeout: TimeSpan.FromSeconds(10));
        h.Start();
        FlowKey flowA = UdpFlow(Packets.ClientA, 5700, Packets.Server, Packets.EchoPort);
        FlowKey flowB = UdpFlow(Packets.ClientB, 5700, Packets.Server, Packets.EchoPort);
        Assert.Equal(UdpNatSendStatus.Sent, await h.Nat.SendAsync(flowA, FlowAction.Proxy, "a"u8.ToArray()));
        h.Clock.AdvanceMs(6000);
        Assert.Equal(UdpNatSendStatus.Sent, await h.Nat.SendAsync(flowB, FlowAction.Proxy, "b"u8.ToArray()));
        SentDatagram sentA = h.Proxy.Sent[0];
        SentDatagram sentB = h.Proxy.Sent[1];
        h.Clock.AdvanceMs(5000); // A has been idle 11s, B only 5s

        h.Proxy.PushData(sentA.LocalPort, ServerEndpoint, "late-a"u8.ToArray());
        h.Proxy.PushData(sentB.LocalPort, ServerEndpoint, "live-b"u8.ToArray());
        byte[] reply = await h.Output.ReadAsync();
        var (ip, _, payload) = Packets.DecodeUdp(reply);
        Assert.Equal("live-b"u8.ToArray(), payload);
        Assert.Equal(Packets.ClientB, ip.Destination);

        await TestWait.UntilAsync(() => h.Nat.GetSnapshot().RepliesExpired == 1 && h.Nat.GetSnapshot().InboundDatagrams == 1, because: "expired reply accounting");
        Assert.False(h.Output.TryRead(out _));
        await h.StopAsync();
        UdpNatSnapshot snap = h.Nat.GetSnapshot();
        Assert.Equal(1, snap.RepliesExpired);
        Assert.Equal(0, snap.RepliesUnknown);
        Assert.Equal(1, snap.SessionsEvictedIdle);
        Assert.Equal(1, snap.ActiveSessions);
        Assert.Equal(1, snap.InboundDatagrams);
        Assert.Equal("live-b".Length, snap.InboundBytes);
    }

    [Fact]
    public async Task ExpiryEvictionAndRouteChangeReleaseTheRetiredTransportBinding()
    {
        await using var h = new Harness(maxSessions: 2, idleTimeout: TimeSpan.FromSeconds(10));
        h.Start();
        FlowKey a = UdpFlow(Packets.ClientA, 5701, Packets.Server, Packets.EchoPort);
        FlowKey b = UdpFlow(Packets.ClientB, 5701, Packets.Server, Packets.EchoPort);
        FlowKey c = UdpFlow(Packets.ClientA, 5702, Packets.Server, Packets.EchoPort);

        Assert.Equal(UdpNatSendStatus.Sent, await h.Nat.SendAsync(a, FlowAction.Direct, "a"u8.ToArray()));
        Assert.Equal(UdpNatSendStatus.Sent, await h.Nat.SendAsync(b, FlowAction.Proxy, "b"u8.ToArray()));
        int directPort = Assert.Single(h.Direct.Sent).LocalPort;
        int proxyPort = Assert.Single(h.Proxy.Sent).LocalPort;
        Assert.Empty(h.Direct.ReleasedPorts);
        Assert.Empty(h.Proxy.ReleasedPorts);

        // Idle expiry releases each retired session on the transport that owned it.
        h.Clock.AdvanceMs(10_001);
        Assert.Equal(2, h.Nat.SweepExpired());
        Assert.Equal(new[] { directPort }, h.Direct.ReleasedPorts);
        Assert.Equal(new[] { proxyPort }, h.Proxy.ReleasedPorts);

        // A new flow succeeds at the cap after expiry released the bindings.
        Assert.Equal(UdpNatSendStatus.Sent, await h.Nat.SendAsync(c, FlowAction.Proxy, "c"u8.ToArray()));
        SentDatagram cSent = h.Proxy.Sent[^1];
        Assert.Equal(1, h.Nat.GetSnapshot().ActiveSessions);

        // Capacity eviction releases the victim's binding synchronously.
        Assert.Equal(UdpNatSendStatus.Sent, await h.Nat.SendAsync(a, FlowAction.Direct, "a2"u8.ToArray()));
        Assert.Equal(2, h.Nat.GetSnapshot().ActiveSessions);
        h.Clock.AdvanceMs(1);
        Assert.Equal(UdpNatSendStatus.Sent, await h.Nat.SendAsync(b, FlowAction.Proxy, "b2"u8.ToArray()));
        Assert.Equal(1, h.Nat.GetSnapshot().SessionsEvictedCapacity);
        Assert.Contains(cSent.LocalPort, h.Proxy.ReleasedPorts);

        // Route change retires the old direct binding on the direct transport.
        int aDirectPort = h.Direct.Sent[^1].LocalPort;
        Assert.Equal(UdpNatSendStatus.Sent, await h.Nat.SendAsync(a, FlowAction.Proxy, "a3"u8.ToArray()));
        Assert.Contains(aDirectPort, h.Direct.ReleasedPorts);
        Assert.Equal(2, h.Nat.GetSnapshot().ActiveSessions);
        await h.StopAsync();
    }

    [Fact]
    public async Task CapacityEvictsLeastRecentlyUsedSession()
    {
        await using var h = new Harness(maxSessions: 2, idleTimeout: TimeSpan.FromSeconds(1000));
        h.Start();
        FlowKey a = UdpFlow(Packets.ClientA, 5800, Packets.Server, Packets.EchoPort);
        FlowKey b = UdpFlow(Packets.ClientB, 5800, Packets.Server, Packets.EchoPort);
        FlowKey c = UdpFlow(Packets.ClientA, 5801, Packets.Server, Packets.EchoPort);

        h.Clock.NowMilliseconds = 0;
        Assert.Equal(UdpNatSendStatus.Sent, await h.Nat.SendAsync(a, FlowAction.Proxy, "a"u8.ToArray()));
        h.Clock.NowMilliseconds = 1;
        Assert.Equal(UdpNatSendStatus.Sent, await h.Nat.SendAsync(b, FlowAction.Proxy, "b"u8.ToArray()));
        h.Clock.NowMilliseconds = 2;
        Assert.Equal(UdpNatSendStatus.Sent, await h.Nat.SendAsync(a, FlowAction.Proxy, "a2"u8.ToArray())); // refresh A
        h.Clock.NowMilliseconds = 3;
        Assert.Equal(UdpNatSendStatus.Sent, await h.Nat.SendAsync(c, FlowAction.Proxy, "c"u8.ToArray()));

        SentDatagram[] sent = h.Proxy.Sent;
        Assert.Equal(4, sent.Length);
        Assert.Equal(sent[0].LocalPort, sent[2].LocalPort);
        Assert.NotEqual(sent[0].LocalPort, sent[1].LocalPort);
        Assert.NotEqual(sent[0].LocalPort, sent[3].LocalPort);
        Assert.NotEqual(sent[1].LocalPort, sent[3].LocalPort);

        UdpNatSnapshot snap = h.Nat.GetSnapshot();
        Assert.Equal(2, snap.ActiveSessions);
        Assert.Equal(2, snap.PeakSessions);
        Assert.Equal(3, snap.SessionsCreated);
        Assert.Equal(1, snap.SessionsEvictedCapacity);
        Assert.Equal(0, snap.SessionsEvictedIdle);
        NatSessionSnapshot[] sessions = h.Nat.GetSessions();
        Assert.Equal(2, sessions.Length);
        Assert.Contains(sessions, s => s.Flow == a);
        Assert.Contains(sessions, s => s.Flow == c);
        Assert.DoesNotContain(sessions, s => s.Flow == b);

        // B was evicted; its reply is dropped as unknown, while A still works as a barrier.
        h.Proxy.PushData(sent[1].LocalPort, ServerEndpoint, "late-b"u8.ToArray());
        h.Proxy.PushData(sent[0].LocalPort, ServerEndpoint, "live-a"u8.ToArray());
        byte[] reply = await h.Output.ReadAsync();
        var (ip, _, payload) = Packets.DecodeUdp(reply);
        Assert.Equal(Packets.ClientA, ip.Destination);
        Assert.Equal("live-a"u8.ToArray(), payload);
        await TestWait.UntilAsync(() => h.Nat.GetSnapshot().RepliesUnknown == 1, because: "evicted session reply");
        Assert.False(h.Output.TryRead(out _));

        await h.StopAsync();
        snap = h.Nat.GetSnapshot();
        Assert.Equal(1, snap.RepliesUnknown);
        Assert.Equal(1, snap.InboundDatagrams);
        Assert.Equal(2, snap.ActiveSessions);
    }

    [Fact]
    public async Task CapacityTieBreakEvictsOldestSessionAtSameTimestamp()
    {
        await using var h = new Harness(maxSessions: 2);
        h.Clock.NowMilliseconds = 100;
        FlowKey a = UdpFlow(Packets.ClientA, 5900, Packets.Server, Packets.EchoPort);
        FlowKey b = UdpFlow(Packets.ClientB, 5900, Packets.Server, Packets.EchoPort);
        FlowKey c = UdpFlow(Packets.ClientA, 5901, Packets.Server, Packets.EchoPort);
        Assert.Equal(UdpNatSendStatus.Sent, await h.Nat.SendAsync(a, FlowAction.Proxy, "a"u8.ToArray()));
        Assert.Equal(UdpNatSendStatus.Sent, await h.Nat.SendAsync(b, FlowAction.Proxy, "b"u8.ToArray()));
        Assert.Equal(UdpNatSendStatus.Sent, await h.Nat.SendAsync(c, FlowAction.Proxy, "c"u8.ToArray()));

        NatSessionSnapshot[] sessions = h.Nat.GetSessions();
        Assert.Equal(2, sessions.Length);
        Assert.DoesNotContain(sessions, s => s.Flow == a);
        Assert.Contains(sessions, s => s.Flow == b);
        Assert.Contains(sessions, s => s.Flow == c);
        Assert.Equal(1, h.Nat.GetSnapshot().SessionsEvictedCapacity);
        Assert.Equal(0, h.Nat.GetSnapshot().SessionsEvictedIdle);
        Assert.Equal(3, h.Nat.GetSnapshot().SessionsCreated);
    }

    [Fact]
    public async Task OversizedPayloadIsRejectedWithoutCreatingASession()
    {
        await using var h = new Harness(withProxy: false);
        FlowKey flow = UdpFlow(Packets.ClientA, 6000, Packets.Server, Packets.EchoPort);
        byte[] tooLarge = new byte[UdpCodec.MaxPayloadIPv4 + 1];
        Assert.Equal(UdpNatSendStatus.DatagramTooLarge, await h.Nat.SendAsync(flow, FlowAction.Direct, tooLarge));
        Assert.Equal(0, h.Direct.SentCount);
        Assert.Equal(0, h.Nat.GetSnapshot().ActiveSessions);
        Assert.Equal(0, h.Nat.GetSnapshot().OutboundDatagrams);

        byte[] maximum = new byte[UdpCodec.MaxPayloadIPv4];
        Assert.Equal(UdpNatSendStatus.Sent, await h.Nat.SendAsync(flow, FlowAction.Direct, maximum));
        Assert.Single(h.Direct.Sent);
        Assert.Equal(UdpCodec.MaxPayloadIPv4, h.Direct.Sent[0].Payload.Length);
    }

    [Fact]
    public async Task IcmpUnreachableIsMappedBackWithQuotedOriginalHeader()
    {
        await using var h = new Harness(withProxy: false);
        h.Start();
        byte[] original = Packets.Udp4(Packets.PublicV4, 12345, Packets.DnsServer, 53, DnsLikePayload);
        FlowKey flow = UdpFlow(Packets.PublicV4, 12345, Packets.DnsServer, 53);
        Assert.Equal(UdpNatSendStatus.Sent, await h.Nat.SendAsync(flow, FlowAction.Direct, DnsLikePayload, original));
        SentDatagram sent = h.Direct.Sent[0];
        h.Direct.PushUnreachable(sent.LocalPort, new DatagramEndpoint(Packets.DnsServer, 53));

        byte[] icmp = await h.Output.ReadAsync();
        Assert.Equal(
            "450000380000400040014e52c6336435c000020a0303464100000000450000350000400040114e45c000020ac6336435303900350021862c",
            Convert.ToHexString(icmp).ToLowerInvariant());
        ParsedIpPacket ip = IpPacketCodec.Parse(icmp);
        Assert.Equal(IpProtocol.Icmp, ip.Protocol);
        Assert.Equal(Packets.DnsServer, ip.Source);
        Assert.Equal(Packets.PublicV4, ip.Destination);
        Assert.Equal(3, icmp[ip.PayloadOffset]);
        Assert.Equal(3, icmp[ip.PayloadOffset + 1]);
        Assert.True(InternetChecksum.Verify(icmp.AsSpan(ip.PayloadOffset, ip.PayloadLength)));
        Assert.Equal(original.AsSpan(0, 28).ToArray(), icmp.AsSpan(ip.PayloadOffset + 8, 28).ToArray());

        await h.StopAsync();
        UdpNatSnapshot snap = h.Nat.GetSnapshot();
        Assert.Equal(1, snap.IcmpUnreachableSent);
        Assert.Equal(0, snap.InboundDatagrams);
        Assert.Equal(0, snap.RepliesDropped);
        Assert.Equal(0, snap.RepliesUnknown);
    }

    [Fact]
    public async Task Icmpv6UnreachableIsMappedBackWithQuotedOriginalHeader()
    {
        await using var h = new Harness(withProxy: false);
        h.Start();
        IpAddress source = IpAddress.Parse("2001:db8::1");
        IpAddress destination = IpAddress.Parse("2001:db8::53");
        byte[] original = Packets.Udp6(source, 12345, destination, 53, DnsLikePayload);
        FlowKey flow = V6UdpFlow(source, 12345, destination, 53);
        Assert.Equal(UdpNatSendStatus.Sent, await h.Nat.SendAsync(flow, FlowAction.Direct, DnsLikePayload, original));
        SentDatagram sent = h.Direct.Sent[0];
        h.Direct.PushUnreachable(sent.LocalPort, new DatagramEndpoint(destination, 53));

        byte[] icmp = await h.Output.ReadAsync();
        Assert.Equal(
            "6000000000383a4020010db800000000000000000000005320010db800000000000000000000000101048e3200000000600000000021114020010db800000000000000000000000120010db800000000000000000000005330390035002116da",
            Convert.ToHexString(icmp).ToLowerInvariant());
        ParsedIpPacket ip = IpPacketCodec.Parse(icmp);
        Assert.Equal(IpProtocol.IcmpV6, ip.Protocol);
        Assert.Equal(destination, ip.Source);
        Assert.Equal(source, ip.Destination);
        Assert.Equal(1, icmp[ip.PayloadOffset]);
        Assert.Equal(4, icmp[ip.PayloadOffset + 1]);
        Assert.Equal(original.AsSpan(0, 48).ToArray(), icmp.AsSpan(ip.PayloadOffset + 8, 48).ToArray());
        ushort storedChecksum = BinaryPrimitives.ReadUInt16BigEndian(icmp.AsSpan(ip.PayloadOffset + 2, 2));
        Assert.Equal((ushort)0x8E32, storedChecksum);
        uint sum = TransportChecksum.AccumulatePseudoHeader(0, AddressFamily.InterNetworkV6, ip.Source, ip.Destination, IpProtocol.IcmpV6, ip.PayloadLength);
        sum = TransportChecksum.AccumulateTransport(sum, icmp.AsSpan(ip.PayloadOffset, ip.PayloadLength), 2);
        Assert.Equal(storedChecksum, InternetChecksum.Finish(sum));

        await h.StopAsync();
        Assert.Equal(1, h.Nat.GetSnapshot().IcmpUnreachableSent);
    }

    [Fact]
    public async Task UnreachableWithoutStoredOriginalPacketIsCountedAsDropped()
    {
        await using var h = new Harness(withProxy: false);
        h.Start();
        FlowKey flow = UdpFlow(Packets.ClientA, 6100, Packets.Server, Packets.EchoPort);
        Assert.Equal(UdpNatSendStatus.Sent, await h.Nat.SendAsync(flow, FlowAction.Direct, "data"u8.ToArray()));
        SentDatagram sent = h.Direct.Sent[0];
        h.Direct.PushUnreachable(sent.LocalPort, ServerEndpoint);
        h.Direct.PushData(sent.LocalPort, ServerEndpoint, "barrier"u8.ToArray());
        byte[] reply = await h.Output.ReadAsync();
        Assert.Equal("barrier"u8.ToArray(), Packets.DecodeUdp(reply).Payload);
        await TestWait.UntilAsync(() => h.Nat.GetSnapshot().RepliesDropped == 1, because: "unreachable without quote");
        Assert.False(h.Output.TryRead(out _));
        await h.StopAsync();
        UdpNatSnapshot snap = h.Nat.GetSnapshot();
        Assert.Equal(1, snap.RepliesDropped);
        Assert.Equal(0, snap.IcmpUnreachableSent);
        Assert.Equal(1, snap.InboundDatagrams);
    }

    [Fact]
    public async Task RouteChangeReplacesSessionOnTheNewTransport()
    {
        await using var h = new Harness();
        h.Start();
        FlowKey flow = UdpFlow(Packets.ClientA, 6200, Packets.Server, Packets.EchoPort);
        Assert.Equal(UdpNatSendStatus.Sent, await h.Nat.SendAsync(flow, FlowAction.Direct, "direct"u8.ToArray()));
        SentDatagram directSent = h.Direct.Sent[0];

        Assert.Equal(UdpNatSendStatus.Sent, await h.Nat.SendAsync(flow, FlowAction.Proxy, "proxy"u8.ToArray()));
        SentDatagram proxySent = h.Proxy.Sent[0];
        Assert.NotEqual(directSent.LocalPort, proxySent.LocalPort);
        NatSessionSnapshot session = Assert.Single(h.Nat.GetSessions());
        Assert.Equal(FlowAction.Proxy, session.Route);
        Assert.Equal(flow, session.Flow);
        Assert.Equal(2, h.Nat.GetSnapshot().SessionsCreated);
        Assert.Equal(1, h.Nat.GetSnapshot().ActiveSessions);

        // The retired direct session identity is no longer valid, even on the direct transport.
        h.Direct.PushData(directSent.LocalPort, ServerEndpoint, "stale"u8.ToArray());
        h.Proxy.PushData(proxySent.LocalPort, ServerEndpoint, "fresh"u8.ToArray());
        byte[] reply = await h.Output.ReadAsync();
        Assert.Equal("fresh"u8.ToArray(), Packets.DecodeUdp(reply).Payload);
        await TestWait.UntilAsync(() => h.Nat.GetSnapshot().RepliesUnknown == 1, because: "stale direct session reply");
        Assert.False(h.Output.TryRead(out _));
        await h.StopAsync();
        Assert.Equal(1, h.Nat.GetSnapshot().InboundDatagrams);
    }

    [Fact]
    public async Task ConstructorValidatesOptionsAndSendValidatesArguments()
    {
        var writer = new FakePacketWriter();
        Assert.Throws<ArgumentNullException>(() => new UdpNat(new UdpNatOptions(), null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new UdpNat(new UdpNatOptions { MaxSessions = 0 }, writer));
        Assert.Throws<ArgumentOutOfRangeException>(() => new UdpNat(new UdpNatOptions { IdleTimeout = TimeSpan.Zero }, writer));
        Assert.Throws<ArgumentOutOfRangeException>(() => new UdpNat(new UdpNatOptions { IdleTimeout = TimeSpan.FromMilliseconds(-1) }, writer));
        Assert.Throws<ArgumentOutOfRangeException>(() => new UdpNat(new UdpNatOptions { FirstLocalPort = 0 }, writer));
        Assert.Throws<ArgumentOutOfRangeException>(() => new UdpNat(new UdpNatOptions { FirstLocalPort = 50000, LastLocalPort = 49999 }, writer));
        Assert.Throws<ArgumentOutOfRangeException>(() => new UdpNat(new UdpNatOptions { LastLocalPort = 70000 }, writer));
        Assert.Throws<ArgumentException>(() => new UdpNat(new UdpNatOptions { MaxSessions = 10, FirstLocalPort = 40000, LastLocalPort = 40008 }, writer));
        Assert.Throws<ArgumentOutOfRangeException>(() => new UdpNat(new UdpNatOptions { ReplyHopLimit = 0 }, writer));

        await using var nat = new UdpNat(new UdpNatOptions(), writer);
        FlowKey udpFlow = UdpFlow(Packets.ClientA, 6300, Packets.Server, Packets.EchoPort);
        var tcpFlow = new FlowKey(AddressFamily.InterNetwork, IpProtocol.Tcp, Packets.ClientA, 6300, Packets.Server, 443);
        await Assert.ThrowsAsync<ArgumentException>(async () => await nat.SendAsync(tcpFlow, FlowAction.Direct, ReadOnlyMemory<byte>.Empty));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await nat.SendAsync(udpFlow, (FlowAction)99, ReadOnlyMemory<byte>.Empty));
        Assert.Equal(UdpNatSendStatus.RouteRejected, await nat.SendAsync(udpFlow, FlowAction.Reject, "x"u8.ToArray()));
        Assert.Equal(0, nat.GetSnapshot().SessionsCreated);
    }

    [Fact]
    public async Task DisposeClearsSessionsDisposesTransportsAndRejectsFurtherSends()
    {
        var h = new Harness();
        h.Start();
        FlowKey flow = UdpFlow(Packets.ClientA, 6400, Packets.Server, Packets.EchoPort);
        Assert.Equal(UdpNatSendStatus.Sent, await h.Nat.SendAsync(flow, FlowAction.Proxy, "x"u8.ToArray()));
        Assert.Equal(1, h.Nat.GetSnapshot().ActiveSessions);

        await h.Nat.DisposeAsync();
        Assert.True(h.Direct.Disposed);
        Assert.True(h.Proxy.Disposed);
        Assert.Equal(0, h.Nat.GetSnapshot().ActiveSessions);
        Assert.Empty(h.Nat.GetSessions());
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await h.Nat.SendAsync(flow, FlowAction.Proxy, "y"u8.ToArray()));
        await h.Nat.DisposeAsync(); // idempotent
        await h.DisposeAsync();
    }

    [Fact]
    public async Task RunAsyncWithoutTransportsReturnsAndSecondRunIsRejected()
    {
        await using (var nat = new UdpNat(new UdpNatOptions(), new FakePacketWriter()))
        {
            await nat.RunAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<InvalidOperationException>(() => nat.RunAsync());
        }

        await using var h = new Harness();
        using var cts = new CancellationTokenSource();
        Task run = h.Nat.RunAsync(cts.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Nat.RunAsync());
        cts.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task RunAsyncWithNoTransportsCannotEvenSend()
    {
        await using var nat = new UdpNat(new UdpNatOptions(), new FakePacketWriter());
        FlowKey flow = UdpFlow(Packets.ClientA, 6500, Packets.Server, Packets.EchoPort);
        Assert.Equal(UdpNatSendStatus.NoTransport, await nat.SendAsync(flow, FlowAction.Direct, "x"u8.ToArray()));
        Assert.Equal(UdpNatSendStatus.NoTransport, await nat.SendAsync(flow, FlowAction.Proxy, "x"u8.ToArray()));
        Assert.Equal(0, nat.GetSnapshot().ActiveSessions);
    }
}
