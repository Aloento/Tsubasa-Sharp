using System.Diagnostics;
using System.Net;
using System.Threading.Channels;
using VpnHood.Net.TcpStack;
using VpnHood.Net.Toolkit.Net;

namespace TunStackSpike;

/// <summary>
/// Optional coarse sample of memory held by established connections and unread
/// inbound data. This is an in-process link, not a TUN adapter or a leak test.
/// </summary>
internal static class MemoryProbe
{
    private const int ServerPort = 8080;
    private const int FirstClientPort = 50000;
    private static readonly IPAddress ClientAddress = IPAddress.Parse("10.0.0.1");
    private static readonly IPAddress ServerAddress = IPAddress.Parse("10.0.0.2");

    public static async Task RunAsync()
    {
        Console.WriteLine("Memory probe: in-process packet injection only; process samples are not a budget or a leak test.");
        await RunScenarioAsync("warmup", LocalTcpStackOptions.Default, connections: 8, bytesPerConnection: 0, print: false);
        await RunScenarioAsync("default idle", LocalTcpStackOptions.Default, connections: 512, bytesPerConnection: 0, print: true);
        await RunScenarioAsync("default buffered", LocalTcpStackOptions.Default, connections: 256, bytesPerConnection: 32 * 1024, print: true);
        await RunScenarioAsync("ios idle", LocalTcpStackOptions.Ios, connections: 40, bytesPerConnection: 0, print: true);
        await RunScenarioAsync("ios buffered", LocalTcpStackOptions.Ios, connections: 40, bytesPerConnection: 8 * 1024, print: true);
    }

    private static (long Managed, long WorkingSet, long Private) Snapshot()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        return (GC.GetTotalMemory(forceFullCollection: true), process.WorkingSet64, process.PrivateMemorySize64);
    }

    private static async Task RunScenarioAsync(
        string name, LocalTcpStackOptions options, int connections, int bytesPerConnection, bool print)
    {
        // Let the caller release the previous scenario's Task before taking the
        // baseline; otherwise its loaded objects can still be reachable here.
        await Task.Yield();
        var before = Snapshot();
        var outbound = Channel.CreateUnbounded<byte[]>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
        using var stack = new LocalTcpStack(options);
        using var listener = stack.Listen(new IpEndPointValue(ServerAddress, ServerPort));
        var primary = new MemoryTcpPeer(
            stack, ClientAddress, ServerAddress, FirstClientPort, ServerPort,
            attachSendHandler: true, outbound: outbound);
        var peers = new List<MemoryTcpPeer>(connections);
        using var runCts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var accepted = new List<LocalTcpClient>(connections);
        var acceptTask = Task.Run(async () => {
            try {
                await foreach (var client in listener.AcceptAllAsync(runCts.Token))
                    accepted.Add(client);
            }
            catch (OperationCanceledException) {
            }
        });

        try {
            for (var i = 0; i < connections; i++) {
                var port = FirstClientPort + i;
                var peer = i == 0
                    ? primary
                    : new MemoryTcpPeer(
                        stack, ClientAddress, ServerAddress, port, ServerPort,
                        attachSendHandler: false, outbound: outbound);
                peers.Add(peer);
                peer.SendSyn(isn: 1000u + (uint)i, options: Program.MssOption(1460));
                var synAck = await primary.ReceiveAsync(TimeSpan.FromSeconds(10), runCts.Token);
                Program.Expect(synAck.DestinationPort == port && synAck.Syn && synAck.Ack,
                    $"memory probe: unexpected answer to SYN from port {port}");
                peer.ServerNext = checked(synAck.SequenceNumber + 1);
                peer.SendAck();

                var acceptClock = Stopwatch.StartNew();
                while (accepted.Count <= i) {
                    if (acceptClock.Elapsed > TimeSpan.FromSeconds(10))
                        throw new TimeoutException($"memory probe: connection {i} was not accepted");
                    await Task.Delay(1);
                }
            }

            if (bytesPerConnection > 0) {
                const int chunkSize = 1460;
                var chunk = new byte[chunkSize];
                for (var i = 0; i < chunk.Length; i++)
                    chunk[i] = (byte)i;

                foreach (var peer in peers) {
                    var remaining = bytesPerConnection;
                    while (remaining > 0) {
                        var take = Math.Min(chunkSize, remaining);
                        peer.SendData(take == chunkSize ? chunk : chunk.AsSpan(0, take).ToArray());
                        remaining -= take;
                        while (primary.RawOutbound.TryRead(out _)) { }
                    }
                }

                var expectedBuffered = (long)connections * bytesPerConnection;
                var fillClock = Stopwatch.StartNew();
                while (stack.Diagnostics.TotalPipeBufferedBytes < expectedBuffered) {
                    if (fillClock.Elapsed > TimeSpan.FromSeconds(10)) {
                        throw new TimeoutException(
                            $"memory probe: buffered {stack.Diagnostics.TotalPipeBufferedBytes} of {expectedBuffered} bytes");
                    }
                    await Task.Delay(5);
                    while (primary.RawOutbound.TryRead(out _)) { }
                }
                while (primary.RawOutbound.TryRead(out _)) { }
            }

            var after = Snapshot();
            if (!print)
                return;

            var managedDelta = after.Managed - before.Managed;
            Console.WriteLine($"{name}: connections={connections}, buffered={stack.Diagnostics.TotalPipeBufferedBytes:N0} B, " +
                $"ConnectionCount={stack.Diagnostics.ConnectionCount}, PeakConnectionCount={stack.Diagnostics.PeakConnectionCount}");
            Console.WriteLine($"  baseline: managed={before.Managed:N0} B, workingSet={before.WorkingSet:N0} B, private={before.Private:N0} B");
            Console.WriteLine($"  loaded:   managed={after.Managed:N0} B, workingSet={after.WorkingSet:N0} B, private={after.Private:N0} B");
            Console.WriteLine($"  delta:    managed={managedDelta:N0} B, workingSet={after.WorkingSet - before.WorkingSet:N0} B, " +
                $"private={after.Private - before.Private:N0} B, perConnectionManaged={managedDelta / connections:N0} B");
        }
        finally {
            await runCts.CancelAsync();
            foreach (var client in accepted)
                await client.DisposeAsync();
            try {
                await acceptTask.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (OperationCanceledException) {
            }
            catch (TimeoutException) {
            }
        }
    }
}
