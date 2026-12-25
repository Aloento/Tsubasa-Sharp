using System.Net;
using System.Text;
using TsubasaSharp.Client.Net;

namespace TsubasaSharp.TcpStack.Tests;

/// <summary>
/// Exercises the real VpnHood LocalTcpStack through TunPipeline and an in-memory TUN device.
/// No OS TUN adapter, real network socket or external host is involved.
/// </summary>
public sealed class LocalTcpStackSmokeTests
{
    private const string ClientIp = "10.0.0.2";
    private const string ServerIp = "203.0.113.10";
    private const int ClientPort = 40000;
    private const int ServerPort = 443;

    [Fact]
    public async Task RealLocalTcpStack_HandshakeAcceptsFlowAndRelaysDataThroughTunPipeline()
    {
        const uint clientInitialSequence = 1_000;
        byte[] request = Encoding.UTF8.GetBytes("GET /smoke HTTP/1.1\r\nHost: stack\r\n\r\n");
        byte[] response = Encoding.UTF8.GetBytes("hello-from-the-real-user-space-stack");
        FakeTunDevice device = new();
        await using TunPipeline pipeline = new(device, new DirectRouter());
        DuplexStreamPair upstreamPair = DuplexStreamPair.Create();
        TaskCompletionSource<TcpFlowContext> accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        DelegateHandler handler = new((context, _) =>
        {
            accepted.TrySetResult(context);
            return ValueTask.FromResult<Stream>(upstreamPair.A);
        });
        VpnHoodTcpTerminator terminator = new(
            handler,
            options: new VpnHoodTcpTerminatorOptions { HandlerTimeout = TestTimeout.Value });
        try
        {
            pipeline.TcpTerminator = terminator;
            terminator.AttachSink(pipeline);

            // 1. A real SYN for an arbitrary destination port is handled by ListenAny().
            byte[] syn = BuildClientPacket(TcpFlags.Syn, clientInitialSequence, acknowledgment: 0);
            await pipeline.ProcessPacketAsync(syn).AsTask().WithTimeout("the SYN to be processed by TunPipeline");
            byte[] synAckPacket = await device.ReadWrittenAsync();
            ParseTcp(synAckPacket, out _, out ParsedTcpSegment synAck);
            Assert.Equal(TcpFlags.Syn | TcpFlags.Ack, synAck.Flags);
            Assert.Equal(ServerPort, synAck.SourcePort);
            Assert.Equal(ClientPort, synAck.DestinationPort);
            Assert.Equal(clientInitialSequence + 1, synAck.AcknowledgmentNumber);
            uint clientNextSequence = clientInitialSequence + 1;
            uint serverNextSequence = synAck.SequenceNumber + 1;

            // 2. The third handshake packet makes the stack publish the established flow.
            byte[] ack = BuildClientPacket(TcpFlags.Ack, clientNextSequence, serverNextSequence);
            await pipeline.ProcessPacketAsync(ack).AsTask().WithTimeout("the handshake ACK to be processed");
            TcpFlowContext context = await accepted.Task.WithTimeout("the real LocalTcpStack to accept the established flow");
            Assert.True(context.FlowId > 0);
            Assert.Equal(new IPEndPoint(IPAddress.Parse(ServerIp), ServerPort), context.Destination);
            Assert.Equal(new IPEndPoint(IPAddress.Parse(ClientIp), ClientPort), context.Source);
            Assert.False(context.CancellationToken.IsCancellationRequested);

            // 3. Client payload traverses the real stack, the adapter relay, and reaches the handler's upstream stream.
            byte[] data = BuildClientPacket(TcpFlags.Psh | TcpFlags.Ack, clientNextSequence, serverNextSequence, request);
            await pipeline.ProcessPacketAsync(data).AsTask().WithTimeout("the request segment to be processed");
            clientNextSequence += (uint)request.Length;
            byte[] requestAtUpstream = await ReadExactlyAsync(upstreamPair.B, request.Length)
                .WithTimeout("the client request to reach the handler's upstream stream");
            Assert.Equal(request, requestAtUpstream);

            // 4. Upstream bytes return through the adapter to the real stack and out of the pipeline to the TUN device.
            await upstreamPair.B.WriteAsync(response.AsMemory()).AsTask().WithTimeout("the upstream response to be queued");
            using MemoryStream responseReceivedByClient = new();
            while (responseReceivedByClient.Length < response.Length)
            {
                byte[] emitted = await device.ReadWrittenAsync();
                ParseTcp(emitted, out ParsedIpPacket ip, out ParsedTcpSegment tcp);
                Assert.Equal(IpProtocol.Tcp, ip.Protocol);
                if (tcp.SourcePort != ServerPort || tcp.DestinationPort != ClientPort)
                {
                    continue;
                }

                // Pure ACKs for the client request can precede the response payload.
                if (tcp.PayloadLength == 0)
                {
                    continue;
                }

                responseReceivedByClient.Write(tcp.GetPayload(emitted));
            }

            Assert.Equal(response, responseReceivedByClient.ToArray());
            serverNextSequence += (uint)response.Length;

            // 5. Acknowledge the response so the stack has no outstanding data, then inspect the shared counters.
            byte[] responseAck = BuildClientPacket(TcpFlags.Ack, clientNextSequence, serverNextSequence);
            await pipeline.ProcessPacketAsync(responseAck).AsTask().WithTimeout("the response ACK to be processed");
            await TestTimeout.UntilAsync(
                () =>
                {
                    TcpTerminatorStatistics current = terminator.GetStatistics();
                    return current.BytesClientToUpstream == request.Length
                        && current.BytesUpstreamToClient == response.Length
                        && current.EmittedPacketsQueued == current.EmittedPacketsWritten;
                },
                "the real-stack traffic to be relayed and the emit queue to drain");

            TcpTerminatorStatistics stats = terminator.GetStatistics();
            Assert.Equal(1, stats.AcceptedConnections);
            Assert.Equal(1, stats.ActiveConnections);
            Assert.Equal(0, stats.CompletedConnections);
            Assert.Equal(0, stats.FailedConnections);
            Assert.Equal(0, stats.RejectedConnections);
            Assert.Equal(0, stats.HandlerExceptions);
            Assert.Equal(0, stats.HandlerTimeouts);
            Assert.Equal(0, stats.RelayErrors);
            Assert.Equal(request.Length, stats.BytesClientToUpstream);
            Assert.Equal(response.Length, stats.BytesUpstreamToClient);
            Assert.Equal(stats.EmittedPacketsQueued, stats.EmittedPacketsWritten);
            Assert.True(stats.EmittedPacketsWritten >= 2, "At least the SYN-ACK and the response segment should be emitted.");
            Assert.Equal(0, stats.EmittedPacketsDropped);
            Assert.Equal(0, stats.EmittedOverflowDrops);
            Assert.Equal(0, stats.EmittedWriteFailures);
            Assert.Equal(0, stats.AcceptLoopErrors);
            Assert.Equal(0, stats.StackProcessingErrors);
            Assert.Equal(0, stats.InvalidPacketsIgnored);
            Assert.Equal(0, stats.NonTcpPacketsIgnored);
            Assert.Equal(4, stats.TcpPacketsProcessed);
            Assert.True(device.WriteCalls >= 2);
        }
        finally
        {
            // Reverse ownership order: stop TCP first, then the pipeline (which owns and disposes the TUN device).
            await terminator.DisposeAsync();
        }
    }

    private static byte[] BuildClientPacket(
        TcpFlags flags,
        uint sequence,
        uint acknowledgment,
        ReadOnlySpan<byte> payload = default)
        => IpPacketWriter.BuildTcp(
            IpVersion.IPv4,
            TestPackets.ClientAddress,
            ClientPort,
            TestPackets.ServerAddress,
            ServerPort,
            sequence,
            acknowledgment,
            flags,
            payload: payload);

    private static void ParseTcp(byte[] packet, out ParsedIpPacket ip, out ParsedTcpSegment tcp)
    {
        Assert.True(
            IpPacketCodec.TryParse(packet, out ip, out PacketError ipError),
            "The emitted packet did not parse as a valid IP packet: " + ipError);
        Assert.True(
            TcpCodec.TryParse(packet, ip, out tcp, out PacketError tcpError),
            "The emitted packet did not parse as a valid TCP segment: " + tcpError);
    }

    private static async Task<byte[]> ReadExactlyAsync(Stream stream, int count)
    {
        byte[] buffer = new byte[count];
        int received = 0;
        while (received < count)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(received, count - received)).ConfigureAwait(false);
            if (read == 0)
            {
                throw new IOException("The upstream stream reached EOF after " + received + " of " + count + " bytes.");
            }

            received += read;
        }

        return buffer;
    }
}
