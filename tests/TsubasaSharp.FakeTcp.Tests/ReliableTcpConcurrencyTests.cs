using TsubasaSharp.FakeTcp;
using Xunit;
using Xunit.Abstractions;

namespace TsubasaSharp.FakeTcp.Tests;

/// <summary>
/// Deterministic lossy-network simulation for many reliable fake-TCP flows sharing
/// one server port. Every flow uses its own Random seed and virtual clock, but all
/// flows run concurrently on thread-pool tasks; the simulation is fully reproducible.
/// </summary>
public sealed class ReliableTcpConcurrencyTests
{
    private static readonly Ipv4Address Loopback = Ipv4Address.Parse("127.0.0.1");
    private const ushort ServerPort = 45230;
    private const int MaxPayload = 300;
    private const int MaxTicks = 20_000;

    private readonly record struct InFlight(bool ToServer, byte[] Packet, int DueTick);

    private sealed record FlowOutcome(int Flow, int Rounds, ReliableTcpStatistics Client, ReliableTcpStatistics Server);

    private readonly ITestOutputHelper _output;

    public ReliableTcpConcurrencyTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task ConcurrentLossyFlows_CompleteExactlyOnce_AndReleaseResources()
    {
        const int FlowCount = 16;
        Task<FlowOutcome>[] tasks = new Task<FlowOutcome>[FlowCount];
        for (int i = 0; i < FlowCount; i++)
        {
            int flow = i;
            tasks[i] = Task.Run(() => RunFlow(flow));
        }

        FlowOutcome[] outcomes = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(FlowCount, outcomes.Length);
        Array.Sort(outcomes, static (a, b) => a.Flow.CompareTo(b.Flow));
        for (int i = 0; i < FlowCount; i++)
            Assert.Equal(i, outcomes[i].Flow);

        long retransmissions = outcomes.Sum(static o => o.Client.Retransmissions + o.Server.Retransmissions);
        long duplicates = outcomes.Sum(static o => o.Client.DuplicateSegments + o.Server.DuplicateSegments);
        long outOfOrder = outcomes.Sum(static o => o.Client.OutOfOrderSegments + o.Server.OutOfOrderSegments);
        Assert.True(retransmissions > 0, "the lossy run must observe retransmissions");
        Assert.True(duplicates > 0, "the lossy run must observe duplicate segments");
        Assert.True(outOfOrder > 0, "delayed copies must produce out-of-order segments");
        Assert.All(outcomes, static o => Assert.InRange(o.Rounds, 1, MaxTicks - 1));
        _output.WriteLine(
            $"flows={FlowCount} completed={outcomes.Length} max_rounds={outcomes.Max(static o => o.Rounds)} " +
            $"total_rounds={outcomes.Sum(static o => o.Rounds)} retransmissions={retransmissions} " +
            $"duplicates={duplicates} out_of_order={outOfOrder}");
    }

    private static FlowOutcome RunFlow(int flow)
    {
        Random rng = new(0x51A7 + flow * 104729);
        ReliableTcpOptions options = new()
        {
            MaxSegmentPayload = MaxPayload,
            MaxSendBufferedBytes = 4096,
            MaxSendBufferedSegments = 64,
            MaxReceiveBufferedBytes = 4096,
            MaxReceiveBufferedSegments = 64,
            MaxDeliveredDatagrams = 64,
            MaxOutgoingPackets = 256,
            InitialRto = TimeSpan.FromMilliseconds(20),
            MaxRto = TimeSpan.FromMilliseconds(200),
        };
        ushort clientPort = (ushort)(41000 + flow);
        uint clientIsn = (uint)rng.NextInt64(0, 1L + uint.MaxValue);
        uint serverIsn = (uint)rng.NextInt64(0, 1L + uint.MaxValue);
        ReliableTcpEndpoint client = new(Loopback, clientPort, Loopback, ServerPort, clientIsn, isServer: false, options);
        ReliableTcpEndpoint server = new(Loopback, ServerPort, Loopback, clientPort, serverIsn, isServer: true, options);

        byte[][] clientToServer = CreateDatagrams(rng, 12);
        byte[][] serverToClient = CreateDatagrams(rng, 12);
        List<InFlight> inFlight = new();

        void Put(byte[]? packet, bool toServer, int tick)
        {
            if (packet is null)
                return;
            int copies = rng.Next(100) < 20 ? 2 : 1;
            for (int copy = 0; copy < copies; copy++)
            {
                if (rng.Next(100) < 28)
                    continue; // independent loss for each copy
                inFlight.Add(new InFlight(toServer, packet, tick + 1 + rng.Next(4)));
            }
        }

        void DrainOutgoing(ReliableTcpEndpoint sender, bool toServer, int tick)
        {
            while (sender.TryDequeueOutgoing(out byte[]? packet))
                Put(packet, toServer, tick);
        }

        byte[]? first = client.Open(TimeSpan.Zero);
        Assert.NotNull(first);
        Put(first, true, 0);

        int clientSent = 0, serverSent = 0, clientReceived = 0, serverReceived = 0;
        bool clientClosing = false, serverClosing = false;
        bool completed = false;
        int completedTick = -1;

        for (int tick = 0; tick < MaxTicks; tick++)
        {
            TimeSpan now = TimeSpan.FromMilliseconds(tick * 5.0);
            for (int i = inFlight.Count - 1; i >= 0; i--)
            {
                InFlight entry = inFlight[i];
                if (entry.DueTick > tick)
                    continue;
                inFlight.RemoveAt(i);
                if (entry.ToServer)
                    server.OnPacket(entry.Packet, now);
                else
                    client.OnPacket(entry.Packet, now);
            }

            DrainOutgoing(client, toServer: true, tick);
            DrainOutgoing(server, toServer: false, tick);

            if (IsSendable(client.State) && clientSent < clientToServer.Length &&
                client.TrySend(clientToServer[clientSent], now, out byte[]? clientPacket))
            {
                clientSent++;
                Put(clientPacket, true, tick);
            }
            if (IsSendable(server.State) && serverSent < serverToClient.Length &&
                server.TrySend(serverToClient[serverSent], now, out byte[]? serverPacket))
            {
                serverSent++;
                Put(serverPacket, false, tick);
            }

            while (client.TryReceive(out byte[]? received))
            {
                Assert.True(clientReceived < serverToClient.Length, $"flow {flow} tick {tick}: client received too many datagrams");
                Assert.Equal(serverToClient[clientReceived], received);
                clientReceived++;
            }
            while (server.TryReceive(out byte[]? received))
            {
                Assert.True(serverReceived < clientToServer.Length, $"flow {flow} tick {tick}: server received too many datagrams");
                Assert.Equal(clientToServer[serverReceived], received);
                serverReceived++;
            }

            if (!clientClosing && clientSent == clientToServer.Length && clientReceived == serverToClient.Length &&
                client.State is ReliableTcpState.Established or ReliableTcpState.CloseWait)
            {
                clientClosing = true;
                Put(client.Close(now), true, tick);
            }
            if (!serverClosing && serverSent == serverToClient.Length && serverReceived == clientToServer.Length &&
                server.State is ReliableTcpState.Established or ReliableTcpState.CloseWait)
            {
                serverClosing = true;
                Put(server.Close(now), false, tick);
            }

            client.OnTick(now);
            server.OnTick(now);
            DrainOutgoing(client, toServer: true, tick);
            DrainOutgoing(server, toServer: false, tick);

            if (client.State == ReliableTcpState.Closed && server.State == ReliableTcpState.Closed &&
                clientReceived == serverToClient.Length && serverReceived == clientToServer.Length)
            {
                completed = true;
                completedTick = tick;
                break;
            }
        }

        string context = $"flow {flow}: completed={completed} tick={completedTick} clientState={client.State} serverState={server.State} " +
            $"clientSent={clientSent} serverSent={serverSent} clientReceived={clientReceived} serverReceived={serverReceived} " +
            $"clientPending={client.PendingSendBytes}/{client.PendingSendSegments} serverPending={server.PendingSendBytes}/{server.PendingSendSegments} " +
            $"clientBuffered={client.ReceiveBufferedBytes}/{client.ReceiveBufferedSegments} serverBuffered={server.ReceiveBufferedBytes}/{server.ReceiveBufferedSegments} " +
            $"clientOutgoing={client.OutgoingPackets} serverOutgoing={server.OutgoingPackets}";
        Assert.True(completed, "flow did not complete within the deterministic tick bound: " + context);
        Assert.False(client.ClosedByReset, context);
        Assert.False(server.ClosedByReset, context);
        Assert.Equal(0, client.PendingSendBytes);
        Assert.Equal(0, client.PendingSendSegments);
        Assert.Equal(0, server.PendingSendBytes);
        Assert.Equal(0, server.PendingSendSegments);
        Assert.Equal(0, client.ReceiveBufferedBytes);
        Assert.Equal(0, client.ReceiveBufferedSegments);
        Assert.Equal(0, server.ReceiveBufferedBytes);
        Assert.Equal(0, server.ReceiveBufferedSegments);
        Assert.Equal(0, client.QueuedDatagrams);
        Assert.Equal(0, server.QueuedDatagrams);
        Assert.Equal(0, client.OutgoingPackets);
        Assert.Equal(0, server.OutgoingPackets);
        Assert.Equal(serverToClient.Length, clientReceived);
        Assert.Equal(clientToServer.Length, serverReceived);
        Assert.Equal(serverToClient.Length, client.Statistics.DeliveredDatagrams);
        Assert.Equal(clientToServer.Length, server.Statistics.DeliveredDatagrams);
        return new FlowOutcome(flow, completedTick, client.Statistics, server.Statistics);
    }

    private static byte[][] CreateDatagrams(Random rng, int count)
    {
        byte[][] result = new byte[count][];
        for (int i = 0; i < count; i++)
            result[i] = TestHelpers.Pattern(rng.Next(1, MaxPayload + 1), rng.Next(1, 256));
        return result;
    }

    private static bool IsSendable(ReliableTcpState state) =>
        state is ReliableTcpState.Established or ReliableTcpState.CloseWait;
}
