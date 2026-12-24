using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using VpnHood.Net.TcpStack;

namespace TunStackSpike;

internal static class Program
{
    internal static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(3);

    private static async Task<int> Main(string[] args)
    {
        if (args.Contains("--memory")) {
            await MemoryProbe.RunAsync();
            return 0;
        }

        var tests = new (string Name, Func<Task> Run)[] {
            ("ipv4-handshake-echo-fin", Ipv4HandshakeEchoFinAsync),
            ("ipv6-handshake-echo-fin", Ipv6HandshakeEchoFinAsync),
            ("rto-retransmit-unacked-data", RtoRetransmitAsync),
            ("out-of-order-no-reassembly", OutOfOrderNoReassemblyAsync),
            ("unknown-endpoint-rst", UnknownEndpointRstAsync),
            ("max-connections-admission", MaxConnectionsAdmissionAsync)
        };

        var version = typeof(LocalTcpStack).Assembly.GetName().Version?.ToString() ?? "unknown";
        Console.WriteLine($"VpnHood.Net.TcpStack assembly version {version}");
        Console.WriteLine($"Host: {Environment.OSVersion}; runtime {Environment.Version}; {RuntimeInformation.ProcessArchitecture}");
        Console.WriteLine("Mode: unprivileged, in-process IP packet injection; no TUN device, driver or socket is used.");

        var failed = 0;
        foreach (var (name, run) in tests) {
            var clock = Stopwatch.StartNew();
            try {
                await run();
                Console.WriteLine($"PASS {name} ({clock.ElapsedMilliseconds} ms)");
            }
            catch (Exception ex) {
                failed++;
                Console.WriteLine($"FAIL {name} ({clock.ElapsedMilliseconds} ms): {ex.GetType().Name}: {ex.Message}");
                Console.Error.WriteLine(ex);
            }
        }

        Console.WriteLine($"Summary: {tests.Length - failed}/{tests.Length} passed");
        return failed == 0 ? 0 : 1;
    }

    internal static byte[] MssOption(ushort mss) =>
        [0x02, 0x04, (byte)(mss >> 8), (byte)(mss & 0xff)];

    internal static void Expect(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static async Task Ipv4HandshakeEchoFinAsync()
    {
        await using var session = SpikeSession.Create(
            IPAddress.Parse("10.0.0.1"), IPAddress.Parse("10.0.0.2"));
        await RunEchoRoundTripAsync(session, mss: 1460, label: "IPv4");
    }

    private static async Task Ipv6HandshakeEchoFinAsync()
    {
        await using var session = SpikeSession.Create(
            IPAddress.Parse("fd00:1::1"), IPAddress.Parse("fd00:1::2"));
        await RunEchoRoundTripAsync(session, mss: 1440, label: "IPv6");
    }

    private static async Task RunEchoRoundTripAsync(SpikeSession session, ushort mss, string label)
    {
        var client = await session.ConnectAsync(clientIsn: 1000, mss);
        using var handlerCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var echoTask = EchoAsync(client, handlerCts.Token);

        var payload = Encoding.UTF8.GetBytes($"Tsubasa-Sharp memory link echo over {label}: hello, stream");
        session.Peer.SendData(payload);

        var echoed = await ReceiveDataAsync(session.Peer, WaitTimeout);
        Expect(echoed.SourceAddress.Equals(session.ServerAddress) && echoed.SourcePort == session.ServerPort,
            "echo must come from the listened server endpoint");
        Expect(echoed.DestinationPort == session.Peer.ClientPort,
            "echo must return to the peer's source port");
        Expect(echoed.SequenceNumber == session.Peer.ServerNext,
            "echo starts at the next server sequence number");
        Expect(echoed.AcknowledgmentNumber == session.Peer.ClientNext,
            "echo acknowledges all data the peer sent");
        Expect(echoed.Payload.AsSpan().SequenceEqual(payload), "echoed bytes match the input");
        Expect(echoed.Window > 0, "the stack advertises a non-zero receive window");

        session.Peer.ServerNext = checked(session.Peer.ServerNext + (uint)echoed.Payload.Length);
        session.Peer.SendAck();
        session.Peer.SendFin();

        TcpSegment? serverFin = null;
        var receiveClock = Stopwatch.StartNew();
        while (receiveClock.Elapsed < WaitTimeout) {
            var segment = await session.Peer.ReceiveAsync(WaitTimeout - receiveClock.Elapsed);
            Expect(segment.IpChecksumValid && segment.TcpChecksumValid, "packet checksums from the stack are valid");
            if (segment.Fin) {
                serverFin = segment;
                break;
            }
        }

        Expect(serverFin is not null, "disposing the stream handler must send FIN");
        Expect(serverFin!.SequenceNumber == session.Peer.ServerNext, "server FIN follows the echoed data");
        Expect(serverFin.AcknowledgmentNumber == session.Peer.ClientNext, "server FIN acknowledges the peer's FIN");
        session.Peer.ServerNext = checked(session.Peer.ServerNext + 1);
        session.Peer.SendAck();
        await echoTask.WaitAsync(WaitTimeout);

        Console.WriteLine($"  {label}: SYN/SYN-ACK/ACK, echo {payload.Length} B, FIN/FIN; window={echoed.Window} B, MSS={mss}");
    }

    private static async Task EchoAsync(LocalTcpClient client, CancellationToken cancellationToken)
    {
        await using var owned = client;
        var buffer = new byte[8192];
        while (true) {
            var read = await owned.Stream.ReadAsync(buffer, cancellationToken);
            if (read == 0)
                return;
            await owned.Stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
    }

    private static async Task RtoRetransmitAsync()
    {
        var options = new LocalTcpStackOptions {
            MaxConnections = 8,
            AcceptQueueCapacity = 8,
            IdleTimeout = TimeSpan.FromSeconds(30),
            IdleCheckInterval = TimeSpan.FromSeconds(1),
            RetransmitTimeout = TimeSpan.FromMilliseconds(300),
            RetransmitMaxTimeout = TimeSpan.FromSeconds(1)
        };
        await using var session = SpikeSession.Create(
            IPAddress.Parse("10.0.0.1"), IPAddress.Parse("10.0.0.2"), options: options);
        using var client = await session.ConnectAsync(clientIsn: 1000, mss: 1460);

        var payload = Encoding.UTF8.GetBytes("unacknowledged payload -> RTO");
        await client.Stream.WriteAsync(payload);
        var first = await ReceiveDataAsync(session.Peer, WaitTimeout);
        Expect(first.SequenceNumber == session.Peer.ServerNext, "first data segment starts at SndNxt");
        Expect(first.Payload.AsSpan().SequenceEqual(payload), "first data payload matches");

        var rtoClock = Stopwatch.StartNew();
        var retransmit = await ReceiveDataAsync(session.Peer, TimeSpan.FromSeconds(3));
        rtoClock.Stop();
        Expect(retransmit.SequenceNumber == first.SequenceNumber, "retransmission reuses the original sequence number");
        Expect(retransmit.Payload.AsSpan().SequenceEqual(payload), "retransmission carries the original payload");

        session.Peer.ServerNext = checked(session.Peer.ServerNext + (uint)first.Payload.Length);
        session.Peer.SendAck();
        Console.WriteLine($"  RTO retransmission observed after {rtoClock.ElapsedMilliseconds} ms (configured RTO 300 ms)");
    }

    private static async Task OutOfOrderNoReassemblyAsync()
    {
        await using var session = SpikeSession.Create(
            IPAddress.Parse("10.0.0.1"), IPAddress.Parse("10.0.0.2"));
        using var client = await session.ConnectAsync(clientIsn: 2000, mss: 1460);

        var first = Enumerable.Range(0, 128).Select(value => (byte)value).ToArray();
        var second = Enumerable.Range(128, 128).Select(value => (byte)value).ToArray();
        var baseSequence = session.Peer.ClientNext;
        var secondSequence = checked(baseSequence + (uint)first.Length);
        var firstReceived = new byte[first.Length];
        var secondReceived = new byte[second.Length];

        var firstRead = client.Stream.ReadExactlyAsync(firstReceived).AsTask();
        session.Peer.SendSegment(secondSequence, second);

        var duplicateAck = await session.Peer.ReceiveAsync(WaitTimeout);
        Expect(duplicateAck.Ack && !duplicateAck.Syn && !duplicateAck.Fin && !duplicateAck.Reset,
            "a segment ahead of the gap should draw an ACK");
        Expect(duplicateAck.Payload.Length == 0, "the duplicate ACK carries no data");
        Expect(duplicateAck.AcknowledgmentNumber == baseSequence,
            "the duplicate ACK still names the missing first byte");
        Expect(!firstRead.IsCompleted, "the stack must not deliver the out-of-order second chunk");

        session.Peer.SendSegment(baseSequence, first);
        await firstRead.WaitAsync(WaitTimeout);
        Expect(firstReceived.AsSpan().SequenceEqual(first), "the in-order first chunk is delivered");

        var firstAck = await ReceivePureAckAsync(session.Peer, WaitTimeout);
        Expect(firstAck.AcknowledgmentNumber == secondSequence,
            "the ACK covers only the contiguous first chunk, not the dropped second chunk");

        var secondRead = client.Stream.ReadExactlyAsync(secondReceived).AsTask();
        await Task.Delay(250);
        Expect(!secondRead.IsCompleted, "the dropped out-of-order chunk is not buffered or delivered later");

        session.Peer.SendSegment(secondSequence, second);
        await secondRead.WaitAsync(WaitTimeout);
        Expect(secondReceived.AsSpan().SequenceEqual(second), "the retransmitted second chunk is delivered");
        session.Peer.ClientNext = checked(secondSequence + (uint)second.Length);
        Console.WriteLine("  ahead-of-gap chunk dropped, duplicate ACK sent, byte delivered only after retransmission (no reassembly/SACK)");
    }

    private static async Task UnknownEndpointRstAsync()
    {
        var clientAddress = IPAddress.Parse("10.0.0.1");
        var serverAddress = IPAddress.Parse("10.0.0.2");
        await using var session = SpikeSession.Create(clientAddress, serverAddress, serverPort: 8080);
        session.Listener.Dispose();
        session.Peer.SendSyn(isn: 7000, options: MssOption(1460));
        var answer = await session.Peer.ReceiveAsync(WaitTimeout);
        Expect(answer.Reset, "a SYN to an endpoint with no listener must draw a reset");
        Expect(answer.AcknowledgmentNumber == 7001, "the reset acknowledges the SYN's sequence number");
        Expect(answer.SourcePort == 8080 && answer.DestinationPort == 49152,
            "the reset is sent back from the unbound destination endpoint");
        Console.WriteLine("  SYN to unbound port -> RST (no silent accept)");
    }

    private static async Task MaxConnectionsAdmissionAsync()
    {
        var options = new LocalTcpStackOptions {
            MaxConnections = 2,
            AcceptQueueCapacity = 8,
            IdleTimeout = TimeSpan.FromSeconds(30),
            IdleCheckInterval = TimeSpan.FromSeconds(1)
        };
        await using var session = SpikeSession.Create(
            IPAddress.Parse("10.0.0.1"), IPAddress.Parse("10.0.0.2"), options: options);

        session.Peer.SendSyn(isn: 1000, options: MssOption(1460), sourcePort: 50001);
        session.Peer.SendSyn(isn: 2000, options: MssOption(1460), sourcePort: 50002);
        session.Peer.SendSyn(isn: 3000, options: MssOption(1460), sourcePort: 50003);

        var byPort = new Dictionary<int, TcpSegment>();
        for (var i = 0; i < 3; i++) {
            var answer = await session.Peer.ReceiveAsync(WaitTimeout);
            Expect(answer.IpChecksumValid && answer.TcpChecksumValid, "admission response checksums are valid");
            byPort.Add(answer.DestinationPort, answer);
        }

        Expect(byPort.Count == 3, "all three SYNs must receive an answer");
        Expect(byPort[50001] is { Syn: true, Ack: true, Reset: false }, "first half-open connection is admitted");
        Expect(byPort[50002] is { Syn: true, Ack: true, Reset: false }, "second half-open connection is admitted");
        Expect(byPort[50003].Reset, "the third connection over MaxConnections=2 must be reset");
        Console.WriteLine("  MaxConnections=2: first two SYNs -> SYN-ACK, third SYN -> RST");
    }

    private static async Task<TcpSegment> ReceiveDataAsync(MemoryTcpPeer peer, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (true) {
            var remaining = timeout - clock.Elapsed;
            if (remaining <= TimeSpan.Zero)
                throw new TimeoutException($"No data segment within {timeout.TotalMilliseconds:F0} ms.");
            var segment = await peer.ReceiveAsync(remaining);
            Expect(segment.IpChecksumValid && segment.TcpChecksumValid, "IP/TCP checksum from the stack is invalid");
            if (segment.Payload.Length > 0)
                return segment;
        }
    }

    private static async Task<TcpSegment> ReceivePureAckAsync(MemoryTcpPeer peer, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (true) {
            var remaining = timeout - clock.Elapsed;
            if (remaining <= TimeSpan.Zero)
                throw new TimeoutException($"No pure ACK within {timeout.TotalMilliseconds:F0} ms.");
            var segment = await peer.ReceiveAsync(remaining);
            Expect(segment.IpChecksumValid && segment.TcpChecksumValid, "IP/TCP checksum from the stack is invalid");
            if (segment.Ack && segment.Payload.Length == 0 && !segment.Syn && !segment.Fin && !segment.Reset)
                return segment;
        }
    }
}
