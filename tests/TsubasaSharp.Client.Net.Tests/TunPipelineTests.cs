using System.Buffers.Binary;

namespace TsubasaSharp.Client.Net.Tests;

public class TunPipelineTests
{
    private static readonly IpAddress DnsServerV6 = IpAddress.Parse("2001:db8::53");
    private static readonly byte[] DnsQuery = Convert.FromHexString("123401000001000000000000076578616d706c650000010001");
    private static readonly byte[] DnsResponse = Convert.FromHexString("123481800001000100000000076578616d706c650000010001c00c000100010000003c00045db8d822");

    private sealed class Harness : IAsyncDisposable
    {
        public readonly FakeTunDevice Device = new();
        public readonly FakeRouter Router = new();
        public readonly FakeDatagramTransport Direct = new();
        public readonly FakeDatagramTransport Proxy = new();
        public readonly FakeDnsInterceptor Dns = new();
        public readonly FakeTcpTerminator Tcp = new();
        public readonly FakeClock Clock = new();
        public readonly TunPipeline Pipeline;
        private readonly CancellationTokenSource _cts = new();
        private Task _run = Task.CompletedTask;

        public Harness(TunPipelineOptions? options = null, bool withDns = true, bool withDirect = true, bool withProxy = true, bool withTcp = true)
        {
            Pipeline = new TunPipeline(
                Device,
                Router,
                options,
                withDns ? Dns : null,
                withDirect ? Direct : null,
                withProxy ? Proxy : null,
                withTcp ? Tcp : null,
                Clock);
        }

        public Task RunAsync()
        {
            _run = Pipeline.RunAsync(_cts.Token).AsTask();
            return _run;
        }

        public async Task StopAsync()
        {
            _cts.Cancel();
            await _run.WaitAsync(TimeSpan.FromSeconds(5));
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { await _run.WaitAsync(TimeSpan.FromSeconds(5)); } catch (TimeoutException) { }
            await Pipeline.DisposeAsync();
            _cts.Dispose();
        }
    }

    private static FlowKey UdpFlow(IpAddress source, int sourcePort, IpAddress destination, int destinationPort)
        => new(AddressFamily.InterNetwork, IpProtocol.Udp, source, sourcePort, destination, destinationPort);

    private static FlowKey V6UdpFlow(IpAddress source, int sourcePort, IpAddress destination, int destinationPort)
        => new(AddressFamily.InterNetworkV6, IpProtocol.Udp, source, sourcePort, destination, destinationPort);

    private static byte[] Ipv6WithFragmentHeader(byte[] ipv6Packet)
    {
        ParsedIpPacket ip = IpPacketCodec.Parse(ipv6Packet);
        byte[] result = new byte[ipv6Packet.Length + 8];
        Buffer.BlockCopy(ipv6Packet, 0, result, 0, 40);
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(4), (ushort)(ip.PayloadLength + 8));
        result[6] = 44; // Fragment extension header.
        result[40] = ip.Protocol;
        result[41] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(42), 0x0001); // offset 0, M=1
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(44), 0x12345678);
        Buffer.BlockCopy(ipv6Packet, 40, result, 48, ipv6Packet.Length - 40);
        return result;
    }

    [Fact]
    public async Task UdpEchoEndToEndWithInMemoryTransports()
    {
        await using var h = new Harness();
        h.Router.Handler = (_, _) => FlowDecision.Proxy("test");
        byte[] query = Packets.Udp4(Packets.ClientA, 5000, Packets.Server, Packets.EchoPort, "hello tun"u8);
        h.Device.Enqueue(query);
        Task run = h.RunAsync();

        await TestWait.UntilAsync(() => h.Proxy.SentCount == 1, because: "NAT handed the datagram to the proxy transport");
        SentDatagram sent = h.Proxy.Sent[0];
        Assert.Equal(new DatagramEndpoint(Packets.Server, Packets.EchoPort), sent.Remote);
        Assert.Equal("hello tun"u8.ToArray(), sent.Payload);
        Assert.Equal(0, h.Direct.SentCount);
        Assert.Equal(1, h.Router.CallCount);
        Assert.Equal(UdpFlow(Packets.ClientA, 5000, Packets.Server, Packets.EchoPort), h.Router.Calls[0]);
        Assert.Equal(0, h.Dns.Calls);

        h.Proxy.PushData(sent.LocalPort, sent.Remote, "echo!"u8.ToArray());
        byte[] reply = await h.Device.ReadWrittenAsync();
        var (ip, udp, payload) = Packets.DecodeUdp(reply);
        Assert.Equal(IpVersion.IPv4, ip.Version);
        Assert.Equal(Packets.Server, ip.Source);
        Assert.Equal(Packets.ClientA, ip.Destination);
        Assert.Equal(Packets.EchoPort, udp.SourcePort);
        Assert.Equal(5000, udp.DestinationPort);
        Assert.Equal((byte)64, ip.HopLimit);
        Assert.Equal("echo!"u8.ToArray(), payload);
        Assert.False(h.Device.TryReadWritten(out _));

        PipelineSnapshot snap = h.Pipeline.Counters.GetSnapshot();
        Assert.Equal(1, snap.PacketsIn);
        Assert.Equal((long)query.Length, snap.BytesIn);
        Assert.Equal(1, snap.PacketsOut);
        Assert.Equal((long)reply.Length, snap.BytesOut);
        Assert.Equal(0, snap.Dropped);
        Assert.Equal(1, snap.UdpForwarded);
        Assert.Equal(0, snap.DnsIntercepted);
        Assert.Equal(0, snap.DeviceReadErrors);

        // Closing the device is the normal end-of-stream signal: the loop and NAT pumps finish cleanly.
        h.Device.Close();
        await run.WaitAsync(TimeSpan.FromSeconds(5));

        UdpNatSnapshot nat = h.Pipeline.Nat.GetSnapshot();
        Assert.Equal(1, nat.ActiveSessions);
        Assert.Equal(1, nat.OutboundDatagrams);
        Assert.Equal("hello tun".Length, nat.OutboundBytes);
        Assert.Equal(1, nat.InboundDatagrams);
        Assert.Equal("echo!".Length, nat.InboundBytes);
        Assert.Equal(0, nat.OutputErrors);
    }

    [Fact]
    public async Task UdpProxyDecisionWithoutTransportFailsClosedAndNeverFallsBackToDirect()
    {
        await using var h = new Harness(withProxy: false);
        byte[] proxied = Packets.Udp4(Packets.ClientA, 5000, Packets.Server, Packets.EchoPort, "must-not-leak"u8);
        string? seenDomain = "not-called";
        h.Router.Handler = (_, domain) => { seenDomain = domain; return FlowDecision.Proxy("proxied by rule"); };

        await h.Pipeline.ProcessPacketAsync(proxied);
        Assert.Null(seenDomain);
        Assert.Equal(0, h.Direct.SentCount);
        Assert.Equal(0, h.Proxy.SentCount);
        Assert.Equal(0, h.Device.WriteCalls);
        Assert.Equal(0, h.Pipeline.Nat.GetSnapshot().ActiveSessions);
        Assert.Empty(h.Pipeline.Nat.GetSessions());
        PipelineSnapshot snap = h.Pipeline.Counters.GetSnapshot();
        Assert.Equal(1, snap.NoTransport);
        Assert.Equal(1, snap.Dropped);
        Assert.Equal(0, snap.UdpForwarded);
        Assert.Equal(1, snap.PacketsIn);
        Assert.Equal((long)proxied.Length, snap.BytesIn);
        Assert.Equal(0, snap.PacketsOut);

        // Reject decisions and router failures also drop and are counted, never forwarded.
        h.Router.Handler = (_, _) => FlowDecision.Reject("blocked");
        await h.Pipeline.ProcessPacketAsync(proxied);
        h.Router.Handler = (_, _) => throw new InvalidOperationException("router bug");
        await h.Pipeline.ProcessPacketAsync(proxied);
        Assert.Equal(0, h.Direct.SentCount);
        snap = h.Pipeline.Counters.GetSnapshot();
        Assert.Equal(2, snap.RouteRejected);
        Assert.Equal(3, snap.Dropped);
        Assert.Equal(3, h.Router.CallCount);

        // A Direct decision uses the direct transport even when the proxy transport is absent.
        h.Router.Handler = (_, _) => FlowDecision.Direct("direct by rule");
        await h.Pipeline.ProcessPacketAsync(proxied);
        Assert.Equal(1, h.Direct.SentCount);
        Assert.Equal(0, h.Proxy.SentCount);
        Assert.Equal((byte[])proxied.AsSpan(20 + 8).ToArray(), h.Direct.Sent[0].Payload);
        snap = h.Pipeline.Counters.GetSnapshot();
        Assert.Equal(1, snap.UdpForwarded);
        Assert.Equal(3, snap.Dropped);
        Assert.Equal(1, h.Pipeline.Nat.GetSnapshot().ActiveSessions);

        // A transport failure is counted as TransportFailed and leaves no session behind.
        h.Direct.SendException = new IOException("upstream down");
        await h.Pipeline.ProcessPacketAsync(Packets.Udp4(Packets.ClientB, 5000, Packets.Server, Packets.EchoPort, "x"u8));
        snap = h.Pipeline.Counters.GetSnapshot();
        Assert.Equal(1, snap.TransportFailed);
        Assert.Equal(4, snap.Dropped);
        Assert.Equal(1, h.Pipeline.Nat.GetSnapshot().ActiveSessions);
        Assert.Equal(1, h.Pipeline.Nat.GetSnapshot().OutboundSendErrors);
    }

    [Fact]
    public async Task DnsInterceptionBypassesNatAndRepliesFromOriginalDestination()
    {
        await using var h = new Harness();
        h.Router.Handler = (_, _) => FlowDecision.Proxy("must not be consulted");
        h.Dns.Handler = _ => ValueTask.FromResult<ReadOnlyMemory<byte>?>(DnsResponse);
        byte[] query = Packets.Udp4(Packets.ClientA, 5000, Packets.DnsServer, 53, DnsQuery);

        await h.Pipeline.ProcessPacketAsync(query);

        byte[] reply = await h.Device.ReadWrittenAsync();
        var (ip, udp, payload) = Packets.DecodeUdp(reply);
        Assert.Equal(Packets.DnsServer, ip.Source);
        Assert.Equal(Packets.ClientA, ip.Destination);
        Assert.Equal(53, udp.SourcePort);
        Assert.Equal(5000, udp.DestinationPort);
        Assert.Equal(IpProtocol.Udp, ip.Protocol);
        Assert.Equal((byte)64, ip.HopLimit);
        Assert.Equal(DnsResponse, payload);
        Assert.True(InternetChecksum.Verify(reply.AsSpan(0, 20)));

        Assert.Equal(1, h.Dns.Calls);
        var (flow, requestPayload) = Assert.Single(h.Dns.Requests);
        Assert.Equal(UdpFlow(Packets.ClientA, 5000, Packets.DnsServer, 53), flow);
        Assert.Equal(DnsQuery, requestPayload);
        Assert.Equal(0, h.Router.CallCount);
        Assert.Equal(0, h.Direct.SentCount);
        Assert.Equal(0, h.Proxy.SentCount);
        Assert.Equal(0, h.Pipeline.Nat.GetSnapshot().SessionsCreated);
        Assert.Empty(h.Pipeline.Nat.GetSessions());

        PipelineSnapshot snap = h.Pipeline.Counters.GetSnapshot();
        Assert.Equal(1, snap.DnsIntercepted);
        Assert.Equal(1, snap.DnsReplied);
        Assert.Equal(1, snap.PacketsOut);
        Assert.Equal((long)reply.Length, snap.BytesOut);
        Assert.Equal(1, snap.PacketsIn);
        Assert.Equal((long)query.Length, snap.BytesIn);
        Assert.Equal(0, snap.Dropped);
        Assert.Equal(0, snap.UdpForwarded);
        Assert.Equal(1, h.Device.WriteCalls);
    }

    [Fact]
    public async Task DnsFailuresAreCountedWithoutEscapingExceptions()
    {
        byte[] query = Packets.Udp4(Packets.ClientA, 5000, Packets.DnsServer, 53, DnsQuery);

        await using (var noInterceptor = new Harness(withDns: false))
        {
            await noInterceptor.Pipeline.ProcessPacketAsync(query);
            PipelineSnapshot snap = noInterceptor.Pipeline.Counters.GetSnapshot();
            Assert.Equal(1, snap.DnsUnavailable);
            Assert.Equal(0, snap.DnsIntercepted);
            Assert.Equal(0, snap.DnsReplied);
            Assert.Equal(1, snap.Dropped);
            Assert.Equal(0, noInterceptor.Device.WriteCalls);
            Assert.Equal(0, noInterceptor.Router.CallCount);
        }

        await using (var throwing = new Harness())
        {
            throwing.Dns.Handler = _ => throw new IOException("resolver exploded");
            await throwing.Pipeline.ProcessPacketAsync(query);
            PipelineSnapshot snap = throwing.Pipeline.Counters.GetSnapshot();
            Assert.Equal(1, snap.DnsIntercepted);
            Assert.Equal(1, snap.DnsFailed);
            Assert.Equal(0, snap.DnsReplied);
            Assert.Equal(1, snap.Dropped);
            Assert.Equal(0, throwing.Device.WriteCalls);
        }

        await using (var silent = new Harness())
        {
            silent.Dns.Handler = static _ => ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            await silent.Pipeline.ProcessPacketAsync(query);
            PipelineSnapshot snap = silent.Pipeline.Counters.GetSnapshot();
            Assert.Equal(1, snap.DnsIntercepted);
            Assert.Equal(0, snap.DnsFailed);
            Assert.Equal(0, snap.DnsReplied);
            Assert.Equal(0, snap.Dropped);
            Assert.Equal(0, silent.Device.WriteCalls);
            Assert.Equal(0, silent.Router.CallCount);
        }

        await using (var oversized = new Harness())
        {
            byte[] tooBig = new byte[UdpCodec.MaxPayloadIPv4 + 1];
            oversized.Dns.Handler = _ => ValueTask.FromResult<ReadOnlyMemory<byte>?>(tooBig);
            await oversized.Pipeline.ProcessPacketAsync(query);
            PipelineSnapshot snap = oversized.Pipeline.Counters.GetSnapshot();
            Assert.Equal(1, snap.DnsIntercepted);
            Assert.Equal(1, snap.DnsFailed);
            Assert.Equal(0, snap.DnsReplied);
            Assert.Equal(1, snap.Dropped);
            Assert.Equal(0, oversized.Device.WriteCalls);
        }
    }

    [Fact]
    public async Task DnsReplyWriteFailureIsCountedAndLaterReplySucceeds()
    {
        await using var h = new Harness();
        h.Dns.Handler = _ => ValueTask.FromResult<ReadOnlyMemory<byte>?>(DnsResponse);
        byte[] query = Packets.Udp4(Packets.ClientA, 5000, Packets.DnsServer, 53, DnsQuery);
        h.Device.WriteException = new IOException("tun write failed");

        await h.Pipeline.ProcessPacketAsync(query);
        PipelineSnapshot snap = h.Pipeline.Counters.GetSnapshot();
        Assert.Equal(1, snap.WriteFailed);
        Assert.Equal(1, snap.Dropped);
        Assert.Equal(1, snap.DnsIntercepted);
        Assert.Equal(0, snap.DnsReplied);
        Assert.Equal(0, snap.PacketsOut);
        Assert.Equal(0, snap.BytesOut);

        h.Device.WriteException = null;
        await h.Pipeline.ProcessPacketAsync(query);
        byte[] reply = await h.Device.ReadWrittenAsync();
        snap = h.Pipeline.Counters.GetSnapshot();
        Assert.Equal(1, snap.WriteFailed);
        Assert.Equal(1, snap.Dropped);
        Assert.Equal(2, snap.DnsIntercepted);
        Assert.Equal(1, snap.DnsReplied);
        Assert.Equal(1, snap.PacketsOut);
        Assert.Equal((long)reply.Length, snap.BytesOut);
        Assert.Equal(DnsResponse, Packets.DecodeUdp(reply).Payload);
        Assert.False(h.Device.TryReadWritten(out _));
    }

    [Fact]
    public async Task DnsInterceptionCanBeDisabledAndThenUsesRouting()
    {
        await using var h = new Harness(new TunPipelineOptions { InterceptDns = false });
        h.Router.Handler = (_, _) => FlowDecision.Proxy();
        h.Dns.Handler = _ => ValueTask.FromResult<ReadOnlyMemory<byte>?>(DnsResponse);
        byte[] query = Packets.Udp4(Packets.ClientA, 5000, Packets.DnsServer, 53, DnsQuery);

        await h.Pipeline.ProcessPacketAsync(query);
        Assert.Equal(0, h.Dns.Calls);
        Assert.Equal(1, h.Router.CallCount);
        Assert.Equal(1, h.Proxy.SentCount);
        SentDatagram sent = h.Proxy.Sent[0];
        Assert.Equal(new DatagramEndpoint(Packets.DnsServer, 53), sent.Remote);
        Assert.Equal(DnsQuery, sent.Payload);
        PipelineSnapshot snap = h.Pipeline.Counters.GetSnapshot();
        Assert.Equal(0, snap.DnsIntercepted);
        Assert.Equal(1, snap.UdpForwarded);
        Assert.Equal(0, snap.Dropped);
    }

    [Fact]
    public async Task Ipv6DnsInterceptionUsesReplyHopLimitAndSwappedEndpoints()
    {
        await using var h = new Harness(new TunPipelineOptions { AllowIpv6 = true, ReplyHopLimit = 33 });
        h.Dns.Handler = _ => ValueTask.FromResult<ReadOnlyMemory<byte>?>(DnsResponse);
        byte[] query = Packets.Udp6(Packets.ClientV6, 5353, DnsServerV6, 53, DnsQuery);

        await h.Pipeline.ProcessPacketAsync(query);
        byte[] reply = await h.Device.ReadWrittenAsync();
        var (ip, udp, payload) = Packets.DecodeUdp(reply);
        Assert.Equal(IpVersion.IPv6, ip.Version);
        Assert.Equal(DnsServerV6, ip.Source);
        Assert.Equal(Packets.ClientV6, ip.Destination);
        Assert.Equal(53, udp.SourcePort);
        Assert.Equal(5353, udp.DestinationPort);
        Assert.Equal((byte)33, ip.HopLimit);
        Assert.Equal(DnsResponse, payload);
        Assert.Equal(V6UdpFlow(Packets.ClientV6, 5353, DnsServerV6, 53), Assert.Single(h.Dns.Requests).Flow);
        Assert.Equal(0, h.Router.CallCount);
        PipelineSnapshot snap = h.Pipeline.Counters.GetSnapshot();
        Assert.Equal(1, snap.DnsIntercepted);
        Assert.Equal(1, snap.DnsReplied);
        Assert.Equal(0, snap.Dropped);
        Assert.Equal(1, snap.PacketsOut);
    }

    [Fact]
    public async Task TcpPacketsAreDelegatedToTerminatorAndRepliesWrittenBack()
    {
        await using var h = new Harness();
        h.Router.Handler = (_, _) => throw new InvalidOperationException("router must not be consulted for TCP");
        byte[] syn = Packets.Tcp4(Packets.ClientA, 40000, Packets.Server, 443, 1000, 0, TcpFlags.Syn);
        byte[] synAck = Packets.Tcp4(Packets.Server, 443, Packets.ClientA, 40000, 5000, 1001, TcpFlags.Syn | TcpFlags.Ack);
        h.Tcp.Handler = _ => ValueTask.FromResult(TcpTerminationResult.FromPacket(synAck));

        await h.Pipeline.ProcessPacketAsync(syn);
        byte[] reply = await h.Device.ReadWrittenAsync();
        Assert.Equal(synAck, reply);

        TcpCapture capture = Assert.Single(h.Tcp.Captures);
        Assert.Equal(IpVersion.IPv4, capture.Version);
        Assert.Equal(Packets.ClientA, capture.SourceAddress);
        Assert.Equal(Packets.Server, capture.DestinationAddress);
        Assert.Equal(40000, capture.SourcePort);
        Assert.Equal(443, capture.DestinationPort);
        Assert.Equal(1000u, capture.SequenceNumber);
        Assert.Equal(0u, capture.AcknowledgmentNumber);
        Assert.Equal(TcpFlags.Syn, capture.Flags);
        Assert.Equal((ushort)65535, capture.Window);
        Assert.Equal((ushort)0, capture.UrgentPointer);
        Assert.Equal((byte)64, capture.HopLimit);
        Assert.Equal((byte)0, capture.TrafficClass);
        Assert.Equal(20, capture.HeaderLength);
        Assert.Empty(capture.Options);
        Assert.Empty(capture.Payload);
        Assert.Equal(syn.Length, capture.RawLength);

        Assert.Equal(0, h.Router.CallCount);
        Assert.Equal(0, h.Dns.Calls);
        Assert.Equal(0, h.Direct.SentCount);
        Assert.Equal(0, h.Proxy.SentCount);
        Assert.Equal(0, h.Pipeline.Nat.GetSnapshot().ActiveSessions);
        PipelineSnapshot snap = h.Pipeline.Counters.GetSnapshot();
        Assert.Equal(1, snap.TcpDelegated);
        Assert.Equal(1, snap.TcpReplyPackets);
        Assert.Equal(1, snap.PacketsIn);
        Assert.Equal(1, snap.PacketsOut);
        Assert.Equal((long)reply.Length, snap.BytesOut);
        Assert.Equal(0, snap.Dropped);
        Assert.Equal(0, snap.UdpForwarded);
    }

    [Fact]
    public async Task TcpTerminatorReturnsMultiplePacketsAndSkipsEmptyOnes()
    {
        await using var h = new Harness();
        byte[] syn = Packets.Tcp4(Packets.ClientA, 40000, Packets.Server, 443, 1000, 0, TcpFlags.Syn);
        byte[] replyA = Packets.Tcp4(Packets.Server, 443, Packets.ClientA, 40000, 5000, 1001, TcpFlags.Syn | TcpFlags.Ack);
        byte[] replyB = Packets.Tcp4(Packets.Server, 443, Packets.ClientA, 40000, 5001, 1001, TcpFlags.Psh | TcpFlags.Ack, "server data"u8);
        h.Tcp.Handler = _ => ValueTask.FromResult(TcpTerminationResult.FromPackets(replyA, ReadOnlyMemory<byte>.Empty, replyB));

        await h.Pipeline.ProcessPacketAsync(syn);
        byte[] first = await h.Device.ReadWrittenAsync();
        byte[] second = await h.Device.ReadWrittenAsync();
        Assert.Equal(replyA, first);
        Assert.Equal(replyB, second);
        Assert.False(h.Device.TryReadWritten(out _));

        PipelineSnapshot snap = h.Pipeline.Counters.GetSnapshot();
        Assert.Equal(1, snap.TcpDelegated);
        Assert.Equal(2, snap.TcpReplyPackets);
        Assert.Equal(2, snap.PacketsOut);
        Assert.Equal((long)(replyA.Length + replyB.Length), snap.BytesOut);
        Assert.Equal(0, snap.Dropped);
    }

    [Fact]
    public async Task Tcp6MetadataIsForwardedAndIpv6GateAppliesBeforeTermination()
    {
        byte[] options = { 1, 1, 8, 10, 0, 0, 0, 1, 0, 0, 0, 0 };
        byte[] tcp6 = Packets.Tcp6(Packets.ClientV6, 40001, Packets.ServerV6, 80, 7, 9, TcpFlags.Psh | TcpFlags.Ack, "abc"u8, options);

        await using (var disabled = new Harness())
        {
            await disabled.Pipeline.ProcessPacketAsync(tcp6);
            Assert.Equal(0, disabled.Tcp.Calls);
            Assert.Equal(1, disabled.Pipeline.Counters.GetSnapshot().Ipv6Disabled);
            Assert.Equal(1, disabled.Pipeline.Counters.GetSnapshot().Dropped);
        }

        await using var h = new Harness(new TunPipelineOptions { AllowIpv6 = true });
        h.Tcp.Handler = _ => ValueTask.FromResult(TcpTerminationResult.Empty);
        await h.Pipeline.ProcessPacketAsync(tcp6);

        TcpCapture capture = Assert.Single(h.Tcp.Captures);
        Assert.Equal(IpVersion.IPv6, capture.Version);
        Assert.Equal(Packets.ClientV6, capture.SourceAddress);
        Assert.Equal(Packets.ServerV6, capture.DestinationAddress);
        Assert.Equal(40001, capture.SourcePort);
        Assert.Equal(80, capture.DestinationPort);
        Assert.Equal(7u, capture.SequenceNumber);
        Assert.Equal(9u, capture.AcknowledgmentNumber);
        Assert.Equal(TcpFlags.Psh | TcpFlags.Ack, capture.Flags);
        Assert.Equal(32, capture.HeaderLength);
        Assert.Equal(options, capture.Options);
        Assert.Equal("abc"u8.ToArray(), capture.Payload);
        Assert.Equal(tcp6.Length, capture.RawLength);
        Assert.Equal(64, capture.HopLimit);

        PipelineSnapshot snap = h.Pipeline.Counters.GetSnapshot();
        Assert.Equal(1, snap.TcpDelegated);
        Assert.Equal(0, snap.TcpReplyPackets);
        Assert.Equal(0, snap.PacketsOut);
        Assert.Equal(0, snap.Dropped);
        Assert.Equal(0, h.Device.WriteCalls);
    }

    [Fact]
    public async Task TcpUnavailableRejectAndFailureAreCounted()
    {
        byte[] syn = Packets.Tcp4(Packets.ClientA, 40000, Packets.Server, 443, 1000, 0, TcpFlags.Syn);

        await using (var withoutTerminator = new Harness(withTcp: false))
        {
            await withoutTerminator.Pipeline.ProcessPacketAsync(syn);
            Assert.Null(withoutTerminator.Pipeline.TcpTerminator);
            PipelineSnapshot snap = withoutTerminator.Pipeline.Counters.GetSnapshot();
            Assert.Equal(1, snap.TcpUnavailable);
            Assert.Equal(1, snap.Dropped);
            Assert.Equal(0, snap.TcpDelegated);
            Assert.Equal(0, withoutTerminator.Device.WriteCalls);
        }

        await using var h = new Harness();
        h.Tcp.Handler = static _ => ValueTask.FromResult(TcpTerminationResult.Reject);
        await h.Pipeline.ProcessPacketAsync(syn);
        PipelineSnapshot rejected = h.Pipeline.Counters.GetSnapshot();
        Assert.Equal(1, rejected.TcpDelegated);
        Assert.Equal(1, rejected.TcpRejected);
        Assert.Equal(1, rejected.Dropped);
        Assert.Equal(0, rejected.TcpReplyPackets);
        Assert.Equal(0, h.Device.WriteCalls);

        h.Tcp.Handler = static _ => throw new InvalidOperationException("tcp stack bug");
        await h.Pipeline.ProcessPacketAsync(syn);
        PipelineSnapshot failed = h.Pipeline.Counters.GetSnapshot();
        Assert.Equal(1, failed.TcpDelegated);
        Assert.Equal(1, failed.TcpRejected);
        Assert.Equal(1, failed.TcpFailed);
        Assert.Equal(2, failed.Dropped);
        Assert.Equal(0, failed.TcpReplyPackets);
        Assert.Equal(0, h.Device.WriteCalls);

        // The terminator property is assignable after construction.
        h.Pipeline.TcpTerminator = null;
        Assert.Null(h.Pipeline.TcpTerminator);
        await h.Pipeline.ProcessPacketAsync(syn);
        Assert.Equal(1, h.Pipeline.Counters.GetSnapshot().TcpUnavailable);
        h.Pipeline.TcpTerminator = h.Tcp;
        Assert.Same(h.Tcp, h.Pipeline.TcpTerminator);
        h.Tcp.Handler = static _ => ValueTask.FromResult(TcpTerminationResult.Empty);
        await h.Pipeline.ProcessPacketAsync(syn);
        PipelineSnapshot after = h.Pipeline.Counters.GetSnapshot();
        Assert.Equal(2, after.TcpDelegated);
        Assert.Equal(3, after.Dropped);
        Assert.Equal(1, after.TcpUnavailable);
        Assert.Equal(3, h.Tcp.Calls);
        Assert.Equal(0, after.PacketsOut);
    }

    [Fact]
    public async Task ProtectedDestinationsAreNeverRoutedOrIntercepted()
    {
        await using var h = new Harness(new TunPipelineOptions { AllowIpv6 = true });
        h.Router.Handler = (_, _) => FlowDecision.Proxy("any rule");
        h.Dns.Handler = _ => ValueTask.FromResult<ReadOnlyMemory<byte>?>(DnsResponse);
        string[] protectedV4 =
        {
            "127.0.0.1", "127.255.255.254", "169.254.10.20", "224.0.0.1", "239.1.2.3", "255.255.255.255", "0.0.0.0",
        };
        string[] protectedV6 =
        {
            "::1", "fe80::1234", "ff02::1", "ff05::1:3", "::", "::ffff:127.0.0.1", "::ffff:169.254.1.1",
        };

        var packets = new List<byte[]>();
        foreach (string text in protectedV4)
            packets.Add(Packets.Udp4(Packets.ClientA, 5000, IpAddress.Parse(text), 53, DnsQuery));
        foreach (string text in protectedV6)
            packets.Add(Packets.Udp6(Packets.ClientV6, 5000, IpAddress.Parse(text), 53, DnsQuery));

        foreach (byte[] packet in packets) await h.Pipeline.ProcessPacketAsync(packet);

        Assert.Equal(0, h.Router.CallCount);
        Assert.Equal(0, h.Dns.Calls);
        Assert.Equal(0, h.Direct.SentCount);
        Assert.Equal(0, h.Proxy.SentCount);
        Assert.Equal(0, h.Device.WriteCalls);
        Assert.Empty(h.Pipeline.Nat.GetSessions());
        PipelineSnapshot snap = h.Pipeline.Counters.GetSnapshot();
        Assert.Equal(packets.Count, snap.Protected);
        Assert.Equal((long)packets.Count, snap.Dropped);
        Assert.Equal((long)packets.Count, snap.PacketsIn);
        Assert.Equal((long)packets.Sum(p => (long)p.Length), snap.BytesIn);
        Assert.Equal(0, snap.UdpForwarded);
        Assert.Equal(0, snap.DnsIntercepted);
        Assert.Equal(0, snap.PacketsOut);

        // Sanity check: a public destination on the same harness is still routed.
        await h.Pipeline.ProcessPacketAsync(Packets.Udp4(Packets.ClientA, 5000, Packets.Server, Packets.EchoPort, "public"u8));
        Assert.Equal(1, h.Router.CallCount);
        Assert.Equal(1, h.Proxy.SentCount);
        Assert.Equal(1, h.Pipeline.Counters.GetSnapshot().UdpForwarded);
    }

    [Fact]
    public async Task ThisNetworkDestinationsAreDroppedBeforeDirectRoutingForUdpAndTcp()
    {
        await using var h = new Harness();
        h.Router.Handler = (_, _) => FlowDecision.Direct("test would leak");
        h.Dns.Handler = _ => ValueTask.FromResult<ReadOnlyMemory<byte>?>(DnsResponse);
        IpAddress thisNetwork = IpAddress.Parse("0.0.0.1");
        byte[] udp = Packets.Udp4(Packets.ClientA, 5000, thisNetwork, 9000, "must-not-leak"u8);
        byte[] tcp = Packets.Tcp4(Packets.ClientA, 5001, thisNetwork, 443, 1000, 0, TcpFlags.Syn);

        await h.Pipeline.ProcessPacketAsync(udp);
        await h.Pipeline.ProcessPacketAsync(tcp);

        Assert.Equal(0, h.Router.CallCount);
        Assert.Equal(0, h.Dns.Calls);
        Assert.Equal(0, h.Direct.SentCount);
        Assert.Equal(0, h.Proxy.SentCount);
        Assert.Equal(0, h.Tcp.Calls);
        Assert.Equal(0, h.Device.WriteCalls);
        Assert.Empty(h.Pipeline.Nat.GetSessions());
        PipelineSnapshot snap = h.Pipeline.Counters.GetSnapshot();
        Assert.Equal(2, snap.Protected);
        Assert.Equal(2, snap.Dropped);
        Assert.Equal(2, snap.PacketsIn);
        Assert.Equal(0, snap.UdpForwarded);
        Assert.Equal(0, snap.TcpDelegated);

        // 0.0.0.0 itself keeps its existing protected behavior; a public destination still routes.
        await h.Pipeline.ProcessPacketAsync(Packets.Udp4(Packets.ClientA, 5000, IpAddress.Parse("0.0.0.0"), 9000, "x"u8));
        Assert.Equal(3, h.Pipeline.Counters.GetSnapshot().Protected);
        await h.Pipeline.ProcessPacketAsync(Packets.Udp4(Packets.ClientA, 5000, Packets.Server, Packets.EchoPort, "public"u8));
        Assert.Equal(1, h.Router.CallCount);
        Assert.Equal(1, h.Direct.SentCount);
        Assert.Equal(0, h.Proxy.SentCount);
    }

    [Fact]
    public async Task Ipv6PacketsAreDroppedByDefaultAndForwardedWhenEnabled()
    {
        byte[] v6Packet = Packets.Udp6(Packets.ClientV6, 6000, Packets.ServerV6, Packets.EchoPort, "v6 payload"u8);

        await using (var disabled = new Harness())
        {
            disabled.Router.Handler = (_, _) => FlowDecision.Proxy();
            await disabled.Pipeline.ProcessPacketAsync(v6Packet);
            PipelineSnapshot snap = disabled.Pipeline.Counters.GetSnapshot();
            Assert.Equal(1, snap.Ipv6Disabled);
            Assert.Equal(1, snap.Dropped);
            Assert.Equal(0, disabled.Router.CallCount);
            Assert.Equal(0, disabled.Proxy.SentCount);
            Assert.Equal(0, disabled.Direct.SentCount);
            Assert.Equal(0, disabled.Device.WriteCalls);
        }

        await using var h = new Harness(new TunPipelineOptions { AllowIpv6 = true });
        h.Router.Handler = (_, _) => FlowDecision.Proxy();
        h.Device.Enqueue(v6Packet);
        Task run = h.RunAsync();
        await TestWait.UntilAsync(() => h.Proxy.SentCount == 1, because: "v6 datagram handed to proxy transport");
        SentDatagram sent = h.Proxy.Sent[0];
        Assert.Equal(new DatagramEndpoint(Packets.ServerV6, Packets.EchoPort), sent.Remote);
        Assert.Equal("v6 payload"u8.ToArray(), sent.Payload);
        Assert.Equal(V6UdpFlow(Packets.ClientV6, 6000, Packets.ServerV6, Packets.EchoPort), h.Router.Calls[0]);

        h.Proxy.PushData(sent.LocalPort, sent.Remote, "v6 reply"u8.ToArray());
        byte[] reply = await h.Device.ReadWrittenAsync();
        var (ip, udp, payload) = Packets.DecodeUdp(reply);
        Assert.Equal(IpVersion.IPv6, ip.Version);
        Assert.Equal(Packets.ServerV6, ip.Source);
        Assert.Equal(Packets.ClientV6, ip.Destination);
        Assert.Equal(Packets.EchoPort, udp.SourcePort);
        Assert.Equal(6000, udp.DestinationPort);
        Assert.Equal((byte)64, ip.HopLimit);
        Assert.Equal("v6 reply"u8.ToArray(), payload);

        h.Device.Close();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        PipelineSnapshot after = h.Pipeline.Counters.GetSnapshot();
        Assert.Equal(0, after.Ipv6Disabled);
        Assert.Equal(1, after.UdpForwarded);
        Assert.Equal(1, after.PacketsOut);
        Assert.Equal(0, after.Dropped);
        UdpNatSnapshot nat = h.Pipeline.Nat.GetSnapshot();
        Assert.Equal(1, nat.SessionsCreated);
        Assert.Equal(1, nat.ActiveSessions);
        Assert.Equal(1, nat.InboundDatagrams);
    }

    [Fact]
    public async Task FragmentedPacketsAreDroppedBeforeRouting()
    {
        byte[] udp4 = Packets.Udp4(Packets.ClientA, 5000, Packets.Server, Packets.EchoPort, "fragmented"u8);
        byte[] firstFragment = Packets.WithIPv4Fragment(udp4, moreFragments: true, fragmentOffset: 0);
        byte[] laterFragment = Packets.WithIPv4Fragment(udp4, moreFragments: false, fragmentOffset: 8);

        await using var h = new Harness(new TunPipelineOptions { AllowIpv6 = true });
        h.Router.Handler = (_, _) => FlowDecision.Proxy();
        await h.Pipeline.ProcessPacketAsync(firstFragment);
        await h.Pipeline.ProcessPacketAsync(laterFragment);
        byte[] udp6 = Packets.Udp6(Packets.ClientV6, 6000, Packets.ServerV6, Packets.EchoPort, "fragmented v6"u8);
        await h.Pipeline.ProcessPacketAsync(Ipv6WithFragmentHeader(udp6));

        PipelineSnapshot snap = h.Pipeline.Counters.GetSnapshot();
        Assert.Equal(3, snap.Fragmented);
        Assert.Equal(3, snap.Dropped);
        Assert.Equal(0, h.Router.CallCount);
        Assert.Equal(0, h.Proxy.SentCount);
        Assert.Equal(0, h.Direct.SentCount);
        Assert.Equal(0, h.Device.WriteCalls);
        Assert.Empty(h.Pipeline.Nat.GetSessions());
    }

    [Fact]
    public async Task IcmpAndUnknownProtocolsAreDroppedWithCountedReasons()
    {
        await using var h = new Harness(new TunPipelineOptions { AllowIpv6 = true });
        h.Router.Handler = (_, _) => FlowDecision.Proxy();
        byte[] icmp4 = Convert.FromHexString("450000380000400040014e52c6336435c000020a0303464100000000450000350000400040114e45c000020ac6336435303900350021862c");
        byte[] icmp6 = Convert.FromHexString("6000000000383a4020010db800000000000000000000005320010db800000000000000000000000101048e3200000000600000000021114020010db800000000000000000000000120010db800000000000000000000005330390035002116da");
        byte[] unknown4 = Packets.Udp4(Packets.ClientA, 5000, Packets.Server, Packets.EchoPort, "x"u8);
        unknown4[9] = 47;
        Packets.FixIPv4HeaderChecksum(unknown4);
        byte[] unknown6 = Packets.Udp6(Packets.ClientV6, 6000, Packets.ServerV6, Packets.EchoPort, "x"u8);
        unknown6[6] = 47;

        await h.Pipeline.ProcessPacketAsync(icmp4);
        await h.Pipeline.ProcessPacketAsync(icmp6);
        await h.Pipeline.ProcessPacketAsync(unknown4);
        await h.Pipeline.ProcessPacketAsync(unknown6);

        PipelineSnapshot snap = h.Pipeline.Counters.GetSnapshot();
        Assert.Equal(2, snap.Icmp);
        Assert.Equal(2, snap.UnsupportedProtocol);
        Assert.Equal(4, snap.Dropped);
        Assert.Equal(4, snap.PacketsIn);
        Assert.Equal(0, snap.UdpForwarded);
        Assert.Equal(0, h.Router.CallCount);
        Assert.Equal(0, h.Proxy.SentCount);
        Assert.Equal(0, h.Device.WriteCalls);
    }

    [Fact]
    public async Task MalformedPacketsNeverEscapeAndAreCounted()
    {
        await using var h = new Harness();
        h.Router.Handler = (_, _) => FlowDecision.Reject("fuzz");
        byte[] valid = Packets.Udp4(Packets.ClientA, 5000, Packets.Server, Packets.EchoPort, "payload"u8);
        byte[] badTransportChecksum = Packets.CorruptUdpPayload(valid);
        byte[] badHeaderChecksum = (byte[])valid.Clone();
        badHeaderChecksum[10] ^= 0xFF;
        byte[] invalidIhl = (byte[])valid.Clone();
        invalidIhl[0] = 0x44;
        Packets.FixIPv4HeaderChecksum(invalidIhl);
        var malformed = new List<byte[]>
        {
            Array.Empty<byte>(),
            new byte[] { 0x45 },
            valid.AsSpan(0, 15).ToArray(),
            valid.AsSpan(0, valid.Length - 1).ToArray(),
            invalidIhl,
            new byte[70000],
        };

        foreach (byte[] packet in malformed) await h.Pipeline.ProcessPacketAsync(packet);
        await h.Pipeline.ProcessPacketAsync(badHeaderChecksum);
        await h.Pipeline.ProcessPacketAsync(badTransportChecksum);

        PipelineSnapshot snap = h.Pipeline.Counters.GetSnapshot();
        Assert.Equal(malformed.Count, snap.Malformed);
        Assert.Equal(2, snap.BadChecksum);
        Assert.Equal(malformed.Count + 2, snap.Dropped);
        Assert.Equal(malformed.Count + 2, snap.PacketsIn);
        Assert.Equal(0, h.Router.CallCount);
        Assert.Equal(0, h.Proxy.SentCount);
        Assert.Equal(0, h.Direct.SentCount);
        Assert.Equal(0, h.Device.WriteCalls);

        // Random and mutated inputs must never throw out of the pipeline or produce replies.
        var random = new Random(20261225);
        long expectedBytes = snap.BytesIn;
        long expectedPackets = snap.PacketsIn;
        for (int i = 0; i < 300; i++)
        {
            int length = random.Next(0, 100);
            byte[] data = new byte[length];
            random.NextBytes(data);
            if (length > 0 && i % 3 == 0) data[0] = 0x45;
            if (length > 0 && i % 3 == 1) data[0] = 0x60;
            expectedBytes += length;
            expectedPackets++;
            await h.Pipeline.ProcessPacketAsync(data);
        }

        for (int i = 0; i < 150; i++)
        {
            byte[] mutated = (byte[])valid.Clone();
            int mutations = random.Next(1, 4);
            for (int m = 0; m < mutations; m++) mutated[random.Next(mutated.Length)] = (byte)random.Next(256);
            expectedBytes += mutated.Length;
            expectedPackets++;
            await h.Pipeline.ProcessPacketAsync(mutated);
        }

        PipelineSnapshot fuzzed = h.Pipeline.Counters.GetSnapshot();
        Assert.Equal(expectedPackets, fuzzed.PacketsIn);
        Assert.Equal(expectedBytes, fuzzed.BytesIn);
        Assert.Equal(0, fuzzed.PacketsOut);
        Assert.Equal(0, h.Device.WriteCalls);
        Assert.Equal(0, h.Proxy.SentCount);
        Assert.Equal(0, h.Direct.SentCount);
    }

    [Fact]
    public async Task CountersSnapshotIsBoundedAndConsistent()
    {
        await using var h = new Harness(withDns: false, withProxy: false, withTcp: false);
        h.Router.Handler = (flow, _) => flow.DestinationPort == 9001 ? FlowDecision.Direct() : FlowDecision.Proxy();
        byte[] icmp4 = Convert.FromHexString("450000380000400040014e52c6336435c000020a0303464100000000450000350000400040114e45c000020ac6336435303900350021862c");
        byte[] unknown4 = Packets.Udp4(Packets.ClientA, 5000, Packets.Server, Packets.EchoPort, "x"u8);
        unknown4[9] = 47;
        Packets.FixIPv4HeaderChecksum(unknown4);

        await h.Pipeline.ProcessPacketAsync(new byte[] { 1, 2, 3 });
        await h.Pipeline.ProcessPacketAsync(Packets.Udp4(Packets.ClientA, 5000, IpAddress.Parse("127.0.0.1"), 9000, "x"u8));
        await h.Pipeline.ProcessPacketAsync(icmp4);
        await h.Pipeline.ProcessPacketAsync(unknown4);
        await h.Pipeline.ProcessPacketAsync(Packets.Udp4(Packets.ClientA, 5000, Packets.DnsServer, 53, DnsQuery));
        await h.Pipeline.ProcessPacketAsync(Packets.Udp4(Packets.ClientA, 5000, Packets.Server, 9000, "x"u8));
        h.Direct.SendException = new IOException("direct transport down");
        await h.Pipeline.ProcessPacketAsync(Packets.Udp4(Packets.ClientA, 5000, Packets.Server, 9001, "x"u8));
        await h.Pipeline.ProcessPacketAsync(Packets.Tcp4(Packets.ClientA, 40000, Packets.Server, 443, 1, 0, TcpFlags.Syn));
        await h.Pipeline.ProcessPacketAsync(Packets.WithIPv4Fragment(Packets.Udp4(Packets.ClientA, 5000, Packets.Server, 9001, "x"u8), true, 0));
        await h.Pipeline.ProcessPacketAsync(Packets.Udp6(Packets.ClientV6, 6000, Packets.ServerV6, Packets.EchoPort, "x"u8));

        PipelineSnapshot snap = h.Pipeline.Counters.GetSnapshot();
        var fields = new (DropReason Reason, long Value)[]
        {
            (DropReason.Malformed, snap.Malformed),
            (DropReason.BadChecksum, snap.BadChecksum),
            (DropReason.Fragmented, snap.Fragmented),
            (DropReason.Ipv6Disabled, snap.Ipv6Disabled),
            (DropReason.Protected, snap.Protected),
            (DropReason.UnsupportedProtocol, snap.UnsupportedProtocol),
            (DropReason.Icmp, snap.Icmp),
            (DropReason.DnsFailed, snap.DnsFailed),
            (DropReason.DnsUnavailable, snap.DnsUnavailable),
            (DropReason.RouteRejected, snap.RouteRejected),
            (DropReason.NoTransport, snap.NoTransport),
            (DropReason.DatagramTooLarge, snap.DatagramTooLarge),
            (DropReason.NatTableFull, snap.NatTableFull),
            (DropReason.TcpUnavailable, snap.TcpUnavailable),
            (DropReason.TcpRejected, snap.TcpRejected),
            (DropReason.TcpFailed, snap.TcpFailed),
            (DropReason.TransportFailed, snap.TransportFailed),
            (DropReason.WriteFailed, snap.WriteFailed),
        };
        Assert.All(fields, f => Assert.Equal(h.Pipeline.Counters.GetDropCount(f.Reason), f.Value));
        long sum = 0;
        foreach (var field in fields) sum += field.Value;
        Assert.Equal(sum, snap.Dropped);
        Assert.Equal(10, snap.Dropped);
        Assert.Equal(1, snap.Malformed);
        Assert.Equal(1, snap.Protected);
        Assert.Equal(1, snap.Icmp);
        Assert.Equal(1, snap.UnsupportedProtocol);
        Assert.Equal(1, snap.DnsUnavailable);
        Assert.Equal(1, snap.NoTransport);
        Assert.Equal(1, snap.TransportFailed);
        Assert.Equal(1, snap.TcpUnavailable);
        Assert.Equal(1, snap.Fragmented);
        Assert.Equal(1, snap.Ipv6Disabled);
        Assert.Equal(10, snap.PacketsIn);
        Assert.Equal(0, snap.PacketsOut);
        Assert.Equal(0, snap.BytesOut);
        Assert.Equal(0, snap.UdpForwarded);
        Assert.Equal(0, h.Device.WriteCalls);
        Assert.Throws<ArgumentOutOfRangeException>(() => h.Pipeline.Counters.GetDropCount((DropReason)18));
        Assert.Throws<ArgumentOutOfRangeException>(() => h.Pipeline.Counters.GetDropCount((DropReason)255));
    }

    [Fact]
    public async Task DeviceReadErrorEndsLoopNormallyAndIsCounted()
    {
        await using var h = new Harness();
        h.Device.ReadException = new IOException("tun gone");
        Task run = h.RunAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        PipelineSnapshot snap = h.Pipeline.Counters.GetSnapshot();
        Assert.Equal(1, snap.DeviceReadErrors);
        Assert.Equal(0, snap.PacketsIn);
        Assert.Equal(0, snap.Dropped);
        Assert.True(h.Device.ReadCalls >= 1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Pipeline.RunAsync().AsTask());
    }

    [Fact]
    public async Task OversizedDeviceReadIsCountedMalformedAndLoopContinues()
    {
        await using var h = new Harness(new TunPipelineOptions { MaxPacketLength = 60 });
        h.Router.Handler = (_, _) => FlowDecision.Proxy();
        byte[] big = Packets.Udp4(Packets.ClientA, 5000, Packets.Server, Packets.EchoPort, new byte[200]);
        byte[] small = Packets.Udp4(Packets.ClientA, 5000, Packets.Server, Packets.EchoPort, "tiny"u8);
        Assert.True(big.Length > 60);
        Assert.True(small.Length <= 60);
        h.Device.Enqueue(big);
        h.Device.Enqueue(small);
        Task run = h.RunAsync();

        await TestWait.UntilAsync(() => h.Proxy.SentCount == 1, because: "small packet after oversized read");
        SentDatagram sent = h.Proxy.Sent[0];
        Assert.Equal("tiny"u8.ToArray(), sent.Payload);
        PipelineSnapshot mid = h.Pipeline.Counters.GetSnapshot();
        Assert.Equal(1, mid.Malformed);
        Assert.Equal(1, mid.PacketsIn);
        Assert.Equal((long)small.Length, mid.BytesIn);
        Assert.Equal(1, mid.UdpForwarded);

        h.Proxy.PushData(sent.LocalPort, sent.Remote, "ok"u8.ToArray());
        byte[] reply = await h.Device.ReadWrittenAsync();
        Assert.Equal("ok"u8.ToArray(), Packets.DecodeUdp(reply).Payload);
        h.Device.Close();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        PipelineSnapshot after = h.Pipeline.Counters.GetSnapshot();
        Assert.Equal(1, after.Malformed);
        Assert.Equal(1, after.PacketsOut);
        Assert.Equal(0, after.DeviceReadErrors);
    }

    [Fact]
    public async Task NatReplyWriteFailureIsCountedAndPumpKeepsRunning()
    {
        await using var h = new Harness();
        h.Router.Handler = (_, _) => FlowDecision.Proxy();
        h.Device.Enqueue(Packets.Udp4(Packets.ClientA, 5000, Packets.Server, Packets.EchoPort, "ping"u8));
        Task run = h.RunAsync();
        await TestWait.UntilAsync(() => h.Proxy.SentCount == 1, because: "NAT send before forced write failure");
        SentDatagram sent = h.Proxy.Sent[0];

        h.Device.WriteException = new IOException("tun write failed");
        h.Proxy.PushData(sent.LocalPort, sent.Remote, "lost"u8.ToArray());
        await TestWait.UntilAsync(() => h.Pipeline.Nat.GetSnapshot().OutputErrors == 1, because: "NAT observed the failed reply write");
        PipelineSnapshot failed = h.Pipeline.Counters.GetSnapshot();
        Assert.Equal(1, failed.WriteFailed);
        Assert.Equal(1, failed.Dropped);
        Assert.Equal(0, failed.PacketsOut);
        Assert.Equal(0, failed.BytesOut);
        UdpNatSnapshot nat = h.Pipeline.Nat.GetSnapshot();
        Assert.Equal(1, nat.OutputErrors);
        Assert.Equal(0, nat.InboundDatagrams);
        Assert.Equal(1, nat.ActiveSessions);

        h.Device.WriteException = null;
        h.Proxy.PushData(sent.LocalPort, sent.Remote, "delivered"u8.ToArray());
        byte[] reply = await h.Device.ReadWrittenAsync();
        Assert.Equal("delivered"u8.ToArray(), Packets.DecodeUdp(reply).Payload);
        await TestWait.UntilAsync(() => h.Pipeline.Nat.GetSnapshot().InboundDatagrams == 1, because: "second reply delivered");
        PipelineSnapshot after = h.Pipeline.Counters.GetSnapshot();
        Assert.Equal(1, after.WriteFailed);
        Assert.Equal(1, after.Dropped);
        Assert.Equal(1, after.PacketsOut);
        Assert.Equal((long)reply.Length, after.BytesOut);
        Assert.Equal(1, after.UdpForwarded);
        Assert.Equal(1, h.Pipeline.Nat.GetSnapshot().OutputErrors);
        Assert.False(h.Device.TryReadWritten(out _));

        h.Device.Close();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task DisposeCancelsRunningLoopDisposesResourcesAndRejectsFurtherCalls()
    {
        var h = new Harness();
        Task run = h.RunAsync();
        byte[] query = Packets.Udp4(Packets.ClientA, 5000, Packets.Server, Packets.EchoPort, "x"u8);

        await h.Pipeline.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(h.Device.Disposed);
        Assert.True(h.Direct.Disposed);
        Assert.True(h.Proxy.Disposed);
        Assert.Equal(0, h.Pipeline.Nat.GetSnapshot().ActiveSessions);
        Assert.Empty(h.Pipeline.Nat.GetSessions());

        await h.Pipeline.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)); // idempotent
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await h.Pipeline.ProcessPacketAsync(query));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await h.Pipeline.WritePacketAsync(query));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => h.Pipeline.RunAsync().AsTask());
        await h.DisposeAsync();
    }

    [Fact]
    public async Task ConstructorValidatesArgumentsAndOptions()
    {
        var device = new FakeTunDevice();
        var router = new FakeRouter();
        Assert.Throws<ArgumentNullException>(() => new TunPipeline(null!, router));
        Assert.Throws<ArgumentNullException>(() => new TunPipeline(device, null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TunPipeline(device, router, new TunPipelineOptions { MaxPacketLength = 39 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TunPipeline(device, router, new TunPipelineOptions { MaxPacketLength = IpPacketCodec.MaxPacketLength + 1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TunPipeline(device, router, new TunPipelineOptions { ReplyHopLimit = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TunPipeline(device, router, new TunPipelineOptions { Nat = new UdpNatOptions { MaxSessions = 0 } }));
        await Task.CompletedTask;
    }
}
